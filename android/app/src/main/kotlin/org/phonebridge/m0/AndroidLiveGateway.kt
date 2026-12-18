package org.phonebridge.m0

import android.Manifest
import android.app.NotificationManager
import android.app.DownloadManager
import android.provider.DocumentsContract
import org.phonebridge.platform.ReceiveLocation
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.provider.Settings
import android.provider.Telephony
import android.service.notification.StatusBarNotification
import com.phonebridge.feature.ui.contracts.*
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.FlowCollector
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import org.phonebridge.platform.NativeSession
import org.phonebridge.platform.AndroidDirectPlatform
import org.phonebridge.platform.LanIdentity
import org.phonebridge.platform.LocalNetworks
import org.phonebridge.platform.PairError
import org.phonebridge.platform.PairWire
import org.phonebridge.platform.PendingNotificationBuffer
import org.phonebridge.platform.PhoneBindingStore
import org.phonebridge.platform.PhoneLanLink
import org.phonebridge.platform.PhoneRoute
import org.phonebridge.platform.PhoneTransfers
import org.phonebridge.platform.PhoneTransferSource
import org.phonebridge.platform.TransferFailure
import android.net.Uri
import org.phonebridge.platform.PhonePairing
import org.phonebridge.platform.PhoneSlots
import org.phonebridge.platform.NotificationCapture
import org.phonebridge.platform.NotificationProbeService
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

