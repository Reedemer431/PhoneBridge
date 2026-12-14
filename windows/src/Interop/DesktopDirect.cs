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
        private readonly Dispatcher _dispatcher;
        private readonly Action _changed;
        private readonly Func<long> _clock;
        private readonly Action<TcpClient, DirectLanLease> _accept;
        private readonly Func<long, byte[], int> _queue;
        private readonly IDesktopDirectPlatform _platform;
        private readonly string _binding;
        private long _path;
        private WireHeader _hello;
        private string _request;
        private object _attempt;
        private bool _regularLan, _disposed, _autoSuppressed;
        private long _deadline, _idleSince = -1;
        private WifiDirectPhase _phase;
        private UiErrorCode _error;
        private IDesktopDirectGroup _group;
        private DirectLanLease _lease;
        private string _hardwareError;

        internal DesktopDirect(Dispatcher dispatcher, string binding, Func<long, byte[], int> queue,
            Action<TcpClient, DirectLanLease> accept, Action changed, Func<long> clock = null, IDesktopDirectPlatform platform = null)
        {
            _dispatcher = dispatcher; _binding = binding; _queue = queue; _accept = accept; _changed = changed;
            _clock = clock ?? (() => (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency)));
            _platform = platform ?? new DesktopDirectPlatform();
            _hardwareError = _platform.HardwareError();
        }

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
                if (_path != update.PathId) Finish("LINK_LOST", false);
                _path = update.PathId;
                _hello = update.RfcommHello;
            }
            else if (update.RfcommLost)
            {
                if (update.PathId == _path) { _hello = null; _path = 0; Finish("LINK_LOST", false); }
            }
            else
            {
                _regularLan = update.Ready != null && !update.SmallTransferPath && update.Direct == null;
                if (_regularLan) Finish("CLOSED", true);
                else if (update.Direct != null && ReferenceEquals(update.Direct, _lease) && _lease.IsReady)
                {
                    if (_phase != WifiDirectPhase.READY)
                    {
                        _idleSince = _clock();
                        SetPhase(WifiDirectPhase.READY);
                    }
                }
                else if (_phase == WifiDirectPhase.READY) Finish("LINK_LOST", true);
            }
        }

        internal void Receive(long path, IDictionary<string, object> message)
        {
            if (_disposed || path != _path || !Negotiated) return;
            var id = (string)message["requestId"];
            if ((string)message["type"] == "DIRECT_END")
            {
                if (id == _request) Finish((string)message["code"], false);
                return;
            }
            bool userRequest = message.TryGetValue("reason", out var reason) && (string)reason == "USER";
            if ((_regularLan && !userRequest) || _autoSuppressed) { Send(id, "DIRECT_END", "code", "CLOSED"); return; }
            if (!Supported)
            {
                Send(id, "DIRECT_END", "code", _hardwareError);
                SetPhase(WifiDirectPhase.FAILED, ErrorCode(_hardwareError));
                return;
            }
            if (_request == null) _ = Start(id);
            // A local start has no wire ID before its first offer. Reuse its GO for the request
            // already admitted by the native session instead of starting a second publisher.
            else if (_lease == null) _request = id;
        }

        internal UiCommandResult Enable(bool enabled)
        {
            if (_disposed) return DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);
            if (!enabled)
            {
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
                _autoSuppressed = false;
                if (_request == null) _ = Start(Guid.NewGuid().ToString("D"));
            }
            return UiCommandResult.Ok(Guid.NewGuid().ToString("D"), enabled ? "正在建立无线直连" : "已关闭无线直连");
        }

        internal void Disconnect()
        {
            Finish("CLOSED", false);
            _path = 0;
            _hello = null;
            _regularLan = false;
            SetPhase(WifiDirectPhase.OFF);
        }

        internal void Tick(bool busy, bool paused)
        {
            if (_disposed) return;
            long now = _clock();
            if (_request == null)
            {
                if (paused) RequestLarge();
                return;
            }
            if (_phase == WifiDirectPhase.READY)
            {
                if (busy) _idleSince = -1;
                else if (_idleSince < 0) _idleSince = now;
                else if (now - _idleSince >= 60_000) Finish("IDLE", true);
            }
            else if (now >= _deadline && _lease?.IsReady != true) Finish("EXPIRED", true);
        }

        internal void RequestLarge()
        {
            if (!_disposed && Supported && Negotiated && !_regularLan && !_autoSuppressed && _request == null)
                _ = Start(Guid.NewGuid().ToString("D"));
        }

        private async Task Start(string id)
        {
            var attempt = new object();
            _attempt = attempt;
            _request = id;
            _deadline = _clock() + 120_000;
            SetPhase(WifiDirectPhase.NEGOTIATING);
            var random = new byte[30];
            try
            {
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
                string ssid = "DIRECT-PB-" + BitConverter.ToString(random, 24, 6).Replace("-", "").ToLowerInvariant();
                string password = Convert.ToBase64String(random, 0, 24).Replace('+', '-').Replace('/', '_');
                Array.Clear(random, 0, random.Length);
                var group = _platform.Start(ssid, password, code => _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ReferenceEquals(_attempt, attempt)) Finish(code, true);
                })));
                _group = group;
                var address = await group.Address.ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() => Offer(attempt, address, ssid, password));
            }
            catch (OperationCanceledException) { }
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
            var lease = new DirectLanLease(address, _clock);
            _lease = lease;
            _deadline = _clock() + 120_000;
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
            for (int i = 0; i < fields.Length; i += 2) message[(string)fields[i]] = fields[i + 1];
            var frame = TransferMessage.Encode(message, 8192);
            try { return _queue(_path, frame); }
            finally { Array.Clear(frame, 0, frame.Length); }
        }

        private void Finish(string code, bool notify)
        {
            string id = _request;
            if (id == null) return;
            _request = null;
            _attempt = null;
            if (notify) Send(id, "DIRECT_END", "code", code);
            var lease = _lease; _lease = null;
            lease?.Dispose();
            var group = _group; _group = null;
            group?.Dispose();
            _idleSince = -1;
            if (code == "CLOSED" || code == "IDLE") SetPhase(WifiDirectPhase.OFF);
            else
            {
                _autoSuppressed = true;
                SetPhase(WifiDirectPhase.FAILED, ErrorCode(code));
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

        public void Dispose() { _disposed = true; Finish("CLOSED", false); }
    }
}
