package com.phonebridge.feature.ui.data

import com.phonebridge.feature.ui.contracts.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

/**
 * Truthful LIVE placeholder aligned with contracts/ui/README.md:
 * sets sourceMode=LIVE, hostConnected=false, link.mode=DISCONNECTED, omits unverifiable audio,
 * returns HOST_NOT_CONNECTED (and UNSUPPORTED_FEATURE for Windows-only audio commands).
 */
class LiveAndroidServiceUnavailableGateway : AndroidPhoneBridgeGateway {

    private var revision = 0L

    private val _state = MutableStateFlow(
        AndroidUiStateSnapshot(
            uiVersion = AndroidUiProtocolConstants.UI_VERSION,
            revision = revision,
            platform = PlatformKind.ANDROID,
            sourceMode = DataSourceMode.LIVE,
            hostConnected = false,
            serviceStatusText = "本机实时通信服务未就绪，请重启应用或检查后台服务状态。",
            coreSoDigestSummary = "本机通信服务未连接",
            binding = BindingState(
                phase = BindingPhase.UNBOUND,
                peerDeviceName = "等待本机服务连接"
            ),
            link = LinkState(
                mode = LinkMode.DISCONNECTED,
                bluetoothStandbyReady = false,
                pendingAckCount = 0
            ),
            permissions = PermissionState(
                otpVisibility = OtpVisibilityMode.RESTRICTED,
                otpVisibilitySummary = "等待本机服务上报通知使用权、伴侣关联与验证码可见性状态。",
                items = listOf(
                    PermissionChecklistItem(
                        key = PermissionKey.NOTIFICATION_ACCESS,
                        granted = false,
                        severity = PermissionSeverity.BLOCKED,
                        canOpenSystemEntry = true,
                        title = "通知使用权",
                        statusLabel = "待检测",
                        detail = "可先前往系统设置确认通知使用权，服务就绪后将自动同步状态。",
                        actionLabel = "前往系统设置"
                    )
                )
            ),
            // Per contracts/ui/README.md: omit audio on Android LIVE when unverifiable
            audio = null,
            android = AndroidStateSection(suppressWhenPhoneUnlocked = false, appFilters = emptyList()),
            lastCommandFeedback = "当前未连接本机通信服务。"
        )
    )

    override val state: StateFlow<AndroidUiStateSnapshot> = _state.asStateFlow()

    override fun applyScenario(scenario: AndroidPrototypeScenario) =
        detached("LIVE 真机模式下不支持模拟场景切换，请切回 SIMULATED 演示原型。")

    override fun setSimulatedClipboardMode(mode: SimulatedClipboardMode) =
        detached("LIVE 真机模式下不支持模拟剪贴板设置。")

    override fun simulateLinkDrop() = detached("LIVE 真机模式下不支持模拟断线。")
    override fun setConnectionEnabled(enabled: Boolean) = detached("真机服务未接入，无法操作连接状态。")
    override fun startQrPairing(overwriteExisting: Boolean) = detached("真机服务未接入，无法启动离线二维码扫描绑定。")
    override fun startManualPairing(overwriteExisting: Boolean) = detached("真机服务未接入，无法执行 SPAKE2 配对。")
    override fun simulateCameraDeniedFallback() = detached("真机服务未接入。")
    override fun completeSimulatedQrScan() = detached("真机服务未接入。")
    override fun submitQrPairing(qrPayload: String) = detached("真机服务未接入，无法提交离线二维码绑定。")
    override fun submitManualPairing(address: String, eightDigitCode: String) = detached("真机服务未接入。")
    override fun cancelPairing() = detached("真机服务未接入。")
    override fun completeBluetoothAndCompanionSteps() = detached("真机服务未接入。")
    override fun unbindDevice() = detached("真机服务未接入。")
    override fun openPermissionEntry(key: PermissionKey) = detached("真机服务未接入，请通过系统入口直接打开 $key。")
    override fun sendFiles(sourceRefs: List<String>, knownSizesBytes: List<Long?>) = detached("真机服务未接入，无法发起文件传输。")
    override fun sendCurrentClipboard() = detached("真机服务未接入，无法发送剪贴板。")
    override fun cancelTransfer(transferId: String) = detached("真机服务未接入。")
    override fun deleteTransferRecord(transferId: String) = detached("真机服务未接入。")
    override fun setSuppressWhenScreenUnlocked(enabled: Boolean) = detached("真机服务未接入。")
    override fun toggleAppFilter(packageName: String, enabled: Boolean) = detached("真机服务未接入。")
    override fun sendSyntheticNotification(kind: SyntheticSendKind) = detached("真机服务未接入，无法经 Rust 核心发送合成通知（AC-2）。")

    // Per contracts/ui/README.md: SET_AUDIO_* belongs to Windows; cross-platform calls return UNSUPPORTED_FEATURE
    override fun setRemoteAudioEnabled(enabled: Boolean) = unsupported("SET_AUDIO_ENABLED 仅限 Windows 端执行。")
    override fun setRemoteAudioVolume(volumePercent: Int) = unsupported("SET_AUDIO_VOLUME 仅限 Windows 端执行。")
    override fun setRemoteAudioMuted(muted: Boolean) = unsupported("SET_AUDIO_MUTED 仅限 Windows 端执行。")

    private fun detached(message: String): UiCommandResult {
        revision += 1L
        _state.value = _state.value.copy(revision = revision, lastCommandFeedback = message)
        return UiCommandResult.fail(UiErrorCode.HOST_NOT_CONNECTED, message)
    }

    private fun unsupported(message: String): UiCommandResult {
        revision += 1L
        _state.value = _state.value.copy(revision = revision, lastCommandFeedback = message)
        return UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, message)
    }
}