internal class AndroidLiveGateway(
    contextProvider: () -> Context,
    private val requestCompanionPicker: AndroidLiveGateway.() -> UiCommandResult =
        AndroidLiveGateway::openSystemCompanionPicker,
) :
    AndroidPhoneBridgeGateway, NotificationProbeService.Sink {
    private val context by lazy(contextProvider)
    private val capture by lazy { NotificationCapture(context) }
    private val deliveryTestDelegate = lazy {
        NotificationDeliveryTest(context, { mutableDirect.value }, capture) { body, binding -> transport.enqueue(body, binding) }
    }
    val deliveryTest: NotificationDeliveryTest by deliveryTestDelegate
    private val filterCommands = Any()
    private val connectionPreferences by lazy { context.getSharedPreferences("connection_preferences", Context.MODE_PRIVATE) }
    private val control = Executors.newSingleThreadScheduledExecutor()
    private val shareScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val mainHandler by lazy { Handler(Looper.getMainLooper()) }
    private val pendingNotifications = PendingNotificationBuffer()
    private val pendingFlushScheduled = AtomicBoolean(false)
    private val wakeLockGate = Any()
    private val notificationWakeLock: PowerManager.WakeLock? by lazy {
        runCatching {
            context.getSystemService(PowerManager::class.java)
                ?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PhoneBridge:NotificationWake")
                ?.apply { setReferenceCounted(false) }
        }.getOrNull()
    }
    @Volatile private var dropCapsuleObserver: (() -> Unit)? = null
    private val pairingBusy = AtomicBoolean(false)
    private val recoveryScheduled = AtomicBoolean(false)
    private val networks by lazy { LocalNetworks(context) }
    internal val directWifiPrompt by lazy { DirectWifiPrompt(context) }
    private val store by lazy { runCatching { PhoneBindingStore(context) }.getOrNull() }
    private val pairingWorker = lazy {
        PhonePairing(checkNotNull(store), networks, transport::pairingEndpoints,
            transport::udpPairingEndpoints, ::installSlots, { companion.device(it) })
    }
    private val pairing by pairingWorker
    private val transferClipboard by lazy { AndroidTransferClipboard(context) }
    private val transfers by lazy { PhoneTransfers(context,
        { mime, bytes -> transferClipboard.write(mime, bytes) },
        { entries -> updateSnapshot { it.copy(transfers = entries) } },
        { event ->
            pairingFeedback.tryEmit(event)
            if (event.errorCode == UiErrorCode.PERMISSION_REQUIRED || event.userMessage == "已发送到电脑")
                android.os.Handler(android.os.Looper.getMainLooper()).post {
                    android.widget.Toast.makeText(context, event.userMessage, android.widget.Toast.LENGTH_SHORT).show()
                }
        },
        // PhoneLanLink needs transfers during construction. Resolve transport only on callback.
        requestDirect = { reason -> transport.requestDirect(reason) },
        requestTurbo = { fallback -> transport.requestTurbo(fallback) },
        warmStart = { transport.warmStart() },
    ) }
    private val shares by lazy { ComputerShare(context, ::refreshShareTarget) { _, _ -> notifyDropCapsuleChanged() } }

    private fun refreshShareTarget() {
        control.execute {
            runCatching {
                val slots = store?.slots ?: return@runCatching
                val active = slots.active?.tuple?.bindingId.orEmpty()
                val peer = state.value.binding
                val id = active.takeIf { it == peer.bindingId && slots.pending == null } ?: ""
                shares.sync(id, peer.peerDeviceName, active)
            }
        }
    }

    fun boundTargetBindingId(): String {
        val slots = store?.slots ?: return ""
        val active = slots.active?.tuple?.bindingId.orEmpty()
        return if (active.isNotEmpty() && slots.pending == null && state.value.binding.bindingId == active) active else ""
    }

    fun displayComputerName(): String =
        shares.displayName(boundTargetBindingId(), state.value.binding.peerDeviceName)

    fun isDropCapsuleEnabled(): Boolean =
        connectionPreferences.getBoolean(PREF_DROP_CAPSULE, false)

    fun setDropCapsuleEnabled(enabled: Boolean) {
        connectionPreferences.edit().putBoolean(PREF_DROP_CAPSULE, enabled).apply()
        notifyDropCapsuleChanged()
    }

    fun setDropCapsuleObserver(observer: (() -> Unit)?) {
        dropCapsuleObserver = observer
    }

    fun notifyDropCapsuleChanged() {
        dropCapsuleObserver?.invoke()
    }
    @Volatile private var clipboardFocus: Any? = null
    private val transport: PhoneLanLink by lazy { PhoneLanLink(context, { pin -> LanIdentity.load(pin) }, networks,
        directWifiPrompt::request, ::recoverIfNeeded,
        { route ->
            updateSnapshot { current ->
                val direct = if (route?.kind == PhoneRoute.Kind.DIRECT) WifiDirectState(true, WifiDirectPhase.READY)
                    else current.link.direct?.let { if (it.isReady) it.copy(phase = WifiDirectPhase.OFF) else it }
                current.copy(link = current.link.copy(
                    mode = when (route?.kind) {
                        null -> LinkMode.DISCONNECTED
                        PhoneRoute.Kind.RFCOMM -> LinkMode.BLUETOOTH_ONLY
                        else -> LinkMode.LAN_FULL
                    }, direct = direct, peerAddress = "", activeCapabilities = route?.hello?.capabilities.orEmpty(),
                    manuallyDisconnected = if (route != null) false else transport.isManuallyDisconnected,
                    senderEpoch = route?.hello?.senderEpoch.orEmpty(), receiverEpoch = route?.hello?.receiverEpoch.orEmpty()))
            }
            if (route != null) schedulePendingFlush()
        },
        { metrics ->
            updateSnapshot { current ->
                current.copy(link = current.link.copy(pendingAckCount = metrics.pending, sentFrameCount = metrics.sent,
                    ackedCount = metrics.acked, resentCount = metrics.resent))
            }
        },
        ::onLanCandidates, transfers, { binding -> companion.deviceAddress(binding) },
        { status -> updateSnapshot { it.copy(link = it.link.copy(direct = status)) } },
        { ready ->
            updateSnapshot { it.copy(link = it.link.copy(bluetoothStandbyReady = ready),
                binding = it.binding.copy(rfcommIdentityVerified = ready)) }
            if (ready) schedulePendingFlush()
        },
        { locator -> companion.device(locator)?.address },
        { id, result -> if (deliveryTestDelegate.isInitialized()) deliveryTest.receipt(id, result) },
        computerNamed = { id, name ->
            updateSnapshot { current ->
                if (current.binding.bindingId != id) current
                else current.copy(binding = current.binding.copy(peerDeviceName = name))
            }
        },
    ) }
    private val abiReady by lazy {
        runCatching {
            val abi = NativeSession.abiVersionV1()
            abi ushr 16 == NativeSession.ABI_VERSION_V1 ushr 16 && abi >= NativeSession.ABI_VERSION_V1
        }.getOrDefault(false) && store != null
    }
    private val mutableDirect = MutableStateFlow(AndroidUiStateSnapshot(
        sourceMode = DataSourceMode.LIVE,
    ))
    override val state: StateFlow<AndroidUiStateSnapshot> = object : StateFlow<AndroidUiStateSnapshot> {
        override val value get() = legacySnapshot(mutableDirect.value)
        override val replayCache get() = listOf(value)
        override suspend fun collect(collector: FlowCollector<AndroidUiStateSnapshot>): Nothing =
            mutableDirect.collect { collector.emit(legacySnapshot(it)) }
    }
    private val stateGate = Any()
    override fun subscribeDirectV1() = mutableDirect.asStateFlow()
    override fun setWifiDirectEnabled(enabled: Boolean): UiCommandResult {
        val slots = store?.slots
        if (slots?.active?.committed != true || slots.pending != null) return PhoneTransfers.failure(UiErrorCode.DEVICE_UNBOUND)
        return transport.enableDirect(enabled)
    }

    override fun setConnectionEnabled(enabled: Boolean): UiCommandResult {
        if (!abiReady) return UiCommandResult.fail(UiErrorCode.HOST_NOT_CONNECTED, "连接服务暂不可用。")
        val slots = store?.slots
        if (slots?.active?.committed != true || slots.pending != null) {
            return PhoneTransfers.failure(UiErrorCode.DEVICE_UNBOUND)
        }
        val allowLan = permissions().isGranted(PermissionKey.LOCAL_NETWORK)
        val result = transport.setConnectionEnabled(slots.active.tuple.bindingId, enabled, allowLan)
        if (result.accepted) {
            if (!enabled) clearPendingNotifications()
            updateSnapshot { current ->
                current.copy(
                    link = current.link.copy(
                        manuallyDisconnected = transport.isManuallyDisconnected,
                    ),
                    lastCommandFeedback = result.userMessage
                )
            }
        }
        return result
    }
    private val pairingFeedback = MutableSharedFlow<UiCommandResult>(extraBufferCapacity = 64)
    private val pairingToastFeedback = MutableSharedFlow<UiCommandResult>(extraBufferCapacity = 8)
    val pairingResults = pairingFeedback.asSharedFlow()
    val pairingToasts = pairingToastFeedback.asSharedFlow()
    override val asyncResults = pairingResults

    private fun emitPairing(result: UiCommandResult) {
        pairingFeedback.tryEmit(result)
        pairingToastFeedback.tryEmit(result)
    }
    private val companion: CompanionAssociation by lazy {
        CompanionAssociation(context, { store?.slots?.active?.tuple?.bindingId }, ::refresh, ::onCompanionResult,
            { pairingOperation }, ::onPairingSelection)
    }
    internal fun onCompanionResult(code: UiErrorCode, message: String) {
        val response = if (code == UiErrorCode.NONE) accepted(message) else UiCommandResult.fail(code, message)
        updateSnapshot { it.copy(lastCommandFeedback = message) }
        emitPairing(response)
    }
    internal fun onLanCandidates(candidates: List<String>) {
        updateSnapshot { it.copy(binding = it.binding.copy(lanCandidates = candidates)) }
    }
    val companionPicker get() = companion.picker
    @Volatile private var overwrite = false
    @Volatile private var closedWindow = false
    @Volatile private var pairingOperation: String? = null
    @Volatile private var pairingSelection: PairingSelection? = null

    private fun onPairingSelection(operation: String, selection: PairingSelection): Boolean = synchronized(stateGate) {
        if (pairingOperation != operation || pairingBusy.get()) return@synchronized false
        pairingSelection = selection
        updateSnapshot { it.copy(binding = it.binding.copy(selectedBluetoothDeviceRef = selection.ref,
            selectedBluetoothDeviceName = selection.name.ifBlank { null })) }
        true
    }

    private fun clearSelection() = synchronized(stateGate) {
        pairingSelection = null
        updateSnapshot { it.copy(binding = it.binding.copy(selectedBluetoothDeviceRef = null, selectedBluetoothDeviceName = null)) }
    }

    private fun activeCompanion(active: org.phonebridge.platform.PairDecision?): CompanionStatus {
        if (active == null) return CompanionStatus()
        val current = companion.status(active.tuple.bindingId)
        if (current.associated) return current
        return active.bluetoothLocator?.let(companion::pairingStatus) ?: current
    }

    private fun start() {
        updateSnapshot { it.copy(
            hostConnected = abiReady,
            serviceStatusText = if (abiReady) "本机宿主已加载，等待绑定电脑。" else "通知宿主无法加载。",
            coreSoDigestSummary = if (abiReady) "Rust 会话 ABI v1 已加载" else "",
            link = it.link.copy(direct = WifiDirectState(supported = AndroidDirectPlatform.supports(context))),
        ) }
        NotificationProbeService.sink = this
        if (abiReady) {
            installSlots(checkNotNull(store).slots)
            refreshShareTarget()
            recoverIfNeeded()
        }
        refresh()
    }

    fun hasBinding(): Boolean = store?.slots?.let { it.active != null || it.pending != null } == true

    fun refresh(): Unit = synchronized(filterCommands) {
        val permissions = permissions()
        defaultSmsPackage()?.let(capture::observePackage)
        val sources = capture.sources().toUiFilters()
        val android = AndroidStateSection(capture.suppressWhenUnlocked, sources,
            connectionPreferences.getBoolean("notification_forwarding", true),
            connectionPreferences.getBoolean("bluetooth_backup", true))
        val active = store?.slots?.active
        val companionStatus = activeCompanion(active)
        val computerName = active?.let { transport.knownComputerName(it) }
        if (abiReady && hasBinding() && !transport.isManuallyDisconnected) {
            if (permissions.isGranted(PermissionKey.LOCAL_NETWORK)) transport.startDiscovery()
            if (mutableDirect.value.link.mode == LinkMode.DISCONNECTED) transport.retryConnection()
        }
        updateSnapshot { current ->
            val binding = current.binding
            current.copy(permissions = permissions, android = android,
                binding = binding.copy(companionAssociated = companionStatus.associated, bluetoothPaired = companionStatus.bonded,
                    peerDeviceName = computerName?.takeIf { active?.tuple?.bindingId == binding.bindingId }
                        ?: binding.peerDeviceName))
        }
    }

    override fun onPosted(notification: StatusBarNotification) {
        if (notification.packageName == context.packageName && deliveryTestDelegate.isInitialized() &&
            deliveryTest.onPosted(notification)) return
        if (!connectionPreferences.getBoolean("notification_forwarding", true)) return
        if (capture.observePackage(notification.packageName)) refresh()
        if (!abiReady) return
        val bindingId = activeBindingId() ?: return
        if (transport.isManuallyDisconnected) return
        val prepared = capture.prepare(notification) ?: return
        if (mutableDirect.value.link.mode != LinkMode.DISCONNECTED) {
            when (transport.enqueue(prepared.forwarded, bindingId)) {
                0 -> {
                    capture.commit(prepared)
                    return
                }
                -11 -> Unit
                else -> return
            }
        }
        pendingNotifications.offer(bindingId, prepared, SystemClock.elapsedRealtime())
        acquireNotificationWakeLock()
        if (permissions().isGranted(PermissionKey.LOCAL_NETWORK)) transport.startDiscovery()
        transport.retryConnection()
        if (mutableDirect.value.link.mode != LinkMode.DISCONNECTED) schedulePendingFlush()
    }

    private fun activeBindingId(): String? = store?.slots?.active?.tuple?.bindingId?.takeIf { it.isNotBlank() }

    private fun acquireNotificationWakeLock() {
        synchronized(wakeLockGate) {
            runCatching { notificationWakeLock?.acquire(NOTIFICATION_WAKE_LOCK_MS) }
        }
    }

    private fun releaseNotificationWakeLock() {
        synchronized(wakeLockGate) {
            runCatching {
                notificationWakeLock?.let { if (it.isHeld) it.release() }
            }
        }
    }

    private fun clearPendingNotifications() {
        pendingNotifications.clear()
        releaseNotificationWakeLock()
    }

    fun releasePendingNotifications() = clearPendingNotifications()

    private fun schedulePendingFlush(delayMs: Long = 0L) {
        if (!pendingFlushScheduled.compareAndSet(false, true)) return
        val task = Runnable {
            pendingFlushScheduled.set(false)
            flushPendingNotifications()
        }
        if (delayMs > 0L) control.schedule(task, delayMs, TimeUnit.MILLISECONDS)
        else control.execute(task)
    }

    private fun flushPendingNotifications() {
        if (!abiReady || !connectionPreferences.getBoolean("notification_forwarding", true) || transport.isManuallyDisconnected) {
            clearPendingNotifications()
            return
        }
        val bindingId = activeBindingId()
        if (bindingId == null) {
            clearPendingNotifications()
            return
        }
        when (pendingNotifications.flush(
            currentBindingId = bindingId,
            now = SystemClock.elapsedRealtime(),
            enqueue = { body, id -> transport.enqueue(body, id) },
            onCommitted = capture::commit,
        )) {
            PendingNotificationBuffer.FlushOutcome.EMPTY,
            PendingNotificationBuffer.FlushOutcome.CLEARED -> releaseNotificationWakeLock()
            PendingNotificationBuffer.FlushOutcome.QUEUE_FULL -> schedulePendingFlush(1_000L)
            PendingNotificationBuffer.FlushOutcome.WAITING_LINK -> Unit
        }
    }

    override fun setForwarding(enabled: Boolean): UiCommandResult = synchronized(filterCommands) {
        connectionPreferences.edit().putBoolean("notification_forwarding", enabled).apply()
        if (!enabled) {
            clearPendingNotifications()
            capture.clear()
        }
        updateSnapshot { it.copy(android = it.android.copy(notificationForwarding = enabled)) }
        accepted(if (enabled) "已开启通知转发" else "已暂停转发新通知")
    }

    override fun setBluetoothBackup(enabled: Boolean): UiCommandResult = synchronized(filterCommands) {
        if (!enabled && mutableDirect.value.link.direct?.isActiveOrConnecting == true)
            return@synchronized UiCommandResult.fail(UiErrorCode.LINK_UNAVAILABLE, "请先结束无线直连。")
        connectionPreferences.edit().putBoolean("bluetooth_backup", enabled).apply()
        transport.setBluetoothBackup(enabled)
        updateSnapshot { it.copy(android = it.android.copy(bluetoothBackup = enabled)) }
        accepted(if (enabled) "已开启蓝牙连接" else "已关闭蓝牙连接")
    }

    override fun onRemoved(key: String) = capture.remove(key)
    override fun onAccessChanged() {
        if (!NotificationProbeService.connected) {
            clearPendingNotifications()
            capture.clear()
        }
        refresh()
    }

    override fun setSuppressWhenScreenUnlocked(enabled: Boolean): UiCommandResult {
        capture.suppressWhenUnlocked = enabled
        refresh()
        return accepted("已更新亮屏抑制设置。")
    }

    override fun toggleAppFilter(packageName: String, enabled: Boolean): UiCommandResult = synchronized(filterCommands) {
        try {
            if (!capture.setEnabled(packageName, enabled))
                return@synchronized UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "无法找到这个通知来源。")
            refresh()
            accepted("已更新通知来源设置。")
        } catch (_: android.database.SQLException) {
            filterWriteFailure()
        }
    }

    override fun setAppFiltersBatch(preset: AppFilterPreset): UiCommandResult = synchronized(filterCommands) {
        try {
            val sms = defaultSmsPackage()
            val sources = capture.setBatch(preset, sms)
            updateSnapshot { it.copy(android = it.android.copy(appFilters = sources.toUiFilters())) }
            val enabled = sources.filter { it.enabled }
            val summary = if (preset == AppFilterPreset.COMMON_ONLY) {
                val names = enabled.joinToString("、") { it.label }.ifEmpty { "无匹配来源" }
                "已启用 $names。" + if (sms == null) "系统尚未设置默认短信应用。" else ""
            } else "已更新 ${sources.size} 个通知来源，${enabled.size} 个已启用。"
            accepted(summary)
        } catch (_: android.database.SQLException) {
            filterWriteFailure()
        }
    }

    private fun List<org.phonebridge.platform.NotificationSource>.toUiFilters() =
        map { AppFilterEntry(it.packageName, it.label, it.hasLauncher, it.enabled) }

    private fun filterWriteFailure() = UiCommandResult.fail(UiErrorCode.PLATFORM_ERROR, "无法保存通知来源设置，请重试。")

    override fun openPermissionEntry(key: PermissionKey): UiCommandResult {
        if (key != PermissionKey.SMS) return if (state.value.permissions.items.any { it.key == key && it.canOpenSystemEntry })
            accepted("正在打开系统授权入口。") else unsupported()
        val packageName = defaultSmsPackage() ?: return smsFailure("系统没有默认短信应用。")
        val intent = smsSettings(packageName)
        if (intent.resolveActivity(context.packageManager) == null) return smsFailure("系统没有提供该短信应用的通知设置入口。")
        return try {
            context.startActivity(intent)
            accepted("已打开默认短信应用的通知设置，请用测试短信核对验证码是否可见。")
        } catch (_: android.content.ActivityNotFoundException) {
            smsFailure("无法打开该短信应用的通知设置。")
        } catch (_: SecurityException) {
            smsFailure("系统拒绝打开该短信应用的通知设置。")
        }
    }

    private fun defaultSmsPackage() = Telephony.Sms.getDefaultSmsPackage(context)
    private fun smsSettings(packageName: String) = Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS)
        .putExtra(Settings.EXTRA_APP_PACKAGE, packageName).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
    private fun smsFailure(reason: String) = UiCommandResult.fail(UiErrorCode.PLATFORM_ERROR,
        "$reason 请在系统设置 → 应用 → 默认短信应用 → 通知中手动检查。")

    private fun permissions(): PermissionState {
        val listener = context.getSystemService(NotificationManager::class.java)
            .isNotificationListenerAccessGranted(ComponentName(context, NotificationProbeService::class.java))
        var notificationStatus = "未授权"
        if (listener) notificationStatus = if (NotificationProbeService.connected) "已授权，监听器已连接" else "已授权，等待系统连接"
        val network = Build.VERSION.SDK_INT < 37 || granted(Manifest.permission.ACCESS_LOCAL_NETWORK)
        val bluetooth = (Build.VERSION.SDK_INT < 31 ||
            granted(Manifest.permission.BLUETOOTH_CONNECT) && granted(Manifest.permission.BLUETOOTH_SCAN)) &&
            granted(if (Build.VERSION.SDK_INT >= 33) Manifest.permission.NEARBY_WIFI_DEVICES else Manifest.permission.ACCESS_FINE_LOCATION)
        val notifications = context.getSystemService(NotificationManager::class.java).areNotificationsEnabled()
        val battery = context.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(context.packageName)
        val camera = granted(Manifest.permission.CAMERA)
        val sms = defaultSmsPackage()
        return PermissionState(
            items = listOf(
                item(PermissionKey.NOTIFICATION_ACCESS, "通知使用权", listener, status = notificationStatus),
                item(PermissionKey.LOCAL_NETWORK, "局域网", network, canOpen = Build.VERSION.SDK_INT >= 37),
                item(PermissionKey.BLUETOOTH_NEARBY, "附近设备", bluetooth),
                item(PermissionKey.FOREGROUND_NOTIFICATION, "应用通知", notifications),
                item(PermissionKey.BATTERY_OPTIMIZATION, "电池优化豁免", battery),
                item(PermissionKey.SMS, "短信来源", false, canOpen = true,
                    status = if (sms == null) "尚未选择默认短信应用" else "默认短信应用：$sms，仅转发系统提供的可见内容"),
                item(PermissionKey.CAMERA, "相机", camera),
            ),
            otpVisibility = if (listener && NotificationProbeService.connected) null else OtpVisibilityMode.RESTRICTED,
            otpVisibilitySummary = if (listener) "验证码显示取决于系统实际提供的内容。" else "需要开启通知使用权。",
        )
    }

    private fun item(
        key: PermissionKey, title: String, granted: Boolean, canOpen: Boolean = true,
        status: String = if (granted) "已授权" else "未授权",
    ) = PermissionChecklistItem(
        key, granted, if (granted) PermissionSeverity.OK else PermissionSeverity.DEGRADED,
        canOpen, title, status, "", if (canOpen) "打开系统设置" else "",
    )

    private fun granted(permission: String) = context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED

    private fun accepted(message: String) = UiCommandResult.ok(UUID.randomUUID().toString(), message)

    private fun unsupported() = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "当前设备功能不可用。")

    private fun installSlots(slots: PhoneSlots) {
        val old = state.value.binding.bindingId
        val active = slots.active
        val pending = slots.pending
        if (active == null && pending == null) transport.stopDiscovery()
        val id = active?.tuple?.bindingId.orEmpty()
        val companionStatus = activeCompanion(active)
        val computerName = if (active == null) "未绑定电脑" else transport.knownComputerName(active) ?: "我的电脑"
        pairingOperation = null
        pairingSelection = null
        if (old != id || active == null) {
            clearPendingNotifications()
            capture.clear()
            DropCapsuleOverlay.pendingDrops.clear()
        }
        updateSnapshot { current ->
            current.copy(binding = current.binding.copy(
                phase = when {
                    pending != null -> BindingPhase.PENDING_COMMIT
                    active != null -> BindingPhase.BOUND
                    else -> BindingPhase.UNBOUND
                },
                bindingId = if (pending == null) id else "",
                peerDeviceName = computerName,
                peerFingerprintShort = active?.pcPin?.take(12).orEmpty(),
                localFingerprintShort = active?.androidPin?.take(12).orEmpty(),
                companionAssociated = companionStatus.associated,
                bluetoothPaired = companionStatus.bonded,
                rfcommIdentityVerified = old == id && current.binding.rfcommIdentityVerified,
                isOverwritePending = pending?.priorBindingId != null,
                protocolCompatible = true,
                protocolNotice = "",
                expiresInSeconds = null,
                activeSessionId = "",
                selectedBluetoothDeviceRef = null,
                selectedBluetoothDeviceName = null,
            ), link = if (old != id || active == null) current.link.copy(manuallyDisconnected = false) else current.link)
        }
        transport.install(active)
        if (deliveryTestDelegate.isInitialized()) deliveryTest.bindingChanged()
        notifyDropCapsuleChanged()
    }

    private fun updateSnapshot(update: (AndroidUiStateSnapshot) -> AndroidUiStateSnapshot) {
        synchronized(stateGate) {
            val current = mutableDirect.value
            val next = update(current)
            if (next != current) mutableDirect.value = next.copy(revision = current.revision + 1)
            if (next.binding.bindingId != current.binding.bindingId ||
                next.binding.peerDeviceName != current.binding.peerDeviceName) refreshShareTarget()
        }
    }

    private fun legacySnapshot(snapshot: AndroidUiStateSnapshot) = snapshot.copy(
        binding = snapshot.binding.copy(selectedBluetoothDeviceRef = null, selectedBluetoothDeviceName = null),
        link = snapshot.link.copy(direct = null,
            activeCapabilities = snapshot.link.activeCapabilities.filter { it != AndroidUiProtocolConstants.CAPABILITY_WIFI_DIRECT_BOOTSTRAP }))

    private fun recoverIfNeeded() {
        val bindingStore = store ?: return
        val slots = bindingStore.slots
        if (slots.pending == null && transport.isManuallyDisconnected) return
        if (slots.pending == null && slots.active == null) return
        if (!recoveryScheduled.compareAndSet(false, true)) return
        control.schedule({
            recoveryScheduled.set(false)
            if (bindingStore.slots.pending == null && transport.isManuallyDisconnected) return@schedule
            if (!pairingBusy.compareAndSet(false, true)) {
                if (bindingStore.slots.pending != null) recoverIfNeeded()
                return@schedule
            }
            try { pairing.recover() } catch (_: Exception) {
                if (bindingStore.slots.pending != null) recoverIfNeeded()
            } finally { pairingBusy.set(false) }
        }, 2, TimeUnit.SECONDS)
    }

    private fun begin(phase: BindingPhase, confirmedOverwrite: Boolean): UiCommandResult {
        if (!abiReady) return UiCommandResult.fail(UiErrorCode.HOST_NOT_CONNECTED, "配对服务暂不可用。")
        val slots = checkNotNull(store).slots
        if (slots.pending != null || pairingBusy.get() || (slots.active != null && !confirmedOverwrite))
            return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "请确认换机或等候当前配对完成。")
        overwrite = confirmedOverwrite
        closedWindow = false
        pairingOperation = UUID.randomUUID().toString()
        clearSelection()
        companion.cancelPairingPicker()
        if (permissions().isGranted(PermissionKey.LOCAL_NETWORK)) {
            transport.startDiscovery(forPairing = true)
            if (phase == BindingPhase.PAIRING_MANUAL) control.execute { transport.publishPairingFallback() }
        }
        updateSnapshot {
            it.copy(binding = it.binding.copy(phase = phase, isOverwritePending = confirmedOverwrite,
                remainingManualAttempts = 5, expiresInSeconds = null, protocolNotice = "", protocolCompatible = true))
        }
        return accepted("已打开配对流程。")
    }

    private fun submit(phase: BindingPhase, operation: (Boolean) -> Unit): UiCommandResult {
        if (state.value.binding.phase != phase || closedWindow || !pairingBusy.compareAndSet(false, true))
            return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "请先打开对应模式的配对流程。")
        val consent = overwrite
        control.execute {
            try {
                if (!closedWindow) {
                    operation(consent)
                    updateSnapshot { it.copy(lastCommandFeedback = "已完成配对。") }
                    emitPairing(accepted("已完成配对。"))
                }
            } catch (error: PairError) {
                if (!closedWindow) showPairFailure(error)
            } catch (_: java.io.IOException) {
                if (!closedWindow) showPairFailure(PairError("LINK_UNAVAILABLE"))
            } catch (_: Exception) {
                if (!closedWindow) showPairFailure(PairError("PLATFORM_ERROR"))
            } finally {
                pairingBusy.set(false)
                if (store?.slots?.pending != null) recoverIfNeeded()
            }
        }
        return accepted("正在验证配对。")
    }

    private fun showPairFailure(error: PairError) {
        val message = when (error.code) {
            "INVALID_PAIRING_CODE" -> "配对码错误，剩余 ${error.remaining ?: 0} 次。"
            "PAIRING_ATTEMPTS_EXCEEDED" -> "配对尝试次数已用完，请在电脑上重新开窗。"
            "PAIR_WINDOW_EXPIRED" -> "配对窗口已过期，请重新打开。"
            "PROTOCOL_VERSION_INCOMPATIBLE" -> "配对协议版本不兼容。"
            "INVALID_FRAME" -> "配对数据格式无效。"
            "LINK_UNAVAILABLE" -> "无法连接电脑，请检查蓝牙、电脑配对窗口或局域网地址。"
            "PLATFORM_ERROR" -> "系统无法完成配对。"
            else -> "配对身份或事务不匹配。"
        }
        updateSnapshot {
            it.copy(lastCommandFeedback = message, binding = it.binding.copy(
                remainingManualAttempts = error.remaining ?: it.binding.remainingManualAttempts,
                expiresInSeconds = if (error.code == "PAIR_WINDOW_EXPIRED") 0 else it.binding.expiresInSeconds,
                protocolNotice = if (error.code == "PROTOCOL_VERSION_INCOMPATIBLE") message else "",
                protocolCompatible = error.code != "PROTOCOL_VERSION_INCOMPATIBLE"))
        }
        val code = when (error.code) {
            "INVALID_PAIRING_CODE" -> UiErrorCode.INVALID_PAIRING_CODE
            "PAIRING_ATTEMPTS_EXCEEDED" -> UiErrorCode.PAIRING_ATTEMPTS_EXCEEDED
            "PROTOCOL_VERSION_INCOMPATIBLE" -> UiErrorCode.PROTOCOL_VERSION_INCOMPATIBLE
            "INVALID_FRAME" -> UiErrorCode.INVALID_FRAME
            "LINK_UNAVAILABLE" -> UiErrorCode.LINK_UNAVAILABLE
            "PLATFORM_ERROR" -> UiErrorCode.PLATFORM_ERROR
            else -> UiErrorCode.SESSION_MISMATCH
        }
        emitPairing(UiCommandResult.fail(code, message))
    }

    override fun applyScenario(scenario: AndroidPrototypeScenario) = unsupported()
    override fun setSimulatedClipboardMode(mode: SimulatedClipboardMode) = unsupported()
    override fun simulateLinkDrop() = unsupported()
    override fun startQrPairing(overwriteExisting: Boolean) = begin(BindingPhase.PAIRING_QR, overwriteExisting)
    override fun startManualPairing(overwriteExisting: Boolean) = begin(BindingPhase.PAIRING_MANUAL, overwriteExisting)
    override fun simulateCameraDeniedFallback() = begin(BindingPhase.PAIRING_MANUAL, overwrite)
    override fun completeSimulatedQrScan() = unsupported()
    override fun selectPairingBluetoothDevice(): UiCommandResult {
        val operation = pairingOperation?.takeUnless { closedWindow || pairingBusy.get() }
            ?: return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "请先打开对应模式的配对流程。")
        if (Build.VERSION.SDK_INT >= 31 && !granted(Manifest.permission.BLUETOOTH_CONNECT))
            return UiCommandResult.fail(UiErrorCode.PERMISSION_REQUIRED, "请选择附近设备授权后重试。")
        clearSelection()
        return when (val code = companion.beginPairing(operation)) {
            UiErrorCode.NONE -> accepted("请在系统选择器中选择电脑。")
            else -> UiCommandResult.fail(code, "无法选择电脑，请检查蓝牙权限及电脑的可发现状态，或使用局域网。")
        }
    }

    private fun verifiedSelection(ref: String) = pairingSelection?.takeIf { it.ref == ref && companion.device(it.locator) != null }
    override fun submitQrPairing(qrPayload: String) = submitQrPairing(qrPayload, null)
    override fun submitQrPairing(qrPayload: String, bluetoothDeviceRef: String?): UiCommandResult {
        val selection = bluetoothDeviceRef?.let(::verifiedSelection)
        if (bluetoothDeviceRef != null && selection == null)
            return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "蓝牙选择已失效，请重新选择电脑。")
        val allowLan = permissions().isGranted(PermissionKey.LOCAL_NETWORK)
        return submit(BindingPhase.PAIRING_QR) { pairing.pairQr(qrPayload, it, selection?.locator, allowLan) }
    }

    override fun submitManualPairing(address: String, eightDigitCode: String) = submitManualPairing(eightDigitCode, null, address)
    override fun submitManualPairing(eightDigitCode: String, bluetoothDeviceRef: String?, address: String?): UiCommandResult {
        if (!eightDigitCode.matches(Regex("[0-9]{8}")))
            return UiCommandResult.fail(UiErrorCode.INVALID_PAIRING_CODE, "请输入八位数字配对码。")
        if (bluetoothDeviceRef != null && !address.isNullOrBlank())
            return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "请选择一种电脑定位方式。")
        if (bluetoothDeviceRef != null) {
            val selection = verifiedSelection(bluetoothDeviceRef)
                ?: return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "蓝牙选择已失效，请重新选择电脑。")
            return submit(BindingPhase.PAIRING_MANUAL) { pairing.pairManual(null, eightDigitCode, it, selection.locator) }
        }
        if (!permissions().isGranted(PermissionKey.LOCAL_NETWORK))
            return UiCommandResult.fail(UiErrorCode.PERMISSION_REQUIRED, "请授权局域网访问或选择蓝牙电脑。")
        val value = address.orEmpty().trim()
        val endpoint = try { PairWire.endpoint(if (':' in value) value else "$value:${PhoneLanLink.PAIR_PORT}") }
        catch (_: PairError) { return UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "请输入局域网配对地址。") }
        return submit(BindingPhase.PAIRING_MANUAL) { pairing.pairManual(endpoint, eightDigitCode, it) }
    }
    override fun cancelPairing(): UiCommandResult {
        closedWindow = true
        pairingOperation = null
        clearSelection()
        if (abiReady) companion.cancelPairingPicker()
        if (abiReady) {
            if (pairingBusy.get() && pairingWorker.isInitialized()) runCatching { pairing.cancel() }
            store?.slots?.let(::installSlots)
        }
        return accepted("已结束前台配对。")
    }
    override fun completeBluetoothAndCompanionSteps(): UiCommandResult = requestCompanionPicker()

    private fun openSystemCompanionPicker(): UiCommandResult {
        val slots = store?.slots
        val bindingId = slots?.active?.tuple?.bindingId
            ?: return UiCommandResult.fail(UiErrorCode.DEVICE_UNBOUND, "请先绑定电脑。")
        if (slots.pending != null)
            return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "请等当前配对完成后选择设备。")
        return when (val code = companion.begin(bindingId)) {
            UiErrorCode.NONE -> accepted("请在系统选择器中选择已绑定的电脑。")
            UiErrorCode.PERMISSION_REQUIRED -> UiCommandResult.fail(code, "系统设备关联缺少授权。")
            UiErrorCode.UNSUPPORTED_FEATURE -> UiCommandResult.fail(code, "此设备没有系统伴侣关联入口。")
            UiErrorCode.SESSION_MISMATCH -> UiCommandResult.fail(code, "系统设备选择已在进行。")
            else -> UiCommandResult.fail(code, "无法打开系统设备选择器。")
        }
    }
    fun consumeCompanionPicker(sender: android.content.IntentSender) = companion.consumePicker(sender)
    fun finishCompanion(result: Int, data: android.content.Intent?) = companion.finish(result, data)
    override fun unbindDevice(): UiCommandResult {
        if (!abiReady) return UiCommandResult.fail(UiErrorCode.HOST_NOT_CONNECTED, "配对服务暂不可用。")
        if (store?.slots?.pending != null || !pairingBusy.compareAndSet(false, true))
            return UiCommandResult.fail(UiErrorCode.SESSION_MISMATCH, "需先完成待裁决的配对。")
        control.execute {
            try { pairing.forget() }
            catch (_: Exception) { showPairFailure(PairError("PLATFORM_ERROR")) }
            finally { pairingBusy.set(false) }
        }
        return accepted("正在解除绑定。")
    }
    fun preparePicker() = transport.preparePicker()
    fun warmSend() = transport.warm()

    fun captureSharedSources(uris: List<Uri>, text: String?, grant: ShareGrant): List<PhoneTransferSource> {
        val sources = ArrayList<PhoneTransferSource>()
        try {
            for (uri in uris) {
                val source = PhoneTransferSource.document(context.contentResolver, uri)
                grant.retain()
                sources += source.withRelease(grant::close)
            }
            if (!text.isNullOrEmpty()) {
                val bytes = text.toByteArray(Charsets.UTF_8)
                if (bytes.size > PhoneTransfers.CLIP_LIMIT) {
                    bytes.fill(0)
                    throw TransferFailure("INVALID_ARGUMENT")
                }
                sources += if (sources.isEmpty()) PhoneTransferSource.clipboard("text/plain;charset=utf-8", bytes)
                    else PhoneTransferSource.sharedText(bytes)
            }
            return sources
        } catch (error: Exception) {
            sources.forEach { runCatching { it.close() } }
            throw error
        }
    }

    fun sendShare(
        origin: String,
        sources: List<PhoneTransferSource>,
        preparationLease: java.io.Closeable? = null,
        onPrepared: ((Boolean) -> Unit)? = null,
    ): UiCommandResult {
        if (origin.isEmpty() || state.value.binding.bindingId != origin) {
            runCatching { preparationLease?.close() }
            return PhoneTransfers.failure(UiErrorCode.SESSION_MISMATCH)
        }
        return transfers.enqueue(sources.size, origin, preparationLease, onPrepared) { sources[it] }
    }

    fun captureAndSubmitShareAsync(
        origin: String,
        uris: List<Uri>,
        text: String?,
        shortcut: String?,
        grant: ShareGrant,
        fromDrop: Boolean = false,
        onRejected: (() -> Unit)? = null,
        onSubmitted: ((String) -> Unit)? = null,
        onCaptureFinished: ((Boolean) -> Unit)? = null,
    ) {
        if (!shareMatches(origin, boundTargetBindingId(), shortcut)) {
            grant.close()
            onRejected?.invoke() ?: onCaptureFinished?.invoke(false)
            showToast(if (origin.isEmpty()) "请先绑定电脑" else "电脑已更换，请重新分享")
            return
        }
        val preparationLease = if (uris.isNotEmpty()) preparePicker() else null
        var handedToCoroutine = false
        try {
            shareScope.launch {
                var sources = emptyList<PhoneTransferSource>()
                var submitted = false
                var leaseTransferred = false
                val preparing = Runnable { showToast("正在准备文件") }
                if (uris.isNotEmpty()) mainHandler.postDelayed(preparing, 500)
                try {
                    sources = captureSharedSources(uris, text, grant)
                    if (!mutableDirect.value.link.manuallyDisconnected &&
                        mutableDirect.value.link.mode == LinkMode.DISCONNECTED
                    ) {
                        if (permissions().isGranted(PermissionKey.LOCAL_NETWORK)) transport.startDiscovery()
                        transport.retryConnection()
                        withTimeoutOrNull(12_000L) {
                            mutableDirect.first { it.link.mode != LinkMode.DISCONNECTED || it.binding.bindingId != origin }
                        }
                    }
                    if (!shareMatches(origin, boundTargetBindingId(), shortcut)) {
                        showToast("设备连接已变化，请重新分享")
                        return@launch
                    }
                    val result = sendShare(origin, sources, preparationLease, onCaptureFinished)
                    leaseTransferred = true
                    submitted = result.accepted
                    if (submitted && onSubmitted != null) onSubmitted(result.operationId)
                    else showToast(if (submitted) "已加入发送队列" else result.userMessage)
                } catch (error: Exception) {
                    if (error is kotlinx.coroutines.CancellationException) throw error
                    val hint = when {
                        error is TransferFailure && error.code == "SOURCE_RESELECT_REQUIRED" && fromDrop ->
                            "未获得拖放读取权限，请使用系统分享"
                        error is TransferFailure && error.code == "INVALID_ARGUMENT" ->
                            "分享内容超出大小或数量限制，请精简后重试"
                        else -> "无法读取分享内容，请检查授权并重新选择"
                    }
                    showToast(hint)
                } finally {
                    mainHandler.removeCallbacks(preparing)
                    if (!submitted) {
                        sources.forEach { runCatching { it.close() } }
                        onRejected?.invoke() ?: onCaptureFinished?.invoke(false)
                    }
                    if (!leaseTransferred) runCatching { preparationLease?.close() }
                    grant.close()
                }
            }
            handedToCoroutine = true
        } finally {
            if (!handedToCoroutine) runCatching { preparationLease?.close() }
        }
    }

    private fun showToast(message: String) {
        mainHandler.post {
            android.widget.Toast.makeText(context, message, android.widget.Toast.LENGTH_SHORT).show()
        }
    }

    fun setClipboardFocus(owner: Any, focused: Boolean) {
        if (focused) clipboardFocus = owner else if (clipboardFocus === owner) clipboardFocus = null
    }

    fun releaseTemporaryClipboard() = transferClipboard.clear()
    fun releaseDirect() { transport.enableDirect(false) }

    override fun sendFiles(sourceRefs: List<String>, knownSizesBytes: List<Long?>): UiCommandResult {
        val lease = if (sourceRefs.isNotEmpty()) preparePicker() else null
        return transfers.enqueue(sourceRefs.size, preparationLease = lease) { index ->
            PhoneTransferSource.document(context.contentResolver, Uri.parse(sourceRefs[index]))
        }
    }

    override fun sendCurrentClipboard(): UiCommandResult {
        transfers.rejection()?.let { return it }
        if (clipboardFocus == null) return PhoneTransfers.failure(UiErrorCode.CLIPBOARD_BUSY)
        val clipboard = context.getSystemService(android.content.ClipboardManager::class.java)
        val lease = if (runCatching { clipboard?.primaryClipDescription?.hasMimeType("image/*") }.getOrNull() == true)
            preparePicker() else null
        val source = try { transferClipboard.source() }
        catch (error: TransferFailure) {
            runCatching { lease?.close() }
            return PhoneTransfers.failure(UiErrorCode.entries.firstOrNull { it.name == error.code } ?: UiErrorCode.PLATFORM_ERROR)
        } catch (_: SecurityException) {
            runCatching { lease?.close() }
            return PhoneTransfers.failure(UiErrorCode.CLIPBOARD_BUSY)
        } catch (error: RuntimeException) {
            runCatching { lease?.close() }
            throw error
        }
        val accepted = transfers.enqueue(1, preparationLease = lease) { source }
        if (!accepted.accepted) source.close()
        return accepted
    }

    override fun openReceivedFile(transferId: String) = openReceived(transferId, false)
    override fun openReceivedFolder(transferId: String) = openReceived(transferId, true)

    private fun openReceived(id: String, folder: Boolean): UiCommandResult {
        val binding = state.value.binding.bindingId
        val file = transfers.received(binding, id)
            ?: return UiCommandResult.fail(UiErrorCode.CARD_EXPIRED, "记录已失效。")
        val label = ReceiveLocation.label(file.tree)
        val uri = if (folder) ReceiveLocation.directory(file.tree) else file.uri
        val mime = if (folder) DocumentsContract.Document.MIME_TYPE_DIR else file.mime
        try {
            if (!folder) context.contentResolver.openAssetFileDescriptor(uri, "r")?.close()
                ?: throw java.io.FileNotFoundException()
            if (binding != state.value.binding.bindingId) return PhoneTransfers.failure(UiErrorCode.SESSION_MISMATCH)
            context.startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(uri, mime)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION))
            return accepted(if (folder) "保存位置为 $label" else "已打开文件")
        } catch (_: Exception) {
            if (!folder) return UiCommandResult.fail(UiErrorCode.PLATFORM_ERROR,
                "无法打开文件，请检查文件是否移走、读取权限或查看应用。保存位置为 $label")
            runCatching { context.startActivity(Intent(DownloadManager.ACTION_VIEW_DOWNLOADS)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) }
            val hint = "无法直达目录，请在文件管理器中查看 $label"
            android.widget.Toast.makeText(context, hint, android.widget.Toast.LENGTH_LONG).show()
            return accepted(hint)
        }
    }

    override fun pauseTransfer(transferId: String, paused: Boolean) = transfers.pause(transferId, paused)
    override fun cancelTransfer(transferId: String) = transfers.cancel(transferId)
    override fun deleteTransferRecord(transferId: String) = transfers.deleteRecord(transferId)
    override fun sendSyntheticNotification(kind: SyntheticSendKind) = unsupported()
    override fun setRemoteAudioEnabled(enabled: Boolean) = unsupported()
    override fun setRemoteAudioVolume(volumePercent: Int) = unsupported()
    override fun setRemoteAudioMuted(muted: Boolean) = unsupported()

    companion object {
        private const val PREF_DROP_CAPSULE = "drop_capsule_enabled"
        private const val NOTIFICATION_WAKE_LOCK_MS = 10_000L
        private var instance: AndroidLiveGateway? = null
        @Synchronized
        fun get(context: Context): AndroidLiveGateway =
            instance ?: AndroidLiveGateway({ context.applicationContext }).also {
                it.start()
                instance = it
            }
    }
}
