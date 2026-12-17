package com.phonebridge.feature.ui.viewmodel

import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.input.TextFieldValue
import com.phonebridge.feature.ui.contracts.*
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.flatMapLatest
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch

enum class AndroidNavTab(val label: String) {
    DASHBOARD("首页"),
    TRANSFERS("传输"),
    NOTIFICATIONS("通知"),
    PAIRING("设备"),
    PERMISSIONS("设置")
}

enum class SimulatedFileBatchPreset {
    /** Exact 5 MiB (2,621,440 B + 2,621,440 B = 5,242,880 B). */
    EXACT_5_MIB,
    /** 5 MiB + 1 B (2,621,440 B + 2,621,441 B = 5,242,881 B). */
    OVER_5_MIB_BY_1B
}

enum class AppFilterMode(val label: String) {
    ALL("全部"),
    ENABLED_ONLY("已开启"),
    NO_LAUNCHER("无启动入口")
}

private fun String.isEightDigitPairingCode() = length == 8 && all { it in '0'..'9' }

/**
 * Derived UI presentation state computed strictly from AndroidUiStateSnapshot (§UI v1 & Plan B).
 */
data class AndroidDerivedUiState(
    val snapshot: AndroidUiStateSnapshot = AndroidUiStateSnapshot(),
    val selectedTab: AndroidNavTab = AndroidNavTab.DASHBOARD,
    val showOverwriteConfirmDialog: Boolean = false,
    val manualAddressInput: String = "",
    val manualCode: TextFieldValue = TextFieldValue(),
    val usePairingLanFallback: Boolean = false,
    val simulatedFileBatchPreset: SimulatedFileBatchPreset = SimulatedFileBatchPreset.EXACT_5_MIB,
    val lastActionFeedback: UiCommandResult? = null,
    val appFilterSearchQuery: String = "",
    val appFilterMode: AppFilterMode = AppFilterMode.ALL,
    val transfersExpanded: Boolean = true
) {
    val transfersCollapsedSummary: String
        get() {
            val list = snapshot.transfers
            if (list.isEmpty()) return ""
            val active = list.count { it.phase == TransferPhase.IN_PROGRESS || it.phase == TransferPhase.QUEUED }
            val paused = list.count {
                it.phase == TransferPhase.PAUSED_BLUETOOTH_ONLY || it.phase == TransferPhase.PAUSED_DISCONNECTED
            }
            val failed = list.count { it.phase == TransferPhase.FAILED }
            val completed = list.count { it.phase == TransferPhase.COMPLETED }
            val canceled = list.count { it.phase == TransferPhase.CANCELED }
            return buildList {
                if (active > 0) add("进行中 $active")
                if (paused > 0) add("已暂停 $paused")
                if (failed > 0) add("失败 $failed")
                if (completed > 0) add("已完成 $completed")
                if (canceled > 0) add("已取消 $canceled")
            }.joinToString(" · ")
        }
    val manualCodeInput: String get() = manualCode.text

    val selectedPairingBluetoothRef: String?
        get() = snapshot.binding.selectedBluetoothDeviceRef?.takeUnless { usePairingLanFallback }

    val canScanPairingQr: Boolean
        get() = snapshot.hostConnected && !snapshot.binding.isWindowExpired &&
            snapshot.binding.phase == BindingPhase.PAIRING_QR &&
            (isSimulatedMode || selectedPairingBluetoothRef != null || usePairingLanFallback)

    val canSubmitManualPairing: Boolean
        get() = snapshot.hostConnected && snapshot.binding.phase == BindingPhase.PAIRING_MANUAL &&
            !snapshot.binding.isWindowExpired && snapshot.binding.remainingManualAttempts > 0 &&
            manualCodeInput.isEightDigitPairingCode() &&
            (selectedPairingBluetoothRef != null ||
                ((isSimulatedMode || usePairingLanFallback) && manualAddressInput.isNotBlank()))

    val isSimulatedMode: Boolean
        get() = snapshot.sourceMode == DataSourceMode.SIMULATED

    val isLiveMode: Boolean
        get() = snapshot.sourceMode == DataSourceMode.LIVE

    val showLiveServiceDisconnectedBanner: Boolean
        get() = isLiveMode && !snapshot.hostConnected

    val showVersionIncompatibleBanner: Boolean
        get() = !snapshot.binding.protocolCompatible

    val showBluetoothOnlyBanner: Boolean
        get() = snapshot.link.mode == LinkMode.BLUETOOTH_ONLY

    val bluetoothBannerText: String
        get() = if (snapshot.link.mode == LinkMode.BLUETOOTH_ONLY) {
            snapshot.link.statusBanner
        } else {
            ""
        }

    val showPermissionDegradedBanner: Boolean
        get() = !(isLiveMode && !snapshot.hostConnected) && (
            snapshot.permissions.isExplicitlyDenied(PermissionKey.NOTIFICATION_ACCESS) ||
                snapshot.permissions.isExplicitlyDenied(PermissionKey.LOCAL_NETWORK) ||
                (snapshot.permissions.otpVisibility != null &&
                    snapshot.permissions.otpVisibility != OtpVisibilityMode.TIMELY)
            )

    val showNotificationAccessQuickActions: Boolean
        get() = !(isLiveMode && !snapshot.hostConnected) &&
            snapshot.permissions.isExplicitlyDenied(PermissionKey.NOTIFICATION_ACCESS)

    val showWifiDirectCard: Boolean
        get() = snapshot.binding.phase == BindingPhase.BOUND &&
            snapshot.binding.protocolCompatible &&
            snapshot.link.direct != null

    val wifiDirectPhaseBadgeText: String
        get() {
            val d = snapshot.link.direct ?: return ""
            if (snapshot.link.mode == LinkMode.LAN_FULL &&
                !snapshot.link.isDirectReady &&
                d.phase == WifiDirectPhase.OFF
            ) {
                return if (snapshot.link.bluetoothStandbyReady) "未开启" else "常规局域网优先"
            }
            return d.phaseBadgeText
        }

    val wifiDirectStatusText: String
        get() {
            val d = snapshot.link.direct ?: return ""
            if (snapshot.link.mode == LinkMode.LAN_FULL &&
                !snapshot.link.isDirectReady &&
                d.phase == WifiDirectPhase.OFF
            ) {
                return if (snapshot.link.bluetoothStandbyReady) "开启后将通过 Wi-Fi Direct 传输，连接完成前继续使用局域网。" else "正在使用局域网。连接两端蓝牙后可手动开启直连。"
            }
            if (snapshot.link.mode == LinkMode.BLUETOOTH_ONLY &&
                d.phase == WifiDirectPhase.OFF &&
                d.supported &&
                !snapshot.link.supportsWifiDirectBootstrap
            ) {
                return "对端尚不支持无线直连闪传（当前蓝牙仅支持通知或 ≤5 MiB 传输）。"
            }
            return d.statusSummary
        }

    val canTriggerWifiDirectAction: Boolean
        get() {
            val d = snapshot.link.direct ?: return false
            if (!snapshot.hostConnected ||
                snapshot.binding.phase != BindingPhase.BOUND ||
                !snapshot.binding.protocolCompatible
            ) {
                return false
            }
            if (d.isActiveOrConnecting) return true
            if (!d.supported) return false
            if (snapshot.link.mode == LinkMode.DISCONNECTED) return false
            if (snapshot.link.mode == LinkMode.LAN_FULL &&
                !snapshot.link.isDirectReady &&
                d.phase == WifiDirectPhase.OFF && !snapshot.link.bluetoothStandbyReady
            ) {
                return false
            }
            return true
        }

    val wifiDirectActionButtonText: String
        get() {
            val d = snapshot.link.direct ?: return "开启直连"
            return when {
                d.isReady -> "关闭直连"
                d.isInFlight -> "取消直连"
                d.phase == WifiDirectPhase.FAILED -> "重试直连"
                !d.supported -> "硬件不支持"
                snapshot.link.mode == LinkMode.LAN_FULL && d.phase == WifiDirectPhase.OFF && !snapshot.link.bluetoothStandbyReady -> "等待蓝牙"
                else -> "开启直连"
            }
        }

    val showWifiDirectPermissionAction: Boolean
        get() = showWifiDirectCard &&
            snapshot.link.direct?.phase == WifiDirectPhase.FAILED &&
            snapshot.link.direct.errorCode == UiErrorCode.PERMISSION_REQUIRED

    /**
     * Plan B (contracts/ui/README.md): SEND_FILES and SEND_CLIPBOARD are clickable in BOTH
     * LAN_FULL and BLUETOOTH_ONLY when bound & connected; disabled when unbound or DISCONNECTED.
     */
    val canSendFile: Boolean
        get() {
            if (!snapshot.hostConnected) return false
            return snapshot.binding.protocolCompatible &&
                snapshot.binding.phase == BindingPhase.BOUND &&
                (snapshot.link.mode == LinkMode.LAN_FULL || snapshot.link.mode == LinkMode.BLUETOOTH_ONLY)
        }

    val canSendClipboard: Boolean
        get() = canSendFile

    val fileActionSubtitle: String
        get() = when {
            !canSendFile -> "需先建立连接"
            snapshot.link.mode == LinkMode.BLUETOOTH_ONLY -> if (snapshot.link.supportsRfcommSmallTransfer) {
                "蓝牙支持 ≤5 MiB，大文件可用${snapshot.link.largeTransferPathLabel}"
            } else {
                "对端尚不支持蓝牙文件传输"
            }
            !snapshot.link.supportsLanTransfer -> "对端尚不支持局域网文件传输"
            else -> "相册或本地文件"
        }

    val clipboardActionSubtitle: String
        get() = when {
            !canSendClipboard -> "需先建立连接"
            snapshot.link.mode == LinkMode.BLUETOOTH_ONLY -> if (snapshot.link.supportsRfcommSmallTransfer) {
                "文字或截图合计 ≤5 MiB"
            } else {
                "对端尚不支持蓝牙剪贴板"
            }
            !snapshot.link.supportsLanTransfer -> "对端尚不支持局域网剪贴板"
            else -> "文字或截图"
        }

    val showOperationFeedback: Boolean
        get() = lastActionFeedback != null && lastActionFeedback.userMessage.isNotBlank()

    val operationFeedbackAccepted: Boolean
        get() = lastActionFeedback?.accepted == true

    val operationFeedbackErrorCode: UiErrorCode
        get() = lastActionFeedback?.errorCode ?: UiErrorCode.NONE

    val operationFeedbackMessage: String
        get() = lastActionFeedback?.userMessage.orEmpty()

    val transferGuidanceText: String
        get() = when {
            !snapshot.hostConnected -> "真机服务未接入，传输入口已禁用。"
            !snapshot.binding.protocolCompatible -> "协议主版本不兼容，请升级两端应用。"
            snapshot.binding.phase != BindingPhase.BOUND -> "尚未绑定电脑，请先完成扫码或手输配对。"
            snapshot.link.mode == LinkMode.DISCONNECTED && snapshot.link.manuallyDisconnected ->
                "已手动断开连接，点击「设备 → 连接」恢复。"
            snapshot.link.mode == LinkMode.DISCONNECTED -> "设备未连接（LINK_UNAVAILABLE），传输入口已禁用。"
            snapshot.link.mode == LinkMode.BLUETOOTH_ONLY -> if (snapshot.link.supportsRfcommSmallTransfer) {
                "蓝牙支持剪贴板与单次合计 ≤5 MiB 文件。大文件可用${snapshot.link.largeTransferPathLabel}。"
            } else {
                "当前为蓝牙连接（旧对端未协商小额传输）：点击发送将提示 UNSUPPORTED_FEATURE。"
            }
            snapshot.link.isDirectReady -> "文件与剪贴板优先通过无线直连传输。"
            !snapshot.link.supportsLanTransfer ->
                "当前为局域网连接（对端尚不支持局域网文件与剪贴板传输）：点击发送将提示 UNSUPPORTED_FEATURE。"
            else -> "文件与剪贴板优先通过局域网传输。"
        }

    val hasAudioPanel: Boolean
        get() = snapshot.audio != null

    val canToggleRemoteAudio: Boolean
        get() = snapshot.audio != null &&
            isSimulatedMode &&
            snapshot.hostConnected &&
            snapshot.binding.phase == BindingPhase.BOUND &&
            snapshot.binding.protocolCompatible

    val canControlRemoteVolume: Boolean
        get() = canToggleRemoteAudio && (snapshot.audio?.canSetVolume == true)

    val showRemoteAudioVolumeUnavailableNotice: Boolean
        get() = snapshot.audio != null && !snapshot.audio.canSetVolume

    val linkBadgeText: String
        get() = when {
            !snapshot.binding.protocolCompatible -> "版本不兼容"
            snapshot.link.mode == LinkMode.LAN_FULL -> when {
                snapshot.link.bluetoothStandbyReady && snapshot.link.isDirectReady -> "蓝牙 · 无线直连"
                snapshot.link.bluetoothStandbyReady -> "蓝牙 · 局域网"
                snapshot.link.isDirectReady -> "无线直连全功能"
                snapshot.link.supportsLanTransfer -> "局域网全功能"
                else -> "局域网 (仅通知)"
            }
            snapshot.link.mode == LinkMode.BLUETOOTH_ONLY -> when {
                snapshot.link.direct?.isInFlight == true -> "蓝牙 · 直连建链中"
                snapshot.link.supportsRfcommSmallTransfer -> "仅蓝牙 (≤5 MiB)"
                else -> "仅蓝牙 (仅通知)"
            }
            else -> if (snapshot.link.manuallyDisconnected) "已手动断开" else "未连接"
        }

    val canToggleManualConnection: Boolean
        get() = snapshot.hostConnected &&
            snapshot.binding.phase == BindingPhase.BOUND &&
            snapshot.binding.protocolCompatible

    val isManualConnectionEnabled: Boolean
        get() = !snapshot.link.manuallyDisconnected

    val manualConnectionActionLabel: String
        get() = when {
            snapshot.link.manuallyDisconnected -> "连接"
            snapshot.link.mode != LinkMode.DISCONNECTED -> "断开连接"
            else -> "取消连接"
        }

    val manualConnectionStatusLabel: String
        get() = when {
            snapshot.link.manuallyDisconnected -> "已手动断开"
            snapshot.link.mode == LinkMode.LAN_FULL -> if (snapshot.link.isDirectReady) "无线直连已连接" else "局域网已连接"
            snapshot.link.mode == LinkMode.BLUETOOTH_ONLY -> "蓝牙已连接"
            else -> "等待连接"
        }

    val sourceBadgeText: String
        get() = when {
            isSimulatedMode -> "SIMULATED (模拟模式)"
            snapshot.hostConnected -> "LIVE · 已连接"
            else -> "LIVE · 未接入"
        }

    val isOverwriteInProgressBannerVisible: Boolean
        get() = snapshot.binding.isOverwritePending &&
            snapshot.binding.phase != BindingPhase.BOUND &&
            snapshot.binding.phase != BindingPhase.UNBOUND

    val filteredAppFilters: List<AppFilterEntry>
        get() {
            val q = appFilterSearchQuery.trim().lowercase()
            return snapshot.android.appFilters.filter { entry ->
                val modeMatch = when (appFilterMode) {
                    AppFilterMode.ALL -> true
                    AppFilterMode.ENABLED_ONLY -> entry.enabled
                    AppFilterMode.NO_LAUNCHER -> !entry.hasLauncherIcon
                }
                val queryMatch = q.isEmpty() ||
                    entry.displayName.lowercase().contains(q) ||
                    entry.packageName.lowercase().contains(q)
                modeMatch && queryMatch
            }
        }
}

