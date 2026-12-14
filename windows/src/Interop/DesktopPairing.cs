using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Xml;

namespace PhoneBridge.Interop
{
    internal sealed class DesktopPairing
    {
        internal const int PairPort = 42736;
        internal const int BusinessPort = 42735;
        private const int WindowSeconds = 120;
        private readonly object _gate = new object();
        private readonly LanIdentity _identity;
        private readonly PairBindingStore _store;
        private readonly Action<PairTransaction> _bindingChanged;
        private readonly Action _windowChanged;
        private PairWindow _window;
        private string _expiredSession, _expiredMethod;

        internal DesktopPairing(LanIdentity identity, PairBindingStore store, Action<PairTransaction> bindingChanged,
            Action windowChanged)
        {
            _identity = identity;
            _store = store;
            _bindingChanged = bindingChanged;
            _windowChanged = windowChanged;
        }

        internal PairTransaction Active { get { lock (_gate) return _store.Slots.Active; } }
        internal bool HasPrepared { get { lock (_gate) { ExpirePrepared(); return _store.Slots.Prepared != null; } } }
        internal bool CanRecover { get { lock (_gate) return _store.Slots.Decisions.Any(decision =>
            decision.State != "COMMITTED" || decision.BindingId == _store.Slots.ActiveId); } }

        internal PairWindow Open(string method, bool overwrite, string[] candidates, bool bluetooth = false)
        {
            lock (_gate)
            {
                ExpirePrepared();
                if (_store.Slots.Prepared != null || (_store.Slots.Active != null && !overwrite))
                    throw new PairRejected("PAIR_REJECTED");
                CloseWindow();
                _expiredSession = _expiredMethod = null;
                if (candidates.Length == 0 && !bluetooth) throw new PairRejected("LINK_UNAVAILABLE");
                var window = new PairWindow
                {
                    Id = Guid.NewGuid().ToString("D"),
                    Method = method,
                    Secret = method == "QR" ? PairFrame.RandomBytes(32) : null,
                    Code = method == "MANUAL" ? ManualCode() : null,
                    PriorBindingId = _store.Slots.ActiveId,
                    Expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + WindowSeconds,
                    Started = Stopwatch.GetTimestamp(),
                    Candidates = candidates.Take(8).ToArray()
                };
                _window = window;
                return window;
            }
        }

        internal PairWindow Window
        {
            get
            {
                lock (_gate)
                {
                    if (_window != null && _window.Expired)
                    {
                        _expiredSession = _window.Id;
                        _expiredMethod = _window.Method;
                        CloseWindow();
                    }
                    return _window;
                }
            }
        }

        internal string QrPayload(PairWindow window)
        {
            lock (_gate)
            {
                if (_window != window || window.Secret == null || window.Expired) return null;
                for (int count = window.Candidates.Length, minimum = Math.Min(1, count); count >= minimum; count--)
                {
                    string uri = "phonebridge:pair:v1:" + PairFrame.Encode(PairFrame.JsonBytes(new
                    {
                        v = 1,
                        sessionId = window.Id,
                        lanCandidates = window.Candidates.Take(count).ToArray(),
                        pcPin = PairFrame.Hex(_identity.Fingerprint),
                        credential = PairFrame.Encode(window.Secret),
                        expiresAt = window.Expires
                    }));
                    if (uri.Length <= 666) return uri;
                }
                return null;
            }
        }

        internal void Cancel()
        {
            lock (_gate)
            {
                CloseWindow();
                _expiredSession = _expiredMethod = null;
                var pending = _store.Slots.Prepared;
                if (pending != null) _store.Save(pending.With("ABORTED"), _store.Slots.ActiveId);
            }
        }

        internal void Unbind()
        {
            lock (_gate)
            {
                CloseWindow();
                _expiredSession = _expiredMethod = null;
                _store.Save(_store.Slots.Prepared?.With("ABORTED"), null);
                _bindingChanged(null);
            }
        }

        internal void Run(TcpClient client) => Run(LanIdentity.Configure(client), false);

