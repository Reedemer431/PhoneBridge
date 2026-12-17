package com.phonebridge.feature.ui.data

import com.phonebridge.feature.ui.contracts.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.util.UUID

/**
 * Deterministic M0-G Android simulator aligned with contracts/ui/ui-v1.schema.json and Plan B.
 * Never puts raw OTP strings into state snapshots or redacted telemetry.
 */
class SimulatedAndroidGateway : AndroidPhoneBridgeGateway {

    companion object {
        const val EXPECTED_SIMULATED_PAIRING_CODE = "48291073"
        const val MAX_RECENT_SUMMARIES = 30
        private const val DEMO_SENDER_EPOCH = "11111111-2222-4333-8444-555555555555"
        private const val DEMO_RECEIVER_EPOCH = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"
    }

    private var revision = 1L
    private var opCounter = 0
    private var seqCounter = 40L
    private var lastMessageId: String = ""
    private var lastSeq: Long = 0L
    private var modeBeforeManualDisconnect: LinkMode = LinkMode.LAN_FULL

    private val _directState = MutableStateFlow(
        buildScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL).copy(revision = revision)
    )
    private val _legacyState = MutableStateFlow(projectLegacyV1(_directState.value))

    override val state: StateFlow<AndroidUiStateSnapshot> = _legacyState.asStateFlow()

    override fun subscribeDirectV1(): StateFlow<AndroidUiStateSnapshot> = _directState.asStateFlow()

    private fun projectLegacyV1(source: AndroidUiStateSnapshot): AndroidUiStateSnapshot {
        val omitPeer = source.link.direct?.phase == WifiDirectPhase.READY
        val filteredCaps = source.link.activeCapabilities.filterNot {
            it == AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP
        }
        return source.copy(
            link = source.link.copy(
                direct = null,
                activeCapabilities = filteredCaps,
                peerAddress = if (omitPeer) "" else source.link.peerAddress
            )
        )
    }

    private fun publishFullSnapshot(next: AndroidUiStateSnapshot) {
        _directState.value = next
        _legacyState.value = projectLegacyV1(next)
    }

    private fun updateState(transform: (AndroidUiStateSnapshot) -> AndroidUiStateSnapshot) {
        revision += 1L
        val next = transform(_directState.value).copy(revision = revision)
        publishFullSnapshot(next)
    }

    override fun applyScenario(scenario: AndroidPrototypeScenario): UiCommandResult {
        lastMessageId = ""
        lastSeq = 0L
        revision += 1L
        publishFullSnapshot(buildScenario(scenario).copy(revision = revision))
        return UiCommandResult.ok(nextOp("scenario"), "已切换模拟场景：$scenario")
    }

    override fun setSimulatedClipboardMode(mode: SimulatedClipboardMode): UiCommandResult {
        val msg = "已设置模拟剪贴板状态：$mode"
        updateState { it.copy(simulatedClipboardMode = mode, lastCommandFeedback = msg) }
        return UiCommandResult.ok(nextOp("clip-mode"), msg)
    }

    override fun simulateLinkDrop(): UiCommandResult {
        val msg = "已模拟链路断开（在途文件转入 PAUSED_DISCONNECTED + LINK_UNAVAILABLE）。"
        updateState { snap ->
            val updatedTransfers = snap.transfers.map { tx ->
                when (tx.phase) {
                    TransferPhase.QUEUED,
                    TransferPhase.IN_PROGRESS,
                    TransferPhase.PAUSED_BLUETOOTH_ONLY -> if (tx.isClipboard) {
                        tx.copy(
                            phase = TransferPhase.FAILED,
                            canCancel = false,
                            reason = UiErrorCode.LINK_UNAVAILABLE
                        )
                    } else {
                        tx.copy(
                            phase = TransferPhase.PAUSED_DISCONNECTED,
                            reason = UiErrorCode.LINK_UNAVAILABLE
                        )
                    }
                    else -> tx
                }
            }
            val nextDirect = snap.link.direct?.let { d ->
                if (d.isActiveOrConnecting) {
                    d.copy(phase = WifiDirectPhase.FAILED, errorCode = UiErrorCode.LINK_UNAVAILABLE)
                } else {
                    d
                }
            }
            snap.copy(
                link = snap.link.copy(
                    mode = LinkMode.DISCONNECTED,
                    direct = nextDirect,
                    activeCapabilities = emptyList(),
                    bluetoothStandbyReady = false,
                    peerAddress = ""
                ),
                transfers = updatedTransfers,
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("drop-link"), msg)
    }

    override fun setConnectionEnabled(enabled: Boolean): UiCommandResult {
        val current = _directState.value
        if (!current.binding.protocolCompatible) {
            return UiCommandResult.fail(UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE, "协议主版本不兼容。")
        }
        if (current.binding.phase != BindingPhase.BOUND) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定电脑，无法操作连接状态。")
        }
        if (!enabled) {
            if (current.link.mode != LinkMode.DISCONNECTED) {
                modeBeforeManualDisconnect = current.link.mode
            }
            val msg = "已手动断开连接（保留绑定，已暂停自动重连与音频）。"
            updateState { snap ->
                val updatedTransfers = snap.transfers.map { tx ->
                    when (tx.phase) {
                        TransferPhase.QUEUED,
                        TransferPhase.IN_PROGRESS,
                        TransferPhase.PAUSED_BLUETOOTH_ONLY -> if (tx.isClipboard) {
                            tx.copy(phase = TransferPhase.FAILED, canCancel = false, reason = UiErrorCode.LINK_UNAVAILABLE)
                        } else {
                            tx.copy(phase = TransferPhase.PAUSED_DISCONNECTED, reason = UiErrorCode.LINK_UNAVAILABLE)
                        }
                        else -> tx
                    }
                }
                val nextDirect = snap.link.direct?.copy(phase = WifiDirectPhase.OFF, errorCode = UiErrorCode.NONE)
                val nextAudio = snap.audio?.copy(actual = AudioActualState.OFF, canSetVolume = false)
                snap.copy(
                    link = snap.link.copy(
                        mode = LinkMode.DISCONNECTED,
                        manuallyDisconnected = true,
                        direct = nextDirect,
                        activeCapabilities = emptyList(),
                        bluetoothStandbyReady = false,
                        peerAddress = ""
                    ),
                    transfers = updatedTransfers,
                    audio = nextAudio,
                    lastCommandFeedback = msg
                )
            }
            return UiCommandResult.ok(nextOp("conn-off"), msg)
        }

        val targetMode = if (modeBeforeManualDisconnect == LinkMode.BLUETOOTH_ONLY) {
            LinkMode.BLUETOOTH_ONLY
        } else {
            LinkMode.LAN_FULL
        }
        val msg = "已重新连接已绑定的电脑。"
        updateState { snap ->
            val resumedTransfers = snap.transfers.map { tx ->
                if (tx.phase == TransferPhase.PAUSED_DISCONNECTED) {
                    if (targetMode == LinkMode.BLUETOOTH_ONLY &&
                        !tx.isClipboard &&
                        (tx.totalBytes == null || tx.totalBytes > AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES)
                    ) {
                        tx.copy(phase = TransferPhase.PAUSED_BLUETOOTH_ONLY, reason = UiErrorCode.LAN_REQUIRED)
                    } else {
                        tx.copy(phase = TransferPhase.IN_PROGRESS, reason = UiErrorCode.NONE)
                    }
                } else {
                    tx
                }
            }
            val caps = if (targetMode == LinkMode.BLUETOOTH_ONLY) {
                listOf(
                    AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                    AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER,
                    AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP
                )
            } else {
                listOf(
                    AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                    AndroidUiProtocolConstants.CAPABILITY_LAN_TRANSFER,
                    AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER
                )
            }
            val nextAudio = snap.audio?.let { a ->
                a.copy(
                    actual = if (a.desiredEnabled) AudioActualState.PLAYING_READY else AudioActualState.OFF,
                    canSetVolume = a.desiredEnabled && snap.activeScenario != AndroidPrototypeScenario.AUDIO_VOLUME_UNAVAILABLE
                )
            }
            snap.copy(
                link = snap.link.copy(
                    mode = targetMode,
                    manuallyDisconnected = false,
                    activeCapabilities = caps,
                    bluetoothStandbyReady = targetMode == LinkMode.LAN_FULL,
                    peerAddress = if (targetMode == LinkMode.BLUETOOTH_ONLY) "BT-RFCOMM" else "192.168.50.14:49152"
                ),
                transfers = resumedTransfers,
                audio = nextAudio,
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("conn-on"), msg)
    }

    override fun startQrPairing(overwriteExisting: Boolean): UiCommandResult {
        val current = _directState.value
        if (current.binding.phase == BindingPhase.BOUND && !overwriteExisting) {
            return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "当前已绑定唯一电脑，请先确认覆盖旧绑定。")
        }
        val hasCamera = current.permissions.isGranted(PermissionKey.CAMERA)
        val nextPhase = if (hasCamera) BindingPhase.PAIRING_QR else BindingPhase.PAIRING_MANUAL
        val msg = if (hasCamera) {
            "已打开离线扫码入口（私钥留在本机 Android Keystore）。"
        } else {
            "相机权限未授权（PERMISSION_REQUIRED），已切换 8 位配对码手输兜底。"
        }
        updateState {
            it.copy(
                binding = it.binding.copy(
                    phase = nextPhase,
                    isOverwritePending = overwriteExisting,
                    remainingManualAttempts = 5,
                    lanCandidates = listOf("192.168.50.14:49152")
                ),
                lastCommandFeedback = msg
            )
        }
        return if (hasCamera) {
            UiCommandResult.ok(nextOp("pair-qr"), msg)
        } else {
            UiCommandResult.fail(UiErrorCode.PERMISSION_REQUIRED, msg)
        }
    }

    override fun startManualPairing(overwriteExisting: Boolean): UiCommandResult {
        val current = _directState.value
        if (current.binding.phase == BindingPhase.BOUND && !overwriteExisting) {
            return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "当前已绑定唯一电脑，请先确认覆盖旧绑定。")
        }
        val msg = "已进入手输 8 位配对码入口（支持局域网或已配对蓝牙 RFCOMM）。"
        updateState {
            it.copy(
                binding = it.binding.copy(
                    phase = BindingPhase.PAIRING_MANUAL,
                    isOverwritePending = overwriteExisting,
                    remainingManualAttempts = 5,
                    lanCandidates = listOf("192.168.50.14:49152")
                ),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("pair-manual"), msg)
    }

    override fun simulateCameraDeniedFallback(): UiCommandResult {
        val current = _directState.value
        val updatedPerms = buildPermissions(
            notificationAccess = current.permissions.isGranted(PermissionKey.NOTIFICATION_ACCESS),
            localNetwork = current.permissions.isGranted(PermissionKey.LOCAL_NETWORK),
            bluetoothNearby = current.permissions.isGranted(PermissionKey.BLUETOOTH_NEARBY),
            foregroundNotice = current.permissions.isGranted(PermissionKey.FOREGROUND_NOTIFICATION),
            batteryIgnored = current.permissions.isGranted(PermissionKey.BATTERY_OPTIMIZATION),
            smsGranted = current.permissions.isGranted(PermissionKey.SMS),
            cameraGranted = false,
            otpVisibility = current.permissions.otpVisibility ?: OtpVisibilityMode.TIMELY
        )
        // Per contracts/ui/README.md: camera denied maps to canonical PERMISSION_REQUIRED + manual entry
        val msg = "相机权限被拒绝（PERMISSION_REQUIRED），已无阻塞切换至 8 位配对码手输入口。"
        updateState {
            it.copy(
                permissions = updatedPerms,
                binding = it.binding.copy(
                    phase = BindingPhase.PAIRING_MANUAL,
                    remainingManualAttempts = 5
                ),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.fail(UiErrorCode.PERMISSION_REQUIRED, msg)
    }

    override fun completeSimulatedQrScan(): UiCommandResult {
        if (_directState.value.binding.phase != BindingPhase.PAIRING_QR) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "当前未处于扫码配对阶段。")
        }
        return submitQrPairing("pb://v1?session=sim-qr&fp=A1B2-C3D4&host=192.168.50.14:49152")
    }

    override fun submitQrPairing(qrPayload: String): UiCommandResult {
        if (_directState.value.binding.phase != BindingPhase.PAIRING_QR) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "当前未处于扫码配对阶段。")
        }
        val trimmed = qrPayload.trim()
        if (trimmed.isEmpty()) {
            val msg = "二维码内容无效或为空，请重新对准电脑端配对二维码。"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, msg)
        }
        if (trimmed.contains("expired", ignoreCase = true)) {
            val msg = "配对窗口已过期或凭据已失效（SESSION_MISMATCH），请在电脑端刷新二维码。"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, msg)
        }
        return commitSimulatedBinding("已通过离线扫码校验 PC 指纹并提交 1 对 1 唯一绑定（旧绑定与历史已清空）。")
    }

    override fun submitManualPairing(address: String, eightDigitCode: String): UiCommandResult {
        val current = _directState.value
        if (current.binding.phase != BindingPhase.PAIRING_MANUAL) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "当前未处于手输配对阶段。")
        }
        if (current.binding.remainingManualAttempts <= 0) {
            val msg = "配对码连续错误已达 5 次上限，请在电脑端刷新配对窗口。"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.PAIRING_ATTEMPTS_EXCEEDED, msg)
        }
        val normalized = eightDigitCode.replace(" ", "").replace("-", "")
        if (normalized.length != 8 || !normalized.all { it.isDigit() }) {
            val msg = "请输入完整的 8 位数字配对码。"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, msg)
        }
        if (normalized != EXPECTED_SIMULATED_PAIRING_CODE) {
            val left = (current.binding.remainingManualAttempts - 1).coerceAtLeast(0)
            val exhausted = left == 0
            val msg = if (exhausted) {
                "配对码连续错误已达 5 次上限，当前配对窗口已失效，请在电脑端刷新。"
            } else {
                "配对码校验失败（剩余可尝试次数：$left / 5）。"
            }
            updateState {
                it.copy(
                    binding = it.binding.copy(remainingManualAttempts = left),
                    lastCommandFeedback = msg
                )
            }
            return UiCommandResult.fail(
                if (exhausted) UiErrorCode.PAIRING_ATTEMPTS_EXCEEDED else UiErrorCode.INVALID_PAIRING_CODE,
                msg
            )
        }
        return commitSimulatedBinding("已通过 SPAKE2 双向确认并提交绑定（地址：${address.ifBlank { "RFCOMM" }}）。")
    }

    override fun cancelPairing(): UiCommandResult {
        val current = _directState.value
        val restoredPhase = if (current.binding.bindingId.isNotEmpty()) BindingPhase.BOUND else BindingPhase.UNBOUND
        val msg = if (restoredPhase == BindingPhase.BOUND) "已取消更换电脑，继续保留原绑定。" else "已取消配对。"
        updateState {
            it.copy(
                binding = it.binding.copy(
                    phase = restoredPhase,
                    isOverwritePending = false,
                    lanCandidates = emptyList()
                ),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("pair-cancel"), msg)
    }

    override fun completeBluetoothAndCompanionSteps(): UiCommandResult {
        if (_directState.value.binding.phase != BindingPhase.BOUND) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "请先完成扫码或手输绑定。")
        }
        val msg = "已完成 CDM 伴侣关联、系统蓝牙配对及 RFCOMM 应用身份挑战。"
        updateState {
            it.copy(
                binding = it.binding.copy(
                    companionAssociated = true,
                    bluetoothPaired = true,
                    rfcommIdentityVerified = true
                ),
                link = it.link.copy(bluetoothStandbyReady = true),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("bt-cdm"), msg)
    }

    override fun unbindDevice(): UiCommandResult {
        lastMessageId = ""
        lastSeq = 0L
        val unbound = buildScenario(AndroidPrototypeScenario.UNBOUND_PAIRING_QR)
        revision += 1L
        val msg = "已解除电脑绑定并清空内存待发队列与去重状态。"
        publishFullSnapshot(
            unbound.copy(
                revision = revision,
                binding = unbound.binding.copy(phase = BindingPhase.UNBOUND, lanCandidates = emptyList()),
                link = unbound.link.copy(direct = null),
                lastCommandFeedback = msg
            )
        )
        return UiCommandResult.ok(nextOp("unbind"), msg)
    }

    override fun setWifiDirectEnabled(enabled: Boolean): UiCommandResult {
        val current = _directState.value
        if (current.binding.phase != BindingPhase.BOUND) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定电脑，无法操作无线直连。")
        }
        if (!current.binding.protocolCompatible) {
            return UiCommandResult.fail(UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE, "协议主版本不兼容。")
        }
        val curDirect = current.link.direct ?: WifiDirectState()

        if (!enabled) {
            val wasDirectLan = curDirect.phase == WifiDirectPhase.READY
            val msg = "无线直连已关闭（会话内临时凭据与网络请求已释放）。"
            updateState { snap ->
                val updatedTransfers = if (wasDirectLan) {
                    snap.transfers.map { tx ->
                        if (!tx.isClipboard &&
                            (tx.phase == TransferPhase.QUEUED || tx.phase == TransferPhase.IN_PROGRESS) &&
                            (tx.totalBytes == null || tx.totalBytes > AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES)
                        ) {
                            tx.copy(phase = TransferPhase.PAUSED_BLUETOOTH_ONLY, reason = UiErrorCode.LAN_REQUIRED)
                        } else {
                            tx
                        }
                    }
                } else {
                    snap.transfers
                }
                val restoredLink = if (wasDirectLan) {
                    snap.link.copy(
                        mode = LinkMode.BLUETOOTH_ONLY,
                        direct = curDirect.copy(phase = WifiDirectPhase.OFF, errorCode = UiErrorCode.NONE),
                        activeCapabilities = listOf(
                            AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                            AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER,
                            AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP
                        ),
                        bluetoothStandbyReady = false,
                        peerAddress = "BT-RFCOMM"
                    )
                } else {
                    snap.link.copy(
                        direct = curDirect.copy(phase = WifiDirectPhase.OFF, errorCode = UiErrorCode.NONE)
                    )
                }
                snap.copy(link = restoredLink, transfers = updatedTransfers, lastCommandFeedback = msg)
            }
            return UiCommandResult.ok(nextOp("direct-stop"), msg)
        }

        if (!curDirect.supported) {
            val hwErr = if (curDirect.errorCode != UiErrorCode.NONE) curDirect.errorCode else UiErrorCode.DIRECT_NO_ADAPTER
            val hwMsg = WifiDirectState.localizeDirectStatus(false, WifiDirectPhase.FAILED, hwErr)
            updateState {
                it.copy(
                    link = it.link.copy(direct = WifiDirectState(supported = false, phase = WifiDirectPhase.FAILED, errorCode = hwErr)),
                    lastCommandFeedback = hwMsg
                )
            }
            return UiCommandResult.fail(hwErr, hwMsg)
        }

        if (current.link.mode == LinkMode.DISCONNECTED) {
            val msg = "设备未连接"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.LINK_UNAVAILABLE, msg)
        }

        if (current.link.mode == LinkMode.LAN_FULL && curDirect.phase == WifiDirectPhase.OFF) {
            val msg = "当前常规局域网高速通道已连接，无需另开无线直连。"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.ok(nextOp("direct-keep-lan"), msg)
        }

        if (current.link.mode == LinkMode.BLUETOOTH_ONLY && !current.link.supportsWifiDirectBootstrap) {
            val msg = "对端尚不支持无线直连闪传"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, msg)
        }

        val msg = "正在建立无线直连"
        updateState {
            it.copy(
                link = it.link.copy(
                    direct = curDirect.copy(phase = WifiDirectPhase.NEGOTIATING, errorCode = UiErrorCode.NONE)
                ),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("direct-start"), msg)
    }

    fun simulateDirectTransition(
        phase: WifiDirectPhase,
        errorCode: UiErrorCode = UiErrorCode.NONE,
        supported: Boolean = true
    ): UiCommandResult {
        if (_directState.value.binding.phase != BindingPhase.BOUND) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "请先绑定电脑。")
        }
        val resolvedErr = if (phase == WifiDirectPhase.FAILED) {
            if (errorCode == UiErrorCode.NONE) UiErrorCode.DIRECT_JOIN_UNAVAILABLE else errorCode
        } else {
            UiErrorCode.NONE
        }
        val nextDirect = WifiDirectState(
            supported = if (phase == WifiDirectPhase.READY) true else supported,
            phase = phase,
            errorCode = resolvedErr
        )
        val msg = nextDirect.statusSummary
        updateState { snap ->
            if (phase == WifiDirectPhase.READY) {
                val resumed = snap.transfers.map { tx ->
                    if (tx.phase == TransferPhase.PAUSED_BLUETOOTH_ONLY) {
                        tx.copy(phase = TransferPhase.IN_PROGRESS, reason = UiErrorCode.NONE)
                    } else {
                        tx
                    }
                }
                snap.copy(
                    link = snap.link.copy(
                        mode = LinkMode.LAN_FULL,
                        direct = nextDirect,
                        activeCapabilities = listOf(
                            AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                            AndroidUiProtocolConstants.CAPABILITY_LAN_TRANSFER
                        ),
                        bluetoothStandbyReady = true,
                        peerAddress = ""
                    ),
                    transfers = resumed,
                    lastCommandFeedback = msg
                )
            } else {
                snap.copy(
                    link = snap.link.copy(
                        mode = LinkMode.BLUETOOTH_ONLY,
                        direct = nextDirect,
                        activeCapabilities = listOf(
                            AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                            AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER,
                            AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP
                        ),
                        bluetoothStandbyReady = false,
                        peerAddress = "BT-RFCOMM"
                    ),
                    lastCommandFeedback = msg
                )
            }
        }
        return UiCommandResult.ok(nextOp("direct-sim"), msg)
    }

    override fun openPermissionEntry(key: PermissionKey): UiCommandResult {
        val msg = "已触发系统权限设置入口：$key"
        updateState { it.copy(lastCommandFeedback = msg) }
        return UiCommandResult.ok(nextOp("perm-open"), msg)
    }

    override fun sendFiles(sourceRefs: List<String>, knownSizesBytes: List<Long?>): UiCommandResult {
        if (sourceRefs.isEmpty()) {
            return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "未选择文件。")
        }
        val current = _directState.value
        val guard = checkTransferGuard(current)
        if (!guard.accepted) {
            updateState { it.copy(lastCommandFeedback = guard.userMessage) }
            return guard
        }

        val resolvedSizes = sourceRefs.indices.map { i ->
            if (i < knownSizesBytes.size) knownSizesBytes[i] else 2_000_000L
        }
        val hasUnknown = resolvedSizes.any { it == null }
        val knownSum = resolvedSizes.filterNotNull().sumOf { it.coerceAtLeast(0L) }

        // Plan B: exact 5,242,880-byte batch quota on BLUETOOTH_ONLY
        if (current.link.mode == LinkMode.BLUETOOTH_ONLY) {
            if (knownSum > AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES) {
                val msg = "本次发送超过 5 MiB，需局域网连接"
                updateState { it.copy(lastCommandFeedback = msg) }
                return UiCommandResult.fail(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, msg)
            }
            if (hasUnknown) {
                // Unknown-length stream hitting byte 5,242,881 fails with BLUETOOTH_SIZE_LIMIT_EXCEEDED
                val opId = nextOp("op-unknown")
                val failedTx = TransferState(
                    id = nextOp("file"),
                    operationId = opId,
                    displayName = sourceRefs.first().substringAfterLast('/'),
                    isClipboard = false,
                    direction = TransferDirection.OUTBOUND,
                    bytesTransferred = 0L,
                    totalBytes = null,
                    phase = TransferPhase.FAILED,
                    canCancel = false,
                    reason = UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED
                )
                val msg = "本次发送超过 5 MiB，需局域网连接"
                updateState { it.copy(transfers = listOf(failedTx) + it.transfers, lastCommandFeedback = msg) }
                return UiCommandResult.fail(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, msg)
            }
        }

        val opId = nextOp("op-files")
        val isBt = current.link.mode == LinkMode.BLUETOOTH_ONLY
        val added = sourceRefs.mapIndexed { idx, ref ->
            val sz = resolvedSizes[idx]
            val name = ref.substringAfterLast('/').ifBlank { "file-${idx + 1}.bin" }
            TransferState(
                id = nextOp("file"),
                operationId = opId,
                displayName = name,
                isClipboard = false,
                direction = TransferDirection.OUTBOUND,
                bytesTransferred = if (isBt && sz != null) sz else (sz?.times(42)?.div(100) ?: 0L),
                totalBytes = sz,
                phase = if (isBt) TransferPhase.COMPLETED else TransferPhase.IN_PROGRESS,
                canCancel = !isBt,
                reason = UiErrorCode.NONE
            )
        }
        val msg = if (isBt) {
            "已通过蓝牙发送 ${added.size} 个文件（合计 $knownSum B，≤5 MiB）。"
        } else {
            "已通过局域网开始发送 ${added.size} 个文件。"
        }
        updateState { it.copy(transfers = added + it.transfers, lastCommandFeedback = msg) }
        return UiCommandResult.ok(opId, msg)
    }

    override fun sendCurrentClipboard(): UiCommandResult {
        val current = _directState.value
        val guard = checkTransferGuard(current)
        if (!guard.accepted) {
            updateState { it.copy(lastCommandFeedback = guard.userMessage) }
            return guard
        }

        when (current.simulatedClipboardMode) {
            SimulatedClipboardMode.EMPTY -> {
                val msg = "剪贴板为空"
                updateState { it.copy(lastCommandFeedback = msg) }
                return UiCommandResult.fail(UiErrorCode.CLIPBOARD_EMPTY, msg)
            }
            SimulatedClipboardMode.UNSUPPORTED_FORMAT -> {
                val msg = "当前剪贴板格式不支持"
                updateState { it.copy(lastCommandFeedback = msg) }
                return UiCommandResult.fail(UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT, msg)
            }
            SimulatedClipboardMode.BUSY -> {
                val msg = "剪贴板正被占用，请稍后重试"
                updateState { it.copy(lastCommandFeedback = msg) }
                return UiCommandResult.fail(UiErrorCode.CLIPBOARD_BUSY, msg)
            }
            else -> Unit
        }

        val (categoryName, payloadBytes) = when (current.simulatedClipboardMode) {
            SimulatedClipboardMode.NORMAL_PNG_SMALL -> "图片" to AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES
            SimulatedClipboardMode.OVER_LIMIT_PNG -> "图片" to (AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES + 1L)
            else -> "文本" to 96L
        }

        if (current.link.mode == LinkMode.BLUETOOTH_ONLY &&
            payloadBytes > AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES
        ) {
            val msg = "本次发送超过 5 MiB，需局域网连接"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, msg)
        }

        val opId = nextOp("op-clip")
        // Schema rule: clipboard displayName is strictly category ("文本" or "图片")
        val item = TransferState(
            id = nextOp("clip"),
            operationId = opId,
            displayName = categoryName,
            isClipboard = true,
            direction = TransferDirection.OUTBOUND,
            bytesTransferred = payloadBytes,
            totalBytes = payloadBytes,
            phase = TransferPhase.COMPLETED,
            canCancel = false,
            reason = UiErrorCode.NONE
        )
        val msg = "已发送到电脑"
        updateState { it.copy(transfers = listOf(item) + it.transfers, lastCommandFeedback = msg) }
        return UiCommandResult.ok(opId, msg)
    }

    override fun cancelTransfer(transferId: String): UiCommandResult {
        val current = _directState.value
        val target = current.transfers.firstOrNull { it.id == transferId && it.canCancel }
            ?: return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "该传输任务不可取消。")
        val updated = current.transfers.map { tx ->
            if (tx.id == transferId) {
                tx.copy(phase = TransferPhase.CANCELED, canCancel = false, reason = UiErrorCode.CANCELED)
            } else {
                tx
            }
        }
        val msg = "已取消传输：${target.displayName}"
        updateState { it.copy(transfers = updated, lastCommandFeedback = msg) }
        return UiCommandResult.ok(nextOp("cancel-tx"), msg)
    }

    override fun deleteTransferRecord(transferId: String): UiCommandResult {
        val target = _directState.value.transfers.firstOrNull { it.id == transferId }
            ?: return UiCommandResult.fail(UiErrorCode.CARD_EXPIRED, "该传输记录已不存在。")
        if (!target.canDeleteRecord) return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "只能删除已结束的传输记录。")
        updateState { it.copy(transfers = it.transfers.filterNot { record -> record.id == transferId }) }
        return UiCommandResult.ok(nextOp("delete-tx"), "已删除传输记录")
    }

    override fun setSuppressWhenScreenUnlocked(enabled: Boolean): UiCommandResult {
        val msg = if (enabled) {
            "已开启“手机亮屏解锁使用时暂停电脑端弹窗”（suppressPopup=true）。"
        } else {
            "已关闭亮屏解锁暂停，无论手机是否亮屏均正常向电脑弹窗（默认）。"
        }
        updateState {
            it.copy(
                android = it.android.copy(suppressWhenPhoneUnlocked = enabled),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("screen-suppress"), msg)
    }

    override fun toggleAppFilter(packageName: String, enabled: Boolean): UiCommandResult {
        val msg = "已更新应用转发规则：$packageName -> ${if (enabled) "允许" else "关闭"}（立即生效）。"
        updateState { snap ->
            snap.copy(
                android = snap.android.copy(
                    appFilters = snap.android.appFilters.map { app ->
                        if (app.packageName == packageName) app.copy(enabled = enabled) else app
                    }
                ),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("app-filter"), msg)
    }

    override fun setAppFiltersBatch(preset: AppFilterPreset): UiCommandResult {
        // The demo list has one simulated default SMS application.
        val filters = _directState.value.android.appFilters.map { app ->
            app.copy(enabled = when (preset) {
                AppFilterPreset.ALL_ON -> true
                AppFilterPreset.ALL_OFF -> false
                AppFilterPreset.COMMON_ONLY -> app.packageName == "example.messages"
            })
        }
        val enabled = filters.filter { it.enabled }
        val summary = if (preset == AppFilterPreset.COMMON_ONLY) {
            "已启用 " + enabled.joinToString("、") { it.displayName }.ifEmpty { "无匹配来源" } + "。"
        } else {
            "已更新 ${filters.size} 个通知来源，${enabled.size} 个已启用。"
        }
        updateState { it.copy(android = it.android.copy(appFilters = filters), lastCommandFeedback = summary) }
        return UiCommandResult.ok(nextOp("app-filter-batch"), summary)
    }

    override fun sendSyntheticNotification(kind: SyntheticSendKind): UiCommandResult {
        val current = _directState.value
        if (!current.binding.protocolCompatible) {
            val msg = "协议主版本不兼容（PROTOCOL_VERSION_INCOMPATIBLE），请升级两端版本。"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE, msg)
        }
        if (current.binding.phase != BindingPhase.BOUND) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定电脑。")
        }
        if (current.link.mode == LinkMode.DISCONNECTED) {
            return UiCommandResult.fail(UiErrorCode.LINK_UNAVAILABLE, "设备未连接")
        }
        if (!current.permissions.isGranted(PermissionKey.NOTIFICATION_ACCESS)) {
            val msg = "通知使用权未授权（PERMISSION_REQUIRED），无法采集并转发通知。"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.PERMISSION_REQUIRED, msg)
        }

        val transport = if (current.link.mode == LinkMode.BLUETOOTH_ONLY) "蓝牙 RFCOMM" else "局域网 TLS"

        if (kind == SyntheticSendKind.RESEND_DROP_FIRST_ACK) {
            val resendId = lastMessageId.ifEmpty {
                seqCounter += 1
                lastSeq = seqCounter
                UUID.randomUUID().toString().lowercase().also { lastMessageId = it }
            }
            // Note: redacted summary NEVER carries raw OTP digits (§UI v1)
            val summary = RedactedSentEventSummary(
                messageId = resendId,
                seq = lastSeq,
                appName = "短信 (丢 ACK 重发)",
                redactedNote = "以原 messageId / 原序号 #$lastSeq 重发：电脑端去重仅展示 1 次，重发收到 ACK，待确认队列清空",
                hasCopyableOtp = true,
                visibility = OtpVisibilityMode.TIMELY,
                transportLabel = transport,
                acked = true
            )
            val note = "模拟丢弃首个 ACK 并以原 ID ($resendId, seq=$lastSeq) 重发成功，待确认队列清空。"
            updateState {
                it.copy(
                    link = it.link.copy(
                        sentFrameCount = (it.link.sentFrameCount ?: 0) + 1,
                        ackedCount = (it.link.ackedCount ?: 0) + 1,
                        resentCount = (it.link.resentCount ?: 0) + 1,
                        pendingAckCount = 0,
                        lastEventNote = note
                    ),
                    recentSentSummaries = (listOf(summary) + it.recentSentSummaries).take(MAX_RECENT_SUMMARIES),
                    lastCommandFeedback = note
                )
            }
            return UiCommandResult.ok(nextOp("resend-ack"), note)
        }

        seqCounter += 1
        val msgId = UUID.randomUUID().toString().lowercase()
        val summary = when (kind) {
            SyntheticSendKind.LEADING_ZERO_OTP -> {
                lastMessageId = msgId
                lastSeq = seqCounter
                RedactedSentEventSummary(
                    messageId = msgId,
                    seq = seqCounter,
                    appName = "短信",
                    redactedNote = "已发送带前导零的合成验证码（摘要已脱敏；电脑端仅在活卡展示复制按钮）",
                    hasCopyableOtp = true,
                    visibility = OtpVisibilityMode.TIMELY,
                    transportLabel = transport,
                    acked = true
                )
            }
            SyntheticSendKind.PLATFORM_REDACTED_OTP -> RedactedSentEventSummary(
                messageId = msgId,
                seq = seqCounter,
                appName = "短信 (Android 15+ 遮盖)",
                redactedNote = "系统隐藏了敏感通知内容：仅推送普通提示，电脑端隐藏复制按钮",
                hasCopyableOtp = false,
                visibility = OtpVisibilityMode.PLATFORM_REDACTED,
                transportLabel = transport,
                acked = true
            )
            SyntheticSendKind.DELAYED_SMS_OTP -> RedactedSentEventSummary(
                messageId = msgId,
                seq = seqCounter,
                appName = "短信 (Android 17 延迟规则)",
                redactedNote = "受 Android 17 SMS OTP 延迟策略影响：标记为延迟到达，不计入实时验证码",
                hasCopyableOtp = false,
                visibility = OtpVisibilityMode.DELAYED,
                transportLabel = transport,
                acked = true
            )
            else -> RedactedSentEventSummary(
                messageId = msgId,
                seq = seqCounter,
                appName = "示例聊天",
                redactedNote = "普通合成通知：会议材料已准备好（seq=$seqCounter）",
                hasCopyableOtp = false,
                visibility = OtpVisibilityMode.TIMELY,
                transportLabel = transport,
                acked = true
            )
        }

        val note = "已通过 $transport 发送合成事件（seq=$seqCounter，已收到 ACK，待确认队列=0）。"
        updateState {
            it.copy(
                link = it.link.copy(
                    sentFrameCount = (it.link.sentFrameCount ?: 0) + 1,
                    ackedCount = (it.link.ackedCount ?: 0) + 1,
                    pendingAckCount = 0,
                    lastEventNote = note
                ),
                recentSentSummaries = (listOf(summary) + it.recentSentSummaries).take(MAX_RECENT_SUMMARIES),
                lastCommandFeedback = note
            )
        }
        return UiCommandResult.ok(nextOp("notify-send"), note)
    }

    override fun setRemoteAudioEnabled(enabled: Boolean): UiCommandResult {
        val currentAudio = _directState.value.audio ?: AudioState()
        val nextActual = if (enabled) AudioActualState.PLAYING_READY else AudioActualState.OFF
        val msg = if (enabled) "模拟：已请求电脑端开启 A2DP 接收。" else "模拟：已关闭电脑端 A2DP 接收。"
        updateState {
            it.copy(
                audio = currentAudio.copy(desiredEnabled = enabled, actual = nextActual),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("audio-toggle"), msg)
    }

    override fun setRemoteAudioVolume(volumePercent: Int): UiCommandResult {
        val currentAudio = _directState.value.audio ?: AudioState()
        if (!currentAudio.canSetVolume) {
            val msg = "此设备的手机音量暂不可单独控制"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.AUDIO_SESSION_UNAVAILABLE, msg)
        }
        val clamped = volumePercent.coerceIn(0, 100)
        val msg = "模拟：电脑端手机独立音量已调至 $clamped%。"
        updateState {
            it.copy(
                audio = currentAudio.copy(volume = clamped, muted = if (clamped > 0) false else currentAudio.muted),
                lastCommandFeedback = msg
            )
        }
        return UiCommandResult.ok(nextOp("audio-vol"), msg)
    }

    override fun setRemoteAudioMuted(muted: Boolean): UiCommandResult {
        val currentAudio = _directState.value.audio ?: AudioState()
        if (!currentAudio.canSetVolume) {
            val msg = "此设备的手机音量暂不可单独控制"
            updateState { it.copy(lastCommandFeedback = msg) }
            return UiCommandResult.fail(UiErrorCode.AUDIO_SESSION_UNAVAILABLE, msg)
        }
        val msg = if (muted) "模拟：已静音电脑端手机音频会话。" else "模拟：已取消静音。"
        updateState { it.copy(audio = currentAudio.copy(muted = muted), lastCommandFeedback = msg) }
        return UiCommandResult.ok(nextOp("audio-mute"), msg)
    }

    private fun commitSimulatedBinding(message: String): UiCommandResult {
        updateState { current ->
            current.copy(
                binding = current.binding.copy(
                    phase = BindingPhase.BOUND,
                    bindingId = "b-47",
                    peerDeviceName = "我的电脑 (模拟 Windows 11)",
                    peerFingerprintShort = "A9:4F:18:C2",
                    localFingerprintShort = "7C:21:E4:90",
                    isOverwritePending = false,
                    protocolCompatible = true,
                    protocolNotice = "",
                    lanCandidates = emptyList()
                ),
                link = current.link.copy(
                    mode = LinkMode.LAN_FULL,
                    direct = WifiDirectState(supported = true, phase = WifiDirectPhase.OFF, errorCode = UiErrorCode.NONE),
                    activeCapabilities = listOf(
                        AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                        AndroidUiProtocolConstants.CAPABILITY_LAN_TRANSFER,
                        AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER
                    ),
                    peerAddress = "192.168.50.14:49152"
                ),
                recentSentSummaries = emptyList(),
                lastCommandFeedback = message
            )
        }
        return UiCommandResult.ok(nextOp("pair-commit"), message)
    }

    private fun checkTransferGuard(current: AndroidUiStateSnapshot): UiCommandResult {
        if (!current.binding.protocolCompatible) {
            return UiCommandResult.fail(UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE, "协议主版本不兼容，已暂停传输。")
        }
        if (current.binding.phase != BindingPhase.BOUND) {
            return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "尚未绑定电脑。")
        }
        if (current.link.mode == LinkMode.DISCONNECTED) {
            return UiCommandResult.fail(UiErrorCode.LINK_UNAVAILABLE, "设备未连接")
        }
        if (current.link.mode == LinkMode.LAN_FULL && !current.link.supportsLanTransfer) {
            return UiCommandResult.fail(
                UiErrorCode.UNSUPPORTED_FEATURE,
                "对端尚不支持局域网文件与剪贴板传输"
            )
        }
        if (current.link.mode == LinkMode.BLUETOOTH_ONLY && !current.link.supportsRfcommSmallTransfer) {
            return UiCommandResult.fail(
                UiErrorCode.UNSUPPORTED_FEATURE,
                "对端尚不支持蓝牙文件与剪贴板传输"
            )
        }
        return UiCommandResult.ok("", "")
    }

    private fun buildScenario(scenario: AndroidPrototypeScenario): AndroidUiStateSnapshot {
        val defaultFilters = listOf(
            AppFilterEntry("example.messages", "短信", hasLauncherIcon = true, enabled = true),
            AppFilterEntry("example.chat", "示例聊天", hasLauncherIcon = true, enabled = true),
            AppFilterEntry("example.work", "办公协作", hasLauncherIcon = true, enabled = true),
            AppFilterEntry("com.android.system.otp.helper", "系统安全通知（无启动入口）", hasLauncherIcon = false, enabled = true),
            AppFilterEntry("example.shopping", "购物促销", hasLauncherIcon = true, enabled = false)
        )

        val base = AndroidUiStateSnapshot(
            uiVersion = AndroidUiProtocolConstants.UI_VERSION,
            revision = revision,
            platform = PlatformKind.ANDROID,
            sourceMode = DataSourceMode.SIMULATED,
            hostConnected = true,
            serviceStatusText = "当前为 M0 模拟数据源（SIMULATED；已对齐 UI v1 Schema 与方案 B）",
            coreSoDigestSummary = "模拟核心状态机（可随时切换查看 LIVE 真机服务视图）",
            activeScenario = scenario,
            binding = BindingState(
                phase = BindingPhase.BOUND,
                bindingId = "b-47",
                peerDeviceName = "我的电脑 (模拟 Windows 11)",
                localFingerprintShort = "7C:21:E4:90",
                peerFingerprintShort = "A9:4F:18:C2",
                companionAssociated = true,
                bluetoothPaired = true,
                rfcommIdentityVerified = true,
                remainingManualAttempts = 5,
                protocolCompatible = true
            ),
            link = LinkState(
                mode = LinkMode.LAN_FULL,
                direct = WifiDirectState(supported = true, phase = WifiDirectPhase.OFF, errorCode = UiErrorCode.NONE),
                activeCapabilities = listOf(
                    AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                    AndroidUiProtocolConstants.CAPABILITY_LAN_TRANSFER,
                    AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER
                ),
                bluetoothStandbyReady = true,
                peerAddress = "192.168.50.14:49152",
                senderEpoch = DEMO_SENDER_EPOCH,
                receiverEpoch = DEMO_RECEIVER_EPOCH,
                pendingAckCount = 0,
                sentFrameCount = 0,
                ackedCount = 0,
                resentCount = 0
            ),
            permissions = buildPermissions(
                notificationAccess = true,
                localNetwork = true,
                bluetoothNearby = true,
                foregroundNotice = true,
                batteryIgnored = true,
                smsGranted = false,
                cameraGranted = true,
                otpVisibility = OtpVisibilityMode.TIMELY
            ),
            audio = AudioState(
                desiredEnabled = true,
                actual = AudioActualState.PLAYING_READY,
                canSetVolume = true,
                volume = 68,
                muted = false,
                reason = UiErrorCode.NONE
            ),
            android = AndroidStateSection(
                suppressWhenPhoneUnlocked = false,
                appFilters = defaultFilters
            )
        )

        return when (scenario) {
            AndroidPrototypeScenario.UNBOUND_PAIRING_QR -> base.copy(
                binding = base.binding.copy(
                    phase = BindingPhase.PAIRING_QR,
                    bindingId = "",
                    peerDeviceName = "未绑定电脑",
                    peerFingerprintShort = "",
                    companionAssociated = false,
                    bluetoothPaired = false,
                    rfcommIdentityVerified = false,
                    lanCandidates = listOf("192.168.50.14:49152")
                ),
                link = base.link.copy(
                    mode = LinkMode.DISCONNECTED,
                    direct = null,
                    activeCapabilities = emptyList(),
                    peerAddress = "",
                    bluetoothStandbyReady = false
                ),
                audio = AudioState(desiredEnabled = false, actual = AudioActualState.OFF),
                lastCommandFeedback = "场景：未绑定 · 扫码 / 手输配对入口（拒绝相机权限自动切手输）。"
            )

            AndroidPrototypeScenario.LAN_FULL_NORMAL -> base.copy(
                transfers = listOf(
                    TransferState(
                        id = "file-android-01",
                        operationId = "op-android-01",
                        displayName = "相册原图_IMG_2026.jpg",
                        isClipboard = false,
                        direction = TransferDirection.OUTBOUND,
                        bytesTransferred = 6_400_000L,
                        totalBytes = 10_000_000L,
                        phase = TransferPhase.IN_PROGRESS,
                        canCancel = true,
                        reason = UiErrorCode.NONE
                    )
                ),
                lastCommandFeedback = "场景：局域网全功能连接（支持通知、分享传文件与剪贴板）。"
            )

            AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY -> base.copy(
                // Matches contracts/ui/examples.json bluetoothAndroid + M3 WIFI_DIRECT_BOOTSTRAP
                link = base.link.copy(
                    mode = LinkMode.BLUETOOTH_ONLY,
                    direct = WifiDirectState(supported = true, phase = WifiDirectPhase.OFF, errorCode = UiErrorCode.NONE),
                    activeCapabilities = listOf(
                        AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                        AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER,
                        AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP
                    ),
                    bluetoothStandbyReady = false,
                    peerAddress = "BT-RFCOMM"
                ),
                transfers = listOf(
                    TransferState(
                        id = "file-paused-lan",
                        operationId = "op-lan",
                        displayName = "录屏素材_60fps.mp4",
                        isClipboard = false,
                        direction = TransferDirection.OUTBOUND,
                        bytesTransferred = AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES,
                        totalBytes = AndroidUiProtocolConstants.BLUETOOTH_SMALL_TRANSFER_LIMIT_BYTES + 1L,
                        phase = TransferPhase.PAUSED_BLUETOOTH_ONLY,
                        canCancel = true,
                        reason = UiErrorCode.LAN_REQUIRED
                    ),
                    TransferState(
                        id = "file-3",
                        operationId = "op-unknown",
                        displayName = "example-stream.bin",
                        isClipboard = false,
                        direction = TransferDirection.OUTBOUND,
                        bytesTransferred = 0L,
                        totalBytes = null,
                        phase = TransferPhase.FAILED,
                        canCancel = false,
                        reason = UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED
                    )
                ),
                lastCommandFeedback = "场景：仅蓝牙（方案 B · 支持通知、剪贴板与 ≤5 MiB 文件，超限返回 BLUETOOTH_SIZE_LIMIT_EXCEEDED）。"
            )

            AndroidPrototypeScenario.BLUETOOTH_LEGACY_NOTIFY_ONLY -> base.copy(
                link = base.link.copy(
                    mode = LinkMode.BLUETOOTH_ONLY,
                    activeCapabilities = listOf(AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK),
                    bluetoothStandbyReady = false,
                    peerAddress = "BT-RFCOMM-LEGACY"
                ),
                lastCommandFeedback = "场景：仅蓝牙（旧对端未协商小额传输 · 点击文件/剪贴板返回 UNSUPPORTED_FEATURE）。"
            )

            AndroidPrototypeScenario.PERMISSION_DENIED_DEGRADED -> base.copy(
                permissions = buildPermissions(
                    notificationAccess = false,
                    localNetwork = false,
                    bluetoothNearby = true,
                    foregroundNotice = false,
                    batteryIgnored = false,
                    smsGranted = false,
                    cameraGranted = false,
                    otpVisibility = OtpVisibilityMode.PLATFORM_REDACTED
                ),
                link = base.link.copy(
                    mode = LinkMode.BLUETOOTH_ONLY,
                    activeCapabilities = listOf(
                        AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                        AndroidUiProtocolConstants.CAPABILITY_RFCOMM_SMALL_TRANSFER,
                        AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP
                    ),
                    bluetoothStandbyReady = false,
                    peerAddress = "BT-RFCOMM"
                ),
                lastCommandFeedback = "场景：权限拒绝与 Android 15/17 OTP 遮盖状态反馈。"
            )

            AndroidPrototypeScenario.NO_FOCUS_OTP_SEND_DEMO -> base.copy(
                lastCommandFeedback = "场景：发送合成验证码与丢 ACK 重发去重演示（摘要脱敏，不泄露原始 OTP）。"
            )

            AndroidPrototypeScenario.AUDIO_VOLUME_UNAVAILABLE -> base.copy(
                audio = AudioState(
                    desiredEnabled = true,
                    actual = AudioActualState.PLAYING_READY,
                    canSetVolume = false,
                    volume = 100,
                    muted = false,
                    reason = UiErrorCode.AUDIO_SESSION_UNAVAILABLE
                ),
                lastCommandFeedback = "场景：电脑端音量不可控反馈（AUDIO_SESSION_UNAVAILABLE）。"
            )

            AndroidPrototypeScenario.PROTOCOL_VERSION_MISMATCH -> base.copy(
                binding = base.binding.copy(
                    protocolCompatible = false,
                    protocolNotice = "协议主版本不兼容（手机 v1，电脑 v2），请升级两端 PhoneBridge 应用。"
                ),
                link = base.link.copy(
                    mode = LinkMode.DISCONNECTED,
                    direct = null,
                    activeCapabilities = emptyList(),
                    peerAddress = ""
                ),
                lastCommandFeedback = "场景：协议主版本不兼容升级提示样例。"
            )
        }
    }

    private fun buildPermissions(
        notificationAccess: Boolean,
        localNetwork: Boolean,
        bluetoothNearby: Boolean,
        foregroundNotice: Boolean,
        batteryIgnored: Boolean,
        smsGranted: Boolean,
        cameraGranted: Boolean,
        otpVisibility: OtpVisibilityMode
    ): PermissionState {
        val otpSummary = when (otpVisibility) {
            OtpVisibilityMode.TIMELY -> "及时可见：通知监听与伴侣状态正常，本地可提取前导零验证码。"
            OtpVisibilityMode.PLATFORM_REDACTED -> "平台遮盖 (Android 15+)：系统已遮盖敏感 OTP 内容，仅发送普通提示，电脑端隐藏复制按钮。"
            OtpVisibilityMode.DELAYED -> "延迟到达 (Android 17 SMS 规则)：部分短信 OTP 受系统延迟策略影响，不计入实时验证码。"
            OtpVisibilityMode.RESTRICTED -> "权限受限：通知使用权未开启，无法同步通知与验证码。"
        }

        val items = listOf(
            PermissionChecklistItem(
                key = PermissionKey.NOTIFICATION_ACCESS,
                granted = notificationAccess,
                severity = if (notificationAccess) PermissionSeverity.OK else PermissionSeverity.BLOCKED,
                canOpenSystemEntry = !notificationAccess,
                title = "通知使用权 (NOTIFICATION_ACCESS)",
                statusLabel = if (notificationAccess) "已授权" else "已拒绝",
                detail = if (notificationAccess) {
                    "已允许本地采集勾选应用的通知与验证码，不会上传云端。"
                } else {
                    "拒绝后无法转发通知；但局域网/蓝牙文件与音频（若已授权）仍可独立使用。"
                },
                actionLabel = "前往通知使用权设置"
            ),
            PermissionChecklistItem(
                key = PermissionKey.LOCAL_NETWORK,
                granted = localNetwork,
                severity = if (localNetwork) PermissionSeverity.OK else PermissionSeverity.DEGRADED,
                canOpenSystemEntry = !localNetwork,
                title = "局域网权限 (LOCAL_NETWORK · Android 17)",
                statusLabel = if (localNetwork) "已授权" else "已拒绝（仍可用蓝牙）",
                detail = if (localNetwork) {
                    "支持 mDNS 局域网发现、高速通知同步与不限蓝牙额度文件/剪贴板互传。"
                } else {
                    "局域网权限被拒时，仍可使用已授权蓝牙同步通知与 ≤5 MiB 剪贴板/文件。"
                },
                actionLabel = "授权局域网访问"
            ),
            PermissionChecklistItem(
                key = PermissionKey.BLUETOOTH_NEARBY,
                granted = bluetoothNearby,
                severity = if (bluetoothNearby) PermissionSeverity.OK else PermissionSeverity.DEGRADED,
                canOpenSystemEntry = !bluetoothNearby,
                title = "附近的设备 / 蓝牙权限 (BLUETOOTH_NEARBY)",
                statusLabel = if (bluetoothNearby) "已授权" else "已拒绝",
                detail = if (bluetoothNearby) {
                    "支持蓝牙 RFCOMM 兜底连接与伴侣设备在场恢复。"
                } else {
                    "拒绝后无法启用蓝牙通知兜底。"
                },
                actionLabel = "授权附近设备"
            ),
            PermissionChecklistItem(
                key = PermissionKey.FOREGROUND_NOTIFICATION,
                granted = foregroundNotice,
                severity = if (foregroundNotice) PermissionSeverity.OK else PermissionSeverity.DEGRADED,
                canOpenSystemEntry = !foregroundNotice,
                title = "前台服务常驻提示 (FOREGROUND_NOTIFICATION)",
                statusLabel = if (foregroundNotice) "已授权" else "未授权（常驻提示隐藏）",
                detail = "区分“常驻提示可见”与“connectedDevice 前台服务运行”；建议开启以掌握后台连接状态。",
                actionLabel = "开启通知权限"
            ),
            PermissionChecklistItem(
                key = PermissionKey.BATTERY_OPTIMIZATION,
                granted = batteryIgnored,
                severity = if (batteryIgnored) PermissionSeverity.OK else PermissionSeverity.DEGRADED,
                canOpenSystemEntry = !batteryIgnored,
                title = "忽略电池优化与厂商后台自启动 (BATTERY_OPTIMIZATION)",
                statusLabel = if (batteryIgnored) "已豁免" else "未设置（熄屏可能延迟）",
                detail = "防止系统 Doze 或厂商清理导致熄屏断连，重启后自动恢复监听。",
                actionLabel = "前往电池优化设置"
            ),
            PermissionChecklistItem(
                key = PermissionKey.SMS,
                granted = smsGranted,
                severity = PermissionSeverity.OK,
                canOpenSystemEntry = false,
                title = "入站短信广播 (SMS · 可选)",
                statusLabel = if (smsGranted) "已授权" else "未授权（仅转发短信通知）",
                detail = if (smsGranted) {
                    "即使关闭短信 App 通知也可同步新短信，并与通知来源短窗去重；不读历史短信。"
                } else {
                    "仅转发短信应用发出的可见通知，不会读取历史短信。"
                },
                actionLabel = if (smsGranted) "已启用双来源去重" else "保持默认范围"
            ),
            PermissionChecklistItem(
                key = PermissionKey.CAMERA,
                granted = cameraGranted,
                severity = if (cameraGranted) PermissionSeverity.OK else PermissionSeverity.DEGRADED,
                canOpenSystemEntry = false,
                title = "相机权限 (CAMERA · 按需)",
                statusLabel = if (cameraGranted) "已授权" else "已拒绝（支持手输配对码）",
                detail = "拒绝相机权限返回 PERMISSION_REQUIRED 并提供 8 位配对码手输入口。",
                actionLabel = "切换手输配对码"
            )
        )

        return PermissionState(
            items = items,
            otpVisibility = otpVisibility,
            otpVisibilitySummary = otpSummary,
            smsCoverageNote = if (smsGranted) "已启用入站短信广播 + 通知去重" else "仅转发短信通知"
        )
    }

    private fun nextOp(prefix: String): String {
        opCounter += 1
        return "$prefix-${opCounter.toString().padStart(4, '0')}"
    }
}
