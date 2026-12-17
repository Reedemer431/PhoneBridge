using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.Services;

namespace PhoneBridge.Desktop.ViewModels
{
    /// <summary>
    /// Single source-of-truth ViewModel for MainWindow, TrayIconController, and FloatingCardManager.
    /// Aligned with contracts/ui/ui-v1.schema.json and M2 transfer contracts (2026-12-04).
    /// </summary>
    public sealed class MainViewModel : ObservableObject
    {
#if PHONEBRIDGE_TEST_FEATURES
        private readonly IPhoneBridgeUiGateway _simulatedGateway;
        private readonly IPhoneBridgeUiGateway _liveGateway;
#endif
        private readonly Dispatcher _dispatcher;
        private readonly System.Threading.CancellationTokenSource _packing = new System.Threading.CancellationTokenSource();
        private readonly HashSet<string> _pendingTrayOperationIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingPanelOperationIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _deliveredTerminalOperationIds = new HashSet<string>(StringComparer.Ordinal);

        private IPhoneBridgeUiGateway _activeGateway;
        private IDisposable _directSubscription;
        private Func<bool> _isMainWindowVisibleProbe;
        private UiStateSnapshot _snapshot;
        private string _dndTrayTooltipOverride;
        private int _selectedTabIndex;
        private bool _showOverwriteConfirm;
        private UiCommandResult _lastCommandError;
        private bool _bluetoothBannerDismissed;
        private bool _readingPairingBluetoothName;
        public string PairingBluetoothName { get; private set; } = "正在读取…";

        public event EventHandler<NotificationCardModel> NotificationCardRequested;
        public event EventHandler DismissAllCardsRequested;

        private const int MaxRecentHistoryItems = 3;

        public ObservableCollection<TransferState> Transfers { get; private set; }
        public ObservableCollection<PermissionItemState> PermissionItems { get; private set; }
        public ObservableCollection<HistorySummaryItem> HistoryItems { get; private set; }
        public ObservableCollection<HistorySummaryItem> RecentHistory { get; private set; }

#if PHONEBRIDGE_TEST_FEATURES
        public RelayCommand SwitchToSimulatedCommand { get; private set; }
        public RelayCommand SwitchToLiveHostCommand { get; private set; }
        public RelayCommand ApplyScenarioCommand { get; private set; }
#endif

        public RelayCommand StartQrPairingCommand { get; private set; }
        public RelayCommand StartManualPairingCommand { get; private set; }
        public RelayCommand ConfirmOverwriteQrCommand { get; private set; }
        public RelayCommand ConfirmOverwriteManualCommand { get; private set; }
        public RelayCommand DismissOverwriteConfirmCommand { get; private set; }
        public RelayCommand CancelPairingCommand { get; private set; }
        public RelayCommand UnbindDeviceCommand { get; private set; }
        public RelayCommand OpenPermissionEntryCommand { get; private set; }
        public RelayCommand DismissCommandErrorCommand { get; private set; }
        public RelayCommand DismissBluetoothBannerCommand { get; private set; }

        public RelayCommand SendClipboardCommand { get; private set; }
        public RelayCommand SendClipboardFromTrayCommand { get; private set; }
        public RelayCommand PauseTransferCommand { get; private set; }
        public RelayCommand CancelTransferCommand { get; private set; }
        public RelayCommand DeleteTransferRecordCommand { get; private set; }
        public RelayCommand OpenReceivedFileCommand { get; private set; }
        public RelayCommand OpenReceivedFolderCommand { get; private set; }
        public RelayCommand ToggleDoNotDisturbCommand { get; private set; }
        public RelayCommand ToggleAudioEnabledCommand { get; private set; }
        public RelayCommand ToggleAudioMuteCommand { get; private set; }
        public RelayCommand ToggleManualConnectionCommand { get; private set; }
        public RelayCommand WifiDirectPrimaryActionCommand { get; private set; }
        public RelayCommand StopWifiDirectCommand { get; private set; }

