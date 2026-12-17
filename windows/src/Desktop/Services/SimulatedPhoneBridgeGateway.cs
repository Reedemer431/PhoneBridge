using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// Deterministic simulated backend aligned with contracts/ui/ui-v1.schema.json and Plan B (2026-12-02).
    /// Keeps live-card OTPs solely in volatile RAM keyed by messageId, revoking them on card close/expiry.
    /// </summary>
    public sealed class SimulatedPhoneBridgeGateway : IPhoneBridgeUiGateway, IPhoneBridgeTransferUiGateway, IPhoneBridgeDirectUiGateway, IPhoneBridgeConnectionUiGateway
    {
        private sealed class DirectSubscriptionToken : IDisposable
        {
            private readonly SimulatedPhoneBridgeGateway _owner;
            private Action<UiStateSnapshot> _callback;

            public DirectSubscriptionToken(SimulatedPhoneBridgeGateway owner, Action<UiStateSnapshot> callback)
            {
                _owner = owner;
                _callback = callback;
            }

            public void Dispose()
            {
                Action<UiStateSnapshot> cb = _callback;
                _callback = null;
                if (cb != null)
                {
                    _owner.RemoveDirectSubscriber(cb);
                }
            }
        }

        private const string SyntheticOtpSample = "002718";
        private const string DemoSenderEpochUuid = "11111111-2222-4333-8444-555555555555";
        private const string DemoReceiverEpochUuid = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";

        private readonly object _syncRoot = new object();
        private readonly IClipboardHost _clipboardHost;
        private readonly List<Action<UiStateSnapshot>> _directSubscribers = new List<Action<UiStateSnapshot>>();
        private readonly HashSet<string> _seenMessageIds = new HashSet<string>();
        private readonly LinkedList<HistorySummaryItem> _ramHistory = new LinkedList<HistorySummaryItem>();
        private readonly Dictionary<string, string> _activeLiveCardOtps = new Dictionary<string, string>();
        private readonly HashSet<string> _committedReceivedTransferIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _cardToReceivedTransferId = new Dictionary<string, string>(StringComparer.Ordinal);

        private UiStateSnapshot _state;
        private long _revision;
        private int _opCounter;
        private long _seqCounter;
        private string _lastOtpMessageId;
        private long _lastOtpSeq;
        private LinkMode _modeBeforeManualDisconnect = LinkMode.LAN_FULL;

        public event EventHandler<UiStateSnapshot> StateChanged;
        public event EventHandler<NotificationCardEventArgs> CardArrived;
        public event EventHandler DismissAllCardsRequested;
        public event EventHandler<TransferTerminalResultEventArgs> TransferTerminalResultArrived;

        public SimulatedPhoneBridgeGateway(IClipboardHost clipboardHost)
        {
            _clipboardHost = clipboardHost;
            _revision = 1;
            _opCounter = 0;
            _seqCounter = 40;
            _lastOtpMessageId = string.Empty;
            _lastOtpSeq = 0;
            _state = BuildScenarioState(PrototypeScenario.LanFullNormal);
            _state.Revision = _revision;
        }

        public UiStateSnapshot GetSnapshot()
        {
            lock (_syncRoot)
            {
                return CloneSnapshot(_state, false);
            }
        }

        public IDisposable SubscribeDirectV1(Action<UiStateSnapshot> onSnapshot)
        {
            if (onSnapshot == null)
            {
                throw new ArgumentNullException("onSnapshot");
            }
            UiStateSnapshot initial;
            lock (_syncRoot)
            {
                _directSubscribers.Add(onSnapshot);
                initial = CloneSnapshot(_state, true);
            }
            onSnapshot(initial);
            return new DirectSubscriptionToken(this, onSnapshot);
        }

        private void RemoveDirectSubscriber(Action<UiStateSnapshot> callback)
        {
            lock (_syncRoot)
            {
                _directSubscribers.Remove(callback);
            }
        }

        public UiCommandResult SetWifiDirectEnabled(bool enabled)
        {
            UiStateSnapshot legacySnap;
            UiStateSnapshot directSnap;
            lock (_syncRoot)
            {
                if (_state.Binding.Phase != BindingPhase.BOUND)
                {
                    return UiCommandResult.Fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定手机，无法操作无线直连。");
                }
                if (!_state.Binding.ProtocolCompatible)
                {
                    return UiCommandResult.Fail(UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE, "协议版本不兼容。");
                }
                if (_state.Link.Direct == null)
                {
                    _state.Link.Direct = new WifiDirectState();
                }

                if (!enabled)
                {
                    // Idempotent stop: immediately revokes current direct generation and returns to OFF + NONE
                    bool wasDirectLan = _state.Link.Direct.Phase == WifiDirectPhase.READY;
                    _state.Link.Direct.Phase = WifiDirectPhase.OFF;
                    _state.Link.Direct.ErrorCode = UiErrorCode.NONE;
                    if (wasDirectLan)
                    {
                        _state.Link.Mode = LinkMode.BLUETOOTH_ONLY;
                        _state.Link.ActiveCapabilities = new List<string>
                        {
                            UiProtocolConstants.CapabilityNotificationAck,
                            UiProtocolConstants.CapabilityRfcommSmallTransfer,
                            UiProtocolConstants.CapabilityWifiDirectBootstrap
                        };
                        _state.Link.PeerAddress = "BT-RFCOMM";
                        _state.Link.BluetoothStandbyReady = false;
                        foreach (TransferState tx in _state.Transfers)
                        {
                            if (!tx.IsClipboard
                                && (tx.Phase == TransferPhase.QUEUED || tx.Phase == TransferPhase.IN_PROGRESS)
                                && (!tx.TotalBytes.HasValue || tx.TotalBytes.Value > UiProtocolConstants.BluetoothSmallTransferLimitBytes))
                            {
                                tx.Phase = TransferPhase.PAUSED_BLUETOOTH_ONLY;
                                tx.Reason = UiErrorCode.LAN_REQUIRED;
                            }
                        }
                    }
                    _state.LastCommandFeedback = "无线直连已关闭（会话内临时凭据与监听已清理）。";
                    BumpRevisionLocked();
                    legacySnap = CloneSnapshot(_state, false);
                    directSnap = CloneSnapshot(_state, true);
                    RaiseSnapshots(legacySnap, directSnap);
                    return UiCommandResult.Ok(NextOpId("direct-stop"), _state.LastCommandFeedback);
                }

                if (!_state.Link.Direct.Supported)
                {
                    UiErrorCode hwErr = _state.Link.Direct.ErrorCode != UiErrorCode.NONE
                        ? _state.Link.Direct.ErrorCode
                        : UiErrorCode.DIRECT_NO_ADAPTER;
                    _state.Link.Direct.Phase = WifiDirectPhase.FAILED;
                    _state.Link.Direct.ErrorCode = hwErr;
                    string hwMsg = WifiDirectState.LocalizeDirectStatus(false, WifiDirectPhase.FAILED, hwErr);
                    _state.LastCommandFeedback = hwMsg;
                    BumpRevisionLocked();
                    legacySnap = CloneSnapshot(_state, false);
                    directSnap = CloneSnapshot(_state, true);
                    RaiseSnapshots(legacySnap, directSnap);
                    return UiCommandResult.Fail(hwErr, hwMsg);
                }

                if (_state.Link.Mode == LinkMode.DISCONNECTED)
                {
                    UiCommandResult fail = UiCommandResult.Fail(UiErrorCode.LINK_UNAVAILABLE, "设备未连接");
                    _state.LastCommandFeedback = fail.UserMessage;
                    BumpRevisionLocked();
                    legacySnap = CloneSnapshot(_state, false);
                    directSnap = CloneSnapshot(_state, true);
                    RaiseSnapshots(legacySnap, directSnap);
                    return fail;
                }

                // Regular LAN already active (and not via direct) -> keep regular LAN without starting GO!
                if (_state.Link.Mode == LinkMode.LAN_FULL && _state.Link.Direct.Phase == WifiDirectPhase.OFF)
                {
                    _state.LastCommandFeedback = "当前常规局域网高速通道已就绪，无需另开无线直连。";
                    BumpRevisionLocked();
                    legacySnap = CloneSnapshot(_state, false);
                    directSnap = CloneSnapshot(_state, true);
                    RaiseSnapshots(legacySnap, directSnap);
                    return UiCommandResult.Ok(NextOpId("direct-keep-lan"), _state.LastCommandFeedback);
                }

                if (_state.Link.Mode == LinkMode.BLUETOOTH_ONLY && !_state.Link.SupportsWifiDirectBootstrap)
                {
                    string unsupportedMsg = "对端尚不支持无线直连闪传";
                    _state.LastCommandFeedback = unsupportedMsg;
                    BumpRevisionLocked();
                    legacySnap = CloneSnapshot(_state, false);
                    directSnap = CloneSnapshot(_state, true);
                    RaiseSnapshots(legacySnap, directSnap);
                    return UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, unsupportedMsg);
                }

                // Start negotiation: enters NEGOTIATING while preserving BLUETOOTH_ONLY until mTLS+pin+HELLO completes
                _state.Link.Direct.Phase = WifiDirectPhase.NEGOTIATING;
                _state.Link.Direct.ErrorCode = UiErrorCode.NONE;
                _state.LastCommandFeedback = "正在建立无线直连";
                BumpRevisionLocked();
                legacySnap = CloneSnapshot(_state, false);
                directSnap = CloneSnapshot(_state, true);
            }

            RaiseSnapshots(legacySnap, directSnap);
            return UiCommandResult.Ok(NextOpId("direct-start"), "正在建立无线直连");
        }

        /// <summary>
        /// Deterministic simulator / self-test transition helper for M3 Wi-Fi Direct phases and error codes.
        /// Never exposes SSID, passphrase, or candidate IP/port in snapshots or messages.
        /// </summary>
        public UiCommandResult SimulateDirectTransition(WifiDirectPhase phase, UiErrorCode errorCode, bool supported)
        {
            UiStateSnapshot legacySnap;
            UiStateSnapshot directSnap;
            lock (_syncRoot)
            {
                if (_state.Binding.Phase != BindingPhase.BOUND)
                {
                    return UiCommandResult.Fail(UiErrorCode.DEVICE_UNBOUND, "请先绑定设备。");
                }
                if (_state.Link.Direct == null)
                {
                    _state.Link.Direct = new WifiDirectState();
                }

                _state.Link.Direct.Supported = supported;
                _state.Link.Direct.Phase = phase;
                _state.Link.Direct.ErrorCode = phase == WifiDirectPhase.FAILED
                    ? (errorCode == UiErrorCode.NONE ? UiErrorCode.DIRECT_JOIN_UNAVAILABLE : errorCode)
                    : UiErrorCode.NONE;

                if (phase == WifiDirectPhase.READY)
                {
                    _state.Link.Direct.Supported = true;
                    _state.Link.Mode = LinkMode.LAN_FULL;
                    _state.Link.ActiveCapabilities = new List<string>
                    {
                        UiProtocolConstants.CapabilityNotificationAck,
                        UiProtocolConstants.CapabilityLanTransfer
                    };
                    _state.Link.BluetoothStandbyReady = true;
                    // Per contracts/ui/README.md §M3 无线直连闪传: omit peerAddress when direct is READY
                    _state.Link.PeerAddress = string.Empty;

                    // Resume PAUSED_BLUETOOTH_ONLY batches under original transfer IDs!
                    foreach (TransferState tx in _state.Transfers)
                    {
                        if (tx.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY)
                        {
                            tx.Phase = TransferPhase.IN_PROGRESS;
                            tx.Reason = UiErrorCode.NONE;
                        }
                    }
                }
                else
                {
                    _state.Link.Mode = LinkMode.BLUETOOTH_ONLY;
                    _state.Link.ActiveCapabilities = new List<string>
                    {
                        UiProtocolConstants.CapabilityNotificationAck,
                        UiProtocolConstants.CapabilityRfcommSmallTransfer,
                        UiProtocolConstants.CapabilityWifiDirectBootstrap
                    };
                    _state.Link.BluetoothStandbyReady = false;
                    _state.Link.PeerAddress = "BT-RFCOMM";
                }

                _state.LastCommandFeedback = WifiDirectState.LocalizeDirectStatus(
                    _state.Link.Direct.Supported,
                    _state.Link.Direct.Phase,
                    _state.Link.Direct.ErrorCode);
                BumpRevisionLocked();
                legacySnap = CloneSnapshot(_state, false);
                directSnap = CloneSnapshot(_state, true);
            }

            RaiseSnapshots(legacySnap, directSnap);
            return UiCommandResult.Ok(NextOpId("direct-sim"), directSnap.LastCommandFeedback);
        }

        public UiCommandResult ApplyScenario(PrototypeScenario scenario)
        {
            UiStateSnapshot snapshot;
            NotificationCardModel autoCard = null;

            lock (_syncRoot)
            {
                _seenMessageIds.Clear();
                _ramHistory.Clear();
                _activeLiveCardOtps.Clear();
                _committedReceivedTransferIds.Clear();
                _cardToReceivedTransferId.Clear();
                _lastOtpMessageId = string.Empty;
                _lastOtpSeq = 0;

                _state = BuildScenarioState(scenario);
                if (scenario == PrototypeScenario.NoFocusCopyShowcase)
                {
                    autoCard = CreateAndRecordSyntheticCardLocked(SyntheticNotificationKind.LeadingZeroOtp);
                }

                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseDismissAllCards();
            RaiseStateChanged(snapshot);

            if (autoCard != null)
            {
                RaiseCardArrived(autoCard);
            }

            return UiCommandResult.Ok(NextOpId("scenario"), string.Format("已切换模拟场景：{0}", scenario));
        }

        public UiCommandResult SetSimulatedClipboardMode(SimulatedClipboardMode mode)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                _state.SimulatedClipboardMode = mode;
                _state.LastCommandFeedback = string.Format("已设置模拟剪贴板状态：{0}", DescribeClipboardMode(mode));
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }
            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("clip-mode"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult SimulateLinkDrop()
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                _state.Link.Mode = LinkMode.DISCONNECTED;
                _state.Link.ActiveCapabilities = new List<string>();
                _state.Link.BluetoothStandbyReady = false;
                _state.Link.PeerAddress = string.Empty;
                _state.Link.RttMs = null;
                if (_state.Link.Direct != null && _state.Link.Direct.IsActiveOrConnecting)
                {
                    _state.Link.Direct.Phase = WifiDirectPhase.FAILED;
                    _state.Link.Direct.ErrorCode = UiErrorCode.LINK_UNAVAILABLE;
                }
                foreach (TransferState tx in _state.Transfers)
                {
                    if (tx.Phase == TransferPhase.QUEUED
                        || tx.Phase == TransferPhase.IN_PROGRESS
                        || tx.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY)
                    {
                        if (tx.IsClipboard)
                        {
                            tx.Phase = TransferPhase.FAILED;
                            tx.CanCancel = false;
                            tx.Reason = UiErrorCode.LINK_UNAVAILABLE;
                        }
                        else
                        {
                            tx.Phase = TransferPhase.PAUSED_DISCONNECTED;
                            tx.Reason = UiErrorCode.LINK_UNAVAILABLE;
                        }
                    }
                }
                _state.LastCommandFeedback = "已模拟链路断开（在途文件转入 PAUSED_DISCONNECTED + LINK_UNAVAILABLE）。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }
            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("drop-link"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult SetConnectionEnabled(bool enabled)
        {
            UiStateSnapshot legacySnap;
            UiStateSnapshot directSnap;
            lock (_syncRoot)
            {
                if (!_state.Binding.ProtocolCompatible)
                {
                    return UiCommandResult.Fail(UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE, "协议版本不兼容。");
                }
                if (_state.Binding.Phase != BindingPhase.BOUND)
                {
                    return UiCommandResult.Fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定手机，无法操作连接状态。");
                }

                if (!enabled)
                {
                    if (_state.Link.Mode != LinkMode.DISCONNECTED)
                    {
                        _modeBeforeManualDisconnect = _state.Link.Mode;
                    }
                    _state.Link.Mode = LinkMode.DISCONNECTED;
                    _state.Link.ManuallyDisconnected = true;
                    _state.Link.ActiveCapabilities = new List<string>();
                    _state.Link.BluetoothStandbyReady = false;
                    _state.Link.PeerAddress = string.Empty;
                    _state.Link.RttMs = null;
                    if (_state.Link.Direct != null)
                    {
                        _state.Link.Direct.Phase = WifiDirectPhase.OFF;
                        _state.Link.Direct.ErrorCode = UiErrorCode.NONE;
                    }
                    foreach (TransferState tx in _state.Transfers)
                    {
                        if (tx.Phase == TransferPhase.QUEUED
                            || tx.Phase == TransferPhase.IN_PROGRESS
                            || tx.Phase == TransferPhase.PAUSED_BLUETOOTH_ONLY)
                        {
                            if (tx.IsClipboard)
                            {
                                tx.Phase = TransferPhase.FAILED;
                                tx.CanCancel = false;
                                tx.Reason = UiErrorCode.LINK_UNAVAILABLE;
                            }
                            else
                            {
                                tx.Phase = TransferPhase.PAUSED_DISCONNECTED;
                                tx.Reason = UiErrorCode.LINK_UNAVAILABLE;
                            }
                        }
                    }
                    if (_state.Audio != null)
                    {
                        _state.Audio.Actual = AudioActualState.OFF;
                        _state.Audio.CanSetVolume = false;
                    }
                    _state.LastCommandFeedback = "已手动断开连接（保留绑定，已暂停入站接收与音频）。";
                    BumpRevisionLocked();
                    legacySnap = CloneSnapshot(_state, false);
                    directSnap = CloneSnapshot(_state, true);
                    RaiseSnapshots(legacySnap, directSnap);
                    return UiCommandResult.Ok(NextOpId("conn-off"), _state.LastCommandFeedback);
                }

                LinkMode targetMode = _modeBeforeManualDisconnect == LinkMode.BLUETOOTH_ONLY
                    ? LinkMode.BLUETOOTH_ONLY
                    : LinkMode.LAN_FULL;
                _state.Link.Mode = targetMode;
                _state.Link.ManuallyDisconnected = false;
                if (targetMode == LinkMode.BLUETOOTH_ONLY)
                {
                    _state.Link.ActiveCapabilities = new List<string>
                    {
                        UiProtocolConstants.CapabilityNotificationAck,
                        UiProtocolConstants.CapabilityRfcommSmallTransfer,
                        UiProtocolConstants.CapabilityWifiDirectBootstrap
                    };
                    _state.Link.BluetoothStandbyReady = false;
                    _state.Link.PeerAddress = "BT-RFCOMM";
                }
                else
                {
                    _state.Link.ActiveCapabilities = new List<string>
                    {
                        UiProtocolConstants.CapabilityNotificationAck,
                        UiProtocolConstants.CapabilityLanTransfer,
                        UiProtocolConstants.CapabilityRfcommSmallTransfer
                    };
                    _state.Link.BluetoothStandbyReady = true;
                    _state.Link.PeerAddress = "192.168.50.28:49152";
                }
                foreach (TransferState tx in _state.Transfers)
                {
                    if (tx.Phase == TransferPhase.PAUSED_DISCONNECTED)
                    {
                        if (targetMode == LinkMode.BLUETOOTH_ONLY
                            && !tx.IsClipboard
                            && (!tx.TotalBytes.HasValue || tx.TotalBytes.Value > UiProtocolConstants.BluetoothSmallTransferLimitBytes))
                        {
                            tx.Phase = TransferPhase.PAUSED_BLUETOOTH_ONLY;
                            tx.Reason = UiErrorCode.LAN_REQUIRED;
                        }
                        else
                        {
                            tx.Phase = TransferPhase.IN_PROGRESS;
                            tx.Reason = UiErrorCode.NONE;
                        }
                    }
                }
                if (_state.Audio != null)
                {
                    _state.Audio.Actual = _state.Audio.DesiredEnabled
                        ? AudioActualState.PLAYING_READY
                        : AudioActualState.OFF;
                    _state.Audio.CanSetVolume = _state.Audio.DesiredEnabled
                        && _state.ActiveScenario != PrototypeScenario.AudioVolumeUnavailable;
                }
                _state.LastCommandFeedback = "已重新连接已绑定的手机。";
                BumpRevisionLocked();
                legacySnap = CloneSnapshot(_state, false);
                directSnap = CloneSnapshot(_state, true);
            }
            RaiseSnapshots(legacySnap, directSnap);
            return UiCommandResult.Ok(NextOpId("conn-on"), directSnap.LastCommandFeedback);
        }

        public UiCommandResult StartQrPairing(bool overwriteExisting)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (_state.Binding.Phase == BindingPhase.BOUND && !overwriteExisting)
                {
                    return UiCommandResult.Fail(
                        UiErrorCode.INVALID_ARGUMENT,
                        "当前已绑定手机，请确认是否覆盖旧绑定。");
                }

                _state.Binding.Phase = BindingPhase.PAIRING_QR;
                _state.Binding.IsOverwritePending = overwriteExisting;
                _state.Binding.ActiveSessionId = "pair-sim-92f4";
                _state.Binding.ManualPairingCode = "48291073";
                _state.Binding.QrPayload = "pb://v1?sid=pair-sim-92f4&fp=A9:4F:18:C2&addr=192.168.50.14:49152&exp=120";
                _state.Binding.LanCandidates = new List<string> { "192.168.50.14:49152", "_phonebridge._tcp.local." };
                _state.Binding.ExpiresInSeconds = 120;
                _state.Binding.RemainingManualAttempts = 5;
                _state.LastCommandFeedback = overwriteExisting
                    ? "已开启覆盖配对二维码窗口（提交前保留旧绑定，提交后将清空旧历史）。"
                    : "已生成本机配对二维码，有效期 2 分钟（私钥仅留在本机）。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("pair-qr"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult StartManualPairing(bool overwriteExisting)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (_state.Binding.Phase == BindingPhase.BOUND && !overwriteExisting)
                {
                    return UiCommandResult.Fail(
                        UiErrorCode.INVALID_ARGUMENT,
                        "当前已绑定手机，请确认是否覆盖旧绑定。");
                }

                _state.Binding.Phase = BindingPhase.PAIRING_MANUAL;
                _state.Binding.IsOverwritePending = overwriteExisting;
                _state.Binding.ActiveSessionId = "pair-sim-92f4";
                _state.Binding.ManualPairingCode = "48291073";
                _state.Binding.QrPayload = string.Empty;
                _state.Binding.LanCandidates = new List<string> { "192.168.50.14:49152" };
                _state.Binding.ExpiresInSeconds = 120;
                _state.Binding.RemainingManualAttempts = 5;
                _state.LastCommandFeedback = "已切换为 8 位配对码手输模式（SPAKE2 双向确认，累计 5 次失败自动失效）。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("pair-manual"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult ConfirmSimulatedPairing(string manualCodeInput)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (_state.Binding.Phase != BindingPhase.PAIRING_QR && _state.Binding.Phase != BindingPhase.PAIRING_MANUAL)
                {
                    return UiCommandResult.Fail(UiErrorCode.DEVICE_UNBOUND, "当前未处于配对窗口。");
                }

                if (_state.Binding.Phase == BindingPhase.PAIRING_MANUAL)
                {
                    string normalized = (manualCodeInput ?? string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty);
                    if (_state.Binding.RemainingManualAttempts <= 0)
                    {
                        return UiCommandResult.Fail(UiErrorCode.PAIRING_ATTEMPTS_EXCEEDED, "配对码连续失败已达上限，请重新开启配对窗口。");
                    }
                    if (!string.Equals(normalized, _state.Binding.ManualPairingCode, StringComparison.Ordinal))
                    {
                        _state.Binding.RemainingManualAttempts = Math.Max(0, _state.Binding.RemainingManualAttempts - 1);
                        _state.LastCommandFeedback = string.Format(
                            "配对码校验失败，剩余可尝试次数：{0}。",
                            _state.Binding.RemainingManualAttempts);
                        BumpRevisionLocked();
                        snapshot = CloneSnapshot(_state);
                        RaiseStateChanged(snapshot);
                        return UiCommandResult.Fail(UiErrorCode.INVALID_PAIRING_CODE, _state.LastCommandFeedback);
                    }
                }

                // Commit clears previous RAM history, live cards & ephemeral pairing fields (§3.1.4 & UI v1)
                _seenMessageIds.Clear();
                _ramHistory.Clear();
                _activeLiveCardOtps.Clear();
                _committedReceivedTransferIds.Clear();
                _cardToReceivedTransferId.Clear();
                _state.Binding.Phase = BindingPhase.BOUND;
                _state.Binding.IsOverwritePending = false;
                _state.Binding.BindingId = "b-47";
                _state.Binding.PeerDeviceName = "我的手机 (模拟 Pixel 9)";
                _state.Binding.PeerFingerprintShort = "7C:21:E4:90";
                _state.Binding.CompanionAssociated = true;
                _state.Binding.BluetoothPaired = false;
                _state.Binding.RfcommIdentityVerified = false;
                _state.Binding.ProtocolCompatible = true;
                _state.Binding.ProtocolNotice = string.Empty;
                ClearPairingWindowFieldsLocked(_state.Binding);

                _state.Link.Mode = LinkMode.LAN_FULL;
                _state.Link.Direct = new WifiDirectState
                {
                    Supported = true,
                    Phase = WifiDirectPhase.OFF,
                    ErrorCode = UiErrorCode.NONE
                };
                _state.Link.ActiveCapabilities = new List<string>
                {
                    UiProtocolConstants.CapabilityNotificationAck,
                    UiProtocolConstants.CapabilityLanTransfer,
                    UiProtocolConstants.CapabilityRfcommSmallTransfer
                };
                _state.Link.PeerAddress = "192.168.50.88";
                _state.Link.RttMs = 4;
                _state.Link.BluetoothStandbyReady = false;
                _state.LastCommandFeedback = "绑定已提交（旧绑定与历史已清空，临时配对码已撤回）。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseDismissAllCards();
            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("pair-commit"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult CancelPairing()
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                bool hadBinding = !string.IsNullOrEmpty(_state.Binding.BindingId);
                _state.Binding.Phase = hadBinding ? BindingPhase.BOUND : BindingPhase.UNBOUND;
                _state.Binding.IsOverwritePending = false;
                ClearPairingWindowFieldsLocked(_state.Binding);
                _state.LastCommandFeedback = hadBinding
                    ? "已取消更换设备，保留原有绑定。"
                    : "已取消配对。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("pair-cancel"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult CompleteBluetoothAssociation()
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (_state.Binding.Phase != BindingPhase.BOUND)
                {
                    return UiCommandResult.Fail(UiErrorCode.DEVICE_UNBOUND, "请先完成手机绑定后再关联系统蓝牙设备。");
                }

                _state.Binding.BluetoothPaired = true;
                _state.Binding.RfcommIdentityVerified = true;
                _state.Link.BluetoothStandbyReady = true;
                _state.LastCommandFeedback = "已完成系统蓝牙配对与 RFCOMM 应用身份挑战关联。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("bt-assoc"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult UnbindDevice()
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                _seenMessageIds.Clear();
                _ramHistory.Clear();
                _activeLiveCardOtps.Clear();
                _committedReceivedTransferIds.Clear();
                _cardToReceivedTransferId.Clear();
                _state = BuildScenarioState(PrototypeScenario.UnboundPairingQr);
                _state.Binding.Phase = BindingPhase.UNBOUND;
                ClearPairingWindowFieldsLocked(_state.Binding);
                _state.LastCommandFeedback = "已解除绑定：连接与音频句柄已释放，活卡与内存历史已全部清空。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseDismissAllCards();
            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("unbind"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult OpenPermissionEntry(PermissionKey key)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                _state.LastCommandFeedback = string.Format("模拟模式：已触发系统权限入口引导（{0}）。", key);
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }
            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("perm-open"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult SendFiles(string[] sourceRefs)
        {
            if (sourceRefs == null || sourceRefs.Length == 0)
            {
                return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "未选择任何文件。");
            }

            long?[] sizes = new long?[sourceRefs.Length];
            for (int i = 0; i < sourceRefs.Length; i++)
            {
                long size = 2 * 1024 * 1024;
                try
                {
                    if (!string.IsNullOrEmpty(sourceRefs[i]) && File.Exists(sourceRefs[i]))
                    {
                        size = new FileInfo(sourceRefs[i]).Length;
                    }
                }
                catch
                {
                    size = 2 * 1024 * 1024;
                }
                sizes[i] = size;
            }
            return SendFilesWithBatchSizes(sourceRefs, sizes);
        }

        public UiCommandResult SendFilesWithBatchSizes(string[] sourceRefs, long?[] knownSizes)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (sourceRefs == null || sourceRefs.Length == 0)
                {
                    return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "未选择任何文件。");
                }

                UiCommandResult guard = CheckTransferRouteAllowedLocked();
                if (!guard.Accepted)
                {
                    _state.LastCommandFeedback = guard.UserMessage;
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return guard;
                }

                string opId = NextOpId("op-files");
                long totalBatchBytes = 0;
                bool anyUnknownLength = false;
                for (int i = 0; i < sourceRefs.Length; i++)
                {
                    long? sz = (knownSizes != null && i < knownSizes.Length) ? knownSizes[i] : (long?)null;
                    if (sz.HasValue)
                    {
                        totalBatchBytes += Math.Max(0L, sz.Value);
                    }
                    else
                    {
                        anyUnknownLength = true;
                    }
                }

                // Plan B: BLUETOOTH_ONLY + RFCOMM_SMALL_TRANSFER enforces exact 5,242,880-byte batch quota
                if (_state.Link.Mode == LinkMode.BLUETOOTH_ONLY)
                {
                    if (totalBatchBytes > UiProtocolConstants.BluetoothSmallTransferLimitBytes)
                    {
                        string limitMsg = "本次发送超过 5 MiB，需局域网连接";
                        _state.LastCommandFeedback = limitMsg;
                        BumpRevisionLocked();
                        snapshot = CloneSnapshot(_state);
                        RaiseStateChanged(snapshot);
                        return UiCommandResult.Fail(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, limitMsg);
                    }
                }

                for (int i = 0; i < sourceRefs.Length; i++)
                {
                    string displayName = Path.GetFileName(sourceRefs[i]);
                    if (string.IsNullOrEmpty(displayName))
                    {
                        displayName = string.Format("file-{0}.bin", i + 1);
                    }

                    long? sz = (knownSizes != null && i < knownSizes.Length) ? knownSizes[i] : (long?)null;
                    bool isBt = _state.Link.Mode == LinkMode.BLUETOOTH_ONLY;
                    TransferState item = new TransferState
                    {
                        Id = NextOpId("file"),
                        OperationId = opId,
                        DisplayName = displayName,
                        IsClipboard = false,
                        Direction = TransferDirection.OUTBOUND,
                        BytesTransferred = isBt && sz.HasValue ? sz.Value : (sz.HasValue ? (long)(sz.Value * 0.42) : 0L),
                        TotalBytes = sz,
                        Phase = isBt ? (anyUnknownLength ? TransferPhase.IN_PROGRESS : TransferPhase.COMPLETED) : TransferPhase.IN_PROGRESS,
                        CanCancel = !isBt || anyUnknownLength,
                        Reason = UiErrorCode.NONE
                    };
                    _state.Transfers.Insert(0, item);
                }

                _state.LastCommandFeedback = _state.Link.Mode == LinkMode.BLUETOOTH_ONLY
                    ? string.Format("已通过蓝牙发送 {0} 个文件（合计 {1}，≤5 MiB）。", sourceRefs.Length, TransferState.FormatBytes(totalBatchBytes))
                    : string.Format("已通过局域网开始发送 {0} 个文件。", sourceRefs.Length);
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
                RaiseStateChanged(snapshot);
                return UiCommandResult.Ok(opId, _state.LastCommandFeedback);
            }
        }

        public UiCommandResult SendClipboard()
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                UiCommandResult guard = CheckTransferRouteAllowedLocked();
                if (!guard.Accepted)
                {
                    _state.LastCommandFeedback = guard.UserMessage;
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return guard;
                }

                SimulatedClipboardMode mode = _state.SimulatedClipboardMode;
                if (mode == SimulatedClipboardMode.Empty)
                {
                    UiCommandResult fail = UiCommandResult.Fail(UiErrorCode.CLIPBOARD_EMPTY, "剪贴板为空");
                    _state.LastCommandFeedback = fail.UserMessage;
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return fail;
                }
                if (mode == SimulatedClipboardMode.UnsupportedFormat)
                {
                    UiCommandResult fail = UiCommandResult.Fail(UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT, "当前剪贴板格式不支持（请走文件发送入口）");
                    _state.LastCommandFeedback = fail.UserMessage;
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return fail;
                }
                if (mode == SimulatedClipboardMode.Busy)
                {
                    UiCommandResult fail = UiCommandResult.Fail(UiErrorCode.CLIPBOARD_BUSY, "剪贴板正被其他应用占用，请稍后重试");
                    _state.LastCommandFeedback = fail.UserMessage;
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return fail;
                }

                long payloadBytes;
                string categoryName;
                if (mode == SimulatedClipboardMode.OverLimitPng)
                {
                    payloadBytes = UiProtocolConstants.BluetoothSmallTransferLimitBytes + 1L;
                    categoryName = "图片";
                }
                else if (mode == SimulatedClipboardMode.NormalPngSmall)
                {
                    // Exact 5,242,880-byte boundary test
                    payloadBytes = UiProtocolConstants.BluetoothSmallTransferLimitBytes;
                    categoryName = "图片";
                }
                else
                {
                    payloadBytes = 128L;
                    categoryName = "文本";
                }

                if (_state.Link.Mode == LinkMode.BLUETOOTH_ONLY && payloadBytes > UiProtocolConstants.BluetoothSmallTransferLimitBytes)
                {
                    UiCommandResult fail = UiCommandResult.Fail(
                        UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED,
                        "本次发送超过 5 MiB，需局域网连接");
                    _state.LastCommandFeedback = fail.UserMessage;
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return fail;
                }

                string opId = NextOpId("op-clip");
                // Schema rule: clipboard displayName uses only category ("文本" or "图片"), never content!
                TransferState clip = new TransferState
                {
                    Id = NextOpId("clip"),
                    OperationId = opId,
                    DisplayName = categoryName,
                    IsClipboard = true,
                    Direction = TransferDirection.OUTBOUND,
                    BytesTransferred = payloadBytes,
                    TotalBytes = payloadBytes,
                    Phase = TransferPhase.COMPLETED,
                    CanCancel = false,
                    Reason = UiErrorCode.NONE
                };
                _state.Transfers.Insert(0, clip);
                _state.LastCommandFeedback = "已发送到手机";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
                RaiseStateChanged(snapshot);
                return UiCommandResult.Ok(opId, "已发送到手机");
            }
        }

        public UiCommandResult CancelTransfer(string transferId)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                TransferState target = null;
                foreach (TransferState item in _state.Transfers)
                {
                    if (string.Equals(item.Id, transferId, StringComparison.Ordinal))
                    {
                        target = item;
                        break;
                    }
                }

                if (target == null || !target.CanCancel)
                {
                    return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "该传输任务不可取消或已完成。");
                }

                target.Phase = TransferPhase.CANCELED;
                target.CanCancel = false;
                target.Reason = UiErrorCode.CANCELED;
                _state.LastCommandFeedback = string.Format("已取消传输：{0}", target.DisplayName);
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("cancel-tx"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult DeleteTransferRecord(string transferId)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                var target = _state.Transfers.FirstOrDefault(item => item.Id == transferId);
                if (target == null) return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "该传输记录已不存在。");
                if (!target.CanDeleteRecord) return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "只能删除已结束的传输记录。");
                _state.Transfers.Remove(target);
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }
            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("delete-tx"), "已删除传输记录");
        }

        public UiCommandResult OpenReceivedFile(string transferId)
        {
            return ResolveCommittedReceivedTransfer(transferId, false);
        }

        public UiCommandResult OpenReceivedFolder(string transferId)
        {
            return ResolveCommittedReceivedTransfer(transferId, true);
        }

        private UiCommandResult ResolveCommittedReceivedTransfer(string transferId, bool openFolder)
        {
            if (string.IsNullOrEmpty(transferId))
            {
                return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "缺少本地接收条目代号。");
            }
            if (transferId.IndexOf('\\') >= 0 || transferId.IndexOf('/') >= 0 || transferId.IndexOf(':') >= 0)
            {
                return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "禁止传入原始路径或 URI，仅接受本机 transferId。");
            }

            UiStateSnapshot snapshot;
            string feedback;
            lock (_syncRoot)
            {
                if (_state.Binding.Phase != BindingPhase.BOUND)
                {
                    return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "卡片或绑定回执已失效。");
                }
                if (!_committedReceivedTransferIds.Contains(transferId))
                {
                    return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "卡片已关闭或本机提交对象已失效");
                }

                feedback = openFolder
                    ? string.Format("已按本机提交回执定位接收目录（transferId={0}）。", transferId)
                    : string.Format("已按本机提交回执打开接收文件（transferId={0}）。", transferId);
                _state.LastCommandFeedback = feedback;
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId(openFolder ? "open-folder" : "open-file"), feedback);
        }

        /// <summary>
        /// UI v1 COPY_OTP: accepts ONLY messageId. Validates active live card in volatile RAM;
        /// returns CARD_EXPIRED once closed/dismissed/expired.
        /// </summary>
        public UiCommandResult CopyOtp(string messageId)
        {
            if (string.IsNullOrEmpty(messageId))
            {
                return UiCommandResult.Fail(UiErrorCode.INVALID_ARGUMENT, "无效的通知标识。");
            }

            string otpToCopy = null;
            lock (_syncRoot)
            {
                if (!_activeLiveCardOtps.TryGetValue(messageId, out otpToCopy) || string.IsNullOrEmpty(otpToCopy))
                {
                    _state.LastCommandFeedback = "卡片已关闭或过期，无法重新复制验证码（CARD_EXPIRED）。";
                    BumpRevisionLocked();
                    UiStateSnapshot expiredSnap = CloneSnapshot(_state);
                    RaiseStateChanged(expiredSnap);
                    return UiCommandResult.Fail(UiErrorCode.CARD_EXPIRED, "卡片已关闭或过期，无法重新复制验证码");
                }
            }

            string clipError = string.Empty;
            bool copied = _clipboardHost != null && _clipboardHost.TryCopySensitiveOtp(otpToCopy, out clipError);
            if (!copied)
            {
                UiErrorCode err = (!string.IsNullOrEmpty(clipError) && clipError.IndexOf("占用", StringComparison.Ordinal) >= 0)
                    ? UiErrorCode.CLIPBOARD_BUSY
                    : UiErrorCode.PLATFORM_ERROR;
                return UiCommandResult.Fail(err, string.IsNullOrEmpty(clipError) ? "复制失败。" : clipError);
            }

            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                // Privacy rule: never include raw OTP digits in feedback or diagnostics!
                _state.LastCommandFeedback = "验证码已无焦点复制到系统剪贴板（已附加历史/云同步排除标记）。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("copy-otp"), snapshot.LastCommandFeedback);
        }

        public void NotifyCardClosed(string messageId)
        {
            if (string.IsNullOrEmpty(messageId))
            {
                return;
            }
            lock (_syncRoot)
            {
                _activeLiveCardOtps.Remove(messageId);
            }
        }

        public UiCommandResult SetDoNotDisturb(bool enabled)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                _state.Windows.DoNotDisturb = enabled;
                if (enabled)
                {
                    _activeLiveCardOtps.Clear();
                }
                _state.LastCommandFeedback = enabled
                    ? "已开启勿扰模式：现有卡片已撤下并撤销活卡复制，新通知仅静默记入内存粗略记录。"
                    : "已关闭勿扰模式：后续新通知将恢复右下角悬浮提示。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            if (enabled)
            {
                RaiseDismissAllCards();
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("dnd"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult SetAudioEnabled(bool enabled)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (!_state.Permissions.IsGranted(PermissionKey.WINDOWS_BLUETOOTH))
                {
                    _state.Audio.DesiredEnabled = false;
                    _state.Audio.Actual = AudioActualState.ERROR;
                    _state.Audio.Reason = UiErrorCode.PERMISSION_REQUIRED;
                    _state.LastCommandFeedback = _state.Audio.ReasonMessage;
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return UiCommandResult.Fail(UiErrorCode.PERMISSION_REQUIRED, _state.Audio.ReasonMessage);
                }

                _state.Audio.DesiredEnabled = enabled;
                if (!enabled)
                {
                    _state.Audio.Actual = AudioActualState.OFF;
                    _state.LastCommandFeedback = "已关闭手机音频播放到电脑（连接已释放，将记忆关闭意图）。";
                }
                else if (_state.Binding.Phase != BindingPhase.BOUND || !_state.Binding.BluetoothPaired)
                {
                    _state.Audio.Actual = AudioActualState.WAITING_FOR_DEVICE;
                    _state.LastCommandFeedback = "已开启音频接收意图，等待已绑定手机完成蓝牙配对并到场。";
                }
                else
                {
                    _state.Audio.Actual = AudioActualState.PLAYING_READY;
                    _state.LastCommandFeedback = _state.Audio.CanSetVolume
                        ? "蓝牙 A2DP 接收通道已就绪（PLAYING_READY），支持独立调节手机音量。"
                        : "蓝牙 A2DP 接收通道已就绪（PLAYING_READY），但此设备的手机音量暂不可单独控制。";
                }

                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("audio-toggle"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult SetAudioVolume(int volumePercent)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (!_state.Audio.CanSetVolume)
                {
                    _state.LastCommandFeedback = "此设备的手机音量暂不可单独控制（AUDIO_SESSION_UNAVAILABLE）。";
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return UiCommandResult.Fail(
                        UiErrorCode.AUDIO_SESSION_UNAVAILABLE,
                        "此设备的手机音量暂不可单独控制");
                }

                int clamped = volumePercent;
                if (clamped < 0) clamped = 0;
                if (clamped > 100) clamped = 100;
                _state.Audio.Volume = clamped;
                if (clamped > 0 && _state.Audio.Muted)
                {
                    _state.Audio.Muted = false;
                }
                _state.LastCommandFeedback = string.Format("手机专属音频会话音量已调整为 {0}%（不影响电脑其他应用及主音量）。", clamped);
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("audio-vol"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult SetAudioMuted(bool muted)
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                if (!_state.Audio.CanSetVolume)
                {
                    _state.LastCommandFeedback = "此设备的手机音量暂不可单独控制（AUDIO_SESSION_UNAVAILABLE）。";
                    BumpRevisionLocked();
                    snapshot = CloneSnapshot(_state);
                    RaiseStateChanged(snapshot);
                    return UiCommandResult.Fail(
                        UiErrorCode.AUDIO_SESSION_UNAVAILABLE,
                        "此设备的手机音量暂不可单独控制");
                }

                _state.Audio.Muted = muted;
                _state.LastCommandFeedback = muted
                    ? "已将手机专属音频会话静音（电脑主音量与其他应用保持不变）。"
                    : "已恢复手机专属音频会话声音。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);
            return UiCommandResult.Ok(NextOpId("audio-mute"), snapshot.LastCommandFeedback);
        }

        public UiCommandResult TriggerSyntheticNotification(SyntheticNotificationKind kind)
        {
            UiStateSnapshot snapshot;
            NotificationCardModel cardToDisplay = null;
            string feedback;

            lock (_syncRoot)
            {
                if (!_state.Binding.ProtocolCompatible)
                {
                    return UiCommandResult.Fail(
                        UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE,
                        "协议主版本不兼容，已拒绝处理业务消息，请升级两端版本。");
                }

                if (_state.Binding.Phase != BindingPhase.BOUND)
                {
                    return UiCommandResult.Fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定手机。");
                }

                if (_state.Link.Mode == LinkMode.DISCONNECTED)
                {
                    return UiCommandResult.Fail(UiErrorCode.LINK_UNAVAILABLE, "设备未连接");
                }

                if (!_state.Permissions.IsGranted(PermissionKey.NOTIFICATION_ACCESS) && kind != SyntheticNotificationKind.FileReceivedCompleted)
                {
                    return UiCommandResult.Fail(
                        UiErrorCode.PERMISSION_REQUIRED,
                        "手机端未授予通知使用权，无法接收新通知（权限拒绝状态演示）。");
                }

                cardToDisplay = CreateAndRecordSyntheticCardLocked(kind);
                feedback = _state.LastCommandFeedback;
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseStateChanged(snapshot);

            if (cardToDisplay != null)
            {
                RaiseCardArrived(cardToDisplay);
            }

            return UiCommandResult.Ok(NextOpId("notify-sim"), feedback);
        }

        public void ClearVolatileMemory()
        {
            UiStateSnapshot snapshot;
            lock (_syncRoot)
            {
                _seenMessageIds.Clear();
                _ramHistory.Clear();
                _activeLiveCardOtps.Clear();
                _committedReceivedTransferIds.Clear();
                _cardToReceivedTransferId.Clear();
                _state.LastCommandFeedback = "内存粗略历史、活卡数据与去重表已清空。";
                BumpRevisionLocked();
                snapshot = CloneSnapshot(_state);
            }

            RaiseDismissAllCards();
            RaiseStateChanged(snapshot);
        }

        private UiCommandResult CheckTransferRouteAllowedLocked()
        {
            if (!_state.Binding.ProtocolCompatible)
            {
                return UiCommandResult.Fail(UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE, "协议主版本不兼容，请升级后重试。");
            }
            if (_state.Binding.Phase != BindingPhase.BOUND)
            {
                return UiCommandResult.Fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定手机，请先完成配对。");
            }
            if (_state.Link.Mode == LinkMode.DISCONNECTED)
            {
                return UiCommandResult.Fail(UiErrorCode.LINK_UNAVAILABLE, "设备未连接");
            }
            if (_state.Link.Mode == LinkMode.LAN_FULL && !_state.Link.SupportsLanTransfer)
            {
                return UiCommandResult.Fail(
                    UiErrorCode.UNSUPPORTED_FEATURE,
                    "对端尚不支持局域网文件与剪贴板传输");
            }
            if (_state.Link.Mode == LinkMode.BLUETOOTH_ONLY && !_state.Link.SupportsRfcommSmallTransfer)
            {
                return UiCommandResult.Fail(
                    UiErrorCode.UNSUPPORTED_FEATURE,
                    "对端尚不支持蓝牙文件与剪贴板传输");
            }
            return UiCommandResult.Ok(string.Empty, string.Empty);
        }

        private NotificationCardModel CreateAndRecordSyntheticCardLocked(SyntheticNotificationKind kind)
        {
            string linkLabel = _state.Link.Mode == LinkMode.BLUETOOTH_ONLY ? "蓝牙 RFCOMM" : "局域网 TLS";
            _state.Link.ReceivedFrameCount = (_state.Link.ReceivedFrameCount ?? 0) + 1;

            if (kind == SyntheticNotificationKind.DuplicateLastOtpResend)
            {
                if (string.IsNullOrEmpty(_lastOtpMessageId))
                {
                    NotificationCardModel firstCard = CreateAndRecordSyntheticCardLocked(SyntheticNotificationKind.LeadingZeroOtp);
                    _state.Link.ReceivedFrameCount = (_state.Link.ReceivedFrameCount ?? 0) + 1;
                    _state.Link.DeduplicatedCount = (_state.Link.DeduplicatedCount ?? 0) + 1;
                    _state.Link.PendingAckCount = 0;
                    _state.Link.LastEventNote = string.Format(
                        "模拟丢弃首个 ACK 后以原 ID ({0}) / 原序号 #{1} 重发：收到 2 次，展示 1 次，去重回 ACK，待发清空。",
                        _lastOtpMessageId,
                        _lastOtpSeq);
                    _state.LastCommandFeedback = _state.Link.LastEventNote;
                    return firstCard;
                }

                _state.Link.DeduplicatedCount = (_state.Link.DeduplicatedCount ?? 0) + 1;
                _state.Link.PendingAckCount = 0;
                _state.Link.LastEventNote = string.Format(
                    "收到重复消息 ID={0} (seq={1})：仅回 ACK，不重复弹窗（已去重 {2} 次）。",
                    _lastOtpMessageId,
                    _lastOtpSeq,
                    _state.Link.DeduplicatedCount ?? 0);
                _state.LastCommandFeedback = _state.Link.LastEventNote;
                return null;
            }

            _seqCounter += 1;
            string messageId = Guid.NewGuid().ToString("D").ToLowerInvariant();
            DateTimeOffset now = DateTimeOffset.Now;
            NotificationCardModel card;
            string redactedSummary;

            if (kind == SyntheticNotificationKind.LeadingZeroOtp)
            {
                _lastOtpMessageId = messageId;
                _lastOtpSeq = _seqCounter;
                card = new NotificationCardModel
                {
                    MessageId = messageId,
                    Seq = _seqCounter,
                    AppName = "短信",
                    Sender = "示例服务",
                    Preview = string.Format("【示例服务】本次登录验证码 {0}，5 分钟内有效（合成样例）", SyntheticOtpSample),
                    OtpDisplayText = SyntheticOtpSample,
                    IsOtpRedacted = false,
                    IsFileComplete = false,
                    ReceivedAt = now,
                    LinkLabel = linkLabel
                };
                redactedSummary = "收到一条验证码消息（验证码已脱敏，不可从历史取回）";
            }
            else if (kind == SyntheticNotificationKind.PlatformRedactedOtp)
            {
                card = new NotificationCardModel
                {
                    MessageId = messageId,
                    Seq = _seqCounter,
                    AppName = "短信",
                    Sender = "示例银行",
                    Preview = "敏感通知内容已被 Android 系统遮盖（无法提取验证码）",
                    OtpDisplayText = string.Empty,
                    IsOtpRedacted = true,
                    IsFileComplete = false,
                    ReceivedAt = now,
                    LinkLabel = linkLabel
                };
                redactedSummary = "敏感通知内容已被平台遮盖（普通提示，无复制按钮）";
            }
            else if (kind == SyntheticNotificationKind.FileReceivedCompleted)
            {
                string rxTransferId = NextOpId("local");
                string rxOpId = NextOpId("op-local");
                const long committedBytes = 4294967313L; // > 4 GiB 64-bit inbound committed sample
                _committedReceivedTransferIds.Add(rxTransferId);
                _cardToReceivedTransferId[messageId] = rxTransferId;
                _state.Transfers.Insert(0, new TransferState
                {
                    Id = rxTransferId,
                    OperationId = rxOpId,
                    DisplayName = "合成演示归档_4GiB.bin",
                    IsClipboard = false,
                    Direction = TransferDirection.INBOUND,
                    BytesTransferred = committedBytes,
                    TotalBytes = committedBytes,
                    Phase = TransferPhase.COMPLETED,
                    CanCancel = false,
                    Reason = UiErrorCode.NONE
                });
                card = new NotificationCardModel
                {
                    MessageId = messageId,
                    Seq = _seqCounter,
                    AppName = "文件已接收",
                    Sender = _state.Binding.PeerDeviceName,
                    Preview = "合成演示归档_4GiB.bin (4.00 GB) 已免确认校验提交至 Downloads\\PhoneBridge",
                    OtpDisplayText = string.Empty,
                    IsOtpRedacted = false,
                    IsFileComplete = true,
                    TransferId = rxTransferId,
                    ReceivedAt = now,
                    LinkLabel = "局域网数据通道"
                };
                redactedSummary = "文件已接收：合成演示归档_4GiB.bin";
            }
            else
            {
                card = new NotificationCardModel
                {
                    MessageId = messageId,
                    Seq = _seqCounter,
                    AppName = "示例聊天",
                    Sender = "同事小张",
                    Preview = "会议材料已整理好，稍后直接传你（合成测试消息）",
                    OtpDisplayText = string.Empty,
                    IsOtpRedacted = false,
                    IsFileComplete = false,
                    ReceivedAt = now,
                    LinkLabel = linkLabel
                };
                redactedSummary = "会议材料已整理好，稍后直接传你";
            }

            _seenMessageIds.Add(messageId);
            AddHistoryRingEntryLocked(new HistorySummaryItem
            {
                ReceivedAt = now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                AppName = card.AppName,
                Sender = card.Sender,
                RedactedSummary = redactedSummary
            });

            _state.Link.PendingAckCount = 0;

            if (_state.Windows.DoNotDisturb)
            {
                _state.Link.LastEventNote = string.Format("勿扰开启：已静默记录 {0}（seq={1}），未弹出卡片。", card.AppName, card.Seq);
                _state.LastCommandFeedback = _state.Link.LastEventNote;
                return null;
            }

            if (card.CanCopyOtp)
            {
                _activeLiveCardOtps[card.MessageId] = card.OtpDisplayText;
            }

            _state.Link.DisplayedNotificationCount = (_state.Link.DisplayedNotificationCount ?? 0) + 1;
            _state.Link.LastEventNote = string.Format(
                "已通过 {0} 接收并展示 {1}（seq={2}，已回 ACK）。",
                card.LinkLabel,
                card.AppName,
                card.Seq);
            _state.LastCommandFeedback = _state.Link.LastEventNote;
            return card;
        }

        private void AddHistoryRingEntryLocked(HistorySummaryItem item)
        {
            _ramHistory.AddFirst(item);
            while (_ramHistory.Count > UiProtocolConstants.MaxHistoryItems)
            {
                _ramHistory.RemoveLast();
            }
        }

        private void BumpRevisionLocked()
        {
            _revision += 1;
            _state.Revision = _revision;
        }

        private static void ClearPairingWindowFieldsLocked(BindingState b)
        {
            b.ActiveSessionId = string.Empty;
            b.ManualPairingCode = string.Empty;
            b.QrPayload = string.Empty;
            b.LanCandidates = new List<string>();
            b.ExpiresInSeconds = null;
        }

        private static string DescribeClipboardMode(SimulatedClipboardMode mode)
        {
            switch (mode)
            {
                case SimulatedClipboardMode.NormalText: return "正常文本 (128 B)";
                case SimulatedClipboardMode.NormalPngSmall: return "正常截图 PNG (5,242,880 B · 精确 5 MiB 边界)";
                case SimulatedClipboardMode.OverLimitPng: return "超限截图 PNG (5,242,881 B · 超过 5 MiB)";
                case SimulatedClipboardMode.Empty: return "剪贴板为空 (CLIPBOARD_EMPTY)";
                case SimulatedClipboardMode.UnsupportedFormat: return "不支持格式：文件引用/HTML (CLIPBOARD_UNSUPPORTED_FORMAT)";
                case SimulatedClipboardMode.Busy: return "剪贴板被占用 (CLIPBOARD_BUSY)";
                default: return mode.ToString();
            }
        }

        private UiStateSnapshot BuildScenarioState(PrototypeScenario scenario)
        {
            UiStateSnapshot s = new UiStateSnapshot
            {
                UiVersion = UiProtocolConstants.UiVersion,
                Revision = _revision,
                Platform = PlatformKind.WINDOWS,
                SourceMode = DataSourceMode.SIMULATED,
                HostConnected = true,
                HostStatusText = "当前为 M0 模拟数据源（SIMULATED；已对齐 UI v1 Schema 与方案 B）",
                HostCoreDigestSummary = "模拟核心状态机（点击右上角“真机宿主状态”查看 LIVE 视图）",
                ActiveScenario = scenario,
                SimulatedClipboardMode = SimulatedClipboardMode.NormalText
            };

            s.Binding = new BindingState
            {
                Phase = BindingPhase.BOUND,
                BindingId = "b-47",
                PeerDeviceName = "我的手机 (模拟 Pixel 9)",
                LocalFingerprintShort = "A9:4F:18:C2",
                PeerFingerprintShort = "7C:21:E4:90",
                CompanionAssociated = true,
                BluetoothPaired = true,
                RfcommIdentityVerified = true,
                RemainingManualAttempts = 5,
                ProtocolCompatible = true,
                IsOverwritePending = false
            };

            s.Link = new LinkState
            {
                Mode = LinkMode.LAN_FULL,
                Direct = new WifiDirectState
                {
                    Supported = true,
                    Phase = WifiDirectPhase.OFF,
                    ErrorCode = UiErrorCode.NONE
                },
                ActiveCapabilities = new List<string>
                {
                    UiProtocolConstants.CapabilityNotificationAck,
                    UiProtocolConstants.CapabilityLanTransfer,
                    UiProtocolConstants.CapabilityRfcommSmallTransfer
                },
                BluetoothStandbyReady = true,
                PeerAddress = "192.168.50.88",
                SenderEpoch = DemoSenderEpochUuid,
                ReceiverEpoch = DemoReceiverEpochUuid,
                RttMs = 4,
                PendingAckCount = 0,
                ReceivedFrameCount = 0,
                DisplayedNotificationCount = 0,
                DeduplicatedCount = 0
            };

            s.Permissions = BuildDefaultPermissions(true, true, true, true, true, false, true, true, OtpVisibilityMode.TIMELY);

            s.Audio = new AudioState
            {
                DesiredEnabled = false,
                Actual = AudioActualState.OFF,
                CanSetVolume = true,
                Volume = 72,
                Muted = false,
                OutputDeviceName = "桌面耳机 (Realtek USB Audio)",
                Reason = UiErrorCode.NONE
            };

            s.Windows = new WindowsStateSection
            {
                DoNotDisturb = false,
                HistorySummaries = new List<HistorySummaryItem>()
            };

            s.Transfers = new List<TransferState>();

            switch (scenario)
            {
                case PrototypeScenario.UnboundPairingQr:
                    s.Binding.Phase = BindingPhase.PAIRING_QR;
                    s.Binding.BindingId = string.Empty;
                    s.Binding.PeerDeviceName = "未绑定手机";
                    s.Binding.PeerFingerprintShort = string.Empty;
                    s.Binding.CompanionAssociated = false;
                    s.Binding.BluetoothPaired = false;
                    s.Binding.RfcommIdentityVerified = false;
                    s.Binding.ActiveSessionId = "pair-sim-92f4";
                    s.Binding.ManualPairingCode = "48291073";
                    s.Binding.QrPayload = "pb://v1?sid=pair-sim-92f4&fp=A9:4F:18:C2&addr=192.168.50.14:49152&exp=120";
                    s.Binding.LanCandidates = new List<string> { "192.168.50.14:49152", "_phonebridge._tcp.local." };
                    s.Binding.ExpiresInSeconds = 120;
                    s.Link.Mode = LinkMode.DISCONNECTED;
                    s.Link.Direct = null;
                    s.Link.ActiveCapabilities = new List<string>();
                    s.Link.PeerAddress = string.Empty;
                    s.Link.RttMs = null;
                    s.Link.BluetoothStandbyReady = false;
                    s.LastCommandFeedback = "场景：未绑定 · 扫码 / 手输配对入口。";
                    break;

                case PrototypeScenario.LanFullNormal:
                    s.Audio.DesiredEnabled = true;
                    s.Audio.Actual = AudioActualState.PLAYING_READY;
                    s.Audio.CanSetVolume = true;
                    s.Audio.Volume = 68;
                    s.Transfers.Add(new TransferState
                    {
                        Id = "file-demo-01",
                        OperationId = "op-demo-01",
                        DisplayName = "项目截图_合集.zip",
                        IsClipboard = false,
                        Direction = TransferDirection.INBOUND,
                        BytesTransferred = 18L * 1024L * 1024L,
                        TotalBytes = 32L * 1024L * 1024L,
                        Phase = TransferPhase.IN_PROGRESS,
                        CanCancel = true,
                        Reason = UiErrorCode.NONE
                    });
                    s.LastCommandFeedback = "场景：局域网全功能连接（传输与独立音量均可用）。";
                    break;

                case PrototypeScenario.BluetoothSmallTransferReady:
                    // Matches contracts/ui/examples.json bluetoothWindows + M3 WIFI_DIRECT_BOOTSTRAP!
                    s.Link.Mode = LinkMode.BLUETOOTH_ONLY;
                    s.Link.Direct = new WifiDirectState
                    {
                        Supported = true,
                        Phase = WifiDirectPhase.OFF,
                        ErrorCode = UiErrorCode.NONE
                    };
                    s.Link.ActiveCapabilities = new List<string>
                    {
                        UiProtocolConstants.CapabilityNotificationAck,
                        UiProtocolConstants.CapabilityRfcommSmallTransfer,
                        UiProtocolConstants.CapabilityWifiDirectBootstrap
                    };
                    s.Link.PeerAddress = "BT-RFCOMM";
                    s.Link.RttMs = 28;
                    s.Link.BluetoothStandbyReady = false;
                    s.Transfers.Add(new TransferState
                    {
                        Id = "file-1",
                        OperationId = "op-lan",
                        DisplayName = "example.bin",
                        IsClipboard = false,
                        Direction = TransferDirection.OUTBOUND,
                        BytesTransferred = UiProtocolConstants.BluetoothSmallTransferLimitBytes,
                        TotalBytes = UiProtocolConstants.BluetoothSmallTransferLimitBytes + 1L,
                        Phase = TransferPhase.PAUSED_BLUETOOTH_ONLY,
                        CanCancel = true,
                        Reason = UiErrorCode.LAN_REQUIRED
                    });
                    s.Transfers.Add(new TransferState
                    {
                        Id = "clip-2",
                        OperationId = "op-bt",
                        DisplayName = "图片",
                        IsClipboard = true,
                        Direction = TransferDirection.OUTBOUND,
                        BytesTransferred = UiProtocolConstants.BluetoothSmallTransferLimitBytes,
                        TotalBytes = UiProtocolConstants.BluetoothSmallTransferLimitBytes,
                        Phase = TransferPhase.COMPLETED,
                        CanCancel = false,
                        Reason = UiErrorCode.NONE
                    });
                    s.Audio.DesiredEnabled = true;
                    s.Audio.Actual = AudioActualState.PLAYING_READY;
                    s.Audio.CanSetVolume = true;
                    s.Audio.Volume = 75;
                    s.LastCommandFeedback = "场景：仅蓝牙（方案 B · 已协商 RFCOMM_SMALL_TRANSFER，支持通知、剪贴板与 ≤5 MiB 文件）。";
                    break;

                case PrototypeScenario.BluetoothLegacyNotifyOnly:
                    // Peer lacks RFCOMM_SMALL_TRANSFER capability -> button clickable but returns UNSUPPORTED_FEATURE
                    s.Link.Mode = LinkMode.BLUETOOTH_ONLY;
                    s.Link.ActiveCapabilities = new List<string>
                    {
                        UiProtocolConstants.CapabilityNotificationAck
                    };
                    s.Link.PeerAddress = "BT-RFCOMM-LEGACY";
                    s.Link.RttMs = 34;
                    s.Link.BluetoothStandbyReady = false;
                    s.LastCommandFeedback = "场景：仅蓝牙（旧对端未协商小额传输 · 点击文件/剪贴板返回 UNSUPPORTED_FEATURE）。";
                    break;

                case PrototypeScenario.PermissionDeniedDegraded:
                    s.Permissions = BuildDefaultPermissions(false, false, true, false, false, false, false, true, OtpVisibilityMode.PLATFORM_REDACTED);
                    s.Link.Mode = LinkMode.BLUETOOTH_ONLY;
                    s.Link.ActiveCapabilities = new List<string>
                    {
                        UiProtocolConstants.CapabilityNotificationAck,
                        UiProtocolConstants.CapabilityRfcommSmallTransfer,
                        UiProtocolConstants.CapabilityWifiDirectBootstrap
                    };
                    s.Link.PeerAddress = "BT-RFCOMM";
                    s.Link.RttMs = 31;
                    s.LastCommandFeedback = "场景：权限拒绝与能力降级（Android 通知权/局域网权被拒，OTP 平台遮盖）。";
                    break;

                case PrototypeScenario.NoFocusCopyShowcase:
                    s.Audio.DesiredEnabled = false;
                    s.Audio.Actual = AudioActualState.OFF;
                    s.LastCommandFeedback = "场景：无焦点复制演示（COPY_OTP 仅传 messageId，关闭卡片后返回 CARD_EXPIRED）。";
                    break;

                case PrototypeScenario.AudioVolumeUnavailable:
                    s.Audio.DesiredEnabled = true;
                    s.Audio.Actual = AudioActualState.PLAYING_READY;
                    s.Audio.CanSetVolume = false;
                    s.Audio.Volume = 100;
                    s.Audio.Muted = false;
                    s.Audio.Reason = UiErrorCode.AUDIO_SESSION_UNAVAILABLE;
                    s.LastCommandFeedback = "场景：音量不可控（保留音频开关，禁用独立音量与静音滑块）。";
                    break;

                case PrototypeScenario.ProtocolVersionMismatch:
                    s.Binding.ProtocolCompatible = false;
                    s.Binding.ProtocolNotice = "检测到对端协议主版本不兼容（本地 v1，对端 v2），请升级两端 PhoneBridge 应用后再连接。";
                    s.Link.Mode = LinkMode.DISCONNECTED;
                    s.Link.Direct = null;
                    s.Link.ActiveCapabilities = new List<string>();
                    s.Link.PeerAddress = string.Empty;
                    s.Link.RttMs = null;
                    s.LastCommandFeedback = "场景：协议主版本不兼容样例（PROTOCOL_VERSION_INCOMPATIBLE）。";
                    break;
            }

            return s;
        }

        private static PermissionState BuildDefaultPermissions(
            bool notificationAccess,
            bool localNetwork,
            bool bluetoothNearby,
            bool foregroundNotice,
            bool batteryIgnored,
            bool smsGranted,
            bool cameraGranted,
            bool winBluetoothReady,
            OtpVisibilityMode otpVisibility)
        {
            PermissionState p = new PermissionState
            {
                OtpVisibility = otpVisibility
            };

            if (otpVisibility == OtpVisibilityMode.TIMELY)
            {
                p.OtpVisibilitySummary = "及时可见：伴侣关联正常，验证码可本地提取并展示复制按钮。";
            }
            else if (otpVisibility == OtpVisibilityMode.PLATFORM_REDACTED)
            {
                p.OtpVisibilitySummary = "平台遮盖 (Android 15+)：系统隐藏了敏感 OTP 文本，桌面仅显示普通提示并隐藏复制按钮。";
            }
            else if (otpVisibility == OtpVisibilityMode.DELAYED)
            {
                p.OtpVisibilitySummary = "延迟到达 (Android 17 SMS 规则)：短信 OTP 可能延迟投递，不计入实时验证码。";
            }
            else
            {
                p.OtpVisibilitySummary = "权限受限：通知使用权未开启，无法同步通知与验证码。";
            }

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.NOTIFICATION_ACCESS,
                Granted = notificationAccess,
                Severity = notificationAccess ? PermissionSeverity.OK : PermissionSeverity.BLOCKED,
                CanOpenSystemEntry = !notificationAccess,
                Title = "Android 通知使用权 (NOTIFICATION_ACCESS)",
                StatusLabel = notificationAccess ? "已授权" : "已拒绝（阻塞通知同步）",
                Detail = notificationAccess
                    ? "可采集勾选应用的可见通知与验证码。"
                    : "用户拒绝了通知使用权，手机不会采集通知；已授权的传输与音频功能仍可独立工作。",
                ActionLabel = "在手机端前往系统设置"
            });

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.LOCAL_NETWORK,
                Granted = localNetwork,
                Severity = localNetwork ? PermissionSeverity.OK : PermissionSeverity.DEGRADED,
                CanOpenSystemEntry = !localNetwork,
                Title = "Android 局域网权限 (LOCAL_NETWORK)",
                StatusLabel = localNetwork ? "已授权" : "已拒绝（已降级仅蓝牙）",
                Detail = localNetwork
                    ? "支持 mDNS 发现、高速通知同步与不限蓝牙额度文件/剪贴板互传。"
                    : "局域网权限未开启，仍可使用已授权蓝牙同步通知与 ≤5 MiB 小额剪贴板/文件。",
                ActionLabel = "引导开启局域网权限"
            });

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.BLUETOOTH_NEARBY,
                Granted = bluetoothNearby,
                Severity = bluetoothNearby ? PermissionSeverity.OK : PermissionSeverity.DEGRADED,
                CanOpenSystemEntry = !bluetoothNearby,
                Title = "Android 附近设备 / 蓝牙权限 (BLUETOOTH_NEARBY)",
                StatusLabel = bluetoothNearby ? "已授权" : "已拒绝",
                Detail = bluetoothNearby
                    ? "支持蓝牙 RFCOMM 兜底连接与伴侣状态检测。"
                    : "无法通过蓝牙兜底推送通知。",
                ActionLabel = "引导开启蓝牙权限"
            });

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.CAMERA,
                Granted = cameraGranted,
                Severity = cameraGranted ? PermissionSeverity.OK : PermissionSeverity.DEGRADED,
                CanOpenSystemEntry = false,
                Title = "Android 相机权限 (CAMERA · 按需)",
                StatusLabel = cameraGranted ? "已授权" : "未授权（可用手输配对码）",
                Detail = cameraGranted
                    ? "可直接离线扫描电脑端配对二维码。"
                    : "拒绝相机权限不影响首次绑定（返回 PERMISSION_REQUIRED 并提供 8 位配对码手输入口）。",
                ActionLabel = "切换手输配对码"
            });

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.SMS,
                Granted = smsGranted,
                Severity = PermissionSeverity.OK,
                CanOpenSystemEntry = false,
                Title = "Android 入站短信广播 (SMS · 可选)",
                StatusLabel = smsGranted ? "已授权" : "未授权（仅转发短信通知）",
                Detail = smsGranted
                    ? "已启用入站短信适配器与通知去重匹配，关闭短信通知时仍可同步。"
                    : "当前仅转发短信应用发出的可见通知，不会读取历史短信。",
                ActionLabel = "保持默认范围"
            });

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.FOREGROUND_NOTIFICATION,
                Granted = foregroundNotice,
                Severity = foregroundNotice ? PermissionSeverity.OK : PermissionSeverity.DEGRADED,
                CanOpenSystemEntry = !foregroundNotice,
                Title = "前台服务常驻通知 (FOREGROUND_NOTIFICATION)",
                StatusLabel = foregroundNotice ? "已授权" : "未授权（常驻提示隐藏）",
                Detail = "区分常驻提示可见与 connectedDevice 服务运行状态。",
                ActionLabel = "开启通知权限"
            });

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.BATTERY_OPTIMIZATION,
                Granted = batteryIgnored,
                Severity = batteryIgnored ? PermissionSeverity.OK : PermissionSeverity.DEGRADED,
                CanOpenSystemEntry = !batteryIgnored,
                Title = "忽略电池优化 (BATTERY_OPTIMIZATION)",
                StatusLabel = batteryIgnored ? "已豁免" : "未设置（熄屏可能延迟）",
                Detail = "降低 Doze 与厂商后台清理对后台连接恢复的影响。",
                ActionLabel = "查看保活引导"
            });

            p.Items.Add(new PermissionItemState
            {
                Key = PermissionKey.WINDOWS_BLUETOOTH,
                Granted = winBluetoothReady,
                Severity = winBluetoothReady ? PermissionSeverity.OK : PermissionSeverity.BLOCKED,
                CanOpenSystemEntry = !winBluetoothReady,
                Title = "Windows 本机蓝牙与 A2DP 能力 (WINDOWS_BLUETOOTH)",
                StatusLabel = winBluetoothReady ? "可用" : "蓝牙已关闭或硬件缺失",
                Detail = winBluetoothReady
                    ? "支持系统蓝牙配对、RFCOMM 兜底与 A2DP 音频接收。"
                    : "请检查 Windows 蓝牙开关与驱动状态。",
                ActionLabel = "检查 Windows 蓝牙设置"
            });

            return p;
        }

        private string NextOpId(string prefix)
        {
            _opCounter += 1;
            return string.Format("{0}-{1:D4}", prefix, _opCounter);
        }

        private UiStateSnapshot CloneSnapshot(UiStateSnapshot source)
        {
            return CloneSnapshot(source, true);
        }

        private UiStateSnapshot CloneSnapshot(UiStateSnapshot source, bool includeDirect)
        {
            List<string> clonedCaps = new List<string>();
            if (source.Link.ActiveCapabilities != null)
            {
                foreach (string cap in source.Link.ActiveCapabilities)
                {
                    if (!includeDirect && string.Equals(cap, UiProtocolConstants.CapabilityWifiDirectBootstrap, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    clonedCaps.Add(cap);
                }
            }

            WifiDirectState clonedDirect = null;
            if (includeDirect && source.Link.Direct != null)
            {
                clonedDirect = new WifiDirectState
                {
                    Supported = source.Link.Direct.Supported,
                    Phase = source.Link.Direct.Phase,
                    ErrorCode = source.Link.Direct.ErrorCode
                };
            }

            bool omitPeerAddr = source.Link.Direct != null && source.Link.Direct.Phase == WifiDirectPhase.READY;

            UiStateSnapshot copy = new UiStateSnapshot
            {
                UiVersion = source.UiVersion,
                Revision = source.Revision,
                Platform = source.Platform,
                SourceMode = source.SourceMode,
                HostConnected = source.HostConnected,
                HostStatusText = source.HostStatusText,
                HostCoreDigestSummary = source.HostCoreDigestSummary,
                ActiveScenario = source.ActiveScenario,
                SimulatedClipboardMode = source.SimulatedClipboardMode,
                LastCommandFeedback = source.LastCommandFeedback,
                Binding = new BindingState
                {
                    Phase = source.Binding.Phase,
                    BindingId = source.Binding.BindingId,
                    PeerDeviceName = source.Binding.PeerDeviceName,
                    LocalFingerprintShort = source.Binding.LocalFingerprintShort,
                    PeerFingerprintShort = source.Binding.PeerFingerprintShort,
                    CompanionAssociated = source.Binding.CompanionAssociated,
                    BluetoothPaired = source.Binding.BluetoothPaired,
                    RfcommIdentityVerified = source.Binding.RfcommIdentityVerified,
                    RemainingManualAttempts = source.Binding.RemainingManualAttempts,
                    ProtocolCompatible = source.Binding.ProtocolCompatible,
                    IsOverwritePending = source.Binding.IsOverwritePending,
                    ActiveSessionId = source.Binding.ActiveSessionId,
                    ManualPairingCode = source.Binding.ManualPairingCode,
                    QrPayload = source.Binding.QrPayload,
                    LanCandidates = new List<string>(source.Binding.LanCandidates),
                    ExpiresInSeconds = source.Binding.ExpiresInSeconds,
                    ProtocolNotice = source.Binding.ProtocolNotice
                },
                Link = new LinkState
                {
                    Mode = source.Link.Mode,
                    Direct = clonedDirect,
                    ActiveCapabilities = clonedCaps,
                    BluetoothStandbyReady = source.Link.BluetoothStandbyReady,
                    ManuallyDisconnected = source.Link.ManuallyDisconnected,
                    PeerAddress = omitPeerAddr ? string.Empty : source.Link.PeerAddress,
                    SenderEpoch = source.Link.SenderEpoch,
                    ReceiverEpoch = source.Link.ReceiverEpoch,
                    RttMs = source.Link.RttMs,
                    PendingAckCount = source.Link.PendingAckCount,
                    SentFrameCount = source.Link.SentFrameCount,
                    AckedCount = source.Link.AckedCount,
                    ResentCount = source.Link.ResentCount,
                    ReceivedFrameCount = source.Link.ReceivedFrameCount,
                    DisplayedNotificationCount = source.Link.DisplayedNotificationCount,
                    DeduplicatedCount = source.Link.DeduplicatedCount,
                    LastEventNote = source.Link.LastEventNote
                },
                Permissions = new PermissionState
                {
                    OtpVisibility = source.Permissions.OtpVisibility,
                    OtpVisibilitySummary = source.Permissions.OtpVisibilitySummary,
                    Items = new List<PermissionItemState>(source.Permissions.Items)
                },
                Audio = new AudioState
                {
                    DesiredEnabled = source.Audio.DesiredEnabled,
                    Actual = source.Audio.Actual,
                    CanSetVolume = source.Audio.CanSetVolume,
                    Volume = source.Audio.Volume,
                    Muted = source.Audio.Muted,
                    Reason = source.Audio.Reason,
                    OutputDeviceName = source.Audio.OutputDeviceName
                },
                Windows = new WindowsStateSection
                {
                    DoNotDisturb = source.Windows.DoNotDisturb,
                    HistorySummaries = new List<HistorySummaryItem>(_ramHistory)
                },
                Transfers = new List<TransferState>()
            };

            foreach (TransferState tx in source.Transfers)
            {
                copy.Transfers.Add(new TransferState
                {
                    Id = tx.Id,
                    OperationId = tx.OperationId,
                    DisplayName = tx.DisplayName,
                    IsClipboard = tx.IsClipboard,
                    Direction = tx.Direction,
                    BytesTransferred = tx.BytesTransferred,
                    TotalBytes = tx.TotalBytes,
                    Phase = tx.Phase,
                    CanCancel = tx.CanCancel,
                    Reason = tx.Reason,
                    DirectLinkPhase = clonedDirect != null ? (WifiDirectPhase?)clonedDirect.Phase : null
                });
            }

            return copy;
        }

        private void RaiseSnapshots(UiStateSnapshot legacySnap, UiStateSnapshot directSnap)
        {
            EventHandler<UiStateSnapshot> handler = StateChanged;
            if (handler != null)
            {
                handler(this, legacySnap);
            }

            Action<UiStateSnapshot>[] subs;
            lock (_syncRoot)
            {
                subs = _directSubscribers.ToArray();
            }
            for (int i = 0; i < subs.Length; i++)
            {
                subs[i](directSnap);
            }
        }

        private void RaiseStateChanged(UiStateSnapshot snapshot)
        {
            UiStateSnapshot legacySnap = CloneSnapshot(snapshot, false);
            RaiseSnapshots(legacySnap, snapshot);
        }

        private void RaiseCardArrived(NotificationCardModel card)
        {
            EventHandler<NotificationCardEventArgs> handler = CardArrived;
            if (handler != null)
            {
                handler(this, new NotificationCardEventArgs(card));
            }
        }

        private void RaiseDismissAllCards()
        {
            EventHandler handler = DismissAllCardsRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
            if (TransferTerminalResultArrived != null && false)
            {
                TransferTerminalResultArrived(this, null);
            }
        }
    }
}
