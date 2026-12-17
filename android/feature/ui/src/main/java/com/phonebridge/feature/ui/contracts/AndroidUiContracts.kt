package com.phonebridge.feature.ui.contracts

import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.emptyFlow

/**
 * Android UI v1 Contract aligned with contracts/ui/ui-v1.schema.json and Plan B (2026-12-02).
 * Cross-boundary serialization uses canonical enum names, never ordinals.
 */
object AndroidUiProtocolConstants {
    const val UI_VERSION = 1
    /** Exact 5 MiB (5,242_880 bytes) Bluetooth small-transfer quota (Plan B). */
    const val BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES = 5_242_880L
    const val CAPABILITY_NOTIFICATION_ACK = "NOTIFICATION_ACK"
    const val CAPABILITY_LAN_TRANSFER = "LAN_TRANSFER"
    const val CAPABILITY_RFCOMM_SMALL_TRANSFER = "RFCOMM_SMALL_TRANSFER"
    const val CAPABILITY_WIFI_DIRECT_BOOTSTRAP = "WIFI_DIRECT_BOOTSTRAP"
}

enum class PlatformKind {
    WINDOWS,
    ANDROID
}

enum class DataSourceMode {
    SIMULATED,
    LIVE
}

enum class BindingPhase {
    UNBOUND,
    PAIRING_QR,
    PAIRING_MANUAL,
    PENDING_COMMIT,
    BOUND
}

enum class LinkMode {
    DISCONNECTED,
    BLUETOOTH_ONLY,
    LAN_FULL
}

enum class PermissionKey {
    NOTIFICATION_ACCESS,
    LOCAL_NETWORK,
    BLUETOOTH_NEARBY,
    FOREGROUND_NOTIFICATION,
    BATTERY_OPTIMIZATION,
    SMS,
    CAMERA,
    WINDOWS_BLUETOOTH
}

enum class PermissionSeverity {
    OK,
    DEGRADED,
    BLOCKED
}

enum class OtpVisibilityMode {
    TIMELY,
    PLATFORM_REDACTED,
    DELAYED,
    RESTRICTED
}

enum class TransferDirection {
    INBOUND,
    OUTBOUND
}

enum class TransferPhase {
    QUEUED,
    IN_PROGRESS,
    PAUSED_BLUETOOTH_ONLY,
    PAUSED_DISCONNECTED,
    COMPLETED,
    FAILED,
    CANCELED;

    val isTerminal: Boolean
        get() = this == COMPLETED || this == FAILED || this == CANCELED
}

enum class AudioActualState {
    OFF,
    WAITING_FOR_DEVICE,
    OPENING,
    PLAYING_READY,
    ERROR
}

enum class WifiDirectPhase {
    OFF,
    NEGOTIATING,
    JOINING,
    AUTHENTICATING,
    READY,
    FAILED
}

/**
 * All 33 canonical error codes from contracts/ui/ui-v1.schema.json (M1 + M2 + M3 Wi-Fi Direct).
 */
enum class UiErrorCode {
    NONE,
    LAN_REQUIRED,
    BLUETOOTH_SIZE_LIMIT_EXCEEDED,
    CLIPBOARD_EMPTY,
    CLIPBOARD_UNSUPPORTED_FORMAT,
    CLIPBOARD_BUSY,
    PERMISSION_REQUIRED,
    NO_SPACE,
    HASH_MISMATCH,
    SOURCE_CHANGED,
    SOURCE_RESELECT_REQUIRED,
    CANCELED,
    AUDIO_SESSION_UNAVAILABLE,
    HOST_NOT_CONNECTED,
    PROTOCOL_VERSION_INCOMPATIBLE,
    INVALID_PAIRING_CODE,
    PAIRING_ATTEMPTS_EXCEEDED,
    DEVICE_UNBOUND,
    CARD_EXPIRED,
    INVALID_ARGUMENT,
    SESSION_MISMATCH,
    INVALID_FRAME,
    QUEUE_FULL,
    LINK_UNAVAILABLE,
    PLATFORM_ERROR,
    DIRECT_NO_ADAPTER,
    DIRECT_WIFI_OFF,
    DIRECT_LEGACY_UNSUPPORTED,
    DIRECT_JOIN_DECLINED,
    DIRECT_JOIN_UNAVAILABLE,
    DIRECT_INTERNET_CONFLICT,
    DIRECT_EXPIRED,
    DIRECT_BUSY,
    UNSUPPORTED_FEATURE
}

