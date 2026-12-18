using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Interop
{
    internal sealed class DesktopLiveGateway : IPhoneBridgeUiGateway, IDesktopPreferences, ITransferPauseGateway, IPhoneBridgeTransferUiGateway, IPhoneBridgeDirectUiGateway, IPhoneBridgeConnectionUiGateway, IDesktopHistoryPreferences, IExplorerArchiveGateway, IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly DesktopPreferences _preferences;
        private long _nameRevision;
        private DateTime _nextNameLookup;
        private readonly NotificationInbox _inbox;
        private readonly string _historyPreferencePath;
        private readonly DesktopPairing _pairing;
        private readonly LanIdentity _identity;
        private readonly TcpListener _pairs;
        private readonly TcpListener _business;
        private readonly bool _lanPairing, _lanBusiness;
        private readonly UdpLanDiscovery _udpDiscovery;
        private readonly DispatcherTimer _timer;
        private readonly DesktopBluetooth _bluetooth;
        private DesktopBluetooth _bluetoothPairing;
        private readonly DesktopAudio _audio;
        private readonly DesktopDirectPlatform _directPlatform = new DesktopDirectPlatform();
        private readonly bool _directHardware;
        private readonly object _routing = new object();
        private DesktopLanReceiver _receiver;
        private DesktopTransfer _transfers;
        private DesktopDirect _direct;
        private PairTransaction _binding;
        private long _generation;
        private long _revision;
        private int _pairBusy;
        private TcpClient _pairClient;
        private int _businessBusy;
        private int _disposed;
        private long _rfcommReady;
        private volatile bool _manuallyDisconnected;
        private LinkState _link = new LinkState();
        private int _received, _displayed, _firstReceipts;
        private readonly string _instance = Guid.NewGuid().ToString("N").Substring(0, 12);
        private readonly Dictionary<string, LanAdvertisement> _advertisements = new Dictionary<string, LanAdvertisement>();

        public event EventHandler<UiStateSnapshot> StateChanged;
        public event EventHandler<NotificationCardEventArgs> CardArrived;
        public event EventHandler DismissAllCardsRequested;
        public event EventHandler<TransferTerminalResultEventArgs> TransferTerminalResultArrived;
        private event Action<UiStateSnapshot> DirectStateChanged;

        internal DesktopLiveGateway(Dispatcher dispatcher, IClipboardHost clipboard)
            : this(dispatcher, clipboard, null, null, null) { }

        internal DesktopLiveGateway(Dispatcher dispatcher, IClipboardHost clipboard, string statePath,
            IDesktopAudioPlatform audioPlatform, DesktopAudioMixer mixer)
        {
            _dispatcher = dispatcher;
            _directHardware = _directPlatform.HardwareError() == null;
            _inbox = new NotificationInbox(clipboard);
            statePath = statePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhoneBridge", "Binding", "slots-v1.json");
            _preferences = new DesktopPreferences(Path.GetDirectoryName(statePath));
            _historyPreferencePath = Path.Combine(Path.GetDirectoryName(statePath), "detailed-history.enabled");
            _inbox.SetDetailedHistory(File.Exists(_historyPreferencePath));
            _identity = LanIdentity.Load();
            _pairs = new TcpListener(IPAddress.Any, DesktopPairing.PairPort);
            _business = new TcpListener(IPAddress.Any, DesktopPairing.BusinessPort);
            try
            {
                _pairing = new DesktopPairing(_identity, new PairBindingStore(statePath), InstallBinding, PostRefresh);
                _lanPairing = TryListen(_pairs, 4);
                _lanBusiness = TryListen(_business, 8);
                try
                {
                    if (_lanPairing && _lanBusiness)
                        _udpDiscovery = new UdpLanDiscovery(new IPEndPoint(IPAddress.Any, DesktopPairing.PairPort),
                            LocalDiscoveryPeer, DesktopPairing.PairPort, DesktopPairing.BusinessPort);
                }
                catch (SocketException) { }
                _audio = new DesktopAudio(dispatcher, Path.GetDirectoryName(statePath), PostRefresh, audioPlatform, mixer);
                InstallBinding(_pairing.Active);
                _bluetooth = new DesktopBluetooth(RunBluetooth, changed: PostRefresh);
                _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, OnTick, _dispatcher);
                if (_lanPairing) AcceptConnections(_pairs, true);
                if (_lanBusiness) AcceptConnections(_business, false);
                MaintainPairingService();
                NetworkChange.NetworkAddressChanged += AddressChanged;
                RefreshAdvertisements();
            }
            catch
            {
                _pairs.Stop();
                _business.Stop();
                _transfers?.Dispose();
                _receiver?.Dispose();
                _bluetooth?.Dispose();
                _bluetoothPairing?.Dispose();
                _audio?.Dispose();
                _udpDiscovery?.Dispose();
                _identity.Dispose();
                throw;
            }
        }

        private static bool TryListen(TcpListener listener, int backlog)
        {
            try { listener.Server.ExclusiveAddressUse = true; listener.Start(backlog); return true; }
            catch (SocketException) { listener.Stop(); return false; }
        }

        private DesktopBluetooth EnsurePairingService() => _bluetoothPairing ?? (_bluetoothPairing =
            new DesktopBluetooth((stream, _, name) => RunBluetoothPairing(stream), DesktopBluetooth.PairingServiceId, PostRefresh));

        private void MaintainPairingService()
        {
            if (_pairing.Window?.Attempts > 0 || _pairing.CanRecover) EnsurePairingService();
            else if (Volatile.Read(ref _pairBusy) == 0 && _bluetoothPairing != null)
            {
                var service = _bluetoothPairing;
                _bluetoothPairing = null;
                service.Dispose();
            }
        }

        private void RunBluetoothPairing(Stream stream)
        {
            if (_disposed != 0 || Interlocked.CompareExchange(ref _pairBusy, 1, 0) != 0) return;
            try { if (_disposed == 0) _pairing.Run(stream, true); }
            finally { Interlocked.Exchange(ref _pairBusy, 0); PostRefresh(); }
        }

        public UiStateSnapshot GetSnapshot() => Snapshot(false);

        private UiStateSnapshot Snapshot(bool directV1)
        {
            var window = _pairing.Window;
            PairTransaction binding;
            DesktopTransfer transfers;
            lock (_routing) { binding = _binding; transfers = _transfers; }
            var state = new BindingState
            {
                Phase = binding == null ? BindingPhase.UNBOUND : binding.Confirmed ? BindingPhase.BOUND : BindingPhase.PENDING_COMMIT,
                BindingId = binding?.Confirmed == true ? binding.BindingId : String.Empty,
                PeerDeviceName = _preferences.Display(binding?.Confirmed == true ? binding.BindingId : null),
                LocalFingerprintShort = PairFrame.Hex(_identity.Fingerprint).Substring(0, 12),
                PeerFingerprintShort = binding?.AndroidPin.Substring(0, 12) ?? String.Empty,
                BluetoothPaired = _audio?.HasAssociation(binding?.BindingId) == true,
                RfcommIdentityVerified = _rfcommReady != 0,
                RemainingManualAttempts = window?.Attempts ?? 0
            };
            if (_pairing.HasPrepared)
            {
                state.Phase = BindingPhase.PENDING_COMMIT;
                state.BindingId = String.Empty;
                state.IsOverwritePending = binding != null;
            }
            else if (window != null && window.Attempts > 0 && !window.Expired)
            {
                state.Phase = window.Method == "QR" ? BindingPhase.PAIRING_QR : BindingPhase.PAIRING_MANUAL;
                state.IsOverwritePending = window.PriorBindingId != null;
                state.ActiveSessionId = window.Id;
                state.QrPayload = _pairing.QrPayload(window) ?? String.Empty;
                state.ManualPairingCode = window.Code ?? String.Empty;
                state.ExpiresInSeconds = (int)Math.Max(0, window.Expires - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                state.LanCandidates = window.Candidates.ToArray();
                if (directV1) state.BluetoothPairingAvailable = _bluetoothPairing?.Advertising == true;
            }
            var link = new LinkState
            {
                Mode = _manuallyDisconnected ? LinkMode.DISCONNECTED : _link.Mode,
                ActiveCapabilities = _manuallyDisconnected ? Array.Empty<string>() : (directV1 ? _link.ActiveCapabilities :
                    _link.ActiveCapabilities.Where(capability => capability != DesktopDirect.Capability).ToArray()),
                BluetoothStandbyReady = !_manuallyDisconnected && _rfcommReady != 0,
                ManuallyDisconnected = _manuallyDisconnected,
                SenderEpoch = _link.SenderEpoch, ReceiverEpoch = _link.ReceiverEpoch,
                ReceivedFrameCount = _received, DisplayedNotificationCount = _displayed,
                DeduplicatedCount = Math.Max(0, _received - _firstReceipts)
            };
            if (directV1) link.Direct = _direct?.Snapshot() ?? new WifiDirectState { Supported = _directHardware };
            return new UiStateSnapshot
            {
                Revision = _revision, SourceMode = DataSourceMode.LIVE, HostConnected = true, Binding = state,
                Link = link, Windows = _inbox.Snapshot(directV1), HostCoreDigestSummary = "Rust 会话 ABI 1.0",
                Audio = _audio?.Snapshot() ?? new AudioState(),
                Permissions = PermissionSnapshot(link.BluetoothStandbyReady),
                Transfers = transfers?.Snapshot() ?? new List<TransferState>(),
                HostStatusText = _udpDiscovery != null ? "接收 Android 通知" : "接收 Android 通知，UDP 发现端口不可用"
            };
        }

        private PermissionState PermissionSnapshot(bool bluetoothConnected)
        {
            bool bluetoothAvailable = bluetoothConnected || _bluetooth?.Advertising == true || _bluetoothPairing?.Advertising == true;
            return new PermissionState
            {
                OtpVisibilitySummary = "请在手机 PhoneBridge 的「权限」页查看通知使用权和短信来源。验证码可见性取决于手机系统提供的通知内容，可用测试短信确认。",
                Items = new[]
                {
                    new PermissionItemState
                    {
                        Key = PermissionKey.WINDOWS_BLUETOOTH,
                        Title = "Windows 本机蓝牙",
                        Granted = bluetoothAvailable,
                        Severity = bluetoothAvailable ? PermissionSeverity.OK : PermissionSeverity.DEGRADED,
                        StatusLabel = bluetoothConnected ? "已连接" : bluetoothAvailable ? "服务已就绪" : "服务未就绪",
                        Detail = bluetoothConnected
                            ? "已通过蓝牙连接绑定的手机。"
                            : "可在 Windows 蓝牙设置检查适配器、电源状态和已配对设备。",
                        CanOpenSystemEntry = true,
                        ActionLabel = "打开蓝牙设置"
                    }
                }
            };
        }

        private async void AcceptConnections(TcpListener listener, bool pairing)
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (Exception error) when (error is ObjectDisposedException || error is SocketException) { return; }
                if (!LocalClient(client))
                {
                    client.Dispose();
                    continue;
                }
                if (pairing)
                {
                    if (Interlocked.CompareExchange(ref _pairBusy, 1, 0) != 0)
                    {
                        client.Dispose();
                        continue;
                    }
                    lock (_routing)
                    {
                        if (_disposed != 0)
                        {
                            client.Dispose();
                            return;
                        }
                        _pairClient = client;
                    }
                }
                else if (Interlocked.Increment(ref _businessBusy) > 8)
                {
                    Interlocked.Decrement(ref _businessBusy);
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(() => RunClient(client, pairing));
            }
        }

        private void RunClient(TcpClient client, bool pairing)
        {
            try
            {
                using (client)
                {
                    if (_disposed != 0) return;
                    if (pairing)
                    {
                        _pairing.Run(client);
                        return;
                    }
                    RunBoundClient(client, false);
                }
            }
            catch (Exception error) when (error is IOException || error is CryptographicException ||
                error is InvalidOperationException || error is ObjectDisposedException)
            {
                // The active binding is retained for the next connection.
            }
            finally
            {
                if (pairing)
                {
                    lock (_routing) _pairClient = null;
                    Interlocked.Exchange(ref _pairBusy, 0);
                    PostRefresh();
                }
                else Interlocked.Decrement(ref _businessBusy);
            }
        }

        internal void RunSmallTransfer(TcpClient client) => RunBoundClient(client, true);

        private void RunBluetooth(Stream stream, string address, string name)
        {
            if (_manuallyDisconnected) return;
            DesktopLanReceiver receiver;
            PairTransaction binding;
            long generation;
            lock (_routing) { receiver = _receiver; binding = _binding; generation = _generation; }
            if (receiver == null || _manuallyDisconnected || !IsCurrent(generation)) return;
            long epoch = receiver.ConnectionEpoch;
            receiver.RunRfcomm(stream, _identity, PairFrame.FromHex(binding.AndroidPin), () =>
                PostTransfer(generation, () =>
                {
                    if (!_manuallyDisconnected && epoch == receiver.ConnectionEpoch)
                    {
                        _audio.Verify(binding.BindingId, address);
                        if (!String.IsNullOrWhiteSpace(name))
                        {
                            ++_nameRevision;
                            _preferences.Observe(binding.BindingId, name);
                            Publish();
                        }
                    }
                }));
        }

        private void RunBoundClient(TcpClient client, bool smallTransfer)
        {
            if (_manuallyDisconnected) return;
            DesktopLanReceiver receiver;
            byte[] peerPin;
            lock (_routing)
            {
                receiver = _receiver;
                if (receiver == null || _disposed != 0 || _manuallyDisconnected) return;
                peerPin = PairFrame.FromHex(_binding.AndroidPin);
            }
            if (smallTransfer) receiver.RunSmallTransfer(client, _identity, peerPin);
            else receiver.Run(client, _identity, peerPin);
        }

        private void InstallBinding(PairTransaction binding)
        {
            lock (_routing)
            {
                if (_disposed != 0) return;
                if (_binding?.BindingId != binding?.BindingId || _generation == 0)
                {
                    long generation = Interlocked.Increment(ref _generation);
                    _manuallyDisconnected = false;
                    var oldDirect = _direct;
                    _direct = null;
                    _transfers?.Dispose();
                    _transfers = null;
                    _receiver?.Dispose();
                    _receiver = null;
                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        oldDirect?.Dispose();
                        if (Interlocked.Read(ref _generation) != generation || _disposed != 0) return;
                        _link = new LinkState();
                        _rfcommReady = 0;
                        _received = _displayed = _firstReceipts = 0;
                        if (binding == null) _preferences.Bind(null);
                        _audio.Bind(binding?.Confirmed == true ? binding.BindingId : null);
                        _audio.SetConnectionPaused(_manuallyDisconnected);
                        ClearVolatileMemory();
                        RefreshAdvertisements();
                    }));
                }
                _binding = binding;
                if (_receiver == null && binding?.Confirmed == true)
                {
                    long generation = _generation;
                    _transfers = new DesktopTransfer(binding.BindingId, DesktopPairing.BusinessPort, () => _preferences.DirectoryPath,
                        (mime, data) => _dispatcher.Invoke(() => IsCurrent(generation)
                            ? DesktopTransferClipboard.Write(mime, data) : UiErrorCode.SESSION_MISMATCH),
                        () => PostTransfer(generation, Publish),
                        (id, result) => PostTransfer(generation, () =>
                            TransferTerminalResultArrived?.Invoke(this, new TransferTerminalResultEventArgs(id, result))),
                        item => PostTransfer(generation, () =>
                        {
                            if (_inbox.DoNotDisturb) return;
                            CardArrived?.Invoke(this, new NotificationCardEventArgs(new NotificationCardModel {
                                MessageId = item.Id, TransferId = item.Id, IsFileComplete = true, AppName = "文件已接收",
                                Sender = item.DisplayName, Preview = TransferState.FormatBytes(item.TotalBytes ?? item.BytesTransferred) + " · 来自 " + _preferences.Display(binding.BindingId), ReceivedAt = DateTimeOffset.Now, LinkLabel = _link.Mode == LinkMode.BLUETOOTH_ONLY ? "蓝牙" : "LAN"
                            }));
                        }));
                    DesktopDirect direct = null;
                    DesktopLanReceiver receiver = null;
                    receiver = new DesktopLanReceiver(binding.BindingId, update => _dispatcher.BeginInvoke(
                        new Action(() => OnPath(generation, receiver, update))), _transfers, (path, bytes) =>
                        {
                            var message = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                                System.Text.Encoding.UTF8.GetString(bytes, 5, bytes.Length - 5));
                            PostTransfer(generation, () =>
                            {
                                if (!_manuallyDisconnected && receiver.IsCurrentRfcomm(path)) direct?.Receive(path, message);
                            });
                        });
                    _receiver = receiver;
                    direct = new DesktopDirect(_dispatcher, binding.BindingId, receiver.QueueDirect, (client, lease) =>
                    {
                        if (IsCurrent(generation)) receiver.Run(client, _identity, PairFrame.FromHex(binding.AndroidPin), lease);
                    }, Publish, platform: _directPlatform,
                        pcPinHex: PairFrame.Hex(_identity.Fingerprint), androidPinHex: binding.AndroidPin);
                    _direct = direct;
                    _transfers.Preferences = _preferences;
                    var transfers = _transfers;
                    transfers.LargeBatch = () => PostTransfer(generation, () =>
                    {
                        if (!_manuallyDisconnected && transfers.HasPaused()) direct.RequestLarge();
                    });
                    direct.FallBack = transfers.FallBack;
                    transfers.DirectUsed = () => PostTransfer(generation, direct.TransferStarted);
                    transfers.TurboBudget = () => _dispatcher.CheckAccess() ? direct.RemainingTurboMs() :
                        _dispatcher.Invoke(direct.RemainingTurboMs);
                    transfers.TurboBatch = path => PostTransfer(generation, () =>
                    {
                        if (transfers.WaitingForTurbo(path) && !direct.TryTurbo(path)) transfers.FallBack(path);
                    });
                    transfers.AudioActive = () => _audio.PlaybackActive;
                    PostTransfer(generation, () =>
                    {
                        _audio.Bind(binding.BindingId);
                        _preferences.Bind(binding.BindingId);
                        _ = LookupPhoneName(binding.BindingId, generation);
                        Publish();
                    });
                }
                PostRefresh();
            }
        }

        private void OnPath(long generation, DesktopLanReceiver receiver, LanPathUpdate update)
        {
            if (_disposed != 0 || generation != Interlocked.Read(ref _generation)) return;
            if (update.NotificationFrame)
            {
                _received++;
                Publish();
                return;
            }
            if (update.FirstReceipt != null)
            {
                _firstReceipts++;
                var card = _inbox.Record(update.FirstReceipt, out var testAck);
                if (card != null) _displayed++;
                Publish();
                if (card != null) CardArrived?.Invoke(this, new NotificationCardEventArgs(card));
                if (testAck != null) receiver.ReplyToNotification(update.PathId, TransferMessage.Encode(testAck));
                return;
            }
            if (_manuallyDisconnected || update.ConnectionEpoch != receiver.ConnectionEpoch) return;
            if (update.RfcommHello != null || update.RfcommLost || update.IncompleteDirect != null)
            {
                if (update.RfcommHello != null) _rfcommReady = update.PathId;
                else if (update.RfcommLost && _rfcommReady == update.PathId)
                {
                    _rfcommReady = 0;
                    _bluetooth?.Lost(update.PathId, () => IsCurrent(generation) && !_manuallyDisconnected &&
                        _rfcommReady == 0 && update.ConnectionEpoch == receiver.ConnectionEpoch);
                }
                _direct?.Path(update);
                Publish();
                return;
            }
            var hello = update.Ready;
            _link = hello == null ? new LinkState() : new LinkState
            {
                Mode = update.SmallTransferPath ? LinkMode.BLUETOOTH_ONLY : LinkMode.LAN_FULL,
                SenderEpoch = hello.SenderEpoch, ReceiverEpoch = hello.ReceiverEpoch,
                ActiveCapabilities = hello.Capabilities ?? Array.Empty<string>()
            };
            _direct?.Path(update);
            Publish();
        }

        private void OnTick(object sender, EventArgs args)
        {
            _inbox.PurgeExpired();
            _audio.RefreshMixer();
            if (!_manuallyDisconnected && DateTime.UtcNow >= _nextNameLookup)
            {
                string binding;
                long generation;
                lock (_routing)
                {
                    binding = _binding?.Confirmed == true ? _binding.BindingId : null;
                    generation = _generation;
                }
                if (binding != null && _audio.HasAssociation(binding))
                    _ = LookupPhoneName(binding, generation);
            }
            var transfers = CurrentTransfers();
            _direct?.Tick(transfers?.HasDirectWork() == true, transfers?.HasPaused() == true);
            if (_pairing.Window != null || _pairing.HasPrepared) Publish();
        }

        private void AddressChanged(object sender, EventArgs args) =>
            _dispatcher.BeginInvoke(new Action(RefreshAdvertisements));

        private void RefreshAdvertisements()
        {
            if (_disposed != 0) return;
            var desired = new HashSet<string>();
            try
            {
                foreach (var nic in LanInterfaces())
                {
                    var properties = nic.GetIPProperties();
                    var index = (uint)properties.GetIPv4Properties().Index;
                    foreach (var item in properties.UnicastAddresses.Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork))
                    {
                        var label = "PB-" + _instance + "-" + index + "-" + item.Address.GetAddressBytes()[3];
                        if (_lanBusiness && !_manuallyDisconnected) AddAdvertisement(desired, label, "_phonebridge._tcp", item.Address, index, DesktopPairing.BusinessPort);
                        if (_lanPairing) AddAdvertisement(desired, label, "_pb-pair._tcp", item.Address, index, DesktopPairing.PairPort);
                    }
                }
                foreach (var stale in _advertisements.Keys.Where(key => !desired.Contains(key)).ToArray())
                {
                    _advertisements[stale].Dispose();
                    _advertisements.Remove(stale);
                }
            }
            catch (Exception error) when (error is NetworkInformationException || error is EntryPointNotFoundException)
            {
                // Known IPs and typed pairing addresses still use authenticated TLS.
            }
        }

        private void AddAdvertisement(HashSet<string> desired, string label, string service, IPAddress address, uint index, int port)
        {
            string key = service + "|" + index + "|" + address;
            desired.Add(key);
            if (!_advertisements.ContainsKey(key))
                _advertisements.Add(key, new LanAdvertisement(label + "." + service + ".local.", label + ".local.",
                    address, index, (ushort)port));
        }

        private void PostRefresh() => _dispatcher.BeginInvoke(new Action(Publish));
        private void Publish()
        {
            if (_disposed != 0) return;
            MaintainPairingService();
            _revision++;
            StateChanged?.Invoke(this, GetSnapshot());
            DirectStateChanged?.Invoke(Snapshot(true));
        }

        private static NetworkInterface[] LanInterfaces() =>
            NetworkInterface.GetAllNetworkInterfaces().Where(nic => nic.OperationalStatus == OperationalStatus.Up &&
                !DesktopDirectPlatform.IsDirectInterface(nic) && !DesktopPhoneGroup.Reserved(nic) &&
                nic.Supports(NetworkInterfaceComponent.IPv4) &&
                (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                 nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                 nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet)).ToArray();

        private static UnicastIPAddressInformation[] LocalAddresses()
        {
            return LanInterfaces().SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Where(address => address.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        }

        private static bool LocalClient(TcpClient client)
        {
            try
            {
                var local = ((IPEndPoint)client.Client.LocalEndPoint).Address;
                var peer = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                if (IPAddress.IsLoopback(peer)) return IPAddress.IsLoopback(local);
                var addresses = LocalAddresses();
                return addresses.Any(candidate => candidate.Address.Equals(local) && OnSubnet(candidate, peer));
            }
            catch (Exception error) when (error is SocketException || error is NetworkInformationException) { return false; }
        }

        private static bool LocalDiscoveryPeer(IPAddress peer)
        {
            if (IPAddress.IsLoopback(peer)) return false;
            try { return LocalAddresses().Any(candidate => OnSubnet(candidate, peer)); }
            catch (NetworkInformationException) { return false; }
        }

        private static bool OnSubnet(UnicastIPAddressInformation subnet, IPAddress peer) => OnSubnet(subnet.Address, subnet.IPv4Mask, peer);

        internal static bool OnSubnet(IPAddress address, IPAddress maskAddress, IPAddress peer)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork || peer.AddressFamily != AddressFamily.InterNetwork ||
                maskAddress?.AddressFamily != AddressFamily.InterNetwork) return false;
            var mask = maskAddress.GetAddressBytes();
            if (mask.All(value => value == 0)) return false;
            var local = address.GetAddressBytes();
            var remote = peer.GetAddressBytes();
            for (int i = 0; i < 4; i++) if (((local[i] ^ remote[i]) & mask[i]) != 0) return false;
            return true;
        }

        private UiCommandResult StartPairing(string mode, bool overwrite)
        {
            try
            {
                var addresses = _lanPairing ? LocalAddresses().Select(candidate => candidate.Address + ":" + DesktopPairing.PairPort)
                    .Distinct().ToArray() : Array.Empty<string>();
                bool bluetooth = EnsurePairingService().WaitForAdvertising();
                var window = _pairing.Open(mode, overwrite, addresses, bluetooth);
                Publish();
                var message = !bluetooth ? "配对窗口已打开，蓝牙服务暂不可用，可使用局域网。" :
                    addresses.Length == 0 ? "蓝牙配对窗口已打开，局域网不可用。" : "配对窗口已打开。";
                return UiCommandResult.Ok(window.Id, message);
            }
            catch (PairRejected error)
            {
                var code = error.Code == "LINK_UNAVAILABLE" ? UiErrorCode.LINK_UNAVAILABLE : UiErrorCode.SESSION_MISMATCH;
                Publish();
                return UiCommandResult.Fail(code, error.Code == "LINK_UNAVAILABLE" ?
                    "蓝牙和局域网配对入口均不可用。" : "请先处理待提交事务或确认换机。");
            }
            catch (Exception error) when (error is IOException || error is NetworkInformationException)
            {
                return UiCommandResult.Fail(UiErrorCode.PLATFORM_ERROR, "无法打开配对窗口。");
            }
        }

        public UiCommandResult StartQrPairing(bool overwriteExisting) => StartPairing("QR", overwriteExisting);
        public UiCommandResult StartManualPairing(bool overwriteExisting) => StartPairing("MANUAL", overwriteExisting);
        public UiCommandResult CancelPairing() => Apply(_pairing.Cancel, "已取消配对窗口。");
        public UiCommandResult UnbindDevice() => Apply(_pairing.Unbind, "已解除绑定。");
        public UiCommandResult CopyOtp(string messageId) => _inbox.Copy(messageId);
        public void NotifyCardClosed(string messageId) => _inbox.Close(messageId);
        public UiCommandResult SetDoNotDisturb(bool enabled)
        {
            _inbox.SetDoNotDisturb(enabled);
            if (enabled) DismissAllCardsRequested?.Invoke(this, EventArgs.Empty);
            Publish();
            return Accepted(enabled ? "已开启勿扰。" : "已关闭勿扰。");
        }

        public bool DetailedHistoryEnabled => _inbox.DetailedHistoryEnabled;

        public UiCommandResult SetDetailedHistory(bool enabled)
        {
            try
            {
                if (enabled)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_historyPreferencePath));
                    using (File.Create(_historyPreferencePath)) { }
                }
                else if (File.Exists(_historyPreferencePath)) File.Delete(_historyPreferencePath);
                _inbox.SetDetailedHistory(enabled);
                Publish();
                return Accepted(enabled ? "已开启详细历史。" : "已清除通知详情。");
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                return UiCommandResult.Fail(UiErrorCode.PLATFORM_ERROR, "无法保存详细历史设置。");
            }
        }

        public void ClearVolatileMemory()
        {
            _inbox.Clear();
            DismissAllCardsRequested?.Invoke(this, EventArgs.Empty);
            Publish();
        }

        private UiCommandResult Apply(Action action, string feedback)
        {
            try { action(); }
            catch (IOException) { return UiCommandResult.Fail(UiErrorCode.PLATFORM_ERROR, "无法保存绑定状态。"); }
            Publish();
            return Accepted(feedback);
        }

        private static UiCommandResult Accepted(string feedback) => UiCommandResult.Ok(Guid.NewGuid().ToString("D"), feedback);
        private static UiCommandResult Unsupported() => UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前版本不支持该操作。");
        public UiCommandResult ApplyScenario(PrototypeScenario scenario) => Unsupported();
        public UiCommandResult SetSimulatedClipboardMode(SimulatedClipboardMode mode) => Unsupported();
        public UiCommandResult SimulateLinkDrop() => Unsupported();
        public UiCommandResult ConfirmSimulatedPairing(string manualCodeInput) => Unsupported();
        public UiCommandResult CompleteBluetoothAssociation() => Unsupported();
        public UiCommandResult OpenPermissionEntry(PermissionKey key)
        {
            if (key != PermissionKey.WINDOWS_BLUETOOTH) return Unsupported();
            try
            {
                using (Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }))
                    return Accepted("已打开 Windows 蓝牙设置。");
            }
            catch (Exception e) when (e is Win32Exception || e is InvalidOperationException)
            {
                return UiCommandResult.Fail(UiErrorCode.PLATFORM_ERROR, "无法打开蓝牙设置。请手动打开 Windows 设置 → 蓝牙和设备。");
            }
        }
        private bool IsCurrent(long generation) => _disposed == 0 && generation == Interlocked.Read(ref _generation);

        private void PostTransfer(long generation, Action action) => _dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsCurrent(generation)) action();
        }));

        private DesktopTransfer CurrentTransfers() { lock (_routing) return _transfers; }

        public IDisposable PrepareSend(bool confirmed)
        {
            if (!_dispatcher.CheckAccess()) return _dispatcher.Invoke(() => PrepareSend(confirmed));
            return _manuallyDisconnected ? null : _direct?.Prepare(confirmed);
        }

        public UiCommandResult SendFiles(string[] sourceRefs)
        {
            using (var warm = PrepareSend(false))
                return CurrentTransfers()?.Files(sourceRefs) ?? DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);
        }
        public UiCommandResult SendArchive(ExplorerArchive archive) =>
            CurrentTransfers()?.Files(new[] { archive.FilePath }, archive) ?? DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);
        public UiCommandResult SendFilesWithBatchSizes(string[] sourceRefs, long?[] knownSizes) => SendFiles(sourceRefs);

        public UiCommandResult SendClipboard()
        {
            if (!_dispatcher.CheckAccess()) return _dispatcher.Invoke(SendClipboard);
            var service = CurrentTransfers();
            if (service == null) return DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);
            return service.CanSend() ?? DesktopTransferClipboard.Read(service, () => PrepareSend(false));
        }

        public UiCommandResult PauseTransfer(string transferId, bool paused) =>
            CurrentTransfers()?.Pause(transferId, paused) ?? DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);

        public UiCommandResult CancelTransfer(string transferId) =>
            CurrentTransfers()?.Cancel(transferId) ?? DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);

        public UiCommandResult DeleteTransferRecord(string transferId) =>
            CurrentTransfers()?.DeleteRecord(transferId) ?? DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);

        private async Task LookupPhoneName(string binding, long generation)
        {
            _nextNameLookup = DateTime.UtcNow.AddMinutes(1);
            long revision = ++_nameRevision;
            if (!UInt64.TryParse(_audio.VerifiedAddress, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var address)) return;
            string name;
            try
            {
                using (var device = await Windows.Devices.Bluetooth.BluetoothDevice.FromBluetoothAddressAsync(address))
                {
                    if (_manuallyDisconnected || !IsCurrent(generation) || revision != _nameRevision ||
                        device?.DeviceInformation.Pairing.IsPaired != true ||
                        address.ToString("x12") != _audio.VerifiedAddress) return;
                    name = device.Name;
                }
            }
            catch (Exception e) when (DesktopBluetooth.IsRadioFailure(e)) { return; }
            if (String.IsNullOrWhiteSpace(name)) return;
            _preferences.Observe(binding, name);
            Publish();
        }

        public string ReceiveDirectory => _preferences.DirectoryPath;

        public UiCommandResult RenamePhone(string bindingId, string alias)
        {
            try
            {
                // Pairing callbacks can acquire _routing while holding the pairing lock.
                if (_pairing.HasPrepared) return DesktopTransfer.Failure(UiErrorCode.SESSION_MISMATCH);
                lock (_routing)
                {
                    if (_binding?.Confirmed != true || _binding.BindingId != bindingId)
                        return DesktopTransfer.Failure(UiErrorCode.SESSION_MISMATCH);
                    if (!_preferences.Rename(bindingId, alias))
                        return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "请输入 1–32 个字符的手机名称。");
                }
                Publish();
                return Accepted("已修改手机名称");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            { return UiCommandResult.Fail(UiErrorCode.PLATFORM_ERROR, "无法保存手机备注。"); }
        }

        public UiCommandResult SetReceiveDirectory(string path)
        {
            try
            {
                _preferences.SetDirectory(path);
                Publish();
                return Accepted("新接收的文件将存入此目录");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
            { return UiCommandResult.Fail(UiErrorCode.PLATFORM_ERROR, "目录不存在、路径过长或不可写，已保留原位置。"); }
        }

        public UiCommandResult OpenReceiveDirectory()
        {
            try
            {
                var folder = ReceiveDirectory;
                if (_preferences.IsDefault) Directory.CreateDirectory(folder);
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException();
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                return Accepted("已打开文件夹");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is Win32Exception)
            { return UiCommandResult.Fail(UiErrorCode.PLATFORM_ERROR, "无法打开文件夹，请更改保存位置。"); }
        }

        public UiCommandResult OpenReceivedFile(string transferId) => OpenReceived(transferId, false);
        public UiCommandResult OpenReceivedFolder(string transferId) => OpenReceived(transferId, true);

        private UiCommandResult OpenReceived(string transferId, bool folder)
        {
            lock (_routing)
            {
                string path = _transfers?.Resolve(transferId);
                if (path == null) return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "文件已移动、删除或记录已失效。");
                try {
                    Process.Start(folder
                        ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                            "/select,\"" + path + "\"") { UseShellExecute = false }
                        : new ProcessStartInfo(path) { UseShellExecute = true });
                    return Accepted(folder ? "已打开所在目录" : "已打开文件");
                }
                catch (System.ComponentModel.Win32Exception) { return DesktopTransfer.Failure(UiErrorCode.PLATFORM_ERROR); }
            }
        }
        public IDisposable SubscribeDirectV1(Action<UiStateSnapshot> onSnapshot)
        {
            if (onSnapshot == null) throw new ArgumentNullException(nameof(onSnapshot));
            DirectStateChanged += onSnapshot;
            onSnapshot(Snapshot(true));
            return new Subscription(() => DirectStateChanged -= onSnapshot);
        }

        public UiCommandResult SetWifiDirectEnabled(bool enabled) => !_dispatcher.CheckAccess()
            ? _dispatcher.Invoke(() => SetWifiDirectEnabled(enabled))
            : !_pairing.HasPrepared && _direct != null && !_manuallyDisconnected
                ? _direct.Enable(enabled)
                : (_manuallyDisconnected ? DesktopTransfer.Failure(UiErrorCode.LINK_UNAVAILABLE) : DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND));

        public UiCommandResult SetConnectionEnabled(bool enabled)
        {
            if (!_dispatcher.CheckAccess()) return _dispatcher.Invoke(() => SetConnectionEnabled(enabled));
            DesktopLanReceiver receiver;
            DesktopDirect direct;
            lock (_routing)
            {
                if (_disposed != 0) return DesktopTransfer.Failure(UiErrorCode.HOST_NOT_CONNECTED);
                if (_binding == null || !_binding.Confirmed || _pairing.HasPrepared)
                    return DesktopTransfer.Failure(UiErrorCode.DEVICE_UNBOUND);
                receiver = _receiver;
                direct = _direct;
                if (!enabled) _manuallyDisconnected = true;
            }
            if (!enabled)
            {
                direct?.Disconnect();
                receiver?.SetPaused(true);
                _audio.SetConnectionPaused(true);
                _link = new LinkState { Mode = LinkMode.DISCONNECTED, ManuallyDisconnected = true };
                _rfcommReady = 0;
                RefreshAdvertisements();
                Publish();
                return Accepted("已手动断开连接（保留绑定，已暂停入站接收与音频）。");
            }
            receiver?.SetPaused(false);
            lock (_routing) _manuallyDisconnected = false;
            _audio.SetConnectionPaused(false);
            _link.ManuallyDisconnected = false;
            RefreshAdvertisements();
            Publish();
            return Accepted("已恢复连接监听，等待手机重连。");
        }

        public UiCommandResult SetAudioEnabled(bool enabled) => _dispatcher.CheckAccess()
            ? _audio.Enable(enabled) : _dispatcher.Invoke(() => _audio.Enable(enabled));
        public UiCommandResult SetAudioVolume(int volumePercent) => volumePercent < 0 || volumePercent > 100
            ? DesktopTransfer.Failure(UiErrorCode.INVALID_ARGUMENT) : ForBoundAudio(() => _audio.SetVolume(volumePercent));
        public UiCommandResult SetAudioMuted(bool muted) => ForBoundAudio(() => _audio.SetMuted(muted));

        private UiCommandResult ForBoundAudio(Func<UiCommandResult> change)
        {
            if (!_dispatcher.CheckAccess()) return _dispatcher.Invoke(() => ForBoundAudio(change));
            lock (_routing)
                return _disposed == 0 && _binding?.Confirmed == true && _audio.HasAssociation(_binding.BindingId)
                    ? change() : DesktopAudio.MixerUnavailable();
        }
        public UiCommandResult TriggerSyntheticNotification(SyntheticNotificationKind kind) => Unsupported();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _timer.Stop();
            NetworkChange.NetworkAddressChanged -= AddressChanged;
            foreach (var advertisement in _advertisements.Values) advertisement.Dispose();
            _advertisements.Clear();
            _business.Stop();
            _pairs.Stop();
            _udpDiscovery?.Dispose();
            _bluetooth?.Dispose();
            _bluetoothPairing?.Dispose();
            _direct?.Dispose();
            _audio?.Dispose();
            lock (_routing)
            {
                _pairClient?.Dispose();
                _transfers?.Dispose();
                _transfers = null;
                _receiver?.Dispose();
                _receiver = null;
            }
            _identity.Dispose();
        }

        private sealed class Subscription : IDisposable
        {
            private Action _dispose;
            internal Subscription(Action dispose) { _dispose = dispose; }
            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}
