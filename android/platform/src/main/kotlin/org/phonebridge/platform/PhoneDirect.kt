package org.phonebridge.platform

import android.os.SystemClock
import com.phonebridge.feature.ui.contracts.UiCommandResult
import com.phonebridge.feature.ui.contracts.UiErrorCode
import com.phonebridge.feature.ui.contracts.WifiDirectPhase
import com.phonebridge.feature.ui.contracts.WifiDirectState
import org.json.JSONObject
import java.io.Closeable
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket

internal data class DirectInvitation(
    val id: String, val ssid: String, val password: String, val endpoints: List<InetSocketAddress>,
    val expiresAt: Long = Long.MAX_VALUE,
)

internal interface PhoneDirectPlatform {
    val supported: Boolean
    fun hasPermission(): Boolean
    fun isWifiEnabled(): Boolean
    fun requestWifiEnable(quiet: Boolean, result: (Boolean) -> Unit): Closeable
    fun host(invitation: DirectInvitation, available: (Boolean) -> Unit): PhoneGroup? = null
    fun request(invitation: DirectInvitation, ready: (PhoneDirectNetwork) -> Unit, failed: (String) -> Unit): Closeable
}

internal interface PhoneGroup : Closeable {
    fun authenticated()
    fun claim(invitation: DirectInvitation): PhoneDirectNetwork?
}

internal interface PhoneDirectNetwork : Closeable {
    val endpoints: List<InetSocketAddress>
    fun dial(endpoint: InetSocketAddress): SSLSocket
}

internal interface PhoneDirectControl {
    fun directRoute(): PhoneRoute?
    fun sendDirect(path: Long, hello: LanHello, id: String, type: String, field: String, value: String): Int
    fun runDirect(socket: SSLSocket, authorize: () -> Boolean, dial: (Int) -> SSLSocket): Boolean
}

internal class DirectPlatformFailure(val code: String) : IOException(code)