@OptIn(ExperimentalCoroutinesApi::class)
class PhoneBridgeUiController(
    private val simulatedGateway: AndroidPhoneBridgeGateway? = null,
    private val liveGateway: AndroidPhoneBridgeGateway,
    private val scope: CoroutineScope,
    startInLiveMode: Boolean = simulatedGateway == null
) {
    private val _activeSource = MutableStateFlow(
        if (startInLiveMode || simulatedGateway == null) DataSourceMode.LIVE else DataSourceMode.SIMULATED
    )
    private val _selectedTab = MutableStateFlow(AndroidNavTab.DASHBOARD)
    private val _showOverwriteDialog = MutableStateFlow(false)
    private val _manualAddress = MutableStateFlow(if (_activeSource.value == DataSourceMode.LIVE) "" else "192.168.50.14:49152")
    private var manualCode = TextFieldValue()
    private var usePairingLanFallback = false
    private val _simulatedFileBatchPreset = MutableStateFlow(SimulatedFileBatchPreset.EXACT_5_MIB)
    private val _lastActionFeedback = MutableStateFlow<UiCommandResult?>(null)
    private var feedbackExpiry: Job? = null
    private val _appFilterSearchQuery = MutableStateFlow("")
    private val _appFilterMode = MutableStateFlow(AppFilterMode.ALL)
    private val _transfersExpanded = MutableStateFlow(true)
    private var _lastObservedSnapshot: AndroidUiStateSnapshot? = null
    private val _handledShareKeys = LinkedHashSet<String>()

    private val activeGateway: AndroidPhoneBridgeGateway
        get() = gatewayFor(_activeSource.value)

    private fun gatewayFor(source: DataSourceMode): AndroidPhoneBridgeGateway =
        if (source == DataSourceMode.LIVE) liveGateway else checkNotNull(simulatedGateway)

    private fun activeSnapshotFlowFor(source: DataSourceMode): StateFlow<AndroidUiStateSnapshot> {
        val gw = gatewayFor(source)
        return gw.subscribeDirectV1() ?: gw.state
    }

    private fun currentGatewaySnapshot(): AndroidUiStateSnapshot =
        activeGateway.subscribeDirectV1()?.value ?: activeGateway.state.value

    private val _snapshotFlow: StateFlow<AndroidUiStateSnapshot> = _activeSource
        .flatMapLatest { source -> activeSnapshotFlowFor(source) }
        .stateIn(scope, SharingStarted.Eagerly, currentGatewaySnapshot())

    private val _uiState = MutableStateFlow(
        AndroidDerivedUiState(snapshot = currentGatewaySnapshot())
    )
    val uiState: StateFlow<AndroidDerivedUiState> = _uiState.asStateFlow()

    init {
        _lastObservedSnapshot = currentGatewaySnapshot()
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            _activeSource
                .flatMapLatest { source ->
                    gatewayFor(source).asyncResults
                }
                .collect { result -> recordExternalFeedback(result) }
        }
        _snapshotFlow
            .map { snap -> rebuildDerived(snap) }
            .stateIn(scope, SharingStarted.Eagerly, rebuildDerived(currentGatewaySnapshot()))
            .also {
                _uiState.value = rebuildDerived(currentGatewaySnapshot())
            }
    }

    private fun isFeedbackSnapshotEvent(
        prev: AndroidUiStateSnapshot?,
        snap: AndroidUiStateSnapshot
    ): Boolean {
        if (snap.sourceMode != DataSourceMode.LIVE || snap.lastCommandFeedback.isBlank()) {
            return false
        }
        if (prev == null || prev.sourceMode != DataSourceMode.LIVE) {
            return false
        }
        if (snap.revision == prev.revision) {
            return false
        }
        return snap.lastCommandFeedback != prev.lastCommandFeedback
    }

    private fun classifyAsyncSnapshotFeedback(snap: AndroidUiStateSnapshot): UiCommandResult {
        val msg = snap.lastCommandFeedback
        val errorCode = when {
            !snap.binding.protocolCompatible || msg.contains("不兼容") -> UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE
            msg.contains("没有可用的无线网卡") -> UiErrorCode.DIRECT_NO_ADAPTER
            msg.contains("Wi-Fi 已关闭") || msg.contains("打开 Wi-Fi") -> UiErrorCode.DIRECT_WIFI_OFF
            msg.contains("Legacy AP") -> UiErrorCode.DIRECT_LEGACY_UNSUPPORTED
            msg.contains("资源正被占用") -> UiErrorCode.DIRECT_BUSY
            msg.contains("连接已过期") -> UiErrorCode.DIRECT_EXPIRED
            msg.contains("已取消无线直连") -> UiErrorCode.DIRECT_JOIN_DECLINED
            msg.contains("可能已取消或网络不可用") -> UiErrorCode.DIRECT_JOIN_UNAVAILABLE
            msg.contains("超过 5 MiB") || msg.contains("超过 5 MB") -> UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED
            msg.contains("剪贴板为空") -> UiErrorCode.CLIPBOARD_EMPTY
            msg.contains("格式不支持") -> UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT
            msg.contains("被占用") -> UiErrorCode.CLIPBOARD_BUSY
            msg.contains("空间不足") -> UiErrorCode.NO_SPACE
            msg.contains("校验不匹配") -> UiErrorCode.HASH_MISMATCH
            msg.contains("发生变化") -> UiErrorCode.SOURCE_CHANGED
            msg.contains("重新选择文件") -> UiErrorCode.SOURCE_RESELECT_REQUIRED
            msg.contains("缺少授权") || msg.contains("完成授权") -> UiErrorCode.PERMISSION_REQUIRED
            msg.contains("未发现设备") || msg.contains("无法连接") || msg.contains("设备未连接") -> UiErrorCode.LINK_UNAVAILABLE
            msg.contains("次数已用完") -> UiErrorCode.PAIRING_ATTEMPTS_EXCEEDED
            msg.contains("配对码错误") -> UiErrorCode.INVALID_PAIRING_CODE
            msg.contains("绑定已更新") || msg.contains("已过期") || msg.contains("不匹配") || msg.contains("未用于新绑定") || msg.contains("身份核验失败") ->
                UiErrorCode.SESSION_MISMATCH
            msg.contains("格式无效") -> UiErrorCode.INVALID_FRAME
            msg.contains("尚不支持") -> UiErrorCode.UNSUPPORTED_FEATURE
            msg.contains("失败") || msg.contains("无法") || msg.contains("未能") || msg.contains("尚未确认") ->
                UiErrorCode.PLATFORM_ERROR
            else -> UiErrorCode.NONE
        }
        return if (errorCode != UiErrorCode.NONE) {
            UiCommandResult.fail(errorCode, msg)
        } else {
            UiCommandResult.ok("async-gateway", msg)
        }
    }

    private fun rebuildDerived(rawSnap: AndroidUiStateSnapshot): AndroidDerivedUiState {
        val directPhase = rawSnap.link.direct?.phase
        val snap = if (rawSnap.transfers.isEmpty()) {
            rawSnap
        } else {
            rawSnap.copy(
                transfers = rawSnap.transfers.map { tx ->
                    if (tx.directLinkPhase == directPhase) tx else tx.copy(directLinkPhase = directPhase)
                }
            )
        }
        if (snap.sourceMode == DataSourceMode.LIVE &&
            _manualAddress.value.isBlank() &&
            snap.binding.lanCandidates.isNotEmpty()
        ) {
            _manualAddress.value = snap.binding.lanCandidates.first()
        }
        val prev = _lastObservedSnapshot
        if (snap.sourceMode == DataSourceMode.LIVE &&
            (!snap.hostConnected || snap.binding.phase != prev?.binding?.phase)) {
            usePairingLanFallback = false
            manualCode = TextFieldValue()
        }
        if (isFeedbackSnapshotEvent(prev, snap)) {
            if (_lastActionFeedback.value?.userMessage != snap.lastCommandFeedback) {
                setFeedback(classifyAsyncSnapshotFeedback(snap))
            }
        }
        _lastObservedSnapshot = snap
        return AndroidDerivedUiState(
            snapshot = snap,
            selectedTab = _selectedTab.value,
            showOverwriteConfirmDialog = _showOverwriteDialog.value,
            manualAddressInput = _manualAddress.value,
            manualCode = manualCode,
            usePairingLanFallback = usePairingLanFallback,
            simulatedFileBatchPreset = _simulatedFileBatchPreset.value,
            lastActionFeedback = _lastActionFeedback.value,
            appFilterSearchQuery = _appFilterSearchQuery.value,
            appFilterMode = _appFilterMode.value,
            transfersExpanded = _transfersExpanded.value
        ).also { _uiState.value = it }
    }

    fun recordExternalFeedback(result: UiCommandResult) {
        setFeedback(result)
        refreshNow()
    }

    private fun setFeedback(result: UiCommandResult?) {
        feedbackExpiry?.cancel()
        _lastActionFeedback.value = result
        feedbackExpiry = if (result == null || result.userMessage.isBlank()) null else scope.launch {
            delay(if (result.accepted) 4500L else 8000L)
            _lastActionFeedback.value = null
            refreshNow()
        }
    }

    private fun refreshNow() {
        rebuildDerived(currentGatewaySnapshot())
    }

    private fun recordAction(res: UiCommandResult): UiCommandResult {
        setFeedback(res)
        refreshNow()
        return res
    }

    fun dismissOperationFeedback() {
        setFeedback(null)
        refreshNow()
    }

    fun setSimulatedFileBatchPreset(preset: SimulatedFileBatchPreset) {
        _simulatedFileBatchPreset.value = preset
        setFeedback(null)
        refreshNow()
    }

    fun pickSimulatedFiles(): UiCommandResult {
        val sizes = when (_simulatedFileBatchPreset.value) {
            SimulatedFileBatchPreset.EXACT_5_MIB -> listOf<Long?>(2_621_440L, 2_621_440L)
            SimulatedFileBatchPreset.OVER_5_MIB_BY_1B -> listOf<Long?>(2_621_440L, 2_621_441L)
        }
        return sendFiles(
            sourceRefs = listOf("content://example.files/photo_a.jpg", "content://example.files/photo_b.jpg"),
            knownSizesBytes = sizes
        )
    }

    fun switchDataSource(mode: DataSourceMode) {
        if (mode == DataSourceMode.SIMULATED && simulatedGateway == null) return
        if (mode == _activeSource.value) return
        if (currentGatewaySnapshot().binding.phase in listOf(BindingPhase.PAIRING_QR, BindingPhase.PAIRING_MANUAL)) {
            activeGateway.cancelPairing()
        }
        _activeSource.value = mode
        _showOverwriteDialog.value = false
        _simulatedFileBatchPreset.value = SimulatedFileBatchPreset.EXACT_5_MIB
        setFeedback(null)
        _handledShareKeys.clear()
        _lastObservedSnapshot = currentGatewaySnapshot()
        usePairingLanFallback = false
        if (mode == DataSourceMode.LIVE) {
            _manualAddress.value = ""
            manualCode = TextFieldValue()
        } else {
            _manualAddress.value = "192.168.50.14:49152"
            manualCode = TextFieldValue()
        }
        refreshNow()
    }

    fun selectTab(tab: AndroidNavTab) {
        _selectedTab.value = tab
        refreshNow()
    }

    fun updateManualAddress(value: String) {
        _manualAddress.value = value
        refreshNow()
    }

    fun selectLanCandidate(address: String) {
        _manualAddress.value = address
        refreshNow()
    }

    fun updateManualCode(value: String) = updateManualCode(TextFieldValue(value, TextRange(value.length)))

    fun updateManualCode(value: TextFieldValue) {
        val digits = value.text.filter { it in '0'..'9' }
        if (digits.length > 8) return
        fun digitRange(range: TextRange) = TextRange(
            value.text.take(range.start).count { it in '0'..'9' },
            value.text.take(range.end).count { it in '0'..'9' }
        )
        manualCode = if (digits == value.text) value else TextFieldValue(
            text = digits,
            selection = digitRange(value.selection),
            composition = value.composition?.let(::digitRange)?.takeUnless { it.collapsed }
        )
        refreshNow()
    }

    fun updateAppFilterSearch(query: String) {
        _appFilterSearchQuery.value = query
        refreshNow()
    }

    fun selectAppFilterMode(mode: AppFilterMode) {
        _appFilterMode.value = mode
        refreshNow()
    }

    fun toggleTransfersExpanded() {
        _transfersExpanded.value = !_transfersExpanded.value
        refreshNow()
    }

    fun setTransfersExpanded(expanded: Boolean) {
        if (_transfersExpanded.value == expanded) return
        _transfersExpanded.value = expanded
        refreshNow()
    }

    fun applyScenario(scenario: AndroidPrototypeScenario): UiCommandResult {
        if (_activeSource.value != DataSourceMode.SIMULATED) {
            switchDataSource(DataSourceMode.SIMULATED)
        }
        _showOverwriteDialog.value = false
        _simulatedFileBatchPreset.value = SimulatedFileBatchPreset.EXACT_5_MIB
        setFeedback(null)
        val res = activeGateway.applyScenario(scenario)
        _selectedTab.value = when (scenario) {
            AndroidPrototypeScenario.UNBOUND_PAIRING_QR -> AndroidNavTab.PAIRING
            AndroidPrototypeScenario.PERMISSION_DENIED_DEGRADED -> AndroidNavTab.PERMISSIONS
            AndroidPrototypeScenario.NO_FOCUS_OTP_SEND_DEMO -> AndroidNavTab.NOTIFICATIONS
            else -> AndroidNavTab.DASHBOARD
        }
        refreshNow()
        return res
    }

    fun setSimulatedClipboardMode(mode: SimulatedClipboardMode): UiCommandResult {
        val res = activeGateway.setSimulatedClipboardMode(mode)
        setFeedback(null)
        refreshNow()
        return res
    }

    fun simulateLinkDrop(): UiCommandResult {
        return recordAction(activeGateway.simulateLinkDrop())
    }

    fun requestStartQrPairing(): UiCommandResult {
        val currentBinding = currentGatewaySnapshot().binding
        if (currentBinding.phase == BindingPhase.BOUND) {
            _showOverwriteDialog.value = true
            _selectedTab.value = AndroidNavTab.PAIRING
            refreshNow()
            return UiCommandResult.ok("overwrite-prompt", "请确认是否覆盖当前已绑定的电脑。")
        }
        val res = activeGateway.startQrPairing(overwriteExisting = currentBinding.isOverwritePending)
        _selectedTab.value = AndroidNavTab.PAIRING
        return recordAction(res)
    }

    fun requestStartManualPairing(): UiCommandResult {
        val currentBinding = currentGatewaySnapshot().binding
        if (currentBinding.phase == BindingPhase.BOUND) {
            _showOverwriteDialog.value = true
            _selectedTab.value = AndroidNavTab.PAIRING
            refreshNow()
            return UiCommandResult.ok("overwrite-prompt", "请确认是否覆盖当前已绑定的电脑。")
        }
        val res = activeGateway.startManualPairing(overwriteExisting = currentBinding.isOverwritePending)
        _selectedTab.value = AndroidNavTab.PAIRING
        return recordAction(res)
    }

    fun confirmOverwriteQr(): UiCommandResult {
        _showOverwriteDialog.value = false
        return recordAction(activeGateway.startQrPairing(overwriteExisting = true))
    }

    fun confirmOverwriteManual(): UiCommandResult {
        _showOverwriteDialog.value = false
        return recordAction(activeGateway.startManualPairing(overwriteExisting = true))
    }

    fun dismissOverwriteDialog() {
        _showOverwriteDialog.value = false
        refreshNow()
    }

    fun simulateCameraDenied(): UiCommandResult {
        return recordAction(activeGateway.simulateCameraDeniedFallback())
    }

    /**
     * Handles real or simulated camera permission denial during QR pairing:
     * falls back smoothly to 8-digit manual pairing while preserving overwriteExisting
     * and surfacing canonical PERMISSION_REQUIRED feedback.
     */
    fun handleCameraPermissionDenied(): UiCommandResult {
        if (_activeSource.value == DataSourceMode.SIMULATED) {
            return simulateCameraDenied()
        }
        val overwrite = currentGatewaySnapshot().binding.isOverwritePending
        val res = activeGateway.startManualPairing(overwriteExisting = overwrite)
        _selectedTab.value = AndroidNavTab.PAIRING
        return if (res.accepted) {
            recordAction(
                UiCommandResult.fail(
                    UiErrorCode.PERMISSION_REQUIRED,
                    "相机权限未授予。请在电脑上开启八位配对码，再选择蓝牙电脑。"
                )
            )
        } else {
            recordAction(res)
        }
    }

    fun completeSimulatedQrScan(): UiCommandResult {
        return recordAction(activeGateway.completeSimulatedQrScan())
    }

    fun submitQrPairing(qrPayload: String): UiCommandResult {
        val binding = currentGatewaySnapshot().binding
        val bluetoothRef = binding.selectedBluetoothDeviceRef?.takeUnless { usePairingLanFallback }
        if (_activeSource.value == DataSourceMode.LIVE && activeGateway.subscribeDirectV1() != null &&
            bluetoothRef == null && !usePairingLanFallback) {
            return recordAction(UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "请选择蓝牙电脑，或使用局域网扫码。"))
        }
        return recordAction(activeGateway.submitQrPairing(qrPayload, bluetoothRef))
    }

    fun selectPairingBluetoothDevice(): UiCommandResult =
        recordAction(activeGateway.selectPairingBluetoothDevice())

    fun setPairingLanFallback(enabled: Boolean) {
        if (enabled == usePairingLanFallback) return
        if (enabled) {
            // Starting the same mode invalidates the selector and any late callback in the host.
            val binding = currentGatewaySnapshot().binding
            val result = when (binding.phase) {
                BindingPhase.PAIRING_QR -> activeGateway.startQrPairing(binding.isOverwritePending)
                BindingPhase.PAIRING_MANUAL -> activeGateway.startManualPairing(binding.isOverwritePending)
                else -> return
            }
            if (!result.accepted) {
                recordAction(result)
                return
            }
        }
        usePairingLanFallback = enabled
        setFeedback(null)
        refreshNow()
    }

    fun submitManualPairing(): UiCommandResult {
        val code = manualCode.text
        if (!code.isEightDigitPairingCode()) {
            return recordAction(UiCommandResult.fail(UiErrorCode.INVALID_PAIRING_CODE, "请输入八位数字配对码。"))
        }
        val bluetoothRef = currentGatewaySnapshot().binding.selectedBluetoothDeviceRef
            ?.takeUnless { usePairingLanFallback }
        val address = _manualAddress.value.trim().takeIf {
            bluetoothRef == null && it.isNotEmpty() && (_activeSource.value == DataSourceMode.SIMULATED || usePairingLanFallback)
        }
        if (bluetoothRef == null && address == null) {
            return recordAction(UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "请选择蓝牙电脑，或输入局域网配对地址。"))
        }
        return recordAction(activeGateway.submitManualPairing(code, bluetoothRef, address))
    }

    fun cancelPairing(): UiCommandResult {
        _showOverwriteDialog.value = false
        return recordAction(activeGateway.cancelPairing())
    }

    fun completeBluetoothAndCompanionSteps(): UiCommandResult {
        return recordAction(activeGateway.completeBluetoothAndCompanionSteps())
    }

    fun unbindDevice(): UiCommandResult {
        _showOverwriteDialog.value = false
        _handledShareKeys.clear()
        return recordAction(activeGateway.unbindDevice())
    }

    fun openPermissionEntry(key: PermissionKey): UiCommandResult {
        return recordAction(activeGateway.openPermissionEntry(key))
    }

    fun sendFiles(sourceRefs: List<String>, knownSizesBytes: List<Long?> = emptyList()): UiCommandResult {
        val dedupedRefs = deduplicatePreservingOrder(sourceRefs)
        if (dedupedRefs.isEmpty()) {
            return recordAction(UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "未选择有效文件。"))
        }
        val alignedSizes = if (knownSizesBytes.size == dedupedRefs.size) knownSizesBytes else emptyList()
        return recordAction(activeGateway.sendFiles(dedupedRefs, alignedSizes))
    }

    /**
     * Captures the active source mode and binding generation before launching the system document picker
     * (contracts/ui/README.md §M2 LIVE 入口、队列和收件卡片).
     */
    fun capturePickerBindingToken(): Pair<DataSourceMode, String>? {
        val snap = currentGatewaySnapshot()
        if (snap.binding.phase != BindingPhase.BOUND || snap.binding.bindingId.isEmpty()) {
            return null
        }
        return snap.sourceMode to snap.binding.bindingId
    }

    /**
     * Submits files returned by the system document picker after re-validating source mode and bindingId.
     */
    fun submitPickedFiles(
        sourceRefs: List<String>,
        capturedMode: DataSourceMode,
        capturedBindingId: String?
    ): UiCommandResult {
        val snap = currentGatewaySnapshot()
        if (snap.sourceMode != capturedMode ||
            snap.binding.phase != BindingPhase.BOUND ||
            capturedBindingId.isNullOrEmpty() ||
            snap.binding.bindingId != capturedBindingId
        ) {
            return recordAction(
                UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "设备连接或绑定已变化，请重新选择文件。")
            )
        }
        return sendFiles(sourceRefs)
    }

    /**
     * Submits an explicit Android system share intent (ACTION_SEND / ACTION_SEND_MULTIPLE) as a single
     * SEND_FILES(sourceRefs) batch, preserving selection order with URI deduplication and guarding against
     * duplicate submission across configuration changes via [shareKey].
     */
    fun submitSharedSources(shareKey: String, sourceRefs: List<String>): UiCommandResult {
        if (shareKey.isNotBlank() && !_handledShareKeys.add(shareKey)) {
            return UiCommandResult.ok("share-dedup", "该次系统分享已提交，无需重复发送。")
        }
        if (_handledShareKeys.size > 64) {
            val oldest = _handledShareKeys.firstOrNull()
            if (oldest != null) _handledShareKeys.remove(oldest)
        }
        _selectedTab.value = AndroidNavTab.DASHBOARD
        return sendFiles(sourceRefs)
    }

    private fun deduplicatePreservingOrder(sourceRefs: List<String>): List<String> {
        val seen = LinkedHashSet<String>()
        for (ref in sourceRefs) {
            val trimmed = ref.trim()
            if (trimmed.isNotEmpty()) {
                seen.add(trimmed)
            }
        }
        return seen.toList()
    }

    fun sendCurrentClipboard(): UiCommandResult {
        return recordAction(activeGateway.sendCurrentClipboard())
    }

    fun togglePause(tx: TransferState) = recordAction(activeGateway.pauseTransfer(tx.id, !tx.userPaused))

    fun cancelTransfer(transferId: String): UiCommandResult {
        return recordAction(activeGateway.cancelTransfer(transferId))
    }

    fun deleteTransferRecord(transferId: String): UiCommandResult {
        return recordAction(activeGateway.deleteTransferRecord(transferId))
    }

    fun openReceivedFile(transferId: String): UiCommandResult {
        return recordAction(activeGateway.openReceivedFile(transferId))
    }

    fun openReceivedFolder(transferId: String): UiCommandResult {
        return recordAction(activeGateway.openReceivedFolder(transferId))
    }

    fun setForwarding(enabled: Boolean) = recordAction(activeGateway.setForwarding(enabled))
    fun setBluetoothBackup(enabled: Boolean) = recordAction(activeGateway.setBluetoothBackup(enabled))

    fun setSuppressWhenScreenUnlocked(enabled: Boolean): UiCommandResult {
        return recordAction(activeGateway.setSuppressWhenScreenUnlocked(enabled))
    }

    fun toggleAppFilter(packageName: String, enabled: Boolean): UiCommandResult {
        return recordAction(activeGateway.toggleAppFilter(packageName, enabled))
    }

    fun setAppFiltersBatch(preset: AppFilterPreset): UiCommandResult =
        recordAction(activeGateway.setAppFiltersBatch(preset))

    fun sendSyntheticNotification(kind: SyntheticSendKind): UiCommandResult {
        return recordAction(activeGateway.sendSyntheticNotification(kind))
    }

    fun setRemoteAudioEnabled(enabled: Boolean): UiCommandResult {
        return recordAction(activeGateway.setRemoteAudioEnabled(enabled))
    }

    fun setRemoteAudioVolume(volumePercent: Int): UiCommandResult {
        return recordAction(activeGateway.setRemoteAudioVolume(volumePercent))
    }

    fun setRemoteAudioMuted(muted: Boolean): UiCommandResult {
        return recordAction(activeGateway.setRemoteAudioMuted(muted))
    }

    fun setWifiDirectEnabled(enabled: Boolean): UiCommandResult {
        val result = activeGateway.setWifiDirectEnabled(enabled)
        if (!enabled || !result.accepted) return recordAction(result)
        setFeedback(null)
        refreshNow()
        return result
    }

    fun triggerWifiDirectPrimaryAction(): UiCommandResult {
        val d = currentGatewaySnapshot().link.direct
        val shouldEnable = d == null || !d.isActiveOrConnecting
        return setWifiDirectEnabled(shouldEnable)
    }

    fun setConnectionEnabled(enabled: Boolean): UiCommandResult {
        return recordAction(activeGateway.setConnectionEnabled(enabled))
    }

    fun toggleManualConnection(): UiCommandResult {
        val shouldEnable = currentGatewaySnapshot().link.manuallyDisconnected
        return setConnectionEnabled(shouldEnable)
    }

}
