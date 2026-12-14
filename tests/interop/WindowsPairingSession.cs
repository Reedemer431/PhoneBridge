using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using PhoneBridge.Interop;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]

internal static class WindowsPairingSession
{
    private static int Main(string[] args)
    {
        var pcName = "PhoneBridge pairing fixture PC " + Guid.NewGuid();
        var androidName = "PhoneBridge pairing fixture handset " + Guid.NewGuid();
        try
        {
            var json = new JavaScriptSerializer();
            var vectors = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(args[0]));
            VerifyManualVector(vectors);
            var file = Path.Combine(args[1], "pair-slots-" + Guid.NewGuid().ToString("N") + ".json");
            var point = PayloadField((Dictionary<string, object>)vectors["frames"], "okA", "point");
            VerifyJournalRecovery(pcName, androidName, file, json, point);
            Console.WriteLine("SPAKE2 vectors match; LAN and RFCOMM attempts share one lock window. No-LAN QR proof accepted over the RFCOMM carrier fixture. Journal recovered across carriers and restarts.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException());
            return 1;
        }
        finally
        {
            DeleteKey(androidName);
            DeleteKey(pcName);
        }
    }

    private static void VerifyManualVector(Dictionary<string, object> vector)
    {
        var attempts = (System.Collections.IList)vector["manualAttempts"];
        var frames = (Dictionary<string, object>)vector["frames"];
        var tls = (Dictionary<string, object>)vector["tls"];
        var androidPin = (string)((Dictionary<string, object>)tls["android"])["pin"];
        var pcPin = (string)((Dictionary<string, object>)tls["windows"])["pin"];
        foreach (Dictionary<string, object> attempt in attempts)
        {
            var input = (Dictionary<string, object>)attempt["input"];
            var prefix = (string)attempt["prefix"];
            var pointA = PayloadField(frames, prefix + "A", "point");
            var pointB = PayloadField(frames, prefix + "B", "point");
            var confirmA = PayloadField(frames, prefix + "Ca", "mac");
            using (var actual = ManualPairing.Respond((string)input["pcCode"], (string)input["sessionId"],
                (string)input["txId"], Decode((string)input["nonce"]), PairFrame.FromHex(androidPin),
                PairFrame.FromHex(pcPin), Decode(pointA), PairFrame.FromHex((string)input["yHex"])))
            {
                Require(PairFrame.Encode(actual.Point) == pointB, "server P-256 share differs from contract vector");
                bool matching = PairFrame.Encode(actual.ConfirmA) == confirmA;
                Require(matching == (prefix == "ok"), "server accepted a wrong confirmation");
                if (matching)
                    Require(PairFrame.Encode(actual.ConfirmB) == PayloadField(frames, prefix + "Cb", "mac"),
                        "server confirmation differs from contract vector");
            }
        }
    }

    private static string PayloadField(Dictionary<string, object> frames, string name, string field) =>
        (string)((Dictionary<string, object>)frames[name])[field];

