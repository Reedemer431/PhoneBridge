using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Threading;
using PhoneBridge.Desktop.Contracts;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("WindowsM3Lifecycle")]

namespace PhoneBridge.Interop
{
    // All coordinator state is confined to the gateway dispatcher.
    internal sealed class DesktopDirect : IDisposable
    {
        internal const string Capability = "WIFI_DIRECT_BOOTSTRAP";
        internal const int TurboWaitMs = 6_500;
        private const int InvitationMs = 120_000;
        private readonly Dispatcher _dispatcher;
        private readonly Action _changed;
        private readonly Func<long> _clock;
        private readonly Action<TcpClient, DirectLanLease> _accept;
        private readonly Func<long, byte[], int> _queue;
        private readonly IDesktopDirectPlatform _platform;
        private readonly string _binding;
        private readonly byte[] _credentialKey;
        private readonly byte[] _credentialPins;
        private int _credentialRotation;
        private long _path, _invitationPath;
        private WireHeader _hello;
        private string _request;
        private object _attempt;
        private bool _regularLan, _disposed, _autoSuppressed, _turboOnly;
        private long _deadline, _idleSince = -1, _retryAfter;
        private long _resumeLargeUntil;
        private bool _resumingLarge, _peerClosed;
        internal Action<long> FallBack { get; set; }
        private WifiDirectPhase _phase;
        private UiErrorCode _error;
        private IDesktopDirectGroup _group;
        private DirectLanLease _lease;
        private string _hardwareError;
        private readonly HashSet<string> _warm = new HashSet<string>();
        private Action _deferredOffer;
        private long _started, _preparedAt = -1, _nextPhoneGroup;
        private bool _preparing, _speculative;

        // The GO can be prepared silently. Do not send credentials or start the
        // phone's permission-capable join until a real transfer requests a route.
        internal IDisposable Prepare(bool confirmed)
        {
            string id = Guid.NewGuid().ToString("D");
            if (!Prepare(id)) return null;
            if (confirmed)
            {
                _speculative = true;
                Promote();
            }
            return new WarmLease(() => _dispatcher.BeginInvoke(new Action(() => Release(id))));
        }

        private sealed class WarmLease : IDisposable
        {
            private Action _release;
            internal WarmLease(Action release) { _release = release; }
            public void Dispose() => System.Threading.Interlocked.Exchange(ref _release, null)?.Invoke();
        }

        private bool Prepare(string id)
        {
            if (_disposed || !Supported || !Negotiated || _regularLan || _autoSuppressed ||
                _clock() < _retryAfter || (_request != null && !_preparing) || _warm.Count >= 64) return false;
            _warm.Add(id);
            if (_request == null)
            {
                _preparing = true;
                _ = Start(Guid.NewGuid().ToString("D"), turbo: true);
            }
            return true;
        }

        private void Release(string id)
        {
            if (_warm.Remove(id) && _warm.Count == 0 && _preparing) Finish("CLOSED", false);
        }

        private void Promote()
        {
            if (!_preparing) return;
            _preparing = false;
            _warm.Clear();
            if (_preparedAt >= 0) _started += _clock() - _preparedAt;
            _preparedAt = -1;
            var offer = _deferredOffer;
            _deferredOffer = null;
            if (offer != null) offer();
            else if (_phase == WifiDirectPhase.OFF) SetPhase(WifiDirectPhase.NEGOTIATING);
        }

        internal int RemainingTurboMs()
        {
            if (_request == null) return TurboWaitMs;
            long elapsed = (_preparedAt < 0 ? _clock() : _preparedAt) - _started;
            return (int)Math.Max(0, TurboWaitMs - Math.Max(0, elapsed));
        }

        internal DesktopDirect(Dispatcher dispatcher, string binding, Func<long, byte[], int> queue,
            Action<TcpClient, DirectLanLease> accept, Action changed, Func<long> clock = null, IDesktopDirectPlatform platform = null,
            string pcPinHex = null, string androidPinHex = null)
        {
            _dispatcher = dispatcher; _binding = binding; _queue = queue; _accept = accept; _changed = changed;
            _clock = clock ?? (() => (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency)));
            _platform = platform ?? new DesktopDirectPlatform();
            _hardwareError = _platform.HardwareError();
            if (!string.IsNullOrEmpty(binding) && !string.IsNullOrEmpty(pcPinHex) && !string.IsNullOrEmpty(androidPinHex))
            {
                _credentialKey = System.Text.Encoding.UTF8.GetBytes(binding);
                _credentialPins = System.Text.Encoding.UTF8.GetBytes("PhoneBridge/WifiDirect/v1\0" +
                    pcPinHex.ToLowerInvariant() + "\0" + androidPinHex.ToLowerInvariant() + "\0");
            }
        }