        internal void Run(Stream carrier, bool bluetooth)
        {
            using (var deadline = new Timer(_ => carrier.Dispose(), null, 15_000, Timeout.Infinite))
            try
            {
                using (var tls = _identity.AcceptPairing(carrier))
                using (var cert = new X509Certificate2(tls.RemoteCertificate))
                {
                    var link = new PairConnection(tls, bluetooth);
                    var pin = LanIdentity.PublicKeyFingerprint(cert);
                    var pc = _identity.Fingerprint;
                    string tx = null;
                    string session = null;
                    try
                    {
                        var first = link.Read();
                        tx = first.Id("txId");
                        if (first.Number("v") != 1) throw new PairRejected("PROTOCOL_VERSION_INCOMPATIBLE");
                        switch (first.String("type"))
                        {
                            case "PAIR_OPEN": Prove(link, cert, first, tx, pin, pc); break;
                            case "PAIR_STATUS":
                                session = first.Id("sessionId");
                                Recover(link, first, tx, PairFrame.Hex(pin)); break;
                            default: throw new PairRejected("PAIR_REJECTED");
                        }
                    }
                    catch (PairRejected rejection)
                    {
                        if (tx != null)
                        {
                            var fields = new System.Collections.Generic.List<object> { "txId", tx, "code", rejection.Code };
                            if (rejection.SessionId != null || session != null)
                                fields.AddRange(new object[] { "sessionId", rejection.SessionId ?? session });
                            if (rejection.Attempts.HasValue)
                                fields.AddRange(new object[] { "remainingManualAttempts", rejection.Attempts.Value });
                            link.Send("PAIR_ERROR", null, fields.ToArray());
                        }
                    }
                    catch (Exception error) when (error is InvalidDataException || error is DecoderFallbackException ||
                        error is XmlException || error is SerializationException || error is FormatException)
                    {
                        if (tx != null) link.Send("PAIR_ERROR", null, "txId", tx, "code", "INVALID_FRAME");
                    }
                }
            }
            catch (Exception error) when (error is IOException || error is SocketException ||
                error is AuthenticationException || error is CryptographicException || error is ObjectDisposedException)
            {
                // A transport failure leaves the persisted decision recoverable.
            }
        }

        private void Prove(PairConnection tls, X509Certificate2 cert, PairFrame first, string tx, byte[] pin, byte[] pc)
        {
            PairWindow window;
            var method = first.String("method");
            lock (_gate)
            {
                ExpirePrepared();
                window = _window;
                if (window == null && method == _expiredMethod)
                    throw new PairRejected("PAIR_WINDOW_EXPIRED", _expiredSession);
                if (window == null || window.Method != method || _store.Slots.Prepared != null ||
                    _store.Slots.Decisions.Exists(item => item.TxId == tx)) throw new PairRejected("PAIR_REJECTED");
                if (window.Expired) throw new PairRejected("PAIR_WINDOW_EXPIRED", window.Id);
                if (window.Attempts == 0) throw new PairRejected("PAIRING_ATTEMPTS_EXCEEDED", window.Id, 0);
            }
            var nonce = PairFrame.RandomBytes(32);
            tls.Send("PAIR_CHALLENGE", null, "txId", tx, "method", method, "sessionId", window.Id,
                "nonce", PairFrame.Encode(nonce), "expiresAt", window.Expires);
            if (method == "QR")
            {
                var proof = ReadStep(tls, "PAIR_QR_PROOF", window.Id, tx);
                var credential = proof.Binary("credential", 32);
                bool valid;
                lock (_gate)
                {
                    valid = _window == window && !window.Expired && PairFrame.Equal(credential, window.Secret);
                }
                if (!valid || !PairFrame.Equal(proof.Binary("clientCert", 8192), cert.RawData))
                    throw new PairRejected("PAIR_REJECTED", window.Id);
                byte[] digest;
                using (var hash = SHA256.Create()) digest = hash.ComputeHash(credential);
                Array.Clear(credential, 0, credential.Length);
                var signingInput = PairFrame.Fields(Encoding.ASCII.GetBytes("PhoneBridge/QR-Proof/1"),
                    IdBytes(window.Id), IdBytes(tx), nonce, pin, pc, digest);
                using (var key = cert.GetECDsaPublicKey())
                {
                    if (key == null || !key.VerifyData(signingInput, RawSignature(proof.Binary("signature", 72)), HashAlgorithmName.SHA256))
                        throw new PairRejected("PAIR_REJECTED", window.Id);
                }
            }
            else
            {
                ConfirmManual(tls, window, tx, nonce, pin, pc);
            }

            PairTransaction prepared;
            lock (_gate)
            {
                if (_window != window || _store.Slots.ActiveId != window.PriorBindingId)
                    throw new PairRejected("PAIR_REJECTED", window.Id);
                if (window.Expired) throw new PairRejected("PAIR_WINDOW_EXPIRED", window.Id);
                prepared = new PairTransaction
                {
                    SessionId = window.Id, TxId = tx, BindingId = Guid.NewGuid().ToString("D"),
                    State = "PREPARED", PriorBindingId = window.PriorBindingId, AndroidPin = PairFrame.Hex(pin),
                    PcPin = PairFrame.Hex(pc), PreparedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };
                _store.Save(prepared, _store.Slots.ActiveId);
                CloseWindow();
            }
            Prepare(tls, prepared);
        }