    private static void VerifyJournalRecovery(string pcName, string handsetName, string file, JavaScriptSerializer json,
        string publicPoint)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(2);
        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            using (var pc = LanIdentity.Load(pcName))
            using (var cng = CngKey.Create(CngAlgorithm.ECDsaP256, handsetName, new CngKeyCreationParameters
            {
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.Signing
            }))
            using (var signer = new ECDsaCng(cng))
            using (var phone = new CertificateRequest("CN=PhoneBridge test handset", signer, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1)))
            {
                var phonePin = LanIdentity.PublicKeyFingerprint(phone);
                var store = new PairBindingStore(file);
                var old = new PairTransaction
                {
                    BindingId = Guid.NewGuid().ToString("D"), TxId = Guid.NewGuid().ToString("D"),
                    SessionId = Guid.NewGuid().ToString("D"), AndroidPin = new string('a', 64),
                    PcPin = PairFrame.Hex(pc.Fingerprint), Confirmed = true, State = "COMMITTED"
                };
                store.Save(old, old.BindingId);
                var pairing = Create(pc, file);
                var window = pairing.Open("QR", true, Array.Empty<string>(), bluetooth: true);
                var qr = pairing.QrPayload(window);
                Require(qr.StartsWith("phonebridge:pair:v1:") && qr.Length <= 666, "QR is present and within encoder capacity");
                var qrPayload = json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Decode(qr.Substring(20))));
                Require(((System.Collections.IList)qrPayload["lanCandidates"]).Count == 0, "Bluetooth-only QR has no LAN address");
                var credential = Decode((string)qrPayload["credential"]);
                var transactionId = Guid.NewGuid().ToString("D");
                PairTransaction tuple = null;
                byte[] firstLeaf = null;
                Exchange(listener, pairing, pc.Fingerprint, phone, stream =>
                {
                    firstLeaf = new X509Certificate2(stream.RemoteCertificate).RawData;
                    PairFrame.Send(stream, "PAIR_OPEN", null, "txId", transactionId, "method", "QR");
                    var challenge = PairFrame.Read(stream);
                    Require(challenge.String("type") == "PAIR_CHALLENGE", "QR challenge received");
                    var session = challenge.Id("sessionId");
                    Require(session == (string)qrPayload["sessionId"], "same window ID as scanned QR");
                    byte[] secretHash;
                    using (var hash = SHA256.Create()) secretHash = hash.ComputeHash(credential);
                    var bytes = PairFrame.Fields(Encoding.ASCII.GetBytes("PhoneBridge/QR-Proof/1"),
                        DesktopPairing.IdBytes(session), DesktopPairing.IdBytes(transactionId), challenge.Binary("nonce", 32),
                        phonePin, pc.Fingerprint, secretHash);
                    PairFrame.Send(stream, "PAIR_QR_PROOF", null, "sessionId", session, "txId", transactionId,
                        "credential", PairFrame.Encode(credential), "clientCert", PairFrame.Encode(phone.RawData),
                        "signature", PairFrame.Encode(Der(signer.SignData(bytes, HashAlgorithmName.SHA256))));
                    var prepare = PairFrame.Read(stream);
                    Require(prepare.String("type") == "PAIR_PREPARE", "old device retained until readiness");
                    tuple = new PairTransaction { SessionId = session, TxId = transactionId, BindingId = prepare.Id("bindingId") };
                }, bluetooth: true);
                Require(pairing.Active.BindingId == old.BindingId && pairing.HasPrepared, "disconnect before READY retains old binding");
                Exchange(listener, pairing, pc.Fingerprint, phone, stream =>
                {
                    PairFrame.Send(stream, "PAIR_OPEN", null, "txId", Guid.NewGuid().ToString("D"), "method", "QR");
                    Require(PairFrame.Read(stream).String("code") == "PAIR_REJECTED", "prepared transaction excludes a new OPEN on LAN");
                });
                pairing = Create(pc, file);
                Exchange(listener, pairing, pc.Fingerprint, phone, stream =>
                {
                    Require(!PairFrame.Equal(firstLeaf, new X509Certificate2(stream.RemoteCertificate).RawData),
                        "fresh pairing handshake certificate preserves only the underlying key");
                    PairFrame.Send(stream, "PAIR_STATUS", tuple);
                    Require(PairFrame.Read(stream).String("state") == "PREPARED", "prepared decision restored");
                    Require(PairFrame.Read(stream).String("type") == "PAIR_PREPARE", "prepare retransmitted");
                    PairFrame.Send(stream, "PAIR_READY", tuple);
                    Require(PairFrame.Read(stream).String("type") == "PAIR_COMMIT", "commit sent only after READY");
                });
                Require(pairing.Active.BindingId == tuple.BindingId && !pairing.Active.Confirmed, "commit is durable, business admission awaits confirmation");
                pairing = Create(pc, file);
                Exchange(listener, pairing, pc.Fingerprint, phone, stream =>
                {
                    PairFrame.Send(stream, "PAIR_STATUS", tuple);
                    Require(PairFrame.Read(stream).String("state") == "COMMITTED", "commit survives restart");
                    Require(PairFrame.Read(stream).String("type") == "PAIR_COMMIT", "commit retransmitted");
                    PairFrame.Send(stream, "PAIR_COMMITTED", tuple);
                }, bluetooth: true);
                Require(pairing.Active.Confirmed && pairing.Active.AndroidPin == PairFrame.Hex(phonePin), "only new handset becomes business eligible");

                Exchange(listener, pairing, pc.Fingerprint, phone, stream =>
                {
                    PairFrame.Send(stream, "PAIR_STATUS", old);
                    Require(PairFrame.Read(stream).String("code") == "PAIR_REJECTED", "retired transaction cannot recover");
                });
                window = pairing.Open("QR", true, new[] { endpoint.ToString() });
                var legacyQr = json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Decode(pairing.QrPayload(window).Substring(20))));
                var legacyCandidates = (System.Collections.IList)legacyQr["lanCandidates"];
                Require(legacyQr.Count == 6 && legacyCandidates.Count == 1 && (string)legacyCandidates[0] == endpoint.ToString(),
                    "LAN QR preserves the legacy six-field format and the real endpoint");
                window.Expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Exchange(listener, pairing, pc.Fingerprint, phone, stream =>
                {
                    PairFrame.Send(stream, "PAIR_OPEN", null, "txId", Guid.NewGuid().ToString("D"), "method", "QR");
                    Require(PairFrame.Read(stream).String("code") == "PAIR_WINDOW_EXPIRED", "expiry boundary is exclusive");
                });
                Require(pairing.Active.BindingId == tuple.BindingId, "expired pairing does not disturb active slot");
                window = pairing.Open("MANUAL", true, new[] { endpoint.ToString() });
                for (int attempt = 1; attempt <= 5; attempt++)
                {
                    Exchange(listener, pairing, pc.Fingerprint, phone, stream =>
                    {
                        var tx = Guid.NewGuid().ToString("D");
                        PairFrame.Send(stream, "PAIR_OPEN", null, "txId", tx, "method", "MANUAL");
                        var challenge = PairFrame.Read(stream);
                        var session = challenge.Id("sessionId");
                        PairFrame.Send(stream, "PAIR_SPAKE_A", null, "sessionId", session, "txId", tx, "point", publicPoint);
                        Require(PairFrame.Read(stream).String("type") == "PAIR_SPAKE_B", "server returned valid SPAKE2 share");
                        PairFrame.Send(stream, "PAIR_CONFIRM_A", null, "sessionId", session, "txId", tx,
                            "mac", PairFrame.Encode(new byte[32]));
                        var rejected = PairFrame.Read(stream);
                        Require(rejected.String("code") == (attempt < 5 ? "INVALID_PAIRING_CODE" : "PAIRING_ATTEMPTS_EXCEEDED"),
                            "incorrect manual attempt is rejected");
                        Require(rejected.Number("remainingManualAttempts") == 5 - attempt, "wrong attempt counted once");
                    }, bluetooth: attempt % 2 == 1);
                }
                Require(window.Attempts == 0 && pairing.Active.BindingId == tuple.BindingId, "manual lock preserves old binding");
                Array.Clear(credential, 0, credential.Length);
            }
        }
        finally { listener.Stop(); File.Delete(file); }
    }

    private static DesktopPairing Create(LanIdentity identity, string file) =>
        new DesktopPairing(identity, new PairBindingStore(file), _ => { }, () => { });

    private static void Exchange(TcpListener listener, DesktopPairing pairing, byte[] serverPin, X509Certificate2 phone,
        Action<SslStream> operation, bool bluetooth = false)
    {
        var worker = Task.Run(() =>
        {
            using (var accepted = listener.AcceptTcpClient()) pairing.Run(LanIdentity.Configure(accepted), bluetooth);
        });
        using (var socket = new TcpClient())
        {
            socket.ReceiveTimeout = 7000;
            socket.Connect((IPEndPoint)listener.LocalEndpoint);
            using (var stream = new SslStream(socket.GetStream(), false, (_, cert, __, ___) =>
            {
                using (var leaf = new X509Certificate2(cert))
                    return PairFrame.Equal(LanIdentity.PublicKeyFingerprint(leaf), serverPin);
            }, (_, __, ___, ____, _____) => phone))
            {
                var collection = new X509CertificateCollection { phone };
                stream.AuthenticateAsClient("fixture", collection, SslProtocols.None, false);
                operation(stream);
            }
        }
        Require(worker.Wait(8000), "pairing worker timed out");
    }

    private static byte[] Der(byte[] raw)
    {
        var buffer = new List<byte> { 0x30, 0 };
        for (int offset = 0; offset < 64; offset += 32)
        {
            int start = offset;
            while (start < offset + 31 && raw[start] == 0) start++;
            bool pad = (raw[start] & 0x80) != 0;
            buffer.Add(2);
            buffer.Add((byte)(offset + 32 - start + (pad ? 1 : 0)));
            if (pad) buffer.Add(0);
            while (start < offset + 32) buffer.Add(raw[start++]);
        }
        buffer[1] = (byte)(buffer.Count - 2);
        return buffer.ToArray();
    }

    private static byte[] Decode(string text)
    {
        text = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='));
    }

    private static void DeleteKey(string name)
    {
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        if (CngKey.Exists(name, provider))
            using (var key = CngKey.Open(name, provider)) key.Delete();
    }

    private static void Require(bool check, string error)
    {
        if (!check) throw new InvalidDataException(error);
    }
}