enum class AndroidPrototypeScenario {
    UNBOUND_PAIRING_QR,
    LAN_FULL_NORMAL,
    BLUETOOTH_SMALL_TRANSFER_READY,
    BLUETOOTH_LEGACY_NOTIFY_ONLY,
    PERMISSION_DENIED_DEGRADED,
    NO_FOCUS_OTP_SEND_DEMO,
    AUDIO_VOLUME_UNAVAILABLE,
    PROTOCOL_VERSION_MISMATCH
}

enum class SimulatedClipboardMode {
    NORMAL_TEXT,
    NORMAL_PNG_SMALL,
    OVER_LIMIT_PNG,
    EMPTY,
    UNSUPPORTED_FORMAT,
    BUSY
}

enum class SyntheticSendKind {
    LEADING_ZERO_OTP,
    RESEND_DROP_FIRST_ACK,
    PLATFORM_REDACTED_OTP,
    DELAYED_SMS_OTP,
    NORMAL_NOTIFICATION
}

data class BindingState(
    val phase: BindingPhase = BindingPhase.UNBOUND,
    val bindingId: String = "",
    val peerDeviceName: String = "未绑定电脑",
    val localFingerprintShort: String = "",
    val peerFingerprintShort: String = "",
    val companionAssociated: Boolean = false,
    val bluetoothPaired: Boolean = false,
    val rfcommIdentityVerified: Boolean = false,
    val remainingManualAttempts: Int = 5,
    val protocolCompatible: Boolean = true,
    val isOverwritePending: Boolean = false,
    val activeSessionId: String = "",
    val manualPairingCode: String = "",
    val qrPayload: String = "",
    val lanCandidates: List<String> = emptyList(),
    val expiresInSeconds: Int? = null,
    val protocolNotice: String = "",
    val selectedBluetoothDeviceRef: String? = null,
    val selectedBluetoothDeviceName: String? = null,
) {
    val isWindowExpired: Boolean
        get() = (phase == BindingPhase.PAIRING_QR || phase == BindingPhase.PAIRING_MANUAL) &&
            expiresInSeconds != null &&
            expiresInSeconds <= 0
}