        private bool PhoneGroupNegotiated => _hello?.Capabilities?.Contains("DIRECT_ANDROID_GO_5G_V1") == true;
        private bool Supported => _hardwareError == null;
        private bool Negotiated => _hello?.Capabilities?.Contains(Capability) == true;
        internal WifiDirectState Snapshot() => new WifiDirectState { Supported = Supported, Phase = _phase, ErrorCode = _error };

        internal void Path(LanPathUpdate update)
        {
            if (_disposed) return;
            if (update.IncompleteDirect != null)
            {
                if (ReferenceEquals(update.IncompleteDirect, _lease)) Finish("AUTH_FAILED", true);
            }
            else if (update.RfcommHello != null)
            {
                if (_path != update.PathId) BootstrapInterrupted();
                _path = update.PathId;
                _hello = update.RfcommHello;
            }
            else if (update.RfcommLost)
            {
                if (update.PathId != _path) return;
                _hello = null;
                _path = 0;
                // From READY onwards the pinned LAN session owns its own lifetime.
                BootstrapInterrupted();
            }
            else
            {
                _regularLan = update.Ready != null && !update.SmallTransferPath && update.Direct == null;
                if (_regularLan) { _resumeLargeUntil = 0; _peerClosed = false; Finish("CLOSED", true); }
                else if (update.Direct != null && ReferenceEquals(update.Direct, _lease) && _lease.IsReady)
                {
                    if (_phase != WifiDirectPhase.READY)
                    {
                        _speculative = false;
                        _preparing = false;
                        _turboOnly = false;
                        _warm.Clear();
                        _deferredOffer = null;
                        _preparedAt = -1;
                        if (_group is DesktopPhoneGroup) _nextPhoneGroup = 0;
                        _idleSince = _clock();
                        SetPhase(WifiDirectPhase.READY);
                    }
                }
                else if (_phase == WifiDirectPhase.READY) Finish("LINK_LOST", true);
            }
        }

        private void BootstrapInterrupted()
        {
            if (_request == null || _phase == WifiDirectPhase.READY) return;
            Finish("LINK_LOST", false);
        }

        internal void Receive(long path, IDictionary<string, object> message)
        {
            if (_disposed || path != _path || !Negotiated) return;
            var id = (string)message["requestId"];
            if ((string)message["type"] == "DIRECT_END")
            {
                if (path == _invitationPath && id == _request)
                {
                    var code = (string)message["code"];
                    _peerClosed = code == "CLOSED";
                    // A VPN can reject an unmarked p2p socket even on the group owner.
                    // Retire this id before one ordinary Windows GO retry, never retry a pin failure.
                    bool retry = code == "JOIN_UNAVAILABLE" && !_resumingLarge && _group is DesktopPhoneGroup &&
                        _phase != WifiDirectPhase.READY && !_turboOnly && !_regularLan && !_autoSuppressed;
                    Finish(code, false);
                    if (retry && _request == null && path == _path && Negotiated)
                    {
                        _retryAfter = 0;
                        _ = Start(Guid.NewGuid().ToString("D"));
                    }
                }
                return;
            }
            message.TryGetValue("reason", out var reason);
            bool userRequest = (string)message["type"] == "DIRECT_REQUEST" && (string)reason == "USER";
            if ((string)reason == "GO_READY" || (string)reason == "GO_SKIP")
            {
                if (id == _request && path == _invitationPath && _group is DesktopPhoneGroup phone)
                    phone.Prepared((string)reason == "GO_READY");
                return;
            }
            if ((string)reason == "PREPARE") { Prepare(id); return; }
            if ((string)reason == "RELEASE") { Release(id); return; }
            // The current bound phone's explicit action is equivalent to Enable(true).
            // A close still blocks every automatic trigger, including picker warm-up.
            if (userRequest) _hardwareError = _platform.HardwareError();
            else if (_autoSuppressed || _regularLan || _clock() < _retryAfter)
            { Send(id, "DIRECT_END", "code", "CLOSED"); return; }
            if ((string)reason == "KEEP")
            {
                if (id == _request) TransferStarted();
                return;
            }
            if (_request == null || _preparing) _speculative = (string)reason == "WARM_BATCH";
            else if ((string)reason != "WARM_BATCH") _speculative = false;
            if (!_speculative) _turboOnly = false;
            if (!Supported)
            {
                Send(id, "DIRECT_END", "code", _hardwareError);
                SetPhase(WifiDirectPhase.FAILED, ErrorCode(_hardwareError));
                return;
            }
            if (userRequest) ResumeManual();
            if (_request == null) _ = Start(id, _speculative);
            // A local start has no wire ID before its first offer. Reuse its GO for the request
            // already admitted by the native session instead of starting a second publisher.
            else if (_lease == null) { _request = id; Promote(); }
        }

