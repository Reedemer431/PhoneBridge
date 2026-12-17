using System;
using System.Collections.Generic;

namespace PhoneBridge.Desktop.Contracts
{
    /// <summary>
    /// UI v1 Contract aligned with contracts/ui/ui-v1.schema.json and Plan B (2026-12-02).
    /// Cross-boundary serialization uses canonical enum names, never numeric ordinals.
    /// </summary>
    public static class UiProtocolConstants
    {
        public const int UiVersion = 1;
        public const int MaxHistoryItems = 40;
        /// <summary>
        /// Exact 5 MiB limit (5,242,880 bytes) for Bluetooth small transfers (Plan B).
        /// </summary>
        public const long BluetoothSmallTransferLimitBytes = 5242880L;
        public const string CapabilityNotificationAck = "NOTIFICATION_ACK";
        public const string CapabilityLanTransfer = "LAN_TRANSFER";
        public const string CapabilityRfcommSmallTransfer = "RFCOMM_SMALL_TRANSFER";
        public const string CapabilityWifiDirectBootstrap = "WIFI_DIRECT_BOOTSTRAP";
    }

    public enum PlatformKind
    {
        WINDOWS = 0,
        ANDROID = 1
    }

    public enum DataSourceMode
    {
        SIMULATED = 0,
        LIVE = 1
    }

    public enum BindingPhase
    {
        UNBOUND = 0,
        PAIRING_QR = 1,
        PAIRING_MANUAL = 2,
        PENDING_COMMIT = 3,
        BOUND = 4
    }

    public enum LinkMode
    {
        DISCONNECTED = 0,
        BLUETOOTH_ONLY = 1,
        LAN_FULL = 2
    }

    public enum PermissionKey
    {
        NOTIFICATION_ACCESS = 0,
        LOCAL_NETWORK = 1,
        BLUETOOTH_NEARBY = 2,
        FOREGROUND_NOTIFICATION = 3,
        BATTERY_OPTIMIZATION = 4,
        SMS = 5,
        CAMERA = 6,
        WINDOWS_BLUETOOTH = 7
    }

    public enum PermissionSeverity
    {
        OK = 0,
        DEGRADED = 1,
        BLOCKED = 2
    }

    public enum OtpVisibilityMode
    {
        TIMELY = 0,
        PLATFORM_REDACTED = 1,
        DELAYED = 2,
        RESTRICTED = 3
    }

    public enum TransferDirection
    {
        INBOUND = 0,
        OUTBOUND = 1
    }

    public enum TransferPhase
    {
        QUEUED = 0,
        IN_PROGRESS = 1,
        PAUSED_BLUETOOTH_ONLY = 2,
        PAUSED_DISCONNECTED = 3,
        COMPLETED = 4,
        FAILED = 5,
        CANCELED = 6
    }

    public enum AudioActualState
    {
        OFF = 0,
        WAITING_FOR_DEVICE = 1,
        OPENING = 2,
        PLAYING_READY = 3,
        ERROR = 4
    }

    public enum WifiDirectPhase
    {
        OFF = 0,
        NEGOTIATING = 1,
        JOINING = 2,
        AUTHENTICATING = 3,
        READY = 4,
        FAILED = 5
    }

    /// <summary>
    /// All 33 canonical error codes from contracts/ui/ui-v1.schema.json (M1 + M2 + M3 Wi-Fi Direct).
    /// </summary>
    public enum UiErrorCode
    {
        NONE = 0,
        LAN_REQUIRED = 1,
        BLUETOOTH_SIZE_LIMIT_EXCEEDED = 2,
        CLIPBOARD_EMPTY = 3,
        CLIPBOARD_UNSUPPORTED_FORMAT = 4,
        CLIPBOARD_BUSY = 5,
        PERMISSION_REQUIRED = 6,
        NO_SPACE = 7,
        AUDIO_SESSION_UNAVAILABLE = 8,
        HOST_NOT_CONNECTED = 9,
        PROTOCOL_VERSION_INCOMPATIBLE = 10,
        INVALID_PAIRING_CODE = 11,
        PAIRING_ATTEMPTS_EXCEEDED = 12,
        DEVICE_UNBOUND = 13,
        CARD_EXPIRED = 14,
        INVALID_ARGUMENT = 15,
        SESSION_MISMATCH = 16,
        INVALID_FRAME = 17,
        QUEUE_FULL = 18,
        LINK_UNAVAILABLE = 19,
        PLATFORM_ERROR = 20,
        UNSUPPORTED_FEATURE = 21,
        HASH_MISMATCH = 22,
        SOURCE_CHANGED = 23,
        SOURCE_RESELECT_REQUIRED = 24,
        CANCELED = 25,
        DIRECT_NO_ADAPTER = 26,
        DIRECT_WIFI_OFF = 27,
        DIRECT_LEGACY_UNSUPPORTED = 28,
        DIRECT_JOIN_DECLINED = 29,
        DIRECT_JOIN_UNAVAILABLE = 30,
        DIRECT_EXPIRED = 31,
        DIRECT_BUSY = 32
    }

    public enum PrototypeScenario
    {
        UnboundPairingQr = 0,
        LanFullNormal = 1,
        BluetoothSmallTransferReady = 2,
        BluetoothLegacyNotifyOnly = 3,
        PermissionDeniedDegraded = 4,
        NoFocusCopyShowcase = 5,
        AudioVolumeUnavailable = 6,
        ProtocolVersionMismatch = 7
    }