        public RelayCommand ClearHistoryCommand { get; private set; }

#if PHONEBRIDGE_TEST_FEATURES
        public MainViewModel(
            IPhoneBridgeUiGateway simulatedGateway,
            IPhoneBridgeUiGateway liveGateway,
            bool startInLiveMode)
        {
            _simulatedGateway = simulatedGateway;
            _liveGateway = liveGateway;
#else
        public MainViewModel(IPhoneBridgeUiGateway liveGateway)
        {
#endif
            _dispatcher = Application.Current != null ? Application.Current.Dispatcher : null;

            Transfers = new ObservableCollection<TransferState>();
            PermissionItems = new ObservableCollection<PermissionItemState>();
            HistoryItems = new ObservableCollection<HistorySummaryItem>();
            RecentHistory = new ObservableCollection<HistorySummaryItem>();

            _dndTrayTooltipOverride = string.Empty;
            _selectedTabIndex = 0;

            InitializeCommands();
#if PHONEBRIDGE_TEST_FEATURES
            AttachGateway(startInLiveMode ? _liveGateway : _simulatedGateway);
#else
            AttachGateway(liveGateway);
#endif
        }

        public UiStateSnapshot CurrentSnapshot
        {
            get { return _snapshot; }
        }

        public DataSourceMode SourceMode
        {
            get { return _snapshot.SourceMode; }
        }

#if PHONEBRIDGE_TEST_FEATURES
        public bool IsSimulatedMode
        {
            get { return _snapshot.SourceMode == DataSourceMode.SIMULATED; }
        }
#endif

        public bool IsLiveMode
        {
            get { return _snapshot.SourceMode == DataSourceMode.LIVE; }
        }

        public string HostStatusText
        {
            get { return _snapshot.HostStatusText; }
        }

        public BindingState Binding
        {
            get { return _snapshot.Binding; }
        }

        public LinkState Link
        {
            get { return _snapshot.Link; }
        }

        public PermissionState Permissions
        {
            get { return _snapshot.Permissions; }
        }

        public string PermissionsPageSummary
        {
            get
            {
                string summary = _snapshot.Permissions.OtpVisibilitySummary;
                return string.IsNullOrWhiteSpace(summary)
                    ? "请在手机 PhoneBridge 的「权限」页查看手机授权，并用测试短信确认验证码可见性。"
                    : summary;
            }
        }

        public AudioState Audio
        {
            get { return _snapshot.Audio; }
        }

        public bool DoNotDisturb
        {
            get { return _snapshot.Windows.DoNotDisturb; }
            set
            {
                if (_snapshot.Windows.DoNotDisturb != value)
                {
                    _dndTrayTooltipOverride = string.Empty;
                    RecordCommandResult(_activeGateway.SetDoNotDisturb(value));
                }
            }
        }

        public bool SupportsDetailedHistory => _activeGateway is IDesktopHistoryPreferences;

        public bool DetailedHistoryEnabled
        {
            get { return (_activeGateway as IDesktopHistoryPreferences)?.DetailedHistoryEnabled == true; }
            set
            {
                if (_activeGateway is IDesktopHistoryPreferences preferences && value != preferences.DetailedHistoryEnabled)
                {
                    RecordCommandResult(preferences.SetDetailedHistory(value));
                    RaisePropertyChanged(nameof(DetailedHistoryEnabled));
                }
            }
        }

        public bool AudioDesiredEnabled
        {
            get { return _snapshot.Audio.DesiredEnabled; }
            set
            {
                if (_snapshot.Audio.DesiredEnabled != value)
                {
                    _activeGateway.SetAudioEnabled(value);
                }
            }
        }

        public int AudioVolume
        {
            get { return _snapshot.Audio.Volume; }
            set
            {
                if (_snapshot.Audio.CanSetVolume && _snapshot.Audio.Volume != value)
                {
                    _activeGateway.SetAudioVolume(value);
                }
            }
        }

        public bool AudioMuted
        {
            get { return _snapshot.Audio.Muted; }
        }

        public string LinkBadgeText
        {
            get
            {
                if (IsLiveMode && !_snapshot.HostConnected)
                {
                    return "宿主不可用";
                }
                if (!_snapshot.Binding.ProtocolCompatible)
                {
                    return "版本不兼容";
                }
                switch (_snapshot.Link.Mode)
                {
                    case LinkMode.LAN_FULL:
                        if (_snapshot.Link.IsDirectReady)
                        {
                            return "无线直连全功能";
                        }
                        return _snapshot.Link.SupportsLanTransfer ? "局域网全功能" : "局域网 (仅通知)";
                    case LinkMode.BLUETOOTH_ONLY:
                        if (_snapshot.Link.Direct != null && _snapshot.Link.Direct.IsInFlight)
                        {
                            return "蓝牙 · 直连建链中";
                        }
                        return _snapshot.Link.SupportsRfcommSmallTransfer ? "仅蓝牙 (≤5 MiB)" : "仅蓝牙 (仅通知)";
                    default:
                        return _snapshot.Link.ManuallyDisconnected ? "已手动断开" : "未连接";
                }
            }
        }

        public string BluetoothBannerText
        {
            get
            {
                if (_snapshot.Link.Mode != LinkMode.BLUETOOTH_ONLY)
                {
                    return string.Empty;
                }
                return _snapshot.Link.StatusBanner;
            }
        }

        public string AudioActualStateText
        {
            get
            {
                switch (_snapshot.Audio.Actual)
                {
                    case AudioActualState.OFF:
                        return "OFF（已关闭）";
                    case AudioActualState.WAITING_FOR_DEVICE:
                        return "WAITING_FOR_DEVICE（等待手机）";
                    case AudioActualState.OPENING:
                        return "OPENING（正在建立）";
                    case AudioActualState.PLAYING_READY:
                        return "PLAYING_READY（接收就绪）";
                    default:
                        return "ERROR（异常）";
                }
            }
        }

        public string FormattedManualCode
        {
            get
            {
                string code = _snapshot.Binding.ManualPairingCode;
                if (string.IsNullOrEmpty(code) || code.Length != 8)
                {
                    return code;
                }
                return code.Substring(0, 4) + " " + code.Substring(4, 4);
            }
        }

        private int _preparingFiles, _packingFiles;
        public string TransferHeading => _packingFiles > 0 ? "正在打包" : _preparingFiles > 0 ? "正在准备文件" : "传输任务";

        public string LastCommandFeedback
        {
            get { return _snapshot.LastCommandFeedback; }
        }

        internal IDesktopPreferences Preferences => _activeGateway as IDesktopPreferences;
        public bool HasPreferences => Preferences != null;
        public bool CanRenamePhone => HasPreferences && IsBoundSummaryVisible;
        public string ReceiveDirectory => Preferences?.ReceiveDirectory ?? "未连接宿主";

        public string TrayTooltipText
        {
            get
            {
                string text;
                if (IsLiveMode && !_snapshot.HostConnected)
                {
                    text = "PhoneBridge - LIVE 宿主不可用";
                }
                else if (DoNotDisturb && !string.IsNullOrEmpty(_dndTrayTooltipOverride))
                {
                    text = string.Format("PhoneBridge (勿扰) - {0}", _dndTrayTooltipOverride);
                }
                else if (DoNotDisturb)
                {
                    text = string.Format("PhoneBridge (勿扰) - {0}", LinkBadgeText);
                }
                else
                {
                    text = string.Format("PhoneBridge - {0}", LinkBadgeText);
                }
                if (IsBoundSummaryVisible) text = DashboardDeviceName + " · " + text;
                if (text.Length > 63)
                {
                    text = text.Substring(0, Char.IsHighSurrogate(text[62]) ? 62 : 63);
                }
                return text;
            }
        }

        public bool ShowCommandErrorBanner
        {
            get { return _lastCommandError != null && !_lastCommandError.Accepted && !string.IsNullOrEmpty(_lastCommandError.UserMessage); }
        }

        public string CommandErrorBannerText
        {
            get
            {
                if (_lastCommandError == null) return string.Empty;
                return string.Format("{0}（{1}）", _lastCommandError.UserMessage, _lastCommandError.ErrorCode);
            }
        }

        public bool IsPairingPendingCommitVisible
        {
            get { return _snapshot.Binding.Phase == BindingPhase.PENDING_COMMIT; }
        }

        public bool IsOverwriteInProgressBannerVisible
        {
            get
            {
                return _snapshot.Binding.IsOverwritePending
                    && _snapshot.Binding.Phase != BindingPhase.BOUND
                    && _snapshot.Binding.Phase != BindingPhase.UNBOUND;
            }
        }

        public string OverwriteInProgressBannerText
        {
            get
            {
                string existingPeer = string.IsNullOrEmpty(_snapshot.Binding.PeerDeviceName)
                    ? "原绑定手机"
                    : _snapshot.Binding.PeerDeviceName;
                return string.Format("换机进行中：新绑定提交前，当前设备「{0}」仍保持可用；取消或中断不会影响旧绑定。", existingPeer);
            }
        }

        public bool IsPairingWindowExpired
        {
            get { return _snapshot.Binding.IsWindowExpired; }
        }

        public bool IsManualAttemptsExhausted
        {
            get
            {
                return _snapshot.Binding.Phase == BindingPhase.PAIRING_MANUAL
                    && _snapshot.Binding.RemainingManualAttempts <= 0;
            }
        }

        public bool ShowManualExpiresCountdown
        {
            get
            {
                return _snapshot.Binding.Phase == BindingPhase.PAIRING_MANUAL
                    && _snapshot.Binding.ExpiresInSeconds.HasValue
                    && _snapshot.Binding.ExpiresInSeconds.Value > 0;
            }
        }

        public bool ShowQrExpiresCountdown
        {
            get
            {
                return _snapshot.Binding.Phase == BindingPhase.PAIRING_QR
                    && _snapshot.Binding.ExpiresInSeconds.HasValue
                    && _snapshot.Binding.ExpiresInSeconds.Value > 0;
            }
        }

        public bool ShowLanCandidatesInQr
        {
            get
            {
                return _snapshot.Binding.Phase == BindingPhase.PAIRING_QR
                    && !string.IsNullOrEmpty(_snapshot.Binding.LanCandidatesDisplay);
            }
        }

        public bool ShowBluetoothOnlyBanner
        {
            get { return _snapshot.Link.Mode == LinkMode.BLUETOOTH_ONLY && !_bluetoothBannerDismissed; }
        }

        public bool ShowVersionIncompatibleBanner
        {
            get { return !_snapshot.Binding.ProtocolCompatible; }
        }

        public bool ShowPermissionDegradedBanner
        {
            get
            {
                if (IsLiveMode && !_snapshot.HostConnected)
                {
                    return false;
                }
                bool notifDenied = _snapshot.Permissions.IsExplicitlyDenied(PermissionKey.NOTIFICATION_ACCESS);
                bool lanDenied = _snapshot.Permissions.IsExplicitlyDenied(PermissionKey.LOCAL_NETWORK);
                bool otpOk = !_snapshot.Permissions.OtpVisibility.HasValue
                    || _snapshot.Permissions.OtpVisibility.Value == OtpVisibilityMode.TIMELY;
                return notifDenied || lanDenied || !otpOk;
            }
        }

        public bool ShowLiveHostDisconnectedBanner
        {
            get { return IsLiveMode && !_snapshot.HostConnected; }
        }

        public bool CanStartPairing
        {
            get { return _snapshot.HostConnected && _snapshot.Binding.ProtocolCompatible; }
        }

        public string PairingUnavailableHint
        {
            get
            {
                if (IsLiveMode && !_snapshot.HostConnected)
                {
                    return string.IsNullOrEmpty(_snapshot.HostStatusText)
                        ? "LIVE 通知宿主未就绪，当前无法发起配对。"
                        : _snapshot.HostStatusText;
                }
                if (!_snapshot.Binding.ProtocolCompatible)
                {
                    return string.IsNullOrEmpty(_snapshot.Binding.ProtocolNotice)
                        ? "协议或原生宿主版本不兼容，请升级后重试。"
                        : _snapshot.Binding.ProtocolNotice;
                }
                return string.Empty;
            }
        }

        public string PairingTransportStatus
        {
            get
            {
                BindingState binding = _snapshot.Binding;
                if (binding.IsWindowExpired) return string.Empty;
                string bluetooth = binding.BluetoothPairingAvailable == true
                    ? "蓝牙配对已开放，请在手机上选择此电脑。"
                    : binding.BluetoothPairingAvailable == false
                        ? "蓝牙配对未开放，请检查电脑蓝牙后重新开启配对窗口。"
                        : string.Empty;
                string lan = string.IsNullOrEmpty(binding.LanCandidatesDisplay)
                    ? "当前无局域网备用地址。"
                    : "可用的局域网备用地址如下。";
                return string.IsNullOrEmpty(bluetooth) ? lan : bluetooth + " " + lan;
            }
        }

        /// <summary>
        /// Plan B (contracts/ui/README.md): SEND_FILES and SEND_CLIPBOARD are clickable in BOTH
        /// LAN_FULL and BLUETOOTH_ONLY when bound & connected; disabled only when unbound/DISCONNECTED.
        /// </summary>
        public bool CanSendFile
        {
            get
            {
                if (!_snapshot.HostConnected) return false;
                return _snapshot.Binding.ProtocolCompatible
                    && _snapshot.Binding.Phase == BindingPhase.BOUND
                    && (_snapshot.Link.Mode == LinkMode.LAN_FULL || _snapshot.Link.Mode == LinkMode.BLUETOOTH_ONLY);
            }
        }

        public bool CanSendClipboard
        {
            get { return CanSendFile; }
        }

        public string TransferGuidanceText
        {
            get
            {
                if (!_snapshot.HostConnected)
                {
                    return "真机宿主未接入，传输入口已禁用。";
                }
                if (!_snapshot.Binding.ProtocolCompatible)
                {
                    return "协议版本不兼容，传输入口已禁用。";
                }
                if (_snapshot.Binding.Phase != BindingPhase.BOUND)
                {
                    return "尚未绑定手机，请先完成扫码或配对码绑定。";
                }
                if (_snapshot.Link.Mode == LinkMode.DISCONNECTED)
                {
                    return _snapshot.Link.ManuallyDisconnected
                        ? "已手动断开连接，点击「配对与设备 → 连接」恢复。"
                        : "设备未连接（LINK_UNAVAILABLE），传输入口已禁用。";
                }
                if (_snapshot.Link.Mode == LinkMode.BLUETOOTH_ONLY)
                {
                    return _snapshot.Link.SupportsRfcommSmallTransfer
                        ? "蓝牙支持剪贴板与单次合计 ≤5 MiB 文件。大文件可用" + _snapshot.Link.LargeTransferPathLabel + "。"
                        : "当前为蓝牙连接（旧对端未协商小额传输）：点击发送将提示 UNSUPPORTED_FEATURE。";
                }
                if (!_snapshot.Link.SupportsLanTransfer)
                {
                    return "当前为局域网连接（对端尚不支持局域网文件与剪贴板传输）：点击发送将提示 UNSUPPORTED_FEATURE。";
                }
                return _snapshot.Link.IsDirectReady
                    ? "文件与剪贴板优先通过无线直连传输。"
                    : "文件与剪贴板优先通过局域网传输。";
            }
        }

        public bool ShowWifiDirectSection
        {
            get
            {
                return _snapshot.Binding.Phase == BindingPhase.BOUND
                    && _snapshot.Binding.ProtocolCompatible
                    && _snapshot.Link.Direct != null;
            }
        }

        public string WifiDirectPhaseBadgeText
        {
            get
            {
                if (_snapshot.Link.Direct == null) return string.Empty;
                if (_snapshot.Link.Mode == LinkMode.LAN_FULL
                    && !_snapshot.Link.IsDirectReady
                    && _snapshot.Link.Direct.Phase == WifiDirectPhase.OFF)
                {
                    return _snapshot.Link.BluetoothStandbyReady ? "未开启" : "等待蓝牙";
                }
                return _snapshot.Link.Direct.PhaseBadgeText;
            }
        }

        public string WifiDirectStatusText
        {
            get
            {
                if (_snapshot.Link.Direct == null) return string.Empty;
                if (_snapshot.Link.Mode == LinkMode.LAN_FULL
                    && !_snapshot.Link.IsDirectReady
                    && _snapshot.Link.Direct.Phase == WifiDirectPhase.OFF)
                {
                    return _snapshot.Link.BluetoothStandbyReady ? "直连就绪前，文件继续通过局域网传输。" : "当前使用局域网。连接两端蓝牙后可开启直连。";
                }
                if (_snapshot.Link.Mode == LinkMode.BLUETOOTH_ONLY
                    && _snapshot.Link.Direct.Phase == WifiDirectPhase.OFF
                    && _snapshot.Link.Direct.Supported
                    && !_snapshot.Link.SupportsWifiDirectBootstrap)
                {
                    return "对端尚不支持无线直连闪传（当前蓝牙通道仅支持通知或 ≤5 MiB 传输）。";
                }
                return _snapshot.Link.Direct.StatusSummary;
            }
        }

        public bool CanTriggerWifiDirectAction
        {
            get
            {
                if (!_snapshot.HostConnected
                    || _snapshot.Binding.Phase != BindingPhase.BOUND
                    || !_snapshot.Binding.ProtocolCompatible
                    || _snapshot.Link.Direct == null)
                {
                    return false;
                }
                if (_snapshot.Link.Direct.IsActiveOrConnecting)
                {
                    return true;
                }
                if (!_snapshot.Link.Direct.Supported)
                {
                    return false;
                }
                if (_snapshot.Link.Mode == LinkMode.DISCONNECTED)
                {
                    return false;
                }
                if (_snapshot.Link.Mode == LinkMode.LAN_FULL
                    && !_snapshot.Link.IsDirectReady
                    && _snapshot.Link.Direct.Phase == WifiDirectPhase.OFF && !_snapshot.Link.BluetoothStandbyReady)
                {
                    return false;
                }
                return true;
            }
        }

        public string WifiDirectActionButtonText
        {
            get
            {
                if (_snapshot.Link.Direct == null) return "开启无线直连";
                if (_snapshot.Link.Direct.IsReady) return "关闭直连";
                if (_snapshot.Link.Direct.IsInFlight) return "取消直连";
                if (_snapshot.Link.Direct.Phase == WifiDirectPhase.FAILED) return "重试直连";
                if (!_snapshot.Link.Direct.Supported) return "硬件不支持";
                if (_snapshot.Link.Mode == LinkMode.LAN_FULL && _snapshot.Link.Direct.Phase == WifiDirectPhase.OFF && !_snapshot.Link.BluetoothStandbyReady) return "等待蓝牙";
                return "开启无线直连";
            }
        }

        public bool ShowWifiDirectPermissionAction
        {
            get
            {
                return ShowWifiDirectSection
                    && _snapshot.Link.Direct.Phase == WifiDirectPhase.FAILED
                    && _snapshot.Link.Direct.ErrorCode == UiErrorCode.PERMISSION_REQUIRED;
            }
        }

        public bool CanToggleAudio
        {
            get
            {
                if (!_snapshot.HostConnected) return false;
                if (_snapshot.Binding.Phase != BindingPhase.BOUND || !_snapshot.Binding.ProtocolCompatible) return false;
                bool bluetoothBlocked = _snapshot.Permissions.Items?.Any(item =>
                    item.Key == PermissionKey.WINDOWS_BLUETOOTH && !item.Granted && item.Severity == PermissionSeverity.BLOCKED) == true;
                return !bluetoothBlocked || _snapshot.Audio.DesiredEnabled;
            }
        }

        public bool CanControlAudioVolume
        {
            get
            {
                if (!_snapshot.HostConnected) return false;
                return _snapshot.Audio.CanSetVolume;
            }
        }

        public bool ShowAudioVolumeUnavailableNotice
        {
            get { return _snapshot.Audio.Actual == AudioActualState.PLAYING_READY && !_snapshot.Audio.CanSetVolume; }
        }

        public bool IsPairingQrVisible
        {
            get { return _snapshot.Binding.Phase == BindingPhase.PAIRING_QR; }
        }

        public bool IsPairingManualVisible
        {
            get { return _snapshot.Binding.Phase == BindingPhase.PAIRING_MANUAL; }
        }

        public bool IsBoundSummaryVisible
        {
            get { return _snapshot.Binding.Phase == BindingPhase.BOUND; }
        }

        public bool ShowPairingWorkbench
        {
            get { return _snapshot.Binding.Phase != BindingPhase.BOUND; }
        }

        public bool IsUnboundIdle
        {
            get { return _snapshot.Binding.Phase == BindingPhase.UNBOUND; }
        }

        public bool ShowHeaderStatusPills
        {
            get { return _snapshot.Binding.Phase == BindingPhase.BOUND; }
        }

        public bool IsLinkLan
        {
            get { return _snapshot.Binding.ProtocolCompatible && _snapshot.Link.Mode == LinkMode.LAN_FULL; }
        }

        public bool IsLinkBluetooth
        {
            get { return _snapshot.Binding.ProtocolCompatible && _snapshot.Link.Mode == LinkMode.BLUETOOTH_ONLY; }
        }

        public bool CanToggleManualConnection
        {
            get
            {
                return _snapshot.HostConnected
                    && _snapshot.Binding.Phase == BindingPhase.BOUND
                    && _snapshot.Binding.ProtocolCompatible;
            }
        }

        public bool IsManuallyDisconnected
        {
            get { return _snapshot.Link.ManuallyDisconnected; }
        }

        public bool IsManualConnectAction
        {
            get { return _snapshot.Link.ManuallyDisconnected; }
        }

        public bool IsCancelConnectWaitAction
        {
            get { return !_snapshot.Link.ManuallyDisconnected && _snapshot.Link.Mode == LinkMode.DISCONNECTED; }
        }

        public string ManualConnectionActionLabel
        {
            get
            {
                if (_snapshot.Link.ManuallyDisconnected) return "连接";
                return _snapshot.Link.Mode != LinkMode.DISCONNECTED ? "断开连接" : "取消连接";
            }
        }

        public string ManualConnectionStatusLabel
        {
            get
            {
                if (_snapshot.Link.ManuallyDisconnected) return "已手动断开";
                if (_snapshot.Link.Mode == LinkMode.LAN_FULL)
                {
                    return _snapshot.Link.IsDirectReady ? "无线直连已连接" : "局域网已连接";
                }
                if (_snapshot.Link.Mode == LinkMode.BLUETOOTH_ONLY) return "蓝牙已连接";
                return "等待连接";
            }
        }

        public System.Collections.Generic.IEnumerable<TransferState> RecentTransfers =>
            OrderedTransfers.Take(2);

        // The live engine appends jobs. The demo gateway prepends them.
        public System.Collections.Generic.IEnumerable<TransferState> OrderedTransfers =>
            (IsLiveMode ? Transfers.Reverse() : Transfers.AsEnumerable()).OrderBy(t => t.CanDeleteRecord);

        public string DeviceBadge => _snapshot.Binding.Phase != BindingPhase.BOUND ? "待配对" :
            _snapshot.Link.Mode == LinkMode.DISCONNECTED ? "未连接" : "已连接";
        public string DirectHint => !ShowWifiDirectSection
            ? (_snapshot.Binding.Phase == BindingPhase.BOUND ? "当前设备未提供直连能力" : "先配对手机，再使用 Wi-Fi Direct")
            : WifiDirectStatusText;

        public string DashboardDeviceName
        {
            get { return _snapshot.Binding.Phase == BindingPhase.BOUND ? _snapshot.Binding.PeerDeviceName : "未绑定手机"; }
        }

        public string DashboardLink
        {
            get
            {
                if (_snapshot.Binding.Phase != BindingPhase.BOUND) return "前往「配对与设备」添加手机";
                if (!_snapshot.Binding.ProtocolCompatible) return "版本不兼容，请更新两端应用";
                if (_snapshot.Link.Mode == LinkMode.LAN_FULL && _snapshot.Link.BluetoothStandbyReady)
                    return _snapshot.Link.ActiveTransportLabel;
                return ManualConnectionStatusLabel.Replace("已连接", "");
            }
        }

        public string HeaderDeviceStatusText
        {
            get
            {
                if (_snapshot.Binding.Phase != BindingPhase.BOUND)
                {
                    return "未绑定手机";
                }
                if (!_snapshot.Binding.ProtocolCompatible)
                {
                    return string.Format("{0} · 版本不兼容", _snapshot.Binding.PeerDeviceName);
                }
                switch (_snapshot.Link.Mode)
                {
                    case LinkMode.LAN_FULL:
                        return _snapshot.Link.IsDirectReady
                            ? string.Format("{0} · 无线直连已连接", _snapshot.Binding.PeerDeviceName)
                            : string.Format("{0} · 局域网已连接", _snapshot.Binding.PeerDeviceName);
                    case LinkMode.BLUETOOTH_ONLY:
                        return (_snapshot.Link.Direct != null && _snapshot.Link.Direct.IsInFlight)
                            ? string.Format("{0} · 正在建立无线直连", _snapshot.Binding.PeerDeviceName)
                            : string.Format("{0} · 仅蓝牙连接", _snapshot.Binding.PeerDeviceName);
                    default:
                        return string.Format("{0} · {1}", _snapshot.Binding.PeerDeviceName,
                            _snapshot.Link.ManuallyDisconnected ? "已手动断开" : "未连接");
                }
            }
        }

        public string DropzoneSubtitleText
        {
            get
            {
                if (CanSendFile && _snapshot.Link.Mode == LinkMode.LAN_FULL && _snapshot.Link.SupportsLanTransfer
                    && _snapshot.Link.BluetoothStandbyReady) return _snapshot.Link.ActiveTransportLabel;
                return TransferGuidanceText;
            }
        }

        public string AudioFriendlyStatusText
        {
            get
            {
                if (_snapshot.Audio.Actual == AudioActualState.PLAYING_READY)
                {
                    string devSuffix = string.IsNullOrEmpty(_snapshot.Audio.OutputDeviceName)
                        ? "实时混音输出"
                        : _snapshot.Audio.OutputDeviceName;
                    return _snapshot.Audio.CanSetVolume
                        ? "已就绪 · " + devSuffix
                        : "已就绪 · 此设备暂不支持独立调音";
                }
                if (_snapshot.Audio.Actual == AudioActualState.WAITING_FOR_DEVICE)
                {
                    if (_snapshot.Audio.Reason == UiErrorCode.LINK_UNAVAILABLE)
                        return "手机蓝牙音频暂未响应 · 正在重试";
                    if (_snapshot.SourceMode == DataSourceMode.LIVE && !_snapshot.Binding.BluetoothPaired)
                        return "等待手机与电脑建立蓝牙连接";
                    return "等待手机蓝牙音频连接";
                }
                if (_snapshot.Audio.Actual == AudioActualState.OPENING)
                {
                    return "正在建立音频通道";
                }
                if (_snapshot.Audio.Actual == AudioActualState.ERROR)
                {
                    return _snapshot.Audio.Reason == UiErrorCode.PERMISSION_REQUIRED
                        ? "Windows 拒绝了蓝牙音频连接"
                        : "Windows 无法打开蓝牙音频通道";
                }
                if (_snapshot.Link.ManuallyDisconnected && _snapshot.Audio.DesiredEnabled)
                {
                    return "已随手动断开暂停 · 重新连接后恢复";
                }
                return "已关闭 · 独立会话记忆";
            }
        }

        public bool HasTransfers
        {
            get { return Transfers.Count > 0; }
        }

        public bool HasNoTransfers
        {
            get { return Transfers.Count == 0; }
        }

        public bool HasHistoryItems
        {
            get { return HistoryItems.Count > 0; }
        }

        public bool HasNoHistoryItems
        {
            get { return HistoryItems.Count == 0; }
        }

        public bool ShowOverwriteConfirm
        {
            get { return _showOverwriteConfirm; }
            set
            {
                if (_showOverwriteConfirm != value)
                {
                    _showOverwriteConfirm = value;
                    RaisePropertyChanged("ShowOverwriteConfirm");
                }
            }
        }

        public int SelectedTabIndex
        {
            get { return _selectedTabIndex; }
            set
            {
                if (value == 1) RefreshPairingBluetoothName();
                if (_selectedTabIndex != value)
                {
                    _selectedTabIndex = value;
                    RaisePropertyChanged("SelectedTabIndex");
                    RaisePropertyChanged("MainViewTabIndex");
                }
            }
        }

        private async void RefreshPairingBluetoothName()
        {
            if (_readingPairingBluetoothName) return;
            _readingPairingBluetoothName = true;
            try
            {
                var name = await Task.Run(LocalBluetoothRadio.ReadNames);
                PairingBluetoothName = name.Length > 0 ? name : "未读取到名称，请检查电脑蓝牙是否开启";
                RaisePropertyChanged(nameof(PairingBluetoothName));
            }
            finally { _readingPairingBluetoothName = false; }
        }

        public int MainViewTabIndex
        {
            get { return (_selectedTabIndex >= 0 && _selectedTabIndex <= 2) ? _selectedTabIndex : 0; }
            set { SelectedTabIndex = value; }
        }

        public void SetMainWindowVisibilityProbe(Func<bool> isVisibleProbe)
        {
            _isMainWindowVisibleProbe = isVisibleProbe;
        }

        public UiCommandResult SendFilesFromUi(string[] paths)
        {
            UiCommandResult result = RecordCommandResult(_activeGateway.SendFiles(paths));
            TrackPanelOutboundOperationIfPending(result);
            return result;
        }

        /// <summary>
        /// Validates source mode and binding generation captured when the file picker opened
        /// before submitting SEND_FILES (contracts/ui/README.md §M2 LIVE 入口、队列和收件卡片).
        /// </summary>
        public UiCommandResult SendPickedFilesFromUi(string[] paths, DataSourceMode capturedMode, string capturedBindingId)
        {
            if (_snapshot.SourceMode != capturedMode
                || _snapshot.Binding.Phase != BindingPhase.BOUND
                || string.IsNullOrEmpty(capturedBindingId)
                || !string.Equals(_snapshot.Binding.BindingId, capturedBindingId, StringComparison.Ordinal))
            {
                return RecordCommandResult(
                    UiCommandResult.Fail(UiErrorCode.SESSION_MISMATCH, "设备连接或绑定已变化，请重新选择文件。"));
            }
            return SendFilesFromUi(paths);
        }

        private void TrackPanelOutboundOperationIfPending(UiCommandResult result)
        {
            if (result == null || !result.Accepted || string.IsNullOrEmpty(result.OperationId))
            {
                return;
            }
            if (!IsOperationAlreadyTerminalInSnapshot(result.OperationId))
            {
                _pendingPanelOperationIds.Add(result.OperationId);
            }
            else
            {
                _deliveredTerminalOperationIds.Add(result.OperationId);
            }
        }

        private UiCommandResult RecordCommandResult(UiCommandResult result)
        {
            if (result != null && !result.Accepted)
            {
                _lastCommandError = result;
            }
            else if (result != null && result.Accepted)
            {
                _lastCommandError = null;
            }
            RaisePropertyChanged("ShowCommandErrorBanner");
            RaisePropertyChanged("CommandErrorBannerText");
            return result;
        }

        /// <summary>
        /// Tray SEND_CLIPBOARD entrypoint (§托盘、面板与分享入口的发送规则).
        /// Keeps MainWindow closed; delivers immediate rejection or async OFFER/COMMITTED result via
        /// non-activating feedback card when DND=false, or updates tray icon tooltip text when DND=true.
        /// </summary>
        public UiCommandResult SendClipboardFromTray()
        {
            return ReportBackgroundSend(_activeGateway.SendClipboard(), "剪贴板发送");
        }

        public UiCommandResult SendFilesFromExplorer(string[] paths)
        {
            return ReportBackgroundSend(_activeGateway.SendFiles(paths), "文件发送");
        }

        internal IDisposable PrepareSend(bool confirmed = false) => (_activeGateway as IExplorerArchiveGateway)?.PrepareSend(confirmed);

        internal async Task SendExplorerSelectionAsync(string[] paths)
        {
            var gateway = _activeGateway;
            var binding = Binding.BindingId;
            var token = _packing.Token;
            if (!CanSendFile || String.IsNullOrEmpty(binding)) {
                DeliverClosedPanelFeedback("文件发送", false, UiErrorCode.LINK_UNAVAILABLE, "请先连接手机，再发送文件或文件夹。");
                return;
            }
            var warm = PrepareSend(false);
            var packingContext = System.Threading.SynchronizationContext.Current;
            bool packing = paths.Length > 1;
            _preparingFiles++;
            if (packing) _packingFiles++;
            RaisePropertyChanged(nameof(TransferHeading));
            ExplorerArchive archive = null;
            try {
                archive = await Task.Run(() => ExplorerArchive.Prepare(paths, token, () =>
                {
                    if (!packing) packingContext?.Post(_ =>
                    {
                        if (packing || token.IsCancellationRequested) return;
                        packing = true;
                        _packingFiles++;
                        RaisePropertyChanged(nameof(TransferHeading));
                    }, null);
                }), token);
                if (token.IsCancellationRequested) return;
                if (gateway != _activeGateway || binding != Binding.BindingId || !CanSendFile) {
                    RejectChangedExplorerRequest();
                    return;
                }
                if (archive == null) {
                    SendFilesFromExplorer(paths);
                    return;
                }
                var service = gateway as IExplorerArchiveGateway;
                var result = service?.SendArchive(archive) ??
                    UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前连接无法发送压缩包。");
                if (result.Accepted) archive = null; // The transfer now owns the temporary file.
                ReportBackgroundSend(result, "压缩包发送");
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            } catch (Exception error) when (error is System.IO.IOException || error is System.IO.InvalidDataException ||
                error is UnauthorizedAccessException || error is ArgumentException || error is NotSupportedException ||
                error is System.Security.SecurityException) {
                if (!token.IsCancellationRequested)
                    DeliverClosedPanelFeedback("文件发送", false, UiErrorCode.SOURCE_RESELECT_REQUIRED,
                        error is System.IO.InvalidDataException ? error.Message :
                        "读取或打包失败，请检查文件占用、访问权限、路径长度和临时磁盘空间。");
            } finally {
                _preparingFiles--;
                if (packing) _packingFiles--;
                packing = true;
                RaisePropertyChanged(nameof(TransferHeading));
                warm?.Dispose();
                archive?.Dispose();
            }
        }

        internal void RejectChangedExplorerRequest()
        {
            DeliverClosedPanelFeedback("右键发送", false, UiErrorCode.SESSION_MISMATCH,
                "等待连接期间设备或剪贴板已变化，请重新发送。");
        }

        private UiCommandResult ReportBackgroundSend(UiCommandResult result, string title)
        {
            bool accepted = result != null && result.Accepted;
            UiErrorCode code = result != null ? result.ErrorCode : UiErrorCode.PLATFORM_ERROR;
            string message = (result != null && !string.IsNullOrEmpty(result.UserMessage)) ? result.UserMessage : "发送失败";
            string operationId = accepted ? result.OperationId : null;
            bool pending = false;

            if (!string.IsNullOrEmpty(operationId))
            {
                if (IsOperationAlreadyTerminalInSnapshot(operationId))
                {
                    _deliveredTerminalOperationIds.Add(operationId);
                }
                else
                {
                    _pendingTrayOperationIds.Add(operationId);
                    pending = true;
                }
            }

            DeliverClosedPanelFeedback(title, accepted && !pending, code, message, operationId, pending);
            return result;
        }

        private void DeliverClosedPanelFeedback(string appTitle, bool succeeded, UiErrorCode errorCode, string message,
            string operationId = null, bool pending = false)
        {
            if (DoNotDisturb)
            {
                _dndTrayTooltipOverride = message;
                RaisePropertyChanged("TrayTooltipText");
            }
            else
            {
                NotificationCardModel feedbackCard = new NotificationCardModel
                {
                    // Both the offer and its receipt belong to the same local status card.
                    MessageId = string.IsNullOrEmpty(operationId) ? Guid.NewGuid().ToString("D") : operationId,
                    AppName = appTitle,
                    Sender = pending ? message : succeeded ? "发送成功" : string.Format("未能完成 ({0})", errorCode),
                    Preview = pending ? "等待手机确认" : message,
                    IsStatusFeedback = true,
                    IsSendPending = pending,
                    FeedbackSucceeded = succeeded,
                    ReceivedAt = DateTimeOffset.Now,
                    LinkLabel = Link.ActiveTransportLabel
                };
                RaiseNotificationCardRequested(feedbackCard);
            }
        }

        private bool IsOperationAlreadyTerminalInSnapshot(string operationId)
        {
            if (string.IsNullOrEmpty(operationId) || _snapshot == null || _snapshot.Transfers == null)
            {
                return false;
            }
            bool anyMatched = false;
            foreach (TransferState tx in _snapshot.Transfers)
            {
                if (string.Equals(tx.OperationId, operationId, StringComparison.Ordinal))
                {
                    anyMatched = true;
                    if (!IsTerminalPhase(tx.Phase))
                    {
                        return false;
                    }
                }
            }
            return anyMatched;
        }

        private static bool IsTerminalPhase(TransferPhase phase)
        {
            return phase == TransferPhase.COMPLETED
                || phase == TransferPhase.FAILED
                || phase == TransferPhase.CANCELED;
        }

        /// <summary>
        /// UI v1 SET_WIFI_DIRECT_ENABLED(enabled): session-scoped toggle (never persisted).
        /// Legacy gateways lacking IPhoneBridgeDirectUiGateway return UNSUPPORTED_FEATURE.
        /// </summary>
        public UiCommandResult SetWifiDirectEnabledFromUi(bool enabled)
        {
            IPhoneBridgeDirectUiGateway directGw = _activeGateway as IPhoneBridgeDirectUiGateway;
            if (directGw == null)
            {
                return RecordCommandResult(
                    UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主尚不支持无线直连闪传。"));
            }
            return RecordCommandResult(directGw.SetWifiDirectEnabled(enabled));
        }

        /// <summary>
        /// UI v1 SET_CONNECTION_ENABLED(enabled): manual connect / disconnect preserving binding.
        /// </summary>
        public UiCommandResult SetConnectionEnabledFromUi(bool enabled)
        {
            IPhoneBridgeConnectionUiGateway connGw = _activeGateway as IPhoneBridgeConnectionUiGateway;
            if (connGw == null)
            {
                return RecordCommandResult(
                    UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主尚不支持手动连接控制。"));
            }
            return RecordCommandResult(connGw.SetConnectionEnabled(enabled));
        }

        /// <summary>
        /// UI v1 OPEN_RECEIVED_FILE(transferId): passes ONLY transferId (never raw path/URI).
        /// </summary>
        public UiCommandResult OpenReceivedFileFromCard(string transferId)
        {
            IPhoneBridgeTransferUiGateway transferGw = _activeGateway as IPhoneBridgeTransferUiGateway;
            if (transferGw == null)
            {
                return RecordCommandResult(
                    UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主尚未接入本机已接收文件打开接口。"));
            }
            return RecordCommandResult(transferGw.OpenReceivedFile(transferId));
        }

        /// <summary>
        /// UI v1 OPEN_RECEIVED_FOLDER(transferId): passes ONLY transferId (never raw path/URI).
        /// </summary>
        public UiCommandResult OpenReceivedFolderFromCard(string transferId)
        {
            IPhoneBridgeTransferUiGateway transferGw = _activeGateway as IPhoneBridgeTransferUiGateway;
            if (transferGw == null)
            {
                return RecordCommandResult(
                    UiCommandResult.Fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主尚未接入本机已接收目录定位接口。"));
            }
            return RecordCommandResult(transferGw.OpenReceivedFolder(transferId));
        }

        /// <summary>
        /// UI v1 COPY_OTP: passes ONLY messageId (never raw OTP string).
        /// </summary>
        public UiCommandResult CopyOtpFromCard(string messageId) => _activeGateway.CopyOtp(messageId);

        public void NotifyCardClosed(string messageId)
        {
            if (_activeGateway != null)
            {
                _activeGateway.NotifyCardClosed(messageId);
            }
        }

        public void ShutdownCleanup()
        {
            _packing.Cancel();
            if (_activeGateway != null)
            {
                _activeGateway.ClearVolatileMemory();
            }
        }

        private void InitializeCommands()
        {
#if PHONEBRIDGE_TEST_FEATURES
            SwitchToSimulatedCommand = new RelayCommand(delegate { AttachGateway(_simulatedGateway); });
            SwitchToLiveHostCommand = new RelayCommand(delegate { AttachGateway(_liveGateway); });

            ApplyScenarioCommand = RelayCommand.ForParameter(
                delegate(object param)
                {
                    if (param == null) return;
                    PrototypeScenario scenario;
                    if (Enum.TryParse<PrototypeScenario>(param.ToString(), out scenario))
                    {
                        if (!IsSimulatedMode)
                        {
                            AttachGateway(_simulatedGateway);
                        }
                        ShowOverwriteConfirm = false;
                        _dndTrayTooltipOverride = string.Empty;
                        _lastCommandError = null;
                        _activeGateway.ApplyScenario(scenario);

                        if (scenario == PrototypeScenario.UnboundPairingQr)
                        {
                            SelectedTabIndex = 1;
                        }
                        else if (scenario == PrototypeScenario.PermissionDeniedDegraded)
                        {
                            SelectedTabIndex = 2;
                        }
                        else if (scenario == PrototypeScenario.NoFocusCopyShowcase)
                        {
                            SelectedTabIndex = 3;
                        }
                        else
                        {
                            SelectedTabIndex = 0;
                        }
                    }
                },
                null);

#endif
            StartQrPairingCommand = new RelayCommand(delegate
            {
                if (_snapshot.Binding.Phase == BindingPhase.BOUND)
                {
                    ShowOverwriteConfirm = true;
                    SelectedTabIndex = 1;
                }
                else
                {
                    ShowOverwriteConfirm = false;
                    RecordCommandResult(_activeGateway.StartQrPairing(_snapshot.Binding.IsOverwritePending));
                    SelectedTabIndex = 1;
                }
            });

            StartManualPairingCommand = new RelayCommand(delegate
            {
                if (_snapshot.Binding.Phase == BindingPhase.BOUND)
                {
                    ShowOverwriteConfirm = true;
                    SelectedTabIndex = 1;
                }
                else
                {
                    ShowOverwriteConfirm = false;
                    RecordCommandResult(_activeGateway.StartManualPairing(_snapshot.Binding.IsOverwritePending));
                    SelectedTabIndex = 1;
                }
            });

            ConfirmOverwriteQrCommand = new RelayCommand(delegate
            {
                ShowOverwriteConfirm = false;
                RecordCommandResult(_activeGateway.StartQrPairing(true));
                SelectedTabIndex = 1;
            });

            ConfirmOverwriteManualCommand = new RelayCommand(delegate
            {
                ShowOverwriteConfirm = false;
                RecordCommandResult(_activeGateway.StartManualPairing(true));
                SelectedTabIndex = 1;
            });

            DismissOverwriteConfirmCommand = new RelayCommand(delegate { ShowOverwriteConfirm = false; });

            CancelPairingCommand = new RelayCommand(delegate
            {
                ShowOverwriteConfirm = false;
                RecordCommandResult(_activeGateway.CancelPairing());
            });

            UnbindDeviceCommand = new RelayCommand(delegate
            {
                ShowOverwriteConfirm = false;
                RecordCommandResult(_activeGateway.UnbindDevice());
            });

            OpenPermissionEntryCommand = RelayCommand.ForParameter(
                delegate(object param)
                {
                    if (param is PermissionKey)
                    {
                        RecordCommandResult(_activeGateway.OpenPermissionEntry((PermissionKey)param));
                    }
                    else if (param != null)
                    {
                        PermissionKey parsed;
                        if (Enum.TryParse<PermissionKey>(param.ToString(), out parsed))
                        {
                            RecordCommandResult(_activeGateway.OpenPermissionEntry(parsed));
                        }
                    }
                },
                null);

            DismissCommandErrorCommand = new RelayCommand(delegate
            {
                _lastCommandError = null;
                RaisePropertyChanged("ShowCommandErrorBanner");
                RaisePropertyChanged("CommandErrorBannerText");
            });

            DismissBluetoothBannerCommand = new RelayCommand(delegate
            {
                _bluetoothBannerDismissed = true;
                RaisePropertyChanged(nameof(ShowBluetoothOnlyBanner));
            });

            SendClipboardCommand = new RelayCommand(
                delegate
                {
                    UiCommandResult res = RecordCommandResult(_activeGateway.SendClipboard());
                    TrackPanelOutboundOperationIfPending(res);
                },
                delegate { return CanSendClipboard; });

            SendClipboardFromTrayCommand = new RelayCommand(
                delegate { SendClipboardFromTray(); },
                delegate { return CanSendClipboard; });

            PauseTransferCommand = RelayCommand.ForParameter(
                param => {
                    if (param is TransferState item && item.CanPause && _activeGateway is ITransferPauseGateway gateway)
                        RecordCommandResult(gateway.PauseTransfer(item.Id, !item.UserPaused));
                }, param => param is TransferState item && item.CanPause && _activeGateway is ITransferPauseGateway);
            CancelTransferCommand = RelayCommand.ForParameter(
                delegate(object param)
                {
                    if (param != null)
                    {
                        RecordCommandResult(_activeGateway.CancelTransfer(param.ToString()));
                    }
                },
                null);

            DeleteTransferRecordCommand = RelayCommand.ForParameter(
                param =>
                {
                    if (param is string id && _activeGateway is IPhoneBridgeTransferUiGateway transferGw)
                        RecordCommandResult(transferGw.DeleteTransferRecord(id));
                },
                param => param is string && _activeGateway is IPhoneBridgeTransferUiGateway);

            OpenReceivedFileCommand = RelayCommand.ForParameter(
                delegate(object param)
                {
                    if (param != null)
                    {
                        OpenReceivedFileFromCard(param.ToString());
                    }
                },
                null);

            OpenReceivedFolderCommand = RelayCommand.ForParameter(
                delegate(object param)
                {
                    if (param != null)
                    {
                        OpenReceivedFolderFromCard(param.ToString());
                    }
                },
                null);

            ToggleDoNotDisturbCommand = new RelayCommand(delegate
            {
                _dndTrayTooltipOverride = string.Empty;
                RecordCommandResult(_activeGateway.SetDoNotDisturb(!_snapshot.Windows.DoNotDisturb));
            });

            ToggleAudioEnabledCommand = new RelayCommand(
                delegate { RecordCommandResult(_activeGateway.SetAudioEnabled(!_snapshot.Audio.DesiredEnabled)); },
                delegate { return CanToggleAudio; });

            ToggleAudioMuteCommand = new RelayCommand(
                delegate { RecordCommandResult(_activeGateway.SetAudioMuted(!_snapshot.Audio.Muted)); },
                delegate { return CanControlAudioVolume; });

            ToggleManualConnectionCommand = new RelayCommand(
                delegate
                {
                    bool shouldEnable = _snapshot.Link.ManuallyDisconnected;
                    SetConnectionEnabledFromUi(shouldEnable);
                },
                delegate { return CanToggleManualConnection; });

            WifiDirectPrimaryActionCommand = new RelayCommand(
                delegate
                {
                    bool shouldEnable = _snapshot.Link.Direct == null || !_snapshot.Link.Direct.IsActiveOrConnecting;
                    SetWifiDirectEnabledFromUi(shouldEnable);
                },
                delegate { return CanTriggerWifiDirectAction; });

            StopWifiDirectCommand = new RelayCommand(
                delegate { SetWifiDirectEnabledFromUi(false); });

            ClearHistoryCommand = new RelayCommand(delegate
            {
                _activeGateway.ClearVolatileMemory();
            });
        }

        private void AttachGateway(IPhoneBridgeUiGateway gateway)
        {
            if (_activeGateway == gateway && _snapshot != null)
            {
                return;
            }

            // Per contracts/ui/README.md: unsubscribe old gateway, dismiss live cards, clear old state, fetch first frame
            if (_directSubscription != null)
            {
                _directSubscription.Dispose();
                _directSubscription = null;
            }
            if (_activeGateway != null)
            {
                _activeGateway.StateChanged -= OnGatewayStateChanged;
                _activeGateway.CardArrived -= OnGatewayCardArrived;
                _activeGateway.DismissAllCardsRequested -= OnGatewayDismissAllCards;
                IPhoneBridgeTransferUiGateway oldTransferGw = _activeGateway as IPhoneBridgeTransferUiGateway;
                if (oldTransferGw != null)
                {
                    oldTransferGw.TransferTerminalResultArrived -= OnGatewayTransferTerminalResult;
                }
            }

            _dndTrayTooltipOverride = string.Empty;
            _lastCommandError = null;
            _pendingTrayOperationIds.Clear();
            _pendingPanelOperationIds.Clear();
            _deliveredTerminalOperationIds.Clear();
            RaiseDismissAllCardsRequested();

            _activeGateway = gateway;
            _activeGateway.CardArrived += OnGatewayCardArrived;
            _activeGateway.DismissAllCardsRequested += OnGatewayDismissAllCards;
            IPhoneBridgeTransferUiGateway nextTransferGw = _activeGateway as IPhoneBridgeTransferUiGateway;
            if (nextTransferGw != null)
            {
                nextTransferGw.TransferTerminalResultArrived += OnGatewayTransferTerminalResult;
            }

            // Prefer M3 subscribeDirectV1 extension when available; legacy gateways fall back to strict v1 StateChanged
            IPhoneBridgeDirectUiGateway nextDirectGw = _activeGateway as IPhoneBridgeDirectUiGateway;
            if (nextDirectGw != null)
            {
                _directSubscription = nextDirectGw.SubscribeDirectV1(delegate(UiStateSnapshot snap)
                {
                    OnGatewayStateChanged(_activeGateway, snap);
                });
            }
            else
            {
                _activeGateway.StateChanged += OnGatewayStateChanged;
                ApplySnapshot(_activeGateway.GetSnapshot());
            }
        }

        private void OnGatewayTransferTerminalResult(object sender, TransferTerminalResultEventArgs e)
        {
            if (e == null || e.Result == null)
            {
                return;
            }
            Action handle = delegate
            {
                string opId = e.OperationId ?? string.Empty;
                if (!string.IsNullOrEmpty(opId) && _deliveredTerminalOperationIds.Contains(opId))
                {
                    return;
                }
                bool fromTray = !string.IsNullOrEmpty(opId) && _pendingTrayOperationIds.Remove(opId);
                bool fromPanel = !string.IsNullOrEmpty(opId) && _pendingPanelOperationIds.Remove(opId);
                bool panelClosed = _isMainWindowVisibleProbe != null && !_isMainWindowVisibleProbe();

                if (!string.IsNullOrEmpty(opId))
                {
                    _deliveredTerminalOperationIds.Add(opId);
                }

                if (!e.Result.Accepted)
                {
                    RecordCommandResult(e.Result);
                }

                if (fromTray || (fromPanel && panelClosed) || (string.IsNullOrEmpty(opId) && panelClosed))
                {
                    DeliverClosedPanelFeedback("传输结果", e.Result.Accepted, e.Result.ErrorCode, e.Result.UserMessage, opId);
                }
            };

            if (_dispatcher != null && !_dispatcher.CheckAccess())
            {
                _dispatcher.BeginInvoke(handle);
            }
            else
            {
                handle();
            }
        }

        private void OnGatewayStateChanged(object sender, UiStateSnapshot snapshot)
        {
            if (_dispatcher != null && !_dispatcher.CheckAccess())
            {
                _dispatcher.BeginInvoke(new Action(delegate { ApplySnapshot(snapshot); }));
                return;
            }
            ApplySnapshot(snapshot);
        }

        private void OnGatewayCardArrived(object sender, NotificationCardEventArgs e)
        {
            if (e == null || e.Card == null) return;
            RaiseNotificationCardRequested(e.Card);
        }

        private void RaiseNotificationCardRequested(NotificationCardModel card)
        {
            Action notify = delegate
            {
                EventHandler<NotificationCardModel> handler = NotificationCardRequested;
                if (handler != null)
                {
                    handler(this, card);
                }
            };

            if (_dispatcher != null && !_dispatcher.CheckAccess())
            {
                _dispatcher.BeginInvoke(notify);
            }
            else
            {
                notify();
            }
        }

        private void OnGatewayDismissAllCards(object sender, EventArgs e)
        {
            RaiseDismissAllCardsRequested();
        }

        private void RaiseDismissAllCardsRequested()
        {
            Action dismiss = delegate
            {
                EventHandler handler = DismissAllCardsRequested;
                if (handler != null)
                {
                    handler(this, EventArgs.Empty);
                }
            };

            if (_dispatcher != null && !_dispatcher.CheckAccess())
            {
                _dispatcher.BeginInvoke(dismiss);
            }
            else
            {
                dismiss();
            }
        }

        private void ApplySnapshot(UiStateSnapshot snapshot)
        {
            if (snapshot.Link.Mode != LinkMode.BLUETOOTH_ONLY || _snapshot?.Binding.BindingId != snapshot.Binding.BindingId)
                _bluetoothBannerDismissed = false;
            _snapshot = snapshot;

            if (snapshot.Binding.Phase != BindingPhase.BOUND)
            {
                _pendingTrayOperationIds.Clear();
                _pendingPanelOperationIds.Clear();
            }

            WifiDirectPhase? directPhase = snapshot.Link.Direct != null
                ? (WifiDirectPhase?)snapshot.Link.Direct.Phase
                : null;
            if (snapshot.Transfers != null)
            {
                foreach (TransferState tx in snapshot.Transfers)
                {
                    tx.DirectLinkPhase = directPhase;
                }
            }

            SyncTransfers(snapshot.Transfers);
            SyncPermissions(snapshot.Permissions.Items);
            SyncHistoryItems(snapshot.Windows.HistorySummaries);
            CheckPendingOperationsForTerminalSnapshot(snapshot.Transfers);

            RaisePropertyChanged(string.Empty);
            SendClipboardCommand.RaiseCanExecuteChanged();
            SendClipboardFromTrayCommand.RaiseCanExecuteChanged();
            ToggleAudioEnabledCommand.RaiseCanExecuteChanged();
            ToggleAudioMuteCommand.RaiseCanExecuteChanged();
            if (ToggleManualConnectionCommand != null)
            {
                ToggleManualConnectionCommand.RaiseCanExecuteChanged();
            }
            if (WifiDirectPrimaryActionCommand != null)
            {
                WifiDirectPrimaryActionCommand.RaiseCanExecuteChanged();
            }
        }

        private void CheckPendingOperationsForTerminalSnapshot(IList<TransferState> transfers)
        {
            if (transfers == null || transfers.Count == 0)
            {
                return;
            }
            if (_pendingTrayOperationIds.Count == 0 && _pendingPanelOperationIds.Count == 0)
            {
                return;
            }

            List<string> candidateOps = new List<string>();
            foreach (string opId in _pendingTrayOperationIds)
            {
                candidateOps.Add(opId);
            }
            foreach (string opId in _pendingPanelOperationIds)
            {
                if (!candidateOps.Contains(opId))
                {
                    candidateOps.Add(opId);
                }
            }

            foreach (string opId in candidateOps)
            {
                bool matchedAny = false;
                bool allTerminal = true;
                bool anyFailedOrCanceled = false;
                bool isClipboard = false;
                UiErrorCode failReason = UiErrorCode.NONE;
                string failStatus = string.Empty;

                foreach (TransferState tx in transfers)
                {
                    if (!string.Equals(tx.OperationId, opId, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    matchedAny = true;
                    if (tx.IsClipboard) isClipboard = true;
                    if (!IsTerminalPhase(tx.Phase))
                    {
                        allTerminal = false;
                        break;
                    }
                    if (tx.Phase == TransferPhase.FAILED || tx.Phase == TransferPhase.CANCELED)
                    {
                        anyFailedOrCanceled = true;
                        failReason = tx.Reason != UiErrorCode.NONE
                            ? tx.Reason
                            : (tx.Phase == TransferPhase.CANCELED ? UiErrorCode.CANCELED : UiErrorCode.PLATFORM_ERROR);
                        failStatus = tx.StatusReason;
                    }
                }

                if (!matchedAny || !allTerminal)
                {
                    continue;
                }

                bool fromTray = _pendingTrayOperationIds.Remove(opId);
                bool fromPanel = _pendingPanelOperationIds.Remove(opId);
                if (_deliveredTerminalOperationIds.Contains(opId))
                {
                    continue;
                }
                _deliveredTerminalOperationIds.Add(opId);

                bool panelClosed = _isMainWindowVisibleProbe != null && !_isMainWindowVisibleProbe();
                if (fromTray || (fromPanel && panelClosed))
                {
                    string title = isClipboard ? "剪贴板发送" : "文件发送";
                    if (anyFailedOrCanceled)
                    {
                        DeliverClosedPanelFeedback(title, false, failReason, failStatus, opId);
                    }
                    else
                    {
                        DeliverClosedPanelFeedback(title, true, UiErrorCode.NONE, "已发送到手机", opId);
                    }
                }
            }
        }

        private void SyncHistoryItems(System.Collections.Generic.IList<HistorySummaryItem> next)
        {
            if (next == null || next.Count == 0)
            {
                if (HistoryItems.Count > 0)
                {
                    HistoryItems.Clear();
                }
                if (RecentHistory.Count > 0)
                {
                    RecentHistory.Clear();
                }
                return;
            }

            if (HistoryItems.Count == next.Count)
            {
                bool allSame = true;
                for (int i = 0; i < next.Count; i++)
                {
                    if (!HistoryEquals(HistoryItems[i], next[i]))
                    {
                        allSame = false;
                        break;
                    }
                }
                if (allSame)
                {
                    return;
                }

                // Ring-buffer cap reached: 1 or more new items prepended at head and oldest dropped from tail
                int shift = 0;
                if (next.Count > 1 && !HistoryEquals(HistoryItems[0], next[0]))
                {
                    for (int candidate = 1; candidate < next.Count; candidate++)
                    {
                        bool matches = true;
                        for (int i = candidate; i < next.Count; i++)
                        {
                            if (!HistoryEquals(HistoryItems[i - candidate], next[i]))
                            {
                                matches = false;
                                break;
                            }
                        }
                        if (matches)
                        {
                            shift = candidate;
                            break;
                        }
                    }
                }
                if (shift > 0)
                {
                    for (int s = 0; s < shift; s++)
                    {
                        HistoryItems.RemoveAt(HistoryItems.Count - 1);
                    }
                    int recentLimit = Math.Min(MaxRecentHistoryItems, next.Count);
                    for (int i = shift - 1; i >= 0; i--)
                    {
                        HistorySummaryItem inserted = next[i];
                        HistoryItems.Insert(0, inserted);
                        if (i < recentLimit)
                        {
                            PrependRecentHistory(inserted, recentLimit);
                        }
                    }
                    return;
                }

                // Same length with in-place field edits (e.g. toggling DetailedHistoryEnabled)
                for (int i = 0; i < next.Count; i++)
                {
                    if (!HistoryEquals(HistoryItems[i], next[i]))
                    {
                        HistorySummaryItem updated = next[i];
                        HistoryItems[i] = updated;
                        if (i < RecentHistory.Count)
                        {
                            RecentHistory[i] = updated;
                        }
                    }
                }
                return;
            }
            else if (HistoryItems.Count > 0 && next.Count > HistoryItems.Count)
            {
                int added = next.Count - HistoryItems.Count;
                bool tailMatches = true;
                for (int i = 0; i < HistoryItems.Count; i++)
                {
                    if (!HistoryEquals(HistoryItems[i], next[i + added]))
                    {
                        tailMatches = false;
                        break;
                    }
                }
                if (tailMatches)
                {
                    for (int i = added - 1; i >= 0; i--)
                    {
                        HistorySummaryItem inserted = next[i];
                        HistoryItems.Insert(0, inserted);
                        if (i < MaxRecentHistoryItems)
                        {
                            PrependRecentHistory(inserted, Math.Min(MaxRecentHistoryItems, HistoryItems.Count));
                        }
                    }
                    return;
                }
            }

            if (HistoryItems.Count > 0)
            {
                HistoryItems.Clear();
            }
            if (RecentHistory.Count > 0)
            {
                RecentHistory.Clear();
            }
            for (int i = 0; i < next.Count; i++)
            {
                HistorySummaryItem h = next[i];
                HistoryItems.Add(h);
                if (i < MaxRecentHistoryItems)
                {
                    RecentHistory.Add(h);
                }
            }
        }

        private void PrependRecentHistory(HistorySummaryItem item, int limit)
        {
            RecentHistory.Insert(0, item);
            while (RecentHistory.Count > limit)
            {
                RecentHistory.RemoveAt(RecentHistory.Count - 1);
            }
        }

        private void SyncTransfers(System.Collections.Generic.IList<TransferState> next)
        {
            if (next == null || next.Count == 0)
            {
                if (Transfers.Count > 0)
                {
                    Transfers.Clear();
                }
                return;
            }

            if (Transfers.Count == next.Count)
            {
                for (int i = 0; i < next.Count; i++)
                {
                    if (!TransferEquals(Transfers[i], next[i]))
                    {
                        Transfers[i] = next[i];
                    }
                }
                return;
            }

            if (Transfers.Count > 0 && next.Count > Transfers.Count)
            {
                int added = next.Count - Transfers.Count;
                bool tailMatches = true;
                for (int i = 0; i < Transfers.Count; i++)
                {
                    if (!TransferEquals(Transfers[i], next[i + added]))
                    {
                        tailMatches = false;
                        break;
                    }
                }
                if (tailMatches)
                {
                    for (int i = added - 1; i >= 0; i--)
                    {
                        Transfers.Insert(0, next[i]);
                    }
                    return;
                }
            }

            Transfers.Clear();
            foreach (TransferState tx in next)
            {
                Transfers.Add(tx);
            }
        }

        private void SyncPermissions(System.Collections.Generic.IList<PermissionItemState> next)
        {
            if (next == null || next.Count == 0)
            {
                if (PermissionItems.Count > 0)
                {
                    PermissionItems.Clear();
                }
                return;
            }

            if (PermissionItems.Count == next.Count)
            {
                for (int i = 0; i < next.Count; i++)
                {
                    if (!PermissionEquals(PermissionItems[i], next[i]))
                    {
                        PermissionItems[i] = next[i];
                    }
                }
                return;
            }

            PermissionItems.Clear();
            foreach (PermissionItemState p in next)
            {
                PermissionItems.Add(p);
            }
        }

        private static bool HistoryEquals(HistorySummaryItem a, HistorySummaryItem b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return string.Equals(a.ReceivedAt, b.ReceivedAt, StringComparison.Ordinal)
                && string.Equals(a.AppName, b.AppName, StringComparison.Ordinal)
                && string.Equals(a.Sender, b.Sender, StringComparison.Ordinal)
                && string.Equals(a.RedactedSummary, b.RedactedSummary, StringComparison.Ordinal)
                && string.Equals(a.DetailText, b.DetailText, StringComparison.Ordinal);
        }

        private static bool TransferEquals(TransferState a, TransferState b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return string.Equals(a.Id, b.Id, StringComparison.Ordinal)
                && string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal)
                && a.Phase == b.Phase
                && a.BytesTransferred == b.BytesTransferred
                && a.TotalBytes == b.TotalBytes
                && a.CanCancel == b.CanCancel
                && a.Reason == b.Reason
                && a.DirectLinkPhase == b.DirectLinkPhase
                && a.BatchSummary == b.BatchSummary && a.Establishing == b.Establishing && a.Verifying == b.Verifying
                && a.TransportLabel == b.TransportLabel && a.BytesPerSecond == b.BytesPerSecond
                && a.UserPaused == b.UserPaused && a.CanPause == b.CanPause && a.CheckingPrefix == b.CheckingPrefix;
        }

        private static bool PermissionEquals(PermissionItemState a, PermissionItemState b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.Key == b.Key
                && a.Granted == b.Granted
                && a.Severity == b.Severity
                && string.Equals(a.StatusLabel, b.StatusLabel, StringComparison.Ordinal)
                && string.Equals(a.Detail, b.Detail, StringComparison.Ordinal);
        }
    }
}