        private void ResumeManual()
        {
            _autoSuppressed = false;
            _nextPhoneGroup = 0;
            _retryAfter = 0;
            _speculative = false;
            _turboOnly = false;
        }

        internal UiCommandResult Enable(bool enabled)
        {
            if (_disposed) return DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);
            if (!enabled)
            {
                _resumeLargeUntil = 0;
                _autoSuppressed = true;
                Finish("CLOSED", true);
                SetPhase(WifiDirectPhase.OFF);
            }
            else
            {
                _hardwareError = _platform.HardwareError();
                if (!Supported)
                {
                    if (_request != null) Finish(_hardwareError, true);
                    else SetPhase(WifiDirectPhase.FAILED, ErrorCode(_hardwareError));
                    return UiCommandResult.Fail(_error, WifiDirectState.LocalizeDirectStatus(false, _phase, _error));
                }
                if (_regularLan && !Negotiated) return UiCommandResult.Ok(Guid.NewGuid().ToString("D"), "已连接常规局域网");
                if (_hello == null) return DesktopTransfer.Failure(UiErrorCode.LINK_UNAVAILABLE);
                if (!Negotiated) return DesktopTransfer.Failure(UiErrorCode.UNSUPPORTED_FEATURE);
                ResumeManual();
                if (_request == null) _ = Start(Guid.NewGuid().ToString("D"));
                else Promote();
                if (_request == null && _phase == WifiDirectPhase.FAILED)
                    return UiCommandResult.Fail(_error, WifiDirectState.LocalizeDirectStatus(Supported, _phase, _error));
            }
            return UiCommandResult.Ok(Guid.NewGuid().ToString("D"), enabled ? "正在建立无线直连" : "已关闭无线直连");
        }

        internal void Disconnect()
        {
            _resumeLargeUntil = 0;
            Finish("CLOSED", false);
            _path = 0;
            _hello = null;
            _regularLan = false;
            SetPhase(WifiDirectPhase.OFF);
        }

        internal void TransferStarted()
        {
            _speculative = _turboOnly = false;
            _idleSince = _clock();
        }

        internal void Tick(bool busy, bool paused)
        {
            if (_disposed) return;
            long now = _clock();
            if (_request == null)
            {
                // DIRECT_END can beat the socket worker that moves the item
                // from in-flight to paused. Keep the window, not the old route.
                if ((!busy && !paused) || now >= _resumeLargeUntil) _resumeLargeUntil = 0;
                if (paused && _resumeLargeUntil > now && Negotiated && Supported && !_regularLan &&
                    !_autoSuppressed && now >= _retryAfter)
                    _ = Start(Guid.NewGuid().ToString("D"), resumingLarge: true);
                else if (paused && !_peerClosed && _phase != WifiDirectPhase.FAILED) RequestLarge();
                return;
            }
            if (_speculative && busy) TransferStarted();
            if (_phase != WifiDirectPhase.READY && (_speculative || _preparing) && now - _started >= 15_000) { Finish("CLOSED", !_preparing); return; }
            if (_phase == WifiDirectPhase.READY)
            {
                // Once the recovered work drains, a later batch on the warm link
                // has its own recovery budget. A flapping active batch does not.
                if (!busy && !paused) _resumingLarge = false;
                if (busy) _idleSince = -1;
                else if (_idleSince < 0) _idleSince = now;
                else if (now - _idleSince >= 300_000) Finish("IDLE", true);
            }
            else if (now >= _deadline && _lease?.IsReady != true) Finish("EXPIRED", true);
        }

        internal void RequestLarge()
        {
            _speculative = false;
            if (_disposed || !Supported || !Negotiated || _regularLan || _autoSuppressed) return;
            if (_clock() < _retryAfter)
            {
                // A new send during a transient cooldown must not lose its only trigger.
                if (_phase == WifiDirectPhase.FAILED && (_error == UiErrorCode.LINK_UNAVAILABLE ||
                    _error == UiErrorCode.DIRECT_JOIN_UNAVAILABLE || _error == UiErrorCode.DIRECT_BUSY))
                    _resumeLargeUntil = _clock() + InvitationMs;
                return;
            }
            _turboOnly = false;
            if (_request == null) _ = Start(Guid.NewGuid().ToString("D"));
            else Promote();
        }

        internal bool TryTurbo(long path)
        {
            _speculative = false;
            if (_disposed || path != _path || !Negotiated || _regularLan || _autoSuppressed || _clock() < _retryAfter)
                return false;
            if (_request == null)
            {
                _hardwareError = _platform.HardwareError();
                if (!Supported) return false;
                _ = Start(Guid.NewGuid().ToString("D"), turbo: true);
            }
            else Promote();
            return _request != null;
        }

        private async Task Start(string id, bool turbo = false, bool resumingLarge = false)
        {
            // If Windows hosting also failed, the normal 15-minute role backoff
            // would repeat that same failed route. Recheck an idle station once.
            bool retryPhoneGroup = resumingLarge && _error == UiErrorCode.DIRECT_JOIN_UNAVAILABLE;
            _resumeLargeUntil = 0;
            _resumingLarge = resumingLarge;
            _peerClosed = false;
            var attempt = new object();
            _attempt = attempt;
            _invitationPath = _path;
            _request = id;
            _turboOnly = turbo;
            _started = _clock();
            _deadline = _clock() + InvitationMs;
            if (_preparing && _platform is DesktopDirectPlatform && PhoneGroupNegotiated)
            {
                // A picker alone must neither turn on a radio nor send credentials. Promote
                // with the actual request id after the batch size has been verified.
                _preparedAt = _started;
                _deferredOffer = () => _ = Start(_request, _turboOnly);
                return;
            }
            if (!_preparing) SetPhase(WifiDirectPhase.NEGOTIATING);
            var random = new byte[30];
            try
            {
                if (_platform is DesktopDirectPlatform)
                {
                    bool enabled = await DesktopDirectPlatform.EnsureWifiEnabledAsync(
                        () => ReferenceEquals(_attempt, attempt), () => !_preparing);
                    if (!ReferenceEquals(_attempt, attempt)) return;
                    if (!enabled) { Finish("WIFI_OFF", true); return; }
                }
                FillCredentialBytes(random);
                string ssid = "DIRECT-PB-" + BitConverter.ToString(random, 24, 6).Replace("-", "").ToLowerInvariant();
                string password = Convert.ToBase64String(random, 0, 24).Replace('+', '-').Replace('/', '_');
                Array.Clear(random, 0, random.Length);
                if (_platform is DesktopDirectPlatform && !_preparing && PhoneGroupNegotiated &&
                    (retryPhoneGroup || _clock() >= _nextPhoneGroup))
                {
                    var adapter = DesktopPhoneGroup.IdleStation();
                    if (adapter != null)
                    {
                        // Distinct role SSID even when DHCP fails and the same invitation falls back.
                        string hosted = ssid.Substring(0, ssid.Length - 1) +
                            (Convert.ToInt32(ssid.Substring(ssid.Length - 1), 16) ^ 8).ToString("x");
                        var phone = new DesktopPhoneGroup(adapter, hosted, password);
                        _group = phone;
                        if (Send(_request, "DIRECT_GO", "ssid", hosted, "passphrase", password, "ttlSeconds", 120) != 0)
                        { Finish("LINK_LOST", false); return; }
                        var local = await phone.Address;
                        if (!ReferenceEquals(_attempt, attempt)) return;
                        if (local != null) { Offer(attempt, local, hosted, password); return; }
                        phone.Dispose();
                        _group = null;
                        _nextPhoneGroup = _clock() + 900_000;
                    }
                }
                var group = _platform.Start(ssid, password, code => _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ReferenceEquals(_attempt, attempt)) Finish(code, true);
                })));
                _group = group;
                var address = await group.Address.ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() => Offer(attempt, address, ssid, password));
            }
            catch (OperationCanceledException)
            {
                await _dispatcher.InvokeAsync(() => { if (ReferenceEquals(_attempt, attempt)) Finish("JOIN_UNAVAILABLE", true); });
            }
            catch (Exception e) when (DesktopBluetooth.IsUnavailable(e) || e is SocketException || e is NetworkInformationException)
            {
                await _dispatcher.InvokeAsync(() => {
                    if (ReferenceEquals(_attempt, attempt)) Finish(e is UnauthorizedAccessException ? "PERMISSION_REQUIRED" :
                        e is SocketException socket && socket.SocketErrorCode == SocketError.AddressAlreadyInUse ? "BUSY" : "LEGACY_UNSUPPORTED", true);
                });
            }
            finally { Array.Clear(random, 0, random.Length); }
        }

        private void Offer(object attempt, IPAddress address, string ssid, string password)
        {
            if (!ReferenceEquals(_attempt, attempt)) return;
            if (address == null) { Finish("LEGACY_UNSUPPORTED", true); return; }
            if (_clock() >= _deadline) { Finish("EXPIRED", true); return; }
            if (_preparing)
            {
                _preparedAt = _clock();
                _deferredOffer = () => Offer(attempt, address, ssid, password);
                return;
            }
            // A deferred promotion runs after Start has returned. Bind here so both
            // publication paths finish the same attempt on the dispatcher.
            DirectLanLease lease;
            try { lease = new DirectLanLease(address, _clock); }
            catch (SocketException error)
            {
                Finish(error.SocketErrorCode == SocketError.AddressAlreadyInUse ? "BUSY" : "JOIN_UNAVAILABLE", true);
                return;
            }
            _lease = lease;
            _deadline = _clock() + InvitationMs;
            lease.Arm(_deadline);
            var endpoint = new Dictionary<string, object> { ["ip"] = address.ToString(), ["port"] = lease.Port };
            if (Send(_request, "DIRECT_OFFER", "ssid", ssid, "passphrase", password,
                "candidates", new[] { endpoint }, "ttlSeconds", 120) != 0)
            { Finish("LINK_LOST", false); return; }
            SetPhase(WifiDirectPhase.JOINING);
            _ = lease.Listen(client =>
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ReferenceEquals(lease, _lease) && _phase == WifiDirectPhase.JOINING)
                        SetPhase(WifiDirectPhase.AUTHENTICATING);
                }));
                _accept(client, lease);
            });
        }

        private int Send(string id, string type, params object[] fields)
        {
            if (!Negotiated) return -12;
            var message = new Dictionary<string, object> { ["v"] = 1, ["type"] = type, ["bindingId"] = _binding,
                ["requestId"] = id, ["senderEpoch"] = _hello.ReceiverEpoch, ["receiverEpoch"] = _hello.SenderEpoch };
            if (_turboOnly && PhoneGroupNegotiated && (type == "DIRECT_OFFER" || type == "DIRECT_GO"))
                message["turbo"] = true;
            for (int i = 0; i < fields.Length; i += 2) message[(string)fields[i]] = fields[i + 1];
            var frame = TransferMessage.Encode(message, 8192);
            try { return _queue(_path, frame); }
            finally { Array.Clear(frame, 0, frame.Length); }
        }

        private void Finish(string code, bool notify)
        {
            string id = _request;
            if (id == null) return;
            // Both the peer's DIRECT_END and local path loss can arrive first.
            // Only the owner of this invitation arms recovery. READY can outlive
            // the invitation TTL, so give a dropped active route a fresh window.
            if (!_preparing && !_speculative && !_turboOnly && !_resumingLarge &&
                (code == "LINK_LOST" || code == "JOIN_UNAVAILABLE" || code == "BUSY"))
                _resumeLargeUntil = _phase == WifiDirectPhase.READY ? _clock() + InvitationMs : _deadline;
            _speculative = false;
            bool unpublished = _preparing;
            _warm.Clear();
            _deferredOffer = null;
            _preparedAt = -1;
            _preparing = false;
            _request = null;
            _attempt = null;
            bool quiet = _turboOnly;
            _turboOnly = false;
            if (!unpublished)
            {
                if (code == "JOIN_DECLINED") _autoSuppressed = true;
                if (code == "AUTH_FAILED") _credentialRotation = unchecked(_credentialRotation + 1);
                long cooldown = CooldownMs(code);
                if (cooldown > 0) _retryAfter = _clock() + cooldown;
                FallBack?.Invoke(_path);
                if (notify && _path == _invitationPath) Send(id, "DIRECT_END", "code", code);
            }
            var lease = _lease; _lease = null;
            lease?.Dispose();
            var group = _group; _group = null;
            if (group is DesktopPhoneGroup && _phase != WifiDirectPhase.READY && code != "CLOSED" &&
                code != "IDLE" && code != "LINK_LOST")
                _nextPhoneGroup = _clock() + 900_000;
            group?.Dispose();
            _idleSince = -1;
            if (quiet || code == "CLOSED" || code == "IDLE") SetPhase(WifiDirectPhase.OFF);
            else SetPhase(WifiDirectPhase.FAILED, ErrorCode(code));
        }

        private void FillCredentialBytes(byte[] output)
        {
            if (_credentialKey == null || _credentialPins == null)
            {
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(output);
                return;
            }
            byte[] rotation = System.Text.Encoding.UTF8.GetBytes(_credentialRotation.ToString(System.Globalization.CultureInfo.InvariantCulture));
            byte[] message = new byte[_credentialPins.Length + rotation.Length];
            byte[] digest = null;
            try
            {
                Buffer.BlockCopy(_credentialPins, 0, message, 0, _credentialPins.Length);
                Buffer.BlockCopy(rotation, 0, message, _credentialPins.Length, rotation.Length);
                using (var hmac = new HMACSHA256(_credentialKey))
                {
                    digest = hmac.ComputeHash(message);
                    Buffer.BlockCopy(digest, 0, output, 0, output.Length);
                }
            }
            finally
            {
                Array.Clear(rotation, 0, rotation.Length);
                Array.Clear(message, 0, message.Length);
                if (digest != null) Array.Clear(digest, 0, digest.Length);
            }
        }

        internal static long CooldownMs(string code)
        {
            switch (code)
            {
                case "CLOSED":
                case "IDLE":
                    return 0;
                case "JOIN_UNAVAILABLE":
                case "EXPIRED":
                case "LINK_LOST":
                case "BUSY":
                case "WIFI_OFF":
                case "INTERNET_CONFLICT":
                    return 5_000;
                case "PERMISSION_REQUIRED":
                case "NO_ADAPTER":
                case "LEGACY_UNSUPPORTED":
                case "AUTH_FAILED":
                default:
                    return 30_000;
            }
        }

        private void SetPhase(WifiDirectPhase phase, UiErrorCode error = UiErrorCode.NONE)
        {
            if (!Supported && phase != WifiDirectPhase.OFF && phase != WifiDirectPhase.FAILED)
            { phase = WifiDirectPhase.FAILED; error = ErrorCode(_hardwareError); }
            _phase = phase; _error = error; _changed();
        }

        private static UiErrorCode ErrorCode(string code) => Enum.TryParse("DIRECT_" + code, out UiErrorCode error) ? error :
            code == "LINK_LOST" ? UiErrorCode.LINK_UNAVAILABLE :
            code == "AUTH_FAILED" ? UiErrorCode.SESSION_MISMATCH : UiErrorCode.PERMISSION_REQUIRED;

        public void Dispose()
        {
            _disposed = true;
            Finish("CLOSED", false);
            if (_credentialKey != null) Array.Clear(_credentialKey, 0, _credentialKey.Length);
            if (_credentialPins != null) Array.Clear(_credentialPins, 0, _credentialPins.Length);
        }
    }
}