    public enum SimulatedClipboardMode
    {
        NormalText = 0,
        NormalPngSmall = 1,
        OverLimitPng = 2,
        Empty = 3,
        UnsupportedFormat = 4,
        Busy = 5
    }

    public enum SyntheticNotificationKind
    {
        LeadingZeroOtp = 0,
        DuplicateLastOtpResend = 1,
        PlatformRedactedOtp = 2,
        NormalMessage = 3,
        FileReceivedCompleted = 4
    }

    public sealed class BindingState
    {
        public BindingPhase Phase { get; set; }
        public string BindingId { get; set; }
        public string PeerDeviceName { get; set; }
        public string LocalFingerprintShort { get; set; }
        public string PeerFingerprintShort { get; set; }
        public bool CompanionAssociated { get; set; }
        public bool BluetoothPaired { get; set; }
        public bool? BluetoothPairingAvailable { get; set; }
        public bool RfcommIdentityVerified { get; set; }
        public int RemainingManualAttempts { get; set; }
        public bool ProtocolCompatible { get; set; }
        public bool IsOverwritePending { get; set; }

        // Pairing-window-only fields (cleared & omitted outside PAIRING_QR / PAIRING_MANUAL)
        public string ActiveSessionId { get; set; }
        public string ManualPairingCode { get; set; }
        public string QrPayload { get; set; }
        public IList<string> LanCandidates { get; set; }
        public int? ExpiresInSeconds { get; set; }

        // Local presentation helpers (not part of wire/ui-v1 schema)
        public string ProtocolNotice { get; set; }

        public bool IsWindowExpired
        {
            get
            {
                return (Phase == BindingPhase.PAIRING_QR || Phase == BindingPhase.PAIRING_MANUAL)
                    && ExpiresInSeconds.HasValue
                    && ExpiresInSeconds.Value <= 0;
            }
        }

        public string CompanionStatusText
        {
            get { return CompanionAssociated ? "已关联" : "未关联"; }
        }

        public string BluetoothStatusText
        {
            get { return BluetoothPaired ? "已配对" : "未配对"; }
        }

        public string RfcommStatusText
        {
            get { return RfcommIdentityVerified ? "已验证" : "待验证"; }
        }

        public string LanCandidatesDisplay
        {
            get
            {
                if (LanCandidates == null || LanCandidates.Count == 0)
                {
                    return string.Empty;
                }
                string[] arr = new string[LanCandidates.Count];
                LanCandidates.CopyTo(arr, 0);
                return string.Join(" · ", arr);
            }
        }

        public BindingState()
        {
            BindingId = string.Empty;
            PeerDeviceName = "未绑定手机";
            LocalFingerprintShort = string.Empty;
            PeerFingerprintShort = string.Empty;
            RemainingManualAttempts = 5;
            ProtocolCompatible = true;
            ActiveSessionId = string.Empty;
            ManualPairingCode = string.Empty;
            QrPayload = string.Empty;
            LanCandidates = new List<string>();
            ProtocolNotice = string.Empty;
        }
    }

    public sealed class WifiDirectState
    {
        public bool Supported { get; set; }
        public WifiDirectPhase Phase { get; set; }
        public UiErrorCode ErrorCode { get; set; }

        public bool IsInFlight
        {
            get
            {
                return Phase == WifiDirectPhase.NEGOTIATING
                    || Phase == WifiDirectPhase.JOINING
                    || Phase == WifiDirectPhase.AUTHENTICATING;
            }
        }

        public bool IsReady
        {
            get { return Phase == WifiDirectPhase.READY; }
        }

        public bool IsActiveOrConnecting
        {
            get { return IsInFlight || IsReady; }
        }

        public string PhaseBadgeText
        {
            get
            {
                switch (Phase)
                {
                    case WifiDirectPhase.NEGOTIATING: return "正在协商";
                    case WifiDirectPhase.JOINING: return "等待手机入网";
                    case WifiDirectPhase.AUTHENTICATING: return "双向身份核验中";
                    case WifiDirectPhase.READY: return "无线直连已就绪";
                    case WifiDirectPhase.FAILED: return "直连未完成";
                    default: return Supported ? "按需待命" : "硬件不支持";
                }
            }
        }

        public string StatusSummary
        {
            get { return LocalizeDirectStatus(Supported, Phase, ErrorCode); }
        }

