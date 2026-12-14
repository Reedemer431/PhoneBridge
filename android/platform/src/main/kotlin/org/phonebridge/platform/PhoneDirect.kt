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
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket

internal data class DirectInvitation(
    val id: String, val ssid: String, val password: String, val endpoints: List<InetSocketAddress>,
)

internal interface PhoneDirectPlatform {
    val supported: Boolean
    fun hasPermission(): Boolean
    fun isWifiEnabled(): Boolean
    fun requestWifiEnable(result: (Boolean) -> Unit): Closeable
    fun request(invitation: DirectInvitation, ready: (PhoneDirectNetwork) -> Unit, failed: (String) -> Unit): Closeable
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
    @Volatile private var inviteUntil = 0L
    private var autoSuppressed = false
    private var attempt: Any? = null
    private var registration: Closeable? = null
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
            if (path == id) { path = 0; hello = null; finish("LINK_LOST", false) }
        } else {
            if (path != id) finish("LINK_LOST", false)
            path = id; hello = negotiated
        }
    }

    fun routeChanged(route: PhoneRoute?) = post {
        if (route?.kind == PhoneRoute.Kind.LAN) finish("CLOSED", true)
        else if (route?.kind == PhoneRoute.Kind.DIRECT) {
            if (phase != WifiDirectPhase.READY && request != null && activeNetwork != null &&
                !closing && now() < inviteUntil && "LAN_TRANSFER" in route.hello.capabilities) publish(WifiDirectPhase.READY)
        }
        else if (phase == WifiDirectPhase.READY) finish("LINK_LOST", true)
    }

    fun enable(enabled: Boolean): UiCommandResult {
        if (stopped) return PhoneTransfers.failure(UiErrorCode.DEVICE_UNBOUND)
        if (!enabled) {
            closing = true
            activeNetwork?.close()
            post { autoSuppressed = true; finish("CLOSED", true); publish(WifiDirectPhase.OFF) }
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
        post { closing = false; autoSuppressed = false; trigger("USER") }
        return accepted("正在建立无线直连")
    }

    private fun accepted(text: String) = UiCommandResult.ok(UUID.randomUUID().toString(), text)

    fun request(reason: String) = post { trigger(reason) }

    private fun trigger(reason: String) {
        val route = session.directRoute()?.kind
        if (!platform.supported || (route != PhoneRoute.Kind.RFCOMM && !(route == PhoneRoute.Kind.LAN && reason == "USER")) ||
            closing || autoSuppressed ||
            request != null || !negotiated()) return
        if (!platform.hasPermission()) { autoSuppressed = true; publish(WifiDirectPhase.FAILED, UiErrorCode.PERMISSION_REQUIRED); return }
        val id = UUID.randomUUID().toString()
        request = id
        inviteUntil = now() + 120_000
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
                if (message.getString("type") == "DIRECT_END") end(id, requestId, message.getString("code"))
                else {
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

    internal fun onOffer(pathId: Long, invitation: DirectInvitation) = post { offer(pathId, invitation) }
    internal fun onEnd(pathId: Long, id: String, code: String) = post { end(pathId, id, code) }

    private fun end(pathId: Long, id: String, code: String) {
        if (pathId == path && negotiated() && request == id) finish(code, false)
    }

    private fun offer(pathId: Long, invitation: DirectInvitation) {
        if (pathId != path || !negotiated() || attempt != null || phase == WifiDirectPhase.READY) return
        request = invitation.id
        if (session.directRoute()?.kind !in listOf(PhoneRoute.Kind.RFCOMM, PhoneRoute.Kind.LAN) || closing || autoSuppressed) { finish("CLOSED", true); return }
        if (!platform.supported) { finish("NO_ADAPTER", true); return }
        if (!platform.hasPermission()) { finish("PERMISSION_REQUIRED", true); return }
        inviteUntil = now() + 120_000
        val generation = Any()
        attempt = generation
        publish(WifiDirectPhase.JOINING)
        if (platform.isWifiEnabled()) {
            requestNetwork(generation, invitation)
        } else {
            var waitingForWifi = true
            registration = platform.requestWifiEnable { enabled ->
                post {
                    if (!waitingForWifi || closing || attempt !== generation) return@post
                    waitingForWifi = false
                    if (now() >= inviteUntil) finish("EXPIRED", true)
                    else if (!enabled) finish("JOIN_DECLINED", true)
                    else {
                        registration?.close()
                        registration = null
                        requestNetwork(generation, invitation)
                    }
                }
            }
        }
    }

    private fun requestNetwork(generation: Any, invitation: DirectInvitation) {
        try {
            registration = platform.request(invitation, { network ->
                if (!post {
                    if (closing || attempt !== generation || now() >= inviteUntil) network.close()
                    else if (activeNetwork == null) {
                        activeNetwork = network
                        publish(WifiDirectPhase.AUTHENTICATING)
                        dialer.execute { connect(generation, network) }
                    } else if (activeNetwork !== network) network.close()
                }) network.close()
            }, { code -> post { if (attempt === generation) finish(code, true) } })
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
        if (notify) send(id, "DIRECT_END", "code", if (code == "INTERNET_CONFLICT") "JOIN_UNAVAILABLE" else code)
        release()
        if (code == "CLOSED" || code == "IDLE") publish(WifiDirectPhase.OFF)
        else {
            autoSuppressed = true
            val error = UiErrorCode.entries.firstOrNull { it.name == "DIRECT_$code" } ?: when (code) {
                "AUTH_FAILED" -> UiErrorCode.SESSION_MISMATCH
                "LINK_LOST" -> UiErrorCode.LINK_UNAVAILABLE
                else -> UiErrorCode.PERMISSION_REQUIRED
            }
            publish(WifiDirectPhase.FAILED, error)
        }
    }

    private fun release() {
        attempt = null
        val network = activeNetwork
        activeNetwork = null
        network?.close()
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

    private companion object { const val CAPABILITY = "WIFI_DIRECT_BOOTSTRAP" }
}