        private void ConfirmManual(PairConnection tls, PairWindow window, string tx, byte[] nonce, byte[] pin, byte[] pc)
        {
            var session = window.Id;
            var exchange = ReadStep(tls, "PAIR_SPAKE_A", session, tx);
            using (var proof = ManualPairing.Respond(window.Code, session, tx, nonce, pin, pc, exchange.Binary("point", 65)))
            {
                tls.Send("PAIR_SPAKE_B", null, "sessionId", session, "txId", tx,
                    "point", PairFrame.Encode(proof.Point));
                var confirmation = ReadStep(tls, "PAIR_CONFIRM_A", session, tx);
                lock (_gate)
                {
                    if (_window != window) throw new PairRejected("PAIR_REJECTED", session);
                    if (window.Expired) throw new PairRejected("PAIR_WINDOW_EXPIRED", session);
                    if (!PairFrame.Equal(confirmation.Binary("mac", 32), proof.ConfirmA))
                    {
                        window.Attempts--;
                        throw new PairRejected(window.Attempts == 0 ? "PAIRING_ATTEMPTS_EXCEEDED" :
                            "INVALID_PAIRING_CODE", session, window.Attempts);
                    }
                }
                tls.Send("PAIR_CONFIRM_B", null, "sessionId", session, "txId", tx,
                    "mac", PairFrame.Encode(proof.ConfirmB));
            }
        }

        private void Recover(PairConnection tls, PairFrame first, string tx, string pin)
        {
            PairTransaction decision;
            lock (_gate)
            {
                ExpirePrepared();
                decision = _store.Slots.Decisions.Find(item => item.TxId == tx);
                if (decision == null || !decision.Matches(first, pin) ||
                    (decision.State == "COMMITTED" && _store.Slots.ActiveId != decision.BindingId))
                    throw new PairRejected("PAIR_REJECTED");
            }
            tls.Send("PAIR_STATE", decision, "state", decision.State);
            if (decision.State == "PREPARED") Prepare(tls, decision);
            if (decision.State == "COMMITTED") ConfirmCommit(tls, decision);
        }

        private void Prepare(PairConnection tls, PairTransaction transaction)
        {
            tls.Send("PAIR_PREPARE", transaction);
            var ready = ReadStep(tls, "PAIR_READY", transaction.SessionId, transaction.TxId);
            if (ready.Id("bindingId") != transaction.BindingId) throw new PairRejected("PAIR_REJECTED", transaction.SessionId);
            lock (_gate)
            {
                ExpirePrepared();
                if (!ReferenceEquals(_store.Slots.Prepared, transaction) || _store.Slots.ActiveId != transaction.PriorBindingId)
                    throw new PairRejected("PAIR_REJECTED", transaction.SessionId);
                transaction = transaction.With("COMMITTED");
                _store.Save(transaction, transaction.BindingId);
                _bindingChanged(transaction);
            }
            ConfirmCommit(tls, transaction);
        }

