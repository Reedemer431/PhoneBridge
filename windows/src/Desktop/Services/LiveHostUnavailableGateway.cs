using System;
using System.Collections.Generic;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// Truthful LIVE mode placeholder when the live Rust session gateway is not yet attached.
    /// Per contracts/ui/README.md: sets hostConnected=false, link.mode=DISCONNECTED, clears sensitive
    /// pairing fields, and returns HOST_NOT_CONNECTED without falsifying real-device connectivity.
    /// </summary>
    public sealed class LiveHostUnavailableGateway : IPhoneBridgeUiGateway, IPhoneBridgeTransferUiGateway, IPhoneBridgeConnectionUiGateway
    {
        private readonly UiStateSnapshot _snapshot;

        public event EventHandler<UiStateSnapshot> StateChanged;
        public event EventHandler<NotificationCardEventArgs> CardArrived;
        public event EventHandler DismissAllCardsRequested;
        public event EventHandler<TransferTerminalResultEventArgs> TransferTerminalResultArrived;

        public LiveHostUnavailableGateway()
            : this(false)
        {
        }

        public LiveHostUnavailableGateway(bool nativeCardHostLoaded)
        {
            string hostStatus = nativeCardHostLoaded
                ? "本机原生组件已加载，但实时通信会话未就绪；请重启应用或检查安装完整性。"
                : "本机实时通信服务未就绪（当前为独立前端运行态，未加载原生通信组件）。";
            string coreSummary = nativeCardHostLoaded
                ? "已加载 phonebridge_windows.dll（会话未连接）"
                : "未加载原生通信组件（phonebridge_windows.dll）";

            _snapshot = new UiStateSnapshot
            {
                UiVersion = UiProtocolConstants.UiVersion,
                Revision = 0,
                Platform = PlatformKind.WINDOWS,
                SourceMode = DataSourceMode.LIVE,
                HostConnected = false,
                HostStatusText = hostStatus,
                HostCoreDigestSummary = coreSummary,
                ActiveScenario = PrototypeScenario.UnboundPairingQr,
                LastCommandFeedback = "当前未连接本机通信服务。",
                Binding = new BindingState
                {
                    Phase = BindingPhase.UNBOUND,
                    PeerDeviceName = "等待本机服务连接",
                    ProtocolCompatible = true,
                    RemainingManualAttempts = 5
                },
                Link = new LinkState
                {
                    Mode = LinkMode.DISCONNECTED,
                    BluetoothStandbyReady = false,
                    PendingAckCount = 0
                },
                Permissions = new PermissionState
                {
                    OtpVisibility = OtpVisibilityMode.RESTRICTED,
                    OtpVisibilitySummary = "等待本机通信服务与手机端上报权限及验证码可见性状态。",
                    Items = new List<PermissionItemState>
                    {
                        new PermissionItemState
                        {
                            Key = PermissionKey.WINDOWS_BLUETOOTH,
                            Granted = false,
                            Severity = PermissionSeverity.BLOCKED,
                            CanOpenSystemEntry = false,
                            Title = "本机通信服务",
                            StatusLabel = nativeCardHostLoaded ? "会话未就绪" : "未连接",
                            Detail = "请使用正式安装包启动应用以加载本机实时通信服务。",
                            ActionLabel = "等待连接"
                        }
                    }
                },
                Audio = new AudioState
                {
                    DesiredEnabled = false,
                    Actual = AudioActualState.OFF,
                    CanSetVolume = false,
                    Volume = 0,
                    Muted = false,
                    Reason = UiErrorCode.HOST_NOT_CONNECTED
                },
                Windows = new WindowsStateSection
                {
                    DoNotDisturb = false,
                    HistorySummaries = new List<HistorySummaryItem>()
                }
            };
        }

        public UiStateSnapshot GetSnapshot() { return _snapshot; }

        public UiCommandResult ApplyScenario(PrototypeScenario scenario)
        {
            return NotConnected("LIVE 真机模式下不支持模拟场景切换，请切回 SIMULATED 演示原型。");
        }

        public UiCommandResult SetSimulatedClipboardMode(SimulatedClipboardMode mode)
        {
            return NotConnected("LIVE 真机模式下不支持设置模拟剪贴板状态。");
        }

        public UiCommandResult SimulateLinkDrop()
        {
            return NotConnected("LIVE 真机模式下不支持模拟断线。");
        }

        public UiCommandResult SetConnectionEnabled(bool enabled)
        {
            return NotConnected("真机宿主未接入，无法操作连接状态。");
        }

        public UiCommandResult StartQrPairing(bool overwriteExisting) { return NotConnected("真机宿主未接入，无法生成 CNG 密钥配对二维码。"); }
        public UiCommandResult StartManualPairing(bool overwriteExisting) { return NotConnected("真机宿主未接入，无法启动 SPAKE2 手输配对。"); }
        public UiCommandResult ConfirmSimulatedPairing(string manualCodeInput) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult CancelPairing() { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult CompleteBluetoothAssociation() { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult UnbindDevice() { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult OpenPermissionEntry(PermissionKey key) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult SendFiles(string[] sourceRefs) { return NotConnected("真机宿主未接入，无法发起文件传输。"); }
        public UiCommandResult SendFilesWithBatchSizes(string[] sourceRefs, long?[] knownSizes) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult SendClipboard() { return NotConnected("真机宿主未接入，无法发送剪贴板。"); }
        public UiCommandResult CancelTransfer(string transferId) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult DeleteTransferRecord(string transferId) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult OpenReceivedFile(string transferId) { return NotConnected("真机宿主未接入，无法解析本机已提交文件回执。"); }
        public UiCommandResult OpenReceivedFolder(string transferId) { return NotConnected("真机宿主未接入，无法解析本机已提交文件目录。"); }
        public UiCommandResult CopyOtp(string messageId) { return NotConnected("真机宿主未接入。"); }
        public void NotifyCardClosed(string messageId) { }
        public UiCommandResult SetDoNotDisturb(bool enabled) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult SetAudioEnabled(bool enabled) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult SetAudioVolume(int volumePercent) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult SetAudioMuted(bool muted) { return NotConnected("真机宿主未接入。"); }
        public UiCommandResult TriggerSyntheticNotification(SyntheticNotificationKind kind) { return NotConnected("LIVE 模式应由已认证 Android 应用发送合成通知（AC-2）。"); }

        public void ClearVolatileMemory()
        {
            EventHandler dismiss = DismissAllCardsRequested;
            if (dismiss != null)
            {
                dismiss(this, EventArgs.Empty);
            }
        }

        private UiCommandResult NotConnected(string message)
        {
            _snapshot.Revision += 1;
            _snapshot.LastCommandFeedback = message;
            EventHandler<UiStateSnapshot> handler = StateChanged;
            if (handler != null)
            {
                handler(this, _snapshot);
            }
            return UiCommandResult.Fail(UiErrorCode.HOST_NOT_CONNECTED, message);
        }

        private void UnusedEventGuard()
        {
            if (CardArrived != null)
            {
                CardArrived(this, null);
            }
            if (TransferTerminalResultArrived != null)
            {
                TransferTerminalResultArrived(this, null);
            }
        }
    }
}