        public static string LocalizeDirectStatus(bool supported, WifiDirectPhase phase, UiErrorCode errorCode)
        {
            if (phase == WifiDirectPhase.READY)
            {
                return "文件与剪贴板通过无线直连传输。连续空闲 5 分钟后自动断开直连。";
            }
            if (phase == WifiDirectPhase.NEGOTIATING)
            {
                return "正在建立无线直连，准备向手机发送一次性邀请…";
            }
            if (phase == WifiDirectPhase.JOINING)
            {
                return "正在建立无线直连。若手机弹出入网提示，请确认连接。";
            }
            if (phase == WifiDirectPhase.AUTHENTICATING)
            {
                return "正在核验设备身份和传输能力…";
            }
            if (phase == WifiDirectPhase.FAILED)
            {
                switch (errorCode)
                {
                    case UiErrorCode.DIRECT_NO_ADAPTER:
                        return "电脑没有可用的无线网卡。";
                    case UiErrorCode.DIRECT_WIFI_OFF:
                        return "Wi-Fi 已关闭，请先打开系统 Wi-Fi 后重试。";
                    case UiErrorCode.DIRECT_LEGACY_UNSUPPORTED:
                        return "当前无线网卡驱动不支持无线直连（Legacy AP）。";
                    case UiErrorCode.DIRECT_BUSY:
                        return "无线直连资源正被占用（如系统移动热点已开启），请释放后重试。";
                    case UiErrorCode.DIRECT_EXPIRED:
                        return "本次无线直连连接已过期（120 秒），可重新发起。";
                    case UiErrorCode.DIRECT_JOIN_DECLINED:
                        return "已取消无线直连连接请求，可手动重试。";
                    case UiErrorCode.DIRECT_JOIN_UNAVAILABLE:
                        return "未连接，可能已取消或网络不可用，可重新尝试。";
                    case UiErrorCode.PERMISSION_REQUIRED:
                        return "缺少无线直连或附近设备系统权限，请先完成授权。";
                    case UiErrorCode.SESSION_MISMATCH:
                        return "无线直连身份核验失败或会话已变更，原传输检查点已保留。";
                    case UiErrorCode.LINK_UNAVAILABLE:
                        return "无线直连或蓝牙控制通道已断开，原传输检查点已保留。";
                    case UiErrorCode.UNSUPPORTED_FEATURE:
                        return "对端尚不支持无线直连闪传。";
                    default:
                        return string.Format("无线直连未能建立（{0}），可重新发起。", errorCode);
                }
            }
            if (!supported)
            {
                return "电脑没有可用的无线网卡或当前平台不支持无线直连。";
            }
            return "仅蓝牙连接时，单次发送满 256 KiB 可自动尝试无线直连，也可以手动开启。";
        }

        public WifiDirectState()
        {
            Supported = true;
            Phase = WifiDirectPhase.OFF;
            ErrorCode = UiErrorCode.NONE;
        }
    }

    public sealed class LinkState
    {
        public LinkMode Mode { get; set; }
        public WifiDirectState Direct { get; set; }
        public IList<string> ActiveCapabilities { get; set; }
        public bool BluetoothStandbyReady { get; set; }
        public bool ManuallyDisconnected { get; set; }
        public string PeerAddress { get; set; }
        public string SenderEpoch { get; set; }
        public string ReceiverEpoch { get; set; }
        public int? RttMs { get; set; }
        public int PendingAckCount { get; set; }
        public int? SentFrameCount { get; set; }
        public int? AckedCount { get; set; }
        public int? ResentCount { get; set; }
        public int? ReceivedFrameCount { get; set; }
        public int? DisplayedNotificationCount { get; set; }
        public int? DeduplicatedCount { get; set; }

        // Presentation helpers derived from mode & activeCapabilities
        public string LastEventNote { get; set; }