data class WifiDirectState(
    val supported: Boolean = true,
    val phase: WifiDirectPhase = WifiDirectPhase.OFF,
    val errorCode: UiErrorCode = UiErrorCode.NONE
) {
    val isInFlight: Boolean
        get() = phase == WifiDirectPhase.NEGOTIATING ||
            phase == WifiDirectPhase.JOINING ||
            phase == WifiDirectPhase.AUTHENTICATING

    val isReady: Boolean
        get() = phase == WifiDirectPhase.READY

    val isActiveOrConnecting: Boolean
        get() = isInFlight || isReady

    val phaseBadgeText: String
        get() = when (phase) {
            WifiDirectPhase.NEGOTIATING -> "正在协商"
            WifiDirectPhase.JOINING -> "正在入网"
            WifiDirectPhase.AUTHENTICATING -> "身份核验中"
            WifiDirectPhase.READY -> "直连已就绪"
            WifiDirectPhase.FAILED -> "直连未完成"
            WifiDirectPhase.OFF -> if (supported) "按需待命" else "硬件不支持"
        }

    val statusSummary: String
        get() = localizeDirectStatus(supported, phase, errorCode)

    companion object {
        fun localizeDirectStatus(
            supported: Boolean,
            phase: WifiDirectPhase,
            errorCode: UiErrorCode
        ): String = when (phase) {
            WifiDirectPhase.READY ->
                "文件与剪贴板通过无线直连传输。连续空闲 5 分钟后自动断开直连。"
            WifiDirectPhase.NEGOTIATING ->
                "正在建立无线直连，等待电脑发送一次性邀请…"
            WifiDirectPhase.JOINING ->
                "正在建立无线直连。若系统弹出入网提示，请确认连接。"
            WifiDirectPhase.AUTHENTICATING ->
                "正在核验设备身份和传输能力…"
            WifiDirectPhase.FAILED -> when (errorCode) {
                UiErrorCode.DIRECT_NO_ADAPTER -> "电脑没有可用的无线网卡。"
                UiErrorCode.DIRECT_WIFI_OFF -> "Wi-Fi 已关闭，请先打开 Wi-Fi 后重试。"
                UiErrorCode.DIRECT_LEGACY_UNSUPPORTED -> "电脑无线网卡驱动不支持无线直连（Legacy AP）。"
                UiErrorCode.DIRECT_BUSY -> "无线直连资源正被占用（如系统热点已开启），请稍后重试。"
                UiErrorCode.DIRECT_EXPIRED -> "本次无线直连连接已过期（120 秒），可重新发起。"
                UiErrorCode.DIRECT_JOIN_DECLINED -> "已取消无线直连连接请求，可手动重试。"
                UiErrorCode.DIRECT_JOIN_UNAVAILABLE -> "未连接，可能已取消或网络不可用，可重新尝试。"
                UiErrorCode.DIRECT_INTERNET_CONFLICT -> "为保留手机上网，无线直连已停止。请检查移动数据，或让手机和电脑连接同一局域网。"
                UiErrorCode.PERMISSION_REQUIRED -> "缺少附近设备或本地网络权限，请先完成授权。"
                UiErrorCode.SESSION_MISMATCH -> "无线直连身份核验失败或会话已变更，原传输检查点已保留。"
                UiErrorCode.LINK_UNAVAILABLE -> "无线直连或蓝牙控制通道已断开，原传输检查点已保留。"
                UiErrorCode.UNSUPPORTED_FEATURE -> "对端尚不支持无线直连闪传。"
                else -> "无线直连未能建立（$errorCode），可重新发起。"
            }
            WifiDirectPhase.OFF -> if (!supported) {
                "当前系统版本或设备硬件不支持应用内无线直连。"
            } else {
                "仅蓝牙连接时，单次发送满 256 KiB 可自动尝试无线直连，也可以手动开启。"
            }
        }
    }
}