internal class PhoneDirect(
    private val platform: PhoneDirectPlatform,
    private val session: PhoneDirectControl,
    private val changed: (WifiDirectState) -> Unit,
    private val now: () -> Long = SystemClock::elapsedRealtime,
) : Closeable {
    private val worker = Executors.newSingleThreadScheduledExecutor()
    private val dialer = Executors.newSingleThreadExecutor()
    private var path = 0L
    @Volatile private var hello: LanHello? = null
    private var request: String? = null
    private var invitationPath = 0L
    private var wifiWait: Any? = null
    private var waitingOffer: DirectInvitation? = null
    @Volatile private var inviteUntil = 0L
    private var autoSuppressed = false
    private var retryAfter = 0L
    private var turboFallback: (() -> Unit)? = null
    private var quiet = false
    @Volatile private var warmStarted: Long? = null
    private var picker: String? = null
    private val pickerLeases = mutableSetOf<Any>()

    fun preparePicker(): Closeable {
        val lease = Any()
        val released = AtomicBoolean(false)
        post {
            // Acquisition precedes its queued close even if the caller has already returned.
            if (pickerLeases.size >= 64) return@post
            if (pickerLeases.isEmpty()) {
                val id = UUID.randomUUID().toString()
                if (canWarm() && send(id, "DIRECT_REQUEST", "reason", "PREPARE") == 0) {
                    picker = id
                    pickerLeases += lease
                }
            } else if (picker != null) {
                pickerLeases += lease
            }
        }
        return Closeable {
            if (!released.compareAndSet(false, true)) return@Closeable
            post {
                if (pickerLeases.remove(lease) && pickerLeases.isEmpty()) {
                    val id = picker ?: return@post
                    picker = null
                    send(id, "DIRECT_REQUEST", "reason", "RELEASE")
                }
            }
        }
    }

    private fun canWarm() = runCatching {
        !closing && !autoSuppressed && request == null && negotiated() &&
            hello?.capabilities?.contains("DIRECT_PREPARE_V1") == true &&
            session.directRoute()?.kind == PhoneRoute.Kind.RFCOMM && platform.supported &&
            platform.hasPermission() && platform.isWifiEnabled() && now() >= retryAfter
    }.getOrDefault(false)

    // Confirmed share/drop only. Picker dwell time never enters the turbo clock.
    fun warm() = post {
        if (canWarm()) {
            warmStarted = now()
            quiet = true
            startRequest("WARM_BATCH")
        }
    }

    fun warmStart() = warmStarted
    private var attempt: Any? = null
    private var registration: Closeable? = null
    private var host: PhoneGroup? = null
    private var hosting: Any? = null
    @Volatile private var activeNetwork: PhoneDirectNetwork? = null
    private var phase = WifiDirectPhase.OFF
    @Volatile private var stopped = false
    @Volatile private var closing = false

    init {
        publish(WifiDirectPhase.OFF)
        worker.scheduleWithFixedDelay(::expire, 1, 1, TimeUnit.SECONDS)
    }

    internal fun checkExpiry() = post(::expire)

    fun disconnect() {
        closing = true
        activeNetwork?.close()
        post {
            picker = null
            pickerLeases.clear()
            path = 0
            hello = null
            finish("CLOSED", false)
            publish(WifiDirectPhase.OFF)
            closing = false
        }
    }

    private fun expire() {
        if (request != null && phase != WifiDirectPhase.READY && now() >= inviteUntil) finish("EXPIRED", true)
    }

    fun pathChanged(id: Long, negotiated: LanHello?) = post {
        if (negotiated == null) {
            if (path != id) return@post
            picker = null
            pickerLeases.clear()
            path = 0
            hello = null
            if (phase != WifiDirectPhase.READY) finish("LINK_LOST", false)
        } else {
            if (path != id) {
                picker = null
                pickerLeases.clear()
                if (phase != WifiDirectPhase.READY) finish("LINK_LOST", false)
            }
            path = id; hello = negotiated
        }
    }

    fun routeChanged(route: PhoneRoute?) = post {
        if (route?.kind == PhoneRoute.Kind.LAN) {
            picker = null
            pickerLeases.clear()
            finish("CLOSED", true)
        }
        else if (route?.kind == PhoneRoute.Kind.DIRECT) {
            if (phase != WifiDirectPhase.READY && request != null && activeNetwork != null &&
                !closing && now() < inviteUntil && "LAN_TRANSFER" in route.hello.capabilities) {
                turboFallback = null
                quiet = false
                host?.authenticated()
                publish(WifiDirectPhase.READY)
            }
        }
        else if (phase == WifiDirectPhase.READY) finish("LINK_LOST", true)
    }

    fun enable(enabled: Boolean): UiCommandResult {
        if (stopped) return PhoneTransfers.failure(UiErrorCode.DEVICE_UNBOUND)
        if (!enabled) {
            closing = true
            activeNetwork?.close()
            post {
                autoSuppressed = true
                picker?.let { id ->
                    picker = null
                    pickerLeases.clear()
                    send(id, "DIRECT_REQUEST", "reason", "RELEASE")
                }
                finish("CLOSED", true)
                publish(WifiDirectPhase.OFF)
            }
            return accepted("已关闭无线直连")
        }
        if (!platform.supported) {
            post { if (request != null) finish("NO_ADAPTER", true) else publish(WifiDirectPhase.FAILED, UiErrorCode.DIRECT_NO_ADAPTER) }
            return UiCommandResult.fail(UiErrorCode.DIRECT_NO_ADAPTER, "此设备没有可用的 Wi-Fi 硬件。")
        }
        val route = session.directRoute() ?: return PhoneTransfers.failure(UiErrorCode.LINK_UNAVAILABLE)
        if (route.kind == PhoneRoute.Kind.LAN && !negotiated()) return accepted("已连接常规局域网")
        if (route.kind == PhoneRoute.Kind.RFCOMM && CAPABILITY !in route.hello.capabilities)
            return PhoneTransfers.failure(UiErrorCode.UNSUPPORTED_FEATURE)
        if (!platform.hasPermission()) {
            post { if (request != null) finish("PERMISSION_REQUIRED", true) else publish(WifiDirectPhase.FAILED, UiErrorCode.PERMISSION_REQUIRED) }
            return PhoneTransfers.failure(UiErrorCode.PERMISSION_REQUIRED)
        }
        post {
            closing = false
            autoSuppressed = false
            quiet = false
            retryAfter = 0
            if (request != null && path == invitationPath && wifiWait == null && hello?.capabilities?.contains("DIRECT_PREPARE_V1") == true)
                send(checkNotNull(request), "DIRECT_REQUEST", "reason", "KEEP")
            else trigger("USER")
        }
        return accepted("正在建立无线直连")
    }

    private fun accepted(text: String) = UiCommandResult.ok(UUID.randomUUID().toString(), text)

    fun request(reason: String) = post { quiet = false; trigger(reason) }

    // Executed on the coordinator, never under the transfer queue lock. A second batch shares
    // the first one's timer in PhoneTransfers and cannot restart a slow association.
    fun requestTurbo(fallback: () -> Unit) {
        val deadline = now() + PhoneTransfers.TURBO_WAIT_MS
        if (!post {
            if (request != null && !closing && !autoSuppressed && phase != WifiDirectPhase.READY) {
                turboFallback = fallback
                return@post
            }
            val available = runCatching {
                !closing && !autoSuppressed && request == null && negotiated() &&
                    session.directRoute()?.kind == PhoneRoute.Kind.RFCOMM && platform.supported &&
                    platform.hasPermission() && now() in retryAfter until deadline
            }.getOrDefault(false)
            if (!available) fallback()
            else {
                turboFallback = fallback
                quiet = true
                startRequest("LARGE_BATCH")
            }
        }) fallback()
    }

    private fun trigger(reason: String) {
        val route = session.directRoute()?.kind
        if (!platform.supported || (route != PhoneRoute.Kind.RFCOMM && !(route == PhoneRoute.Kind.LAN && reason == "USER")) ||
            closing || autoSuppressed || (reason != "USER" && now() < retryAfter) ||
            request != null || !negotiated()) return
        if (!platform.hasPermission()) { retryAfter = now() + cooldownMs("PERMISSION_REQUIRED"); publish(WifiDirectPhase.FAILED, UiErrorCode.PERMISSION_REQUIRED); return }
        startRequest(reason)
    }

    private fun startRequest(reason: String) {
        picker = null
        pickerLeases.clear()
        val id = UUID.randomUUID().toString()
        request = id
        invitationPath = path
        inviteUntil = now() + 120_000
        if ((quiet || hello?.capabilities?.contains("DIRECT_ANDROID_GO_5G_V1") == true) && !platform.isWifiEnabled()) {
            awaitWifi(reason)
            return
        }
        sendRequest(id, reason)
    }

    private fun sendRequest(id: String, reason: String) {
        if (send(id, "DIRECT_REQUEST", "reason", reason) != 0) finish("LINK_LOST", false)
        else publish(WifiDirectPhase.NEGOTIATING)
    }

    // Native validates the binding, frame shape, direction and current RFCOMM path.
    fun receive(id: Long, bytes: ByteArray) {
        if (!post {
            try {
                if (id != path || !negotiated()) return@post
                val message = JSONObject(bytes.decodeToString(5))
                val requestId = message.getString("requestId")
                // Only the negotiated native extension accepts this hint. Never turn a
                // user-initiated or already active request into a silent one.
                if (request == null && message.optBoolean("turbo", false)) quiet = true
                if (message.getString("type") == "DIRECT_END") end(id, requestId, message.getString("code"))
                else if (message.getString("type") == "DIRECT_GO") {
                    prepareHost(id, DirectInvitation(requestId, message.getString("ssid"),
                        message.getString("passphrase"), emptyList()))
                } else {
                    val candidates = message.getJSONArray("candidates")
                    val endpoints = List(candidates.length()) { index ->
                        val value = candidates.getJSONObject(index)
                        val address = value.getString("ip").split('.').map { it.toInt().toByte() }.toByteArray()
                        InetSocketAddress(InetAddress.getByAddress(address), value.getInt("port"))
                    }
                    offer(id, DirectInvitation(requestId, message.getString("ssid"), message.getString("passphrase"), endpoints))
                }
            } finally { bytes.fill(0) }
        }) bytes.fill(0)
    }

    private fun prepareHost(pathId: Long, invitation: DirectInvitation) {
        if (pathId != path || attempt != null || hosting != null || phase == WifiDirectPhase.READY ||
            hello?.capabilities?.contains("DIRECT_ANDROID_GO_5G_V1") != true) return
        if (closing || autoSuppressed || wifiWait != null || !platform.hasPermission() ||
            !platform.isWifiEnabled() || session.directRoute()?.kind != PhoneRoute.Kind.RFCOMM) {
            send(invitation.id, "DIRECT_REQUEST", "reason", "GO_SKIP")
            return
        }
        picker = null
        pickerLeases.clear()
        request = invitation.id
        invitationPath = pathId
        inviteUntil = now() + 120_000L
        publish(WifiDirectPhase.NEGOTIATING)
        val token = Any()
        hosting = token
        val requestId = invitation.id
        fun reply(ok: Boolean) {
            if (hosting !== token || closing || path != pathId || attempt != null) return
            if (!ok) releaseHost()
            if (send(requestId, "DIRECT_REQUEST", "reason", if (ok) "GO_READY" else "GO_SKIP") != 0)
                finish("LINK_LOST", false)
        }
        host = runCatching { platform.host(invitation) { ok -> post { reply(ok) } } }.getOrNull()
        if (host == null) reply(false)
    }

    private fun releaseHost() {
        hosting = null
        host?.close()
        host = null
    }

    internal fun onOffer(pathId: Long, invitation: DirectInvitation) = post { offer(pathId, invitation) }
    internal fun onEnd(pathId: Long, id: String, code: String) = post { end(pathId, id, code) }

    private fun end(pathId: Long, id: String, code: String) {
        if (pathId == path && pathId == invitationPath && negotiated() && request == id) finish(code, false)
    }

    private fun offer(pathId: Long, invitation: DirectInvitation) {
        if (pathId != path || !negotiated() || attempt != null || phase == WifiDirectPhase.READY) return
        picker = null
        pickerLeases.clear()
        request = invitation.id
        invitationPath = pathId
        if (session.directRoute()?.kind !in listOf(PhoneRoute.Kind.RFCOMM, PhoneRoute.Kind.LAN) || closing || autoSuppressed) { finish("CLOSED", true); return }
        if (!platform.supported) { finish("NO_ADAPTER", true); return }
        if (!platform.hasPermission()) { finish("PERMISSION_REQUIRED", true); return }
        inviteUntil = now() + 120_000
        attempt = Any()
        publish(WifiDirectPhase.JOINING)
        if (wifiWait != null) waitingOffer = invitation
        else if (platform.isWifiEnabled()) requestNetwork(checkNotNull(attempt), invitation)
        else {
            waitingOffer = invitation
            awaitWifi(null)
        }
    }

    // On a phone-originated request prompt before waiting for the Windows GO.
    // A simultaneous offer takes over the same panel, never a second radio request.
    private fun awaitWifi(reason: String?) {
        val token = Any()
        wifiWait = token
        fun complete(enabled: Boolean) {
            if (closing || wifiWait !== token) return
            wifiWait = null
            val offer = waitingOffer
            waitingOffer = null
            registration?.close()
            registration = null
            when {
                now() >= inviteUntil -> finish("EXPIRED", offer != null)
                !enabled -> finish(if (quiet) "WIFI_OFF" else "JOIN_DECLINED", offer != null)
                offer != null -> requestNetwork(checkNotNull(attempt), offer)
                else -> sendRequest(checkNotNull(request), checkNotNull(reason))
            }
        }
        try {
            registration = platform.requestWifiEnable(quiet) { enabled -> post { complete(enabled) } }
            if (quiet) worker.schedule({ complete(false) }, PhoneTransfers.TURBO_WAIT_MS, TimeUnit.MILLISECONDS)
        } catch (_: RuntimeException) { complete(false) }
    }

    private fun requestNetwork(generation: Any, invitation: DirectInvitation) {
        try {
            val hosted = host?.claim(invitation)
            if (hosted == null) releaseHost()
            val available: (PhoneDirectNetwork) -> Unit = { network ->
                if (!post {
                    if (closing || attempt !== generation || now() >= inviteUntil) network.close()
                    else if (activeNetwork == null) {
                        activeNetwork = network
                        publish(WifiDirectPhase.AUTHENTICATING)
                        dialer.execute { connect(generation, network) }
                    } else if (activeNetwork !== network) network.close()
                }) network.close()
            }
            if (hosted != null) available(hosted)
            else registration = platform.request(invitation.copy(expiresAt = inviteUntil), available,
                { code -> post { if (attempt === generation) finish(code, true) } })
        } catch (error: DirectPlatformFailure) { finish(error.code, true) }
        catch (_: SecurityException) { finish("PERMISSION_REQUIRED", true) }
        catch (_: RuntimeException) { finish("JOIN_UNAVAILABLE", true) }
    }

    private fun connect(generation: Any, network: PhoneDirectNetwork) {
        var code = "JOIN_UNAVAILABLE"
        for (endpoint in network.endpoints) {
            if (closing || stopped || activeNetwork !== network || now() >= inviteUntil) return
            try {
                network.dial(endpoint).use { socket ->
                    if (closing || activeNetwork !== network) return
                    val result = session.runDirect(socket, { !closing && activeNetwork === network && now() < inviteUntil }) { port ->
                        if (closing || activeNetwork !== network || port != endpoint.port) throw IOException("Expired direct route")
                        network.dial(InetSocketAddress(endpoint.address, port))
                    }
                    code = if (result) "LINK_LOST" else "AUTH_FAILED"
                }
                break
            } catch (_: SSLException) { code = "AUTH_FAILED" }
            catch (_: IOException) { }
            catch (_: SecurityException) { code = "PERMISSION_REQUIRED" }
        }
        post { if (attempt === generation && activeNetwork === network) finish(code, true) }
    }

    private fun send(id: String, kind: String, name: String, value: String): Int {
        val selected = hello ?: return -12
        return session.sendDirect(path, selected, id, kind, name, value)
    }

    private fun finish(code: String, notify: Boolean) {
        val id = request ?: return
        request = null
        warmStarted = null
        val silent = quiet
        quiet = false
        val resume = turboFallback
        turboFallback = null
        resume?.invoke()
        if (notify && invitationPath == path && (wifiWait == null || waitingOffer != null)) send(id, "DIRECT_END", "code", if (code == "INTERNET_CONFLICT") "JOIN_UNAVAILABLE" else code)
        release()
        val cooldown = cooldownMs(code)
        if (cooldown > 0L) retryAfter = now() + cooldown
        if (code == "JOIN_DECLINED") autoSuppressed = true
        if (silent || code == "CLOSED" || code == "IDLE") {
            publish(WifiDirectPhase.OFF)
        } else {
            val error = UiErrorCode.entries.firstOrNull { it.name == "DIRECT_$code" } ?: when (code) {
                "AUTH_FAILED" -> UiErrorCode.SESSION_MISMATCH
                "LINK_LOST" -> UiErrorCode.LINK_UNAVAILABLE
                else -> UiErrorCode.PERMISSION_REQUIRED
            }
            publish(WifiDirectPhase.FAILED, error)
        }
    }

    private fun release() {
        picker = null
        pickerLeases.clear()
        attempt = null
        wifiWait = null
        waitingOffer = null
        val network = activeNetwork
        activeNetwork = null
        network?.close()
        releaseHost()
        registration?.close()
        registration = null
    }

    private fun negotiated() = hello?.capabilities?.contains(CAPABILITY) == true

    private fun publish(next: WifiDirectPhase, error: UiErrorCode = UiErrorCode.NONE) {
        val supported = platform.supported
        val hardwareFailure = !supported && next != WifiDirectPhase.OFF && next != WifiDirectPhase.FAILED
        phase = if (hardwareFailure) WifiDirectPhase.FAILED else next
        if (!stopped) changed(WifiDirectState(supported, phase, if (hardwareFailure) UiErrorCode.DIRECT_NO_ADAPTER else error))
    }

    private fun post(action: () -> Unit): Boolean = try {
        if (stopped) false else { worker.execute(action); true }
    } catch (_: RejectedExecutionException) { false }

    @Synchronized override fun close() {
        if (stopped) return
        stopped = true
        closing = true
        activeNetwork?.close()
        worker.execute { release() }
        worker.shutdown()
        dialer.shutdownNow()
    }

    internal companion object {
        private const val CAPABILITY = "WIFI_DIRECT_BOOTSTRAP"

        internal fun cooldownMs(code: String): Long = when (code) {
            "CLOSED", "IDLE" -> 0L
            "JOIN_UNAVAILABLE", "EXPIRED", "LINK_LOST", "BUSY", "WIFI_OFF", "INTERNET_CONFLICT" -> 5_000L
            "PERMISSION_REQUIRED", "NO_ADAPTER", "LEGACY_UNSUPPORTED", "AUTH_FAILED" -> 30_000L
            else -> 30_000L
        }
    }
}