        private void ConfirmCommit(PairConnection tls, PairTransaction transaction)
        {
            tls.Send("PAIR_COMMIT", transaction);
            var committed = ReadStep(tls, "PAIR_COMMITTED", transaction.SessionId, transaction.TxId);
            if (committed.Id("bindingId") != transaction.BindingId)
                throw new PairRejected("PAIR_REJECTED", transaction.SessionId);
            lock (_gate)
            {
                var active = _store.Slots.Active;
                if (active?.TxId != transaction.TxId) throw new PairRejected("PAIR_REJECTED", transaction.SessionId);
                if (!active.Confirmed)
                {
                    active = active.With("COMMITTED", true);
                    _store.Save(active, active.BindingId);
                    _bindingChanged(active);
                }
            }
        }

        private void ExpirePrepared()
        {
            var pending = _store.Slots.Prepared;
            if (pending != null && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - pending.PreparedAt >= WindowSeconds)
            {
                _store.Save(pending.With("ABORTED"), _store.Slots.ActiveId);
                _windowChanged();
            }
        }

        private void CloseWindow()
        {
            if (_window == null) return;
            if (_window.Secret != null) Array.Clear(_window.Secret, 0, _window.Secret.Length);
            _window = null;
            _windowChanged();
        }

        private static string ManualCode()
        {
            const uint bound = 100000000;
            uint value;
            do { value = BitConverter.ToUInt32(PairFrame.RandomBytes(4), 0); }
            while (value >= UInt32.MaxValue - UInt32.MaxValue % bound);
            return (value % bound).ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static byte[] IdBytes(string id) => PairFrame.FromHex(id.Replace("-", ""));

        private static PairFrame ReadStep(PairConnection tls, string type, string session, string tx)
        {
            var frame = tls.Read();
            if (frame.Number("v") != 1) throw new PairRejected("PROTOCOL_VERSION_INCOMPATIBLE", session);
            if (frame.String("type") != type || frame.Id("sessionId") != session || frame.Id("txId") != tx)
                throw new PairRejected("PAIR_REJECTED", session);
            return frame;
        }

        private sealed class PairConnection
        {
            private readonly SslStream _tls;
            private readonly bool _bluetooth;
            internal PairConnection(SslStream tls, bool bluetooth) { _tls = tls; _bluetooth = bluetooth; }
            internal PairFrame Read() => PairFrame.Read(_tls, _bluetooth);
            internal void Send(string type, PairTransaction transaction, params object[] fields) =>
                PairFrame.Send(_tls, _bluetooth, type, transaction, fields);
        }

        private static byte[] RawSignature(byte[] der)
        {
            if (der.Length < 8 || der[0] != 0x30 || der[1] != der.Length - 2)
                throw new InvalidDataException();
            var raw = new byte[64];
            int position = 2;
            var order = PairFrame.FromHex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551");
            for (int component = 0; component < 2; component++)
            {
                if (position + 2 > der.Length || der[position++] != 2) throw new InvalidDataException();
                int length = der[position++];
                if (length < 1 || length > 33 || position + length > der.Length || (der[position] & 128) != 0)
                    throw new InvalidDataException();
                if (der[position] == 0)
                {
                    if (length < 2 || (der[position + 1] & 128) == 0) throw new InvalidDataException();
                    position++;
                    length--;
                }
                if (length > 32) throw new InvalidDataException();
                int offset = component * 32;
                Buffer.BlockCopy(der, position, raw, offset + 32 - length, length);
                int compare = 0;
                for (int i = 0; i < 32 && compare == 0; i++) compare = raw[offset + i].CompareTo(order[i]);
                if (compare >= 0) throw new InvalidDataException();
                position += length;
            }
            if (position != der.Length) throw new InvalidDataException();
            return raw;
        }
    }

    internal sealed class PairWindow
    {
        internal string Id, Method, Code, PriorBindingId;
        internal byte[] Secret;
        internal string[] Candidates;
        internal long Expires, Started;
        internal int Attempts = 5;
        internal bool Expired => DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= Expires ||
            Stopwatch.GetTimestamp() - Started >= Stopwatch.Frequency * 120;
    }

    internal sealed class PairRejected : Exception
    {
        internal readonly string Code, SessionId;
        internal readonly int? Attempts;
        internal PairRejected(string code, string session = null, int? attempts = null)
        {
            Code = code;
            SessionId = session;
            Attempts = attempts;
        }
    }
}