data class LinkState(
    val mode: LinkMode = LinkMode.DISCONNECTED,
    val direct: WifiDirectState? = null,
    val activeCapabilities: List<String> = emptyList(),
    val bluetoothStandbyReady: Boolean = false,
    val manuallyDisconnected: Boolean = false,
    val peerAddress: String = "",
    val senderEpoch: String = "",
    val receiverEpoch: String = "",
    val pendingAckCount: Int = 0,
    val sentFrameCount: Int? = null,
    val ackedCount: Int? = null,
    val resentCount: Int? = null,
    val lastEventNote: String = ""
) {
    val supportsLanTransfer: Boolean
        get() = activeCapabilities.contains(AndroidUiProtocolConstants.CAPABILITY_LAN_TRANSFER)

    val supportsRfcommSmallTransfer: Boolean
        get() = activeCapabilities.contains(AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER)

    val supportsWifiDirectBootstrap: Boolean
        get() = activeCapabilities.contains(AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP)

    val largeTransferPathLabel: String
        get() = if (direct?.supported == true && supportsWifiDirectBootstrap) "局域网或无线直连" else "局域网"

    val isDirectReady: Boolean
        get() = direct?.phase == WifiDirectPhase.READY &&
            mode == LinkMode.LAN_FULL &&
            supportsLanTransfer

    val activeTransportLabel: String
        get() = when (mode) {
            LinkMode.LAN_FULL -> when {
                bluetoothStandbyReady && isDirectReady -> "蓝牙同步通知 · 文件与剪贴板走无线直连"
                bluetoothStandbyReady && supportsLanTransfer -> "蓝牙同步通知 · 文件与剪贴板走局域网"
                isDirectReady -> "无线直连高速通道"
                supportsLanTransfer -> "局域网 TLS 主通道"
                else -> "局域网 TLS（仅基础通知）"
            }
            LinkMode.BLUETOOTH_ONLY -> when {
                direct?.isInFlight == true -> "蓝牙 RFCOMM（正在建立无线直连）"
                supportsRfcommSmallTransfer -> "蓝牙 RFCOMM（通知 + 单次 ≤5 MiB）"
                else -> "蓝牙 RFCOMM（仅基础通知）"
            }
            LinkMode.DISCONNECTED -> if (manuallyDisconnected) "已手动断开" else "未连接"
        }

    val statusBanner: String
        get() = when (mode) {
            LinkMode.LAN_FULL -> when {
                bluetoothStandbyReady && supportsLanTransfer -> activeTransportLabel
                isDirectReady -> "无线直连已就绪，文件与剪贴板均通过直连传输。"
                supportsLanTransfer -> "局域网已就绪，可同步通知、高速互传文件与剪贴板。"
                else -> "当前为局域网连接，仅同步通知（对端尚不支持局域网文件与剪贴板传输）"
            }
            LinkMode.BLUETOOTH_ONLY -> when {
                direct?.isInFlight == true -> if (supportsRfcommSmallTransfer) {
                    "正在建立无线直连。单次发送不超过 5 MiB 时，最多等待 6.5 秒，直连未就绪则走蓝牙。"
                } else {
                    "正在建立无线直连，蓝牙继续同步通知。"
                }
                direct?.phase == WifiDirectPhase.FAILED -> if (supportsRfcommSmallTransfer) {
                    "蓝牙继续同步通知和传输单次不超过 5 MiB 的内容。更大批次等待直连或局域网恢复。"
                } else {
                    "当前为蓝牙连接，仅同步通知（等待直连或局域网恢复）"
                }
                supportsRfcommSmallTransfer ->
                    "当前为蓝牙连接，支持通知、剪贴板与 ≤5 MiB 文件（大文件可用$largeTransferPathLabel）"
                else ->
                    "当前为蓝牙连接，仅同步通知（对端尚不支持蓝牙文件与剪贴板传输）"
            }
            LinkMode.DISCONNECTED -> if (manuallyDisconnected) {
                "已手动断开连接：自动重连已暂停，点击「连接」恢复。"
            } else {
                "设备未连接：尚未建立已认证控制通道。"
            }
        }
}

data class PermissionChecklistItem(
    val key: PermissionKey,
    val granted: Boolean,
    val severity: PermissionSeverity,
    val canOpenSystemEntry: Boolean,
    val title: String,
    val statusLabel: String,
    val detail: String,
    val actionLabel: String
)

data class PermissionState(
    val items: List<PermissionChecklistItem> = emptyList(),
    val otpVisibility: OtpVisibilityMode? = null,
    val otpVisibilitySummary: String = "",
    val smsCoverageNote: String = "仅转发短信通知"
) {
    fun isGranted(key: PermissionKey): Boolean = items.any { it.key == key && it.granted }

    fun isExplicitlyDenied(key: PermissionKey): Boolean = items.any { it.key == key && !it.granted }
}