        public bool SupportsLanTransfer
        {
            get
            {
                if (ActiveCapabilities == null) return false;
                foreach (string cap in ActiveCapabilities)
                {
                    if (string.Equals(cap, UiProtocolConstants.CapabilityLanTransfer, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public bool SupportsRfcommSmallTransfer
        {
            get
            {
                if (ActiveCapabilities == null) return false;
                foreach (string cap in ActiveCapabilities)
                {
                    if (string.Equals(cap, UiProtocolConstants.CapabilityRfcommSmallTransfer, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public bool SupportsWifiDirectBootstrap
        {
            get
            {
                if (ActiveCapabilities == null) return false;
                foreach (string cap in ActiveCapabilities)
                {
                    if (string.Equals(cap, UiProtocolConstants.CapabilityWifiDirectBootstrap, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public bool IsDirectReady
        {
            get
            {
                return Direct != null
                    && Direct.Phase == WifiDirectPhase.READY
                    && Mode == LinkMode.LAN_FULL
                    && SupportsLanTransfer;
            }
        }

        public string ActiveTransportLabel
        {
            get
            {
                switch (Mode)
                {
                    case LinkMode.LAN_FULL:
                        if (BluetoothStandbyReady && SupportsLanTransfer)
                        {
                            return IsDirectReady ? "蓝牙同步通知 · 文件与剪贴板走无线直连" : "蓝牙同步通知 · 文件与剪贴板走局域网";
                        }
                        if (IsDirectReady)
                        {
                            return "无线直连高速通道";
                        }
                        return SupportsLanTransfer
                            ? "局域网 TLS 主通道"
                            : "局域网 TLS（仅基础通知）";
                    case LinkMode.BLUETOOTH_ONLY:
                        if (Direct != null && Direct.IsInFlight)
                        {
                            return "蓝牙 RFCOMM（正在建立无线直连）";
                        }
                        return SupportsRfcommSmallTransfer
                            ? "蓝牙 RFCOMM（通知 + 单次 ≤5 MiB）"
                            : "蓝牙 RFCOMM（仅基础通知）";
                    default:
                        return ManuallyDisconnected ? "已手动断开" : "未连接";
                }
            }
        }

        public string StatusBanner
        {
            get
            {
                switch (Mode)
                {
                    case LinkMode.LAN_FULL:
                        if (BluetoothStandbyReady && SupportsLanTransfer)
                        {
                            return ActiveTransportLabel;
                        }
                        if (IsDirectReady)
                        {
                            return "无线直连已就绪，文件与剪贴板均通过直连传输。";
                        }
                        return SupportsLanTransfer
                            ? "局域网已就绪，可同步通知、高速互传文件与剪贴板。"
                            : "当前为局域网连接，仅同步通知（对端尚不支持局域网文件与剪贴板传输）";
                    case LinkMode.BLUETOOTH_ONLY:
                        if (Direct != null && Direct.IsInFlight)
                        {
                            return SupportsRfcommSmallTransfer
                                ? "正在建立无线直连。单次发送不超过 5 MiB 时，最多等待 6.5 秒，直连未就绪则走蓝牙。"
                                : "正在建立无线直连，蓝牙继续同步通知。";
                        }
                        if (Direct != null && Direct.Phase == WifiDirectPhase.FAILED)
                        {
                            return SupportsRfcommSmallTransfer
                                ? "蓝牙继续同步通知和传输单次不超过 5 MiB 的内容。更大批次等待直连或局域网恢复。"
                                : "当前为蓝牙连接，仅同步通知（等待直连或局域网恢复）";
                        }
                        return SupportsRfcommSmallTransfer
                            ? "当前为蓝牙连接，支持通知、剪贴板与 ≤5 MiB 文件（大文件可用" + LargeTransferPathLabel + "）"
                            : "当前为蓝牙连接，仅同步通知（对端尚不支持蓝牙文件与剪贴板传输）";
                    default:
                        return ManuallyDisconnected
                            ? "已手动断开连接：已暂停入站接收与音频，点击「连接」恢复。"
                            : "设备未连接：尚未建立已认证控制通道。";
                }
            }
        }

        public string LargeTransferPathLabel
        {
            get { return Direct != null && Direct.Supported && SupportsWifiDirectBootstrap ? "局域网或无线直连" : "局域网"; }
        }

        public LinkState()
        {
            ActiveCapabilities = new List<string>();
            PeerAddress = string.Empty;
            SenderEpoch = string.Empty;
            ReceiverEpoch = string.Empty;
            LastEventNote = string.Empty;
        }
    }

    public sealed class PermissionItemState
    {
        public PermissionKey Key { get; set; }
        public bool Granted { get; set; }
        public PermissionSeverity Severity { get; set; }
        public bool CanOpenSystemEntry { get; set; }

        // Local localized labels derived from key/granted/severity
        public string Title { get; set; }
        public string StatusLabel { get; set; }
        public string Detail { get; set; }
        public string ActionLabel { get; set; }

        public PermissionItemState()
        {
            Title = string.Empty;
            StatusLabel = string.Empty;
            Detail = string.Empty;
            ActionLabel = string.Empty;
        }
    }

    public sealed class PermissionState
    {
        public IList<PermissionItemState> Items { get; set; }
        public OtpVisibilityMode? OtpVisibility { get; set; }

        // Localized helper
        public string OtpVisibilitySummary { get; set; }

        public bool IsGranted(PermissionKey key)
        {
            if (Items == null) return false;
            foreach (PermissionItemState item in Items)
            {
                if (item.Key == key)
                {
                    return item.Granted;
                }
            }
            return false;
        }

        public bool IsExplicitlyDenied(PermissionKey key)
        {
            if (Items == null) return false;
            foreach (PermissionItemState item in Items)
            {
                if (item.Key == key)
                {
                    return !item.Granted;
                }
            }
            return false;
        }

        public PermissionState()
        {
            Items = new List<PermissionItemState>();
            OtpVisibilitySummary = string.Empty;
        }
    }

    public sealed class TransferState
    {
        public string Id { get; set; }
        public string OperationId { get; set; }
        /// <summary>
        /// For clipboard entries, must only be category label such as "文本" or "图片" (never raw content).
        /// </summary>
        public string DisplayName { get; set; }
        public bool IsClipboard { get; set; }
        public TransferDirection Direction { get; set; }
        public long BytesTransferred { get; set; }
        public long? TotalBytes { get; set; }
        public TransferPhase Phase { get; set; }
        public bool CanCancel { get; set; }
        public UiErrorCode Reason { get; set; }
        /// <summary>
        /// Local presentation-only hint reflecting current link.direct.phase (never serialized to UI v1 JSON).
        /// </summary>
        public WifiDirectPhase? DirectLinkPhase { get; set; }

        public bool CanDeleteRecord => IsTerminalPhase(Phase);

        internal static bool IsTerminalPhase(TransferPhase phase) =>
            phase == TransferPhase.COMPLETED || phase == TransferPhase.FAILED || phase == TransferPhase.CANCELED;

        public string DirectionLabel
        {
            get { return Direction == TransferDirection.OUTBOUND ? "电脑 → 手机" : "手机 → 电脑"; }
        }

        public string StatusReason
        {
            get { return Establishing ? "正在建立高速连接" : LocalizeTransferStatusWithDirect(Phase, Reason, DirectLinkPhase); }
        }

        public double ProgressPercent
        {
            get
            {
                if (Phase == TransferPhase.COMPLETED)
                {
                    return 100.0;
                }
                if (!TotalBytes.HasValue || TotalBytes.Value <= 0)
                {
                    return 0.0;
                }
                double pct = ((double)BytesTransferred / (double)TotalBytes.Value) * 100.0;
                if (pct < 0.0) return 0.0;
                if (BytesTransferred < TotalBytes.Value && pct > 99.0) return 99.0;
                if (pct > 100.0) return 100.0;
                return pct;
            }
        }

        public bool CanOpenReceivedObject
        {
            get
            {
                return Phase == TransferPhase.COMPLETED
                    && Direction == TransferDirection.INBOUND
                    && !IsClipboard
                    && !string.IsNullOrEmpty(Id);
            }
        }

        public string CompletedOutcomeLabel
        {
            get
            {
                if (Direction == TransferDirection.OUTBOUND)
                {
                    return "已发送到手机";
                }
                return IsClipboard ? "已写入电脑剪贴板" : "已保存到本机";
            }
        }

        public string TransportLabel { get; set; }
        public bool Establishing { get; set; }
        public bool Verifying { get; set; }
        public int BatchCompleted { get; set; }
        public int BatchCount { get; set; }
        public long BatchBytes { get; set; }
        public long? BatchTotal { get; set; }
        public long? BatchElapsedMs { get; set; }
        public string BatchSummary => BatchCount < 2 ? "" :
            $"已完成 {BatchCompleted}/{BatchCount} 项 · {FormatBytes(BatchBytes)}" +
            (BatchTotal.HasValue ? " / " + FormatBytes(BatchTotal.Value) : "") +
            (BatchElapsedMs.HasValue ? $" · 共 {BatchElapsedMs.Value / 1000.0:0.0} 秒" : "");

        public long BytesPerSecond { get; set; }
        public bool CheckingPrefix { get; set; }
        public bool UserPaused { get; set; }
        public bool CanPause { get; set; }
        public string PauseLabel => UserPaused ? "继续" : "暂停";
        public string KindGlyph => IsClipboard ? "\uE77F" :
            (DisplayName ?? "").EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "\uEA90" :
            (DisplayName ?? "").EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "\uE714" : "\uE8A5";
        public string CompactStatus => Phase == TransferPhase.IN_PROGRESS
            ? (UserPaused ? "已暂停" : (Direction == TransferDirection.OUTBOUND ? "发送中" : "接收中") + " · " + ActiveDetails)
            : Phase == TransferPhase.COMPLETED ? CompletedOutcomeLabel + " · " + FormatBytes(TotalBytes ?? BytesTransferred) : StatusReason;
        public string PauseGlyph => UserPaused ? "\uE768" : "\uE769";
        public bool UnknownProgress => !TotalBytes.HasValue;
        public bool IndeterminateProgress => Phase == TransferPhase.IN_PROGRESS && (UnknownProgress || CheckingPrefix);
        public string ActiveDetails
        {
            get
            {
                var details = new List<string>();
                if (!string.IsNullOrEmpty(TransportLabel)) details.Add(TransportLabel);
                if (UserPaused) return "已暂停";
                if (Verifying) details.Add("正在校验文件");
                else if (CheckingPrefix) details.Add("正在恢复传输 · 校验已传的 " + FormatBytes(BytesTransferred));
                else if (BytesTransferred == TotalBytes) details.Add("等待校验完成");
                else if (BytesPerSecond > 0) {
                    details.Add(FormatBytes(BytesPerSecond) + "/s");
                    var remaining = BatchCount > 1 ? BatchTotal - BatchBytes : TotalBytes - BytesTransferred;
                    if (remaining.HasValue) {
                        long seconds = (long)Math.Ceiling(Math.Max(0, remaining.Value) / (double)BytesPerSecond);
                        details.Add(seconds >= 60 ? $"约剩 {seconds / 60} 分 {seconds % 60} 秒" : $"约剩 {seconds} 秒");
                    }
                } else details.Add("正在传输 · 测速中");
                return string.Join(" · ", details);
            }
        }

        public string SizeSummary
        {
            get
            {
                if (!TotalBytes.HasValue)
                {
                    return string.Format("已传 {0}（未知总长）", FormatBytes(BytesTransferred));
                }
                return string.Format("{0} / {1}", FormatBytes(BytesTransferred), FormatBytes(TotalBytes.Value));
            }
        }

        public TransferState()
        {
            Id = string.Empty;
            OperationId = string.Empty;
            DisplayName = string.Empty;
            Reason = UiErrorCode.NONE;
        }

        public static string LocalizeTransferStatus(TransferPhase phase, UiErrorCode reason)
        {
            return LocalizeTransferStatusWithDirect(phase, reason, null);
        }

        public static string LocalizeTransferStatusWithDirect(
            TransferPhase phase,
            UiErrorCode reason,
            WifiDirectPhase? directPhase)
        {
            switch (phase)
            {
                case TransferPhase.QUEUED:
                    return "排队等待发送";
                case TransferPhase.IN_PROGRESS:
                    return "正在流式传输";
                case TransferPhase.PAUSED_BLUETOOTH_ONLY:
                    if (directPhase.HasValue)
                    {
                        if (directPhase.Value == WifiDirectPhase.NEGOTIATING
                            || directPhase.Value == WifiDirectPhase.JOINING
                            || directPhase.Value == WifiDirectPhase.AUTHENTICATING)
                        {
                            return "正在建立无线直连，就绪后自动续传（LAN_REQUIRED）";
                        }
                        if (directPhase.Value == WifiDirectPhase.FAILED)
                        {
                            return "等待直连或局域网恢复（LAN_REQUIRED）";
                        }
                    }
                    return "等待局域网恢复（LAN_REQUIRED）";
                case TransferPhase.PAUSED_DISCONNECTED:
                    return "连接已断开，等待恢复（LINK_UNAVAILABLE）";
                case TransferPhase.COMPLETED:
                    return "已完成";
                case TransferPhase.CANCELED:
                    return "已取消，临时对象已回收";
                case TransferPhase.FAILED:
                    if (reason == UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED)
                        return "本次发送超过 5 MiB，需局域网连接（BLUETOOTH_SIZE_LIMIT_EXCEEDED）";
                    if (reason == UiErrorCode.UNSUPPORTED_FEATURE)
                        return "对端尚不支持当前通道的文件与剪贴板传输（UNSUPPORTED_FEATURE）";
                    if (reason == UiErrorCode.LINK_UNAVAILABLE)
                        return "设备未连接（LINK_UNAVAILABLE）";
                    if (reason == UiErrorCode.NO_SPACE)
                        return "存储空间不足（NO_SPACE）";
                    if (reason == UiErrorCode.HASH_MISMATCH)
                        return "内容完整性校验不匹配，未发布临时文件（HASH_MISMATCH）";
                    if (reason == UiErrorCode.SOURCE_CHANGED)
                        return "源文件在传输途中发生变化，请重新发送（SOURCE_CHANGED）";
                    if (reason == UiErrorCode.SOURCE_RESELECT_REQUIRED)
                        return "无法读取源文件，请关闭独占该文件的程序或重新选择文件（SOURCE_RESELECT_REQUIRED）";
                    if (reason == UiErrorCode.CANCELED)
                        return "已取消，临时对象已回收（CANCELED）";
                    return string.Format("传输失败（{0}）", reason);
                default:
                    return string.Empty;
            }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return string.Format("{0} B", bytes);
            double kb = bytes / 1024.0;
            if (kb < 1024.0) return string.Format("{0:0.0} KB", kb);
            double mb = kb / 1024.0;
            if (mb < 1024.0) return string.Format("{0:0.00} MB", mb);
            double gb = mb / 1024.0;
            return string.Format("{0:0.00} GB", gb);
        }
    }

    public sealed class AudioState
    {
        public bool DesiredEnabled { get; set; }
        public AudioActualState Actual { get; set; }
        public bool CanSetVolume { get; set; }
        public int Volume { get; set; }
        public bool Muted { get; set; }
        public UiErrorCode Reason { get; set; }
        public string OutputDeviceName { get; set; }

        public string ReasonMessage
        {
            get
            {
                if (!CanSetVolume && Reason == UiErrorCode.AUDIO_SESSION_UNAVAILABLE)
                {
                    return "此设备的手机音量暂不可单独控制";
                }
                if (Reason == UiErrorCode.HOST_NOT_CONNECTED)
                {
                    return "未接入真机音频宿主，独立音量滑块已禁用。";
                }
                if (Reason == UiErrorCode.PERMISSION_REQUIRED)
                {
                    return "Windows 未允许打开蓝牙音频接收通道。";
                }
                if (Reason == UiErrorCode.LINK_UNAVAILABLE)
                {
                    return "手机蓝牙音频暂未响应，正在重新连接。";
                }
                if (Reason == UiErrorCode.PLATFORM_ERROR)
                {
                    return "Windows 音频服务无法打开蓝牙音频接收通道。";
                }
                if (Actual == AudioActualState.PLAYING_READY && CanSetVolume)
                {
                    return "已识别手机专属音频会话，支持独立音量与静音控制。";
                }
                return "首次安装默认关闭，开启后记忆您的上次选择（锁屏不改变开关意图）。";
            }
        }

        public AudioState()
        {
            OutputDeviceName = string.Empty;
            Reason = UiErrorCode.NONE;
        }
    }

    /// <summary>
    /// RAM-only coarse history item (max 40 entries, cleared on exit/unbind, never persisted).
    /// Matches contracts/ui/ui-v1.schema.json $defs/history (ISO 8601 receivedAt with timezone).
    /// </summary>
    public sealed class HistorySummaryItem
    {
        public string ReceivedAt { get; set; }
        public string AppName { get; set; }
        public string IconRef { get; set; }
        public string Sender { get; set; }
        public string RedactedSummary { get; set; }
        internal string DetailText { get; set; }
        public string DisplaySummary { get { return DetailText ?? RedactedSummary; } }

        public string HeaderTitle
        {
            get
            {
                if (string.IsNullOrEmpty(Sender))
                {
                    return string.IsNullOrEmpty(AppName) ? "通知" : AppName;
                }
                return string.Format("{0} · {1}", AppName, Sender);
            }
        }

        public string TimeText
        {
            get
            {
                DateTimeOffset dto;
                if (DateTimeOffset.TryParse(ReceivedAt, out dto))
                {
                    return dto.ToLocalTime().ToString("HH:mm:ss");
                }
                return ReceivedAt;
            }
        }

        public HistorySummaryItem()
        {
            ReceivedAt = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");
            AppName = string.Empty;
            IconRef = string.Empty;
            Sender = string.Empty;
            RedactedSummary = string.Empty;
        }
    }

    public interface IDesktopHistoryPreferences
    {
        bool DetailedHistoryEnabled { get; }
        UiCommandResult SetDetailedHistory(bool enabled);
    }

    public sealed class WindowsStateSection
    {
        public bool DoNotDisturb { get; set; }
        public IList<HistorySummaryItem> HistorySummaries { get; set; }

        public WindowsStateSection()
        {
            HistorySummaries = new List<HistorySummaryItem>();
        }
    }

    /// <summary>
    /// Live notification / status card payload delivered separately from snapshot history (§通知的所有权).
    /// UI passes ONLY MessageId back to COPY_OTP; closing or expiring the card immediately revokes it.
    /// </summary>
    public sealed class NotificationCardModel
    {
        public string MessageId { get; set; }
        public long Seq { get; set; }
        public string AppName { get; set; }
        public string Sender { get; set; }
        public string Preview { get; set; }
        /// <summary>
        /// Present only for display on an active live card (preserves leading zeros like "002718").
        /// Never stored in snapshot history or sent back by COPY_OTP.
        /// </summary>
        public string OtpDisplayText { get; set; }
        public bool IsOtpRedacted { get; set; }
        public bool IsFileComplete { get; set; }
        public bool IsStatusFeedback { get; set; }
        public bool IsSendPending { get; set; }
        public bool FeedbackSucceeded { get; set; }
        /// <summary>
        /// Local committed inbound file transferId used exclusively by OPEN_RECEIVED_FILE / OPEN_RECEIVED_FOLDER.
        /// UI never passes raw paths/URIs back across the command boundary (contracts/ui/README.md §M2 LIVE 入口、队列和收件卡片).
        /// </summary>
        public string TransferId { get; set; }
        public string CommittedFilePath { get; set; }
        public string CommittedFolderPath { get; set; }
        public DateTimeOffset ReceivedAt { get; set; }
        public string LinkLabel { get; set; }

        public bool CanCopyOtp
        {
            get { return !IsOtpRedacted && !IsStatusFeedback && !IsFileComplete && !string.IsNullOrEmpty(OtpDisplayText); }
        }

        public bool CanOpenReceivedFile
        {
            get { return IsFileComplete && !IsStatusFeedback && !string.IsNullOrEmpty(TransferId); }
        }

        public NotificationCardModel()
        {
            MessageId = string.Empty;
            AppName = string.Empty;
            Sender = string.Empty;
            Preview = string.Empty;
            OtpDisplayText = string.Empty;
            TransferId = string.Empty;
            CommittedFilePath = string.Empty;
            CommittedFolderPath = string.Empty;
            LinkLabel = string.Empty;
            ReceivedAt = DateTimeOffset.Now;
        }
    }

    public sealed class UiCommandResult
    {
        public bool Accepted { get; set; }
        public string OperationId { get; set; }
        public UiErrorCode ErrorCode { get; set; }
        public string UserMessage { get; set; }

        public static UiCommandResult Ok(string operationId, string message)
        {
            return new UiCommandResult
            {
                Accepted = true,
                OperationId = operationId,
                ErrorCode = UiErrorCode.NONE,
                UserMessage = message
            };
        }

        public static UiCommandResult Fail(UiErrorCode code, string message)
        {
            if (code == UiErrorCode.NONE)
            {
                code = UiErrorCode.INVALID_ARGUMENT;
            }
            return new UiCommandResult
            {
                Accepted = false,
                OperationId = string.Empty,
                ErrorCode = code,
                UserMessage = message
            };
        }
    }

    public sealed class UiStateSnapshot
    {
        // Canonical UI v1 schema fields
        public int UiVersion { get; set; }
        public long Revision { get; set; }
        public PlatformKind Platform { get; set; }
        public DataSourceMode SourceMode { get; set; }
        public bool HostConnected { get; set; }
        public BindingState Binding { get; set; }
        public LinkState Link { get; set; }
        public PermissionState Permissions { get; set; }
        public IList<TransferState> Transfers { get; set; }
        public AudioState Audio { get; set; }
        public WindowsStateSection Windows { get; set; }

        // Local presentation & simulator telemetry (excluded from UI v1 JSON snapshot)
        public string HostStatusText { get; set; }
        public string HostCoreDigestSummary { get; set; }
        public PrototypeScenario ActiveScenario { get; set; }
        public SimulatedClipboardMode SimulatedClipboardMode { get; set; }
        public string LastCommandFeedback { get; set; }

        public UiStateSnapshot()
        {
            UiVersion = UiProtocolConstants.UiVersion;
            Platform = PlatformKind.WINDOWS;
            Binding = new BindingState();
            Link = new LinkState();
            Permissions = new PermissionState();
            Transfers = new List<TransferState>();
            Audio = new AudioState();
            Windows = new WindowsStateSection();
            HostStatusText = string.Empty;
            HostCoreDigestSummary = string.Empty;
            LastCommandFeedback = string.Empty;
        }
    }

    public sealed class NotificationCardEventArgs : EventArgs
    {
        public NotificationCardModel Card { get; private set; }

        public NotificationCardEventArgs(NotificationCardModel card)
        {
            Card = card;
        }
    }

    /// <summary>
    /// Primary UI-to-Backend contract aligned with contracts/ui/ui-v1.schema.json.
    /// </summary>
    public interface IPhoneBridgeUiGateway
    {
        event EventHandler<UiStateSnapshot> StateChanged;
        event EventHandler<NotificationCardEventArgs> CardArrived;
        event EventHandler DismissAllCardsRequested;

        UiStateSnapshot GetSnapshot();
        UiCommandResult ApplyScenario(PrototypeScenario scenario);
        UiCommandResult SetSimulatedClipboardMode(SimulatedClipboardMode mode);
        UiCommandResult SimulateLinkDrop();

        UiCommandResult StartQrPairing(bool overwriteExisting);
        UiCommandResult StartManualPairing(bool overwriteExisting);
        UiCommandResult ConfirmSimulatedPairing(string manualCodeInput);
        UiCommandResult CancelPairing();
        UiCommandResult CompleteBluetoothAssociation();
        UiCommandResult UnbindDevice();
        UiCommandResult OpenPermissionEntry(PermissionKey key);

        UiCommandResult SendFiles(string[] sourceRefs);
        UiCommandResult SendFilesWithBatchSizes(string[] sourceRefs, long?[] knownSizes);
        UiCommandResult SendClipboard();
        UiCommandResult CancelTransfer(string transferId);

        /// <summary>
        /// COPY_OTP passes ONLY messageId; host validates live card & copies on STA thread.
        /// Late requests after card close/expiry return CARD_EXPIRED.
        /// </summary>
        UiCommandResult CopyOtp(string messageId);
        void NotifyCardClosed(string messageId);

        UiCommandResult SetDoNotDisturb(bool enabled);
        UiCommandResult SetAudioEnabled(bool enabled);
        UiCommandResult SetAudioVolume(int volumePercent);
        UiCommandResult SetAudioMuted(bool muted);

        UiCommandResult TriggerSyntheticNotification(SyntheticNotificationKind kind);
        void ClearVolatileMemory();
    }

    public sealed class TransferTerminalResultEventArgs : EventArgs
    {
        public string OperationId { get; private set; }
        public UiCommandResult Result { get; private set; }

        public TransferTerminalResultEventArgs(string operationId, UiCommandResult result)
        {
            OperationId = operationId ?? string.Empty;
            Result = result;
        }
    }

    /// <summary>
    /// M2 compatible extension interface for local committed file opening and async transfer terminal events
    /// (contracts/ui/README.md §托盘、面板与分享入口的发送规则 & §M2 LIVE 入口、队列和收件卡片).
    /// </summary>
    public interface ITransferPauseGateway
    {
        UiCommandResult PauseTransfer(string transferId, bool paused);
    }

    internal interface IDesktopPreferences
    {
        string ReceiveDirectory { get; }
        UiCommandResult SetReceiveDirectory(string path);
        UiCommandResult OpenReceiveDirectory();
        UiCommandResult RenamePhone(string bindingId, string alias);
    }

    public interface IPhoneBridgeTransferUiGateway
    {
        event EventHandler<TransferTerminalResultEventArgs> TransferTerminalResultArrived;

        UiCommandResult DeleteTransferRecord(string transferId);

        /// <summary>
        /// OPEN_RECEIVED_FILE(transferId): resolves ONLY a committed local inbound file for the active binding;
        /// never accepts raw paths/URIs. Returns CARD_EXPIRED if card/receipt is expired, unbound, or missing.
        /// </summary>
        UiCommandResult OpenReceivedFile(string transferId);

        /// <summary>
        /// OPEN_RECEIVED_FOLDER(transferId): resolves ONLY the parent folder of a committed local inbound file
        /// for the active binding; returns CARD_EXPIRED if expired, unbound, or missing.
        /// </summary>
        UiCommandResult OpenReceivedFolder(string transferId);
    }

    /// <summary>
    /// M3 compatible extension interface for in-app Wi-Fi Direct high-speed link bootstrap
    /// (contracts/ui/README.md §M3 无线直连闪传).
    /// Legacy consumers using only IPhoneBridgeUiGateway continue receiving strict M1/M2 projections
    /// without link.direct or DIRECT_* error codes.
    /// </summary>
    public interface IPhoneBridgeDirectUiGateway
    {
        /// <summary>
        /// Subscribes to full snapshots including optional link.direct with monotonic revision ordering.
        /// Delivers the current snapshot immediately upon subscription; disposing unsubscribes cleanly.
        /// </summary>
        IDisposable SubscribeDirectV1(Action<UiStateSnapshot> onSnapshot);

        /// <summary>
        /// SET_WIFI_DIRECT_ENABLED(enabled): session-scoped toggle (initial OFF, never persisted).
        /// </summary>
        UiCommandResult SetWifiDirectEnabled(bool enabled);
    }

    /// <summary>
    /// Compatible extension interface for manual connect / disconnect of a bound device
    /// without unbinding or clearing keys.
    /// </summary>
    public interface IPhoneBridgeConnectionUiGateway
    {
        /// <summary>
        /// SET_CONNECTION_ENABLED(enabled): pauses/tears down active links & audio when false,
        /// resumes listening/reconnection & audio when true.
        /// </summary>
        UiCommandResult SetConnectionEnabled(bool enabled);
    }

    /// <summary>
    /// Host port for non-activating HWND management (§5.1).
    /// Signature kept stable for Sol's windows/src/Interop/NativeCardHost.cs.
    /// </summary>
    public interface INonActivatingCardHost
    {
        void AttachNonActivatingBehavior(IntPtr hwnd);
        void ShowNoActivate(IntPtr hwnd);
        void MoveNoActivate(IntPtr hwnd, int x, int y, int width, int height);
        IntPtr GetForegroundWindowHandle();
        string DescribeHostImplementation();
    }

    /// <summary>
    /// Host port for sensitive clipboard copy (§5.2) with Windows Clipboard History & Cloud Sync exclusion.
    /// Signature kept stable for Sol's windows/src/Interop/NativeCardHost.cs.
    /// </summary>
    public interface IClipboardHost
    {
        bool TryCopySensitiveOtp(string otpText, out string errorMessage);
    }
}