data class TransferState(
    val id: String,
    val operationId: String,
    /** For clipboard entries, must only be category label ("文本" / "图片"). */
    val displayName: String,
    val isClipboard: Boolean,
    val direction: TransferDirection,
    val bytesTransferred: Long,
    val totalBytes: Long?,
    val phase: TransferPhase,
    val canCancel: Boolean,
    val reason: UiErrorCode = UiErrorCode.NONE,
    /** Presentation-only context reflecting current link.direct.phase (never serialized to UI v1 JSON). */
    val directLinkPhase: WifiDirectPhase? = null,
    val transportLabel: String? = null,
    val bytesPerSecond: Long = 0,
    val checkingPrefix: Boolean = false,
    val canPause: Boolean = false,
    val userPaused: Boolean = false,
    val savedLocation: String? = null,
    val establishing: Boolean = false,
    val verifying: Boolean = false,
    val batchCount: Int = 0,
    val batchCompleted: Int = 0,
    val batchBytes: Long = 0,
    val batchTotal: Long? = null,
    val batchElapsedMs: Long? = null,
) {
    val directionLabel: String
        get() = if (direction == TransferDirection.OUTBOUND) "手机 → 电脑" else "电脑 → 手机"

    val progressFraction: Float
        get() {
            if (phase == TransferPhase.COMPLETED) return 1f
            val total = totalBytes ?: return 0f
            if (total <= 0L) return 0f
            val ratio = (bytesTransferred.toDouble() / total.toDouble()).coerceIn(0.0, 1.0)
            return if (bytesTransferred < total && ratio > 0.99) 0.99f else ratio.toFloat()
        }

    val displayPercent: Int
        get() {
            if (phase == TransferPhase.COMPLETED) return 100
            val total = totalBytes ?: return 0
            if (total <= 0L) return 0
            val rawPct = ((bytesTransferred.toDouble() / total.toDouble()) * 100.0).toInt().coerceIn(0, 100)
            return if (bytesTransferred < total && rawPct >= 100) 99 else rawPct
        }

    val needsReselect: Boolean
        get() = phase == TransferPhase.FAILED && reason == UiErrorCode.SOURCE_RESELECT_REQUIRED

    val canDeleteRecord: Boolean
        get() = phase.isTerminal

    val canOpenReceived: Boolean
        get() = phase == TransferPhase.COMPLETED && !isClipboard && direction == TransferDirection.INBOUND && id.isNotBlank()

    val completedOutcomeText: String
        get() = when {
            direction == TransferDirection.OUTBOUND && isClipboard -> "已发送到电脑"
            direction == TransferDirection.OUTBOUND -> "对端已校验提交"
            isClipboard -> "已写入手机剪贴板"
            else -> "已存入 " + (savedLocation ?: "Download/PhoneBridge")
        }

    val completedBadgeText: String
        get() = when {
            direction == TransferDirection.OUTBOUND -> "已送达"
            isClipboard -> "已接收"
            else -> "已保存"
        }

    val statusReason: String
        get() = when (phase) {
            TransferPhase.QUEUED -> if (establishing) "正在建立高速连接" else "排队等待发送"
            TransferPhase.IN_PROGRESS -> if (userPaused) "已暂停" else "正在流式传输"
            TransferPhase.PAUSED_BLUETOOTH_ONLY -> when (directLinkPhase) {
                WifiDirectPhase.NEGOTIATING,
                WifiDirectPhase.JOINING,
                WifiDirectPhase.AUTHENTICATING -> "正在建立无线直连，就绪后自动续传（LAN_REQUIRED）"
                WifiDirectPhase.FAILED -> "等待直连或局域网恢复（LAN_REQUIRED）"
                else -> "等待局域网恢复（LAN_REQUIRED）"
            }
            TransferPhase.PAUSED_DISCONNECTED -> "连接已断开，等待恢复（LINK_UNAVAILABLE）"
            TransferPhase.COMPLETED -> "已完成"
            TransferPhase.CANCELED -> "已取消，临时对象已回收"
            TransferPhase.FAILED -> when (reason) {
                UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED -> "本次发送超过 5 MiB，需局域网连接（BLUETOOTH_SIZE_LIMIT_EXCEEDED）"
                UiErrorCode.UNSUPPORTED_FEATURE -> "对端尚不支持当前通道的文件与剪贴板传输（UNSUPPORTED_FEATURE）"
                UiErrorCode.LINK_UNAVAILABLE -> "设备未连接（LINK_UNAVAILABLE）"
                UiErrorCode.NO_SPACE -> "存储空间不足（NO_SPACE）"
                UiErrorCode.HASH_MISMATCH -> "内容完整性校验不匹配，未发布临时文件（HASH_MISMATCH）"
                UiErrorCode.SOURCE_CHANGED -> "源文件在传输途中发生变化，请重新发送（SOURCE_CHANGED）"
                UiErrorCode.SOURCE_RESELECT_REQUIRED -> "源文件授权已失效，请重新选择文件（SOURCE_RESELECT_REQUIRED）"
                UiErrorCode.CANCELED -> "已取消，临时对象已回收（CANCELED）"
                else -> "传输失败（$reason）"
            }
        }
}

data class AudioState(
    val desiredEnabled: Boolean = false,
    val actual: AudioActualState = AudioActualState.OFF,
    val canSetVolume: Boolean = false,
    val volume: Int = 70,
    val muted: Boolean = false,
    val reason: UiErrorCode = UiErrorCode.NONE,
    val outputDeviceName: String = ""
) {
    val reasonMessage: String
        get() = when {
            !canSetVolume && reason == UiErrorCode.AUDIO_SESSION_UNAVAILABLE ->
                "此设备的手机音量暂不可单独控制"
            reason == UiErrorCode.HOST_NOT_CONNECTED ->
                "未接入真机服务，音频状态待上报。"
            actual == AudioActualState.PLAYING_READY && canSetVolume ->
                "电脑端已识别手机专属音频会话，支持独立调节音量。"
            else -> "电脑端音频接收默认恢复上次开关意图。"
        }
}

data class NotificationTestStatus(val message: String = "", val running: Boolean = false)

data class AppFilterEntry(
    val packageName: String,
    val displayName: String,
    val hasLauncherIcon: Boolean,
    val enabled: Boolean
)

enum class AppFilterPreset { ALL_ON, ALL_OFF, COMMON_ONLY }

data class AndroidStateSection(
    val suppressWhenPhoneUnlocked: Boolean = false,
    val appFilters: List<AppFilterEntry> = emptyList(),
    val notificationForwarding: Boolean = true,
    val bluetoothBackup: Boolean = true
)

/**
 * Sanitized local demo telemetry only — NEVER stores raw OTP digits or message bodies (§UI v1).
 */
data class RedactedSentEventSummary(
    val messageId: String,
    val seq: Long,
    val appName: String,
    val redactedNote: String,
    val hasCopyableOtp: Boolean,
    val visibility: OtpVisibilityMode,
    val transportLabel: String,
    val acked: Boolean
)

data class UiCommandResult(
    val accepted: Boolean,
    val operationId: String = "",
    val errorCode: UiErrorCode = UiErrorCode.NONE,
    val userMessage: String = ""
) {
    companion object {
        fun ok(operationId: String, message: String) = UiCommandResult(
            accepted = true,
            operationId = operationId,
            errorCode = UiErrorCode.NONE,
            userMessage = message
        )

        fun fail(code: UiErrorCode, message: String): UiCommandResult {
            val safeCode = if (code == UiErrorCode.NONE) UiErrorCode.INVALID_ARGUMENT else code
            return UiCommandResult(
                accepted = false,
                operationId = "",
                errorCode = safeCode,
                userMessage = message
            )
        }
    }
}

data class AndroidUiStateSnapshot(
    val uiVersion: Int = AndroidUiProtocolConstants.UI_VERSION,
    val revision: Long = 0L,
    val platform: PlatformKind = PlatformKind.ANDROID,
    val sourceMode: DataSourceMode = DataSourceMode.SIMULATED,
    val hostConnected: Boolean = true,
    val binding: BindingState = BindingState(),
    val link: LinkState = LinkState(),
    val permissions: PermissionState = PermissionState(),
    val transfers: List<TransferState> = emptyList(),
    /** Present on Android only when verifiable (simulated or negotiated); omitted (null) in LIVE if unavailable. */
    val audio: AudioState? = null,
    val android: AndroidStateSection = AndroidStateSection(),
    // Local demo/presentation metadata (outside wire UI v1 JSON snapshot)
    val serviceStatusText: String = "",
    val coreSoDigestSummary: String = "",
    val activeScenario: AndroidPrototypeScenario = AndroidPrototypeScenario.LAN_FULL_NORMAL,
    val simulatedClipboardMode: SimulatedClipboardMode = SimulatedClipboardMode.NORMAL_TEXT,
    val recentSentSummaries: List<RedactedSentEventSummary> = emptyList(),
    val lastCommandFeedback: String = ""
)

interface AndroidPhoneBridgeGateway {
    val state: StateFlow<AndroidUiStateSnapshot>

    /**
     * Optional M3 extension subscription (§M3 无线直连闪传):
     * Gateways supporting Wi-Fi Direct return a full snapshot stream carrying [LinkState.direct]
     * with monotonic revision ordering. Legacy gateways inherit null and keep strict v1 projection on [state].
     */
    fun subscribeDirectV1(): StateFlow<AndroidUiStateSnapshot>? = null

    /**
     * M3 SET_WIFI_DIRECT_ENABLED(enabled): session-scoped toggle (initial OFF, never persisted).
     * Legacy gateways inherit UNSUPPORTED_FEATURE.
     */
    fun setWifiDirectEnabled(enabled: Boolean): UiCommandResult =
        UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主尚不支持无线直连闪传。")

    /**
     * Manual connect / disconnect toggle for a bound device (preserves binding & keys;
     * pauses auto-reconnect while disabled until re-enabled).
     */
    fun setConnectionEnabled(enabled: Boolean): UiCommandResult =
        UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主尚不支持手动连接控制。")

    /** Optional per-event async command result stream (default empty for snapshot-only gateways). */
    val asyncResults: Flow<UiCommandResult>
        get() = emptyFlow()

    fun applyScenario(scenario: AndroidPrototypeScenario): UiCommandResult
    fun setSimulatedClipboardMode(mode: SimulatedClipboardMode): UiCommandResult
    fun simulateLinkDrop(): UiCommandResult

    fun startQrPairing(overwriteExisting: Boolean): UiCommandResult
    fun startManualPairing(overwriteExisting: Boolean): UiCommandResult
    fun simulateCameraDeniedFallback(): UiCommandResult
    fun completeSimulatedQrScan(): UiCommandResult
    fun submitQrPairing(qrPayload: String): UiCommandResult =
        UiCommandResult.fail(UiErrorCode.HOST_NOT_CONNECTED, "扫码配对服务暂不可用。")
    fun submitManualPairing(address: String, eightDigitCode: String): UiCommandResult
    fun selectPairingBluetoothDevice(): UiCommandResult =
        UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主不支持蓝牙设备选择。")
    fun submitQrPairing(qrPayload: String, bluetoothDeviceRef: String?): UiCommandResult =
        if (bluetoothDeviceRef == null) submitQrPairing(qrPayload)
        else UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主不支持蓝牙配对。")
    fun submitManualPairing(eightDigitCode: String, bluetoothDeviceRef: String?, address: String?): UiCommandResult =
        if (bluetoothDeviceRef == null && !address.isNullOrBlank()) submitManualPairing(address, eightDigitCode)
        else UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主不支持蓝牙配对。")
    fun setAppFiltersBatch(preset: AppFilterPreset): UiCommandResult =
        UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主不支持批量通知来源设置。")
    fun cancelPairing(): UiCommandResult
    fun completeBluetoothAndCompanionSteps(): UiCommandResult
    fun unbindDevice(): UiCommandResult
    fun openPermissionEntry(key: PermissionKey): UiCommandResult

    fun sendFiles(sourceRefs: List<String>, knownSizesBytes: List<Long?> = emptyList()): UiCommandResult
    fun sendCurrentClipboard(): UiCommandResult
    fun pauseTransfer(transferId: String, paused: Boolean): UiCommandResult = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前连接不支持暂停")
    fun cancelTransfer(transferId: String): UiCommandResult
    fun deleteTransferRecord(transferId: String): UiCommandResult

    // Hosts resolve a completed inbound record locally. No paths or URIs from the UI.
    fun openReceivedFile(transferId: String): UiCommandResult =
        UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主不支持打开文件。")
    fun openReceivedFolder(transferId: String): UiCommandResult =
        UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前宿主不支持跳转存储位置。")

    fun setForwarding(enabled: Boolean): UiCommandResult = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前设备不支持此操作")
    fun setBluetoothBackup(enabled: Boolean): UiCommandResult = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前设备不支持此操作")
    fun setSuppressWhenScreenUnlocked(enabled: Boolean): UiCommandResult
    fun toggleAppFilter(packageName: String, enabled: Boolean): UiCommandResult
    fun sendSyntheticNotification(kind: SyntheticSendKind): UiCommandResult

    // Simulator-only audio controls; LIVE Android returns UNSUPPORTED_FEATURE per contracts/ui/README.md
    fun setRemoteAudioEnabled(enabled: Boolean): UiCommandResult
    fun setRemoteAudioVolume(volumePercent: Int): UiCommandResult
    fun setRemoteAudioMuted(muted: Boolean): UiCommandResult
}
