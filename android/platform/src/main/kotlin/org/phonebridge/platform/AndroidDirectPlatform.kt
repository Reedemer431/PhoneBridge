package org.phonebridge.platform

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiManager
import android.net.wifi.WifiNetworkSpecifier
import android.net.wifi.p2p.WifiP2pConfig
import android.net.wifi.p2p.WifiP2pManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import android.os.SystemClock
import android.telephony.TelephonyManager
import java.io.Closeable
import java.io.IOException
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext

internal data class DirectLinkProperties(val addresses: List<Inet4Address>, val connected: List<DirectPrefix>)
internal data class DirectInternetRoute(val wifi: Boolean, val validated: Boolean, val cellular: Boolean = false,
                                        val vpn: Boolean = false)

internal class DirectInternetPolicy(private val original: DirectInternetRoute, private val supportsConcurrentWifi: Boolean) {
    fun canJoin(cellularReady: Boolean): Boolean = cellularReady || when {
        original.wifi -> supportsConcurrentWifi
        original.cellular -> !original.validated
        else -> true
    }

    fun interrupted(current: DirectInternetRoute, usingCellular: Boolean): Boolean =
        (original.vpn && !current.vpn) || ((original.validated || usingCellular) &&
            (!current.validated || (original.wifi && !usingCellular && !current.wifi)))
}

/** One default-network observer per invitation, including P2P cleanup and cellular setup.
 * All samples and deadlines are serialized on the observer's handler. */
internal class DirectInternetGuard(
    private val now: () -> Long,
    private val interrupted: (Boolean) -> Boolean,
    private val schedule: (Runnable, Long) -> Unit,
    private val cancel: (Runnable) -> Unit,
    private val conflict: () -> Unit,
) : Closeable {
    private var since: Long? = null
    private var pending: Runnable? = null
    private var usingCellular = false
    private var closed = false

    fun check(cellularReady: Boolean = false) {
        if (closed) return
        usingCellular = usingCellular || cellularReady
        if (!interrupted(usingCellular)) {
            since = null
            pending?.let(cancel)
            pending = null
            return
        }
        val time = now()
        val start = since ?: time.also { since = it }
        val remaining = AndroidDirectPlatform.INTERNET_GRACE_MS - (time - start)
        if (remaining <= 0) {
            close()
            conflict()
        } else if (pending == null) {
            val timer = object : Runnable {
                override fun run() {
                    if (pending !== this) return
                    pending = null
                    check()
                }
            }
            pending = timer
            schedule(timer, remaining)
        }
    }

    override fun close() {
        closed = true
        pending?.let(cancel)
        pending = null
    }
}

internal data class DirectPrefix(val address: Inet4Address, val length: Int) {
    fun contains(ip: Inet4Address): Boolean {
        if (length !in 1..30) return false
        val hostMask = -1 ushr length
        val candidate = ByteBuffer.wrap(ip.address).int
        return (candidate and hostMask) !in listOf(0, hostMask) &&
            (candidate and hostMask.inv()) == (ByteBuffer.wrap(address.address).int and hostMask.inv())
    }
}

internal fun matchesDirectGroupName(networkName: String?, expectedSsid: String): Boolean =
    networkName == expectedSsid || networkName.isNullOrBlank() || networkName.equals("<unknown ssid>", ignoreCase = true)

/** Single-handler arbitration. Only one of the two paths may deliver a candidate. */
internal class P2pJoinWindow(start: Long, expiresAt: Long) {
    val deadline = minOf(start + P2P_JOIN_MS, expiresAt)
    var pending = true
        private set

    fun probeTimeout(now: Long, vpnWithoutNetwork: Boolean = false) =
        (deadline - now).coerceIn(0, if (vpnWithoutNetwork) 400 else 1_200).toInt()
    fun accept(now: Long): Boolean {
        if (!pending || now >= deadline) return false
        pending = false
        return true
    }
    fun fallback(cleanup: () -> Unit, retry: () -> Unit) {
        if (!pending) return
        pending = false
        cleanup()
        retry()
    }

    companion object {
        const val P2P_JOIN_MS = 2_500L
    }
}

// Binding-scoped platform instance. Never retain an SSID, password or network object here.
internal data class DirectEnvironment(val handle: Long?, val vpn: Boolean, val cellular: Boolean, val wifi: Boolean)

// Per binding, single-use until authenticated again. A failed association or
// regulatory rejection leaves the next attempt free to choose a different channel.
internal class DirectChannelPreference {
    private var frequency: Int? = null
    private var until = 0L

    @Synchronized fun remember(mhz: Int, now: Long) {
        frequency = mhz.takeIf { it in 5000..5895 }
        until = now + 15 * 60_000
    }

    @Synchronized fun take(now: Long): Int? {
        val candidate = frequency
        frequency = null
        return candidate.takeIf { now < until }
    }
}

internal class DirectPreference {
    private var preferred: DirectEnvironment? = null
    private var until = 0L

    @Synchronized fun remember(environment: DirectEnvironment, now: Long) {
        preferred = environment
        until = now + 15 * 60_000
    }

    @Synchronized fun skipP2p(environment: DirectEnvironment, now: Long): Boolean {
        if (environment != preferred || now >= until) preferred = null
        return preferred != null
    }
}

internal fun internetConflict(specifier: Boolean, originallyWifi: Boolean, concurrent: Boolean,
                              cellularInternet: Boolean, wifiInternet: Boolean) =
    specifier && originallyWifi && !concurrent && !cellularInternet && !wifiInternet

private data class P2pAddress(val name: String, val local: Inet4Address, val prefix: Int) {
    val link = DirectLinkProperties(listOf(local), listOf(DirectPrefix(local, prefix)))

    @Suppress("DEPRECATION")
    fun network(connectivity: ConnectivityManager): Network? = runCatching {
        connectivity.allNetworks.firstOrNull { connectivity.getLinkProperties(it)?.interfaceName == name }
    }.getOrNull()

    fun binding(network: Network?) = DirectSocketBinding(
        { link.takeIf { this in candidates(name) } },
        { socket -> if (network != null) network.bindSocket(socket) else socket.bind(InetSocketAddress(local, 0)) },
    )

    companion object {
        fun candidates(name: String): List<P2pAddress> =
            NetworkInterface.getNetworkInterfaces()?.toList().orEmpty().filter {
                it.name.startsWith("p2p") && it.name == name && it.isUp
            }.flatMap { nic ->
                nic.interfaceAddresses.mapNotNull { address ->
                    val ip = address.address as? Inet4Address ?: return@mapNotNull null
                    if (ip.isAnyLocalAddress || ip.isLoopbackAddress || ip.isMulticastAddress ||
                        (ip.address[0].toInt() and 255) !in 1..223) return@mapNotNull null
                    P2pAddress(nic.name, ip, address.networkPrefixLength.toInt())
                }
            }
    }
}

internal class DirectSocketBinding(
    private val properties: () -> DirectLinkProperties?,
    private val bindToNetwork: (Socket) -> Unit,
) : Closeable {
    private val sockets = mutableSetOf<Socket>()
    private var closed = false

    fun connect(socket: Socket, endpoint: InetSocketAddress, timeout: Int) {
        bind(socket, endpoint)
        socket.connect(endpoint, timeout)
        verify(socket, endpoint)
    }

    @Synchronized private fun bind(socket: Socket, endpoint: InetSocketAddress) {
        if (closed || socket.isConnected || !allows(endpoint, properties())) throw IOException("Direct route unavailable")
        sockets.removeAll(Socket::isClosed)
        bindToNetwork(socket)
        sockets += socket
    }

    @Synchronized private fun verify(socket: Socket, endpoint: InetSocketAddress) {
        val link = properties()
        if (closed || socket !in sockets || socket.remoteSocketAddress != endpoint || !allows(endpoint, link) ||
            link?.addresses?.any { it == socket.localAddress } != true)
            throw IOException("Direct socket did not use the requested interface")
    }

    override fun close() {
        val active = synchronized(this) {
            closed = true
            sockets.toList().also { sockets.clear() }
        }
        active.forEach { runCatching { it.close() } }
    }

    companion object {
        fun allows(endpoint: InetSocketAddress, link: DirectLinkProperties?): Boolean {
            val ip = endpoint.address as? Inet4Address ?: return false
            if (ip.isAnyLocalAddress || ip.isLoopbackAddress || ip.isMulticastAddress ||
                (ip.address[0].toInt() and 255) !in 1..223 || link == null || ip in link.addresses) return false
            return link.connected.any { prefix -> prefix.contains(ip) && link.addresses.any(prefix::contains) }
        }
    }
}

internal class AndroidDirectPlatform(
    private val context: Context,
    private val networks: LocalNetworks,
    private val openWifiPrompt: (Boolean, (Boolean) -> Unit) -> Closeable,
    private val tls: () -> SSLContext,
) : PhoneDirectPlatform {
    private val manager = context.getSystemService(ConnectivityManager::class.java)
    private val wifi = context.getSystemService(WifiManager::class.java)
    override val supported: Boolean = supports(context)

    override fun hasPermission(): Boolean {
        val permission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.NEARBY_WIFI_DEVICES else Manifest.permission.ACCESS_FINE_LOCATION
        return context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED &&
            (Build.VERSION.SDK_INT < 37 ||
                context.checkSelfPermission(Manifest.permission.ACCESS_LOCAL_NETWORK) == PackageManager.PERMISSION_GRANTED)
    }

    override fun isWifiEnabled(): Boolean = wifi?.isWifiEnabled == true

    override fun requestWifiEnable(quiet: Boolean, result: (Boolean) -> Unit) = openWifiPrompt(quiet, result)

    private val preference = DirectPreference()
    private val channels = DirectChannelPreference()

    @Suppress("DEPRECATION")
    private fun ConnectivityManager.hasInternetOn(transport: Int): Boolean = allNetworks.any { network ->
        val caps = getNetworkCapabilities(network) ?: return@any false
        caps.hasTransport(transport) && !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) &&
            caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
    }

    @Suppress("DEPRECATION")
    private fun lowLatencyLock(): Closeable {
        val lock = runCatching {
            wifi?.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "PhoneBridge:Direct")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        }.getOrNull()
        val released = AtomicBoolean()
        return Closeable {
            if (released.compareAndSet(false, true)) runCatching { if (lock?.isHeld == true) lock.release() }
        }
    }

    override fun host(invitation: DirectInvitation, available: (Boolean) -> Unit): PhoneGroup? {
        if (wifi?.is5GHzBandSupported != true || !hasPermission() || !isWifiEnabled()) return null
        val service = context.getSystemService(WifiP2pManager::class.java) ?: return null
        return LocalGroup(service, invitation, available).also { it.start() }
    }

    // A group is only a radio reservation. The phone is still the TLS client and the
    // Windows listener is still the only authority for HELLO and per-file data grants.
    private inner class LocalGroup(
        private val service: WifiP2pManager,
        proposal: DirectInvitation,
        private val result: (Boolean) -> Unit,
    ) : PhoneGroup {
        private val handler = Handler(Looper.getMainLooper())
        private val closed = AtomicBoolean()
        private val lock = lowLatencyLock()
        private val id = proposal.id
        private val ssid = proposal.ssid
        @Volatile private var passphrase: String? = proposal.password
        private var channel: WifiP2pManager.Channel? = null
        private var accepted = false
        private var submitted = false
        private var decided = false
        @Volatile private var local: P2pAddress? = null
        @Volatile private var frequency = 0
        private val deadline = Runnable { decide(false) }

        fun start() {
            handler.post {
                if (closed.get()) return@post
                handler.postDelayed(deadline, 2_500)
                try {
                    val current = service.initialize(context, handler.looper) { decide(false) }
                        ?: return@post decide(false)
                    channel = current
                    service.requestGroupInfo(current) { existing ->
                        if (existing != null || closed.get() || decided) decide(false)
                        else create(current)
                    }
                } catch (_: RuntimeException) { decide(false) }
            }
        }

        private fun create(current: WifiP2pManager.Channel, preferred: Int? = channels.take(SystemClock.elapsedRealtime())) {
            if (decided || closed.get()) return
            try {
                val config = WifiP2pConfig.Builder().setNetworkName(ssid)
                    .setPassphrase(checkNotNull(passphrase))
                    .apply {
                        if (preferred != null) setGroupOperatingFrequency(preferred)
                        else setGroupOperatingBand(WifiP2pConfig.GROUP_OWNER_BAND_5GHZ)
                    }
                    .enablePersistentMode(false).build()
                service.createGroup(current, config, object : WifiP2pManager.ActionListener {
                    override fun onSuccess() {
                        submitted = false
                        accepted = true
                        if (closed.get()) cleanup() else inspect(current)
                    }

                    override fun onFailure(reason: Int) {
                        submitted = false
                        if (closed.get()) cleanup()
                        else if (preferred != null && reason == WifiP2pManager.ERROR) create(current, null)
                        else decide(false)
                    }
                })
                submitted = true
            } catch (_: RuntimeException) { decide(false) }
        }

        private fun inspect(current: WifiP2pManager.Channel) {
            if (closed.get() || decided) return
            try {
                service.requestGroupInfo(current) { group ->
                    if (closed.get() || decided) return@requestGroupInfo
                    val name = group?.`interface`
                    if (name != null && group.isGroupOwner && group.frequency in 5000..5895 &&
                        matchesDirectGroupName(group.networkName, ssid)) {
                        val address = runCatching { P2pAddress.candidates(name).singleOrNull() }.getOrNull()
                        if (address != null) {
                            networks.reserveDirectInterface(name)
                            local = address
                            frequency = group.frequency
                            return@requestGroupInfo decide(true)
                        }
                    }
                    handler.postDelayed({ inspect(current) }, 60)
                }
            } catch (_: RuntimeException) { decide(false) }
        }

        private fun decide(ok: Boolean) {
            if (decided || closed.get()) return
            decided = true
            handler.removeCallbacks(deadline)
            result(ok)
        }

        override fun authenticated() {
            if (!closed.get()) channels.remember(frequency, SystemClock.elapsedRealtime())
        }

        override fun claim(invitation: DirectInvitation): PhoneDirectNetwork? {
            if (closed.get() || invitation.id != id || invitation.ssid != ssid ||
                invitation.password != passphrase) return null
            passphrase = null
            val address = local ?: return null
            val candidates = invitation.endpoints.filter { DirectSocketBinding.allows(it, address.link) }
            if (candidates.isEmpty()) throw DirectPlatformFailure("JOIN_UNAVAILABLE")
            val connectivity = checkNotNull(manager)
            val network = address.network(connectivity)
            val binding = address.binding(network)
            val quickProbe = AtomicBoolean(network == null && connectivity.internetRoute().vpn)
            return object : PhoneDirectNetwork {
                override val endpoints = candidates
                override fun dial(endpoint: InetSocketAddress) = connectLanTls(tls(), endpoint, isolated = binding,
                    connectTimeoutMs = if (quickProbe.getAndSet(false)) 400 else 3_000)
                override fun close() = binding.close()
            }
        }

        override fun close() {
            if (!closed.compareAndSet(false, true)) return
            passphrase = null
            lock.close()
            handler.post {
                handler.removeCallbacks(deadline)
                handler.postDelayed({ dispose() }, 1_200)
                if (!submitted) cleanup()
            }
        }

        private fun cleanup() {
            val current = channel ?: return
            if (!accepted) return dispose()
            try {
                service.requestGroupInfo(current) { group ->
                    if (channel !== current) return@requestGroupInfo
                    // Never remove an unnamed replacement group. Closing our channel
                    // releases an unidentifiable, nonpersistent reservation.
                    if (group?.isGroupOwner == true && group.networkName == ssid &&
                        (local == null || group.`interface` == local?.name)) runCatching { service.removeGroup(current, null) }
                    dispose()
                }
            } catch (_: RuntimeException) { dispose() }
        }

        private fun dispose() {
            local?.let { networks.releaseDirectInterface(it.name) }
            local = null
            val current = channel
            channel = null
            runCatching { current?.close() }
        }
    }

    override fun request(invitation: DirectInvitation, ready: (PhoneDirectNetwork) -> Unit, failed: (String) -> Unit): Closeable {
        if (!supported) throw DirectPlatformFailure("NO_ADAPTER")
        if (!hasPermission()) throw DirectPlatformFailure("PERMISSION_REQUIRED")
        if (!isWifiEnabled()) throw DirectPlatformFailure("WIFI_OFF")
        val manager = checkNotNull(manager)
        val originalInternet = manager.internetRoute()
        val p2p = if (context.packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI_DIRECT))
            context.getSystemService(WifiP2pManager::class.java) else null
        val handler = Handler(Looper.getMainLooper())
        val closed = AtomicBoolean()
        val concurrent = Build.VERSION.SDK_INT >= 31 && wifi?.isStaConcurrencyForLocalOnlyConnectionsSupported == true
        val environment = DirectEnvironment(manager.activeNetwork?.networkHandle, originalInternet.vpn,
            originalInternet.cellular, originalInternet.wifi)
        val onSpecifier = AtomicBoolean(false)
        val guard = DirectInternetGuard(SystemClock::elapsedRealtime, {
            // A missing sample or VPN validation transition does not prove loss of Internet.
            onSpecifier.get() && originalInternet.wifi && !concurrent && runCatching {
                internetConflict(true, originalInternet.wifi, concurrent,
                    manager.hasInternetOn(NetworkCapabilities.TRANSPORT_CELLULAR),
                    manager.hasInternetOn(NetworkCapabilities.TRANSPORT_WIFI))
            }.getOrDefault(false)
        }, { task, delay -> handler.postDelayed(task, delay) }, { handler.removeCallbacks(it) }) {
            if (!closed.get()) failed("INTERNET_CONFLICT")
        }
        fun recheck(cellularReady: Boolean) {
            if (Looper.myLooper() == handler.looper) {
                if (!closed.get()) guard.check(cellularReady)
            } else handler.post { if (!closed.get()) guard.check(cellularReady) }
        }
        val observer = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) = recheck(false)
            override fun onLost(network: Network) = recheck(false)
            override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) = recheck(false)
        }
        val latency = lowLatencyLock()
        fun stopGuard() {
            latency.close()
            closed.set(true)
            handler.post { guard.close() }
            runCatching { manager.unregisterNetworkCallback(observer) }
        }
        try {
            manager.registerDefaultNetworkCallback(observer, handler)
            fun specifier(): Closeable {
                onSpecifier.set(true)
                return requestSpecifier(invitation, originalInternet, ready, failed, ::recheck)
            }
            val attempt = if (p2p == null || preference.skipP2p(environment, SystemClock.elapsedRealtime())) specifier()
                else P2pAttempt(p2p, manager, invitation, environment, ready, failed, ::specifier).also { it.start() }
            return Closeable {
                if (closed.compareAndSet(false, true)) {
                    stopGuard()
                    attempt.close()
                }
            }
        } catch (error: Exception) {
            stopGuard()
            throw error
        }
    }

    // This attempt's handler serializes group callbacks, socket probe and handoff to the specifier.
    private inner class P2pAttempt(
        private val p2p: WifiP2pManager,
        private val connectivity: ConnectivityManager,
        private val invitation: DirectInvitation,
        private val environment: DirectEnvironment,
        private val ready: (PhoneDirectNetwork) -> Unit,
        private val failed: (String) -> Unit,
        private val joinSpecifier: () -> Closeable,
    ) : Closeable {
        private val closed = AtomicBoolean()
        private val thread = HandlerThread("phonebridge-direct-p2p").apply { start() }
        private val handler = Handler(thread.looper)
        private val window = P2pJoinWindow(SystemClock.elapsedRealtime(), invitation.expiresAt)
        private var channel: WifiP2pManager.Channel? = null
        private var submitted = false
        private var accepted = false
        private var checkingGroup = false
        private var released = false
        private val cleanupTimeout = Runnable { disposeChannel() }
        private var reservedInterface: String? = null
        private var route: PhoneDirectNetwork? = null
        private var specifier: Closeable? = null
        private val timeout = Runnable { fallback(remember = accepted && environment.vpn) }

        fun start() {
            handler.post {
                if (closed.get()) return@post
                handler.postDelayed(timeout, (window.deadline - SystemClock.elapsedRealtime()).coerceAtLeast(0))
                try {
                    val current = p2p.initialize(context, thread.looper) {
                        if (!closed.get() && !released && channel != null) {
                            if (window.pending) fallback() else failed("LINK_LOST")
                        }
                    } ?: return@post fallback()
                    channel = current
                    // Do not remove a group that was already active before our attempt.
                    p2p.requestGroupInfo(current) { existing ->
                        if (closed.get() || !window.pending) return@requestGroupInfo
                        if (existing != null) fallback() else connect(current)
                    }
                } catch (_: RuntimeException) { fallback() }
            }
        }

        private fun connect(current: WifiP2pManager.Channel) {
            try {
                val config = WifiP2pConfig.Builder()
                    .setNetworkName(invitation.ssid)
                    .setPassphrase(invitation.password)
                    .apply {
                        if (wifi?.is5GHzBandSupported == true)
                            setGroupOperatingBand(WifiP2pConfig.GROUP_OWNER_BAND_5GHZ)
                    }
                    .enablePersistentMode(false)
                    .build()
                p2p.connect(current, config, object : WifiP2pManager.ActionListener {
                    override fun onFailure(reason: Int) {
                        submitted = false
                        if (closed.get() || !window.pending) releaseP2p() else fallback()
                    }
                    override fun onSuccess() {
                        submitted = false
                        accepted = true
                        if (closed.get() || !window.pending) releaseP2p() else inspect(current)
                    }
                })
                submitted = true
            } catch (_: RuntimeException) { fallback() }
        }

        private fun inspect(current: WifiP2pManager.Channel) {
            if (closed.get() || !window.pending) return
            try {
                p2p.requestGroupInfo(current) { group ->
                    if (closed.get() || !window.pending) return@requestGroupInfo
                    val name = group?.`interface`
                    if (accepted && name != null && !group.isGroupOwner && matchesDirectGroupName(group.networkName, invitation.ssid)) {
                        val addresses = runCatching { P2pAddress.candidates(name) }.getOrElse { return@requestGroupInfo fallback() }
                        for (address in addresses) {
                            val endpoints = invitation.endpoints.filter { DirectSocketBinding.allows(it, address.link) }
                            if (endpoints.isNotEmpty()) return@requestGroupInfo probe(address, endpoints)
                        }
                    }
                    handler.postDelayed({ inspect(current) }, 80)
                }
            } catch (_: RuntimeException) { fallback() }
        }

        private fun probe(address: P2pAddress, endpoints: List<InetSocketAddress>) {
            val network = address.network(connectivity)
            val vpnWithoutNetwork = network == null && connectivity.internetRoute().vpn
            val binding = address.binding(network)
            networks.reserveDirectInterface(address.name)
            reservedInterface = address.name
            try {
                val wait = window.probeTimeout(SystemClock.elapsedRealtime(), vpnWithoutNetwork)
                if (wait == 0) return fallback()
                Socket().use { binding.connect(it, endpoints.first(), wait) }
                if (closed.get() || !window.accept(SystemClock.elapsedRealtime())) return fallback()
                handler.removeCallbacks(timeout)
                val candidate = object : PhoneDirectNetwork {
                    override val endpoints = endpoints
                    override fun dial(endpoint: InetSocketAddress) = connectLanTls(tls(), endpoint, isolated = binding)
                    override fun close() = binding.close()
                }
                route = candidate
                ready(candidate)
            } catch (_: Exception) { fallback(remember = vpnWithoutNetwork) }
            finally {
                if (route == null) {
                    binding.close()
                    if (reservedInterface == address.name) {
                        reservedInterface = null
                        networks.releaseDirectInterface(address.name)
                    }
                }
            }
        }

        private fun releaseP2p() {
            released = true
            handler.removeCallbacks(timeout)
            route?.close()
            route = null
            reservedInterface?.let {
                reservedInterface = null
                networks.releaseDirectInterface(it)
            }
            val current = channel ?: return disposeChannel()
            if (!handler.hasCallbacks(cleanupTimeout)) handler.postDelayed(cleanupTimeout, 1_200)
            // A delayed onSuccess must still clean up the attempt. A rejected connect must never
            // cancel another application's negotiation or remove a group we do not own.
            if (submitted || checkingGroup) return
            if (!accepted) return disposeChannel()
            checkingGroup = true
            try {
                p2p.requestGroupInfo(current) { group ->
                    if (channel !== current) return@requestGroupInfo
                    runCatching {
                        if (group == null) p2p.cancelConnect(current, null)
                        else if (accepted && !group.isGroupOwner && matchesDirectGroupName(group.networkName, invitation.ssid))
                            p2p.removeGroup(current, null)
                    }
                    disposeChannel()
                }
            } catch (_: RuntimeException) { disposeChannel() }
        }

        private fun disposeChannel() {
            handler.removeCallbacks(cleanupTimeout)
            val current = channel
            channel = null
            runCatching { current?.close() }
            if (closed.get()) {
                specifier?.close()
                specifier = null
                thread.quitSafely()
            }
        }

        private fun fallback(remember: Boolean = false) {
            if (closed.get()) return
            // Queue release first, without waiting for group-info or the cleanup watchdog.
            window.fallback(::releaseP2p) {
                if (remember) preference.remember(environment, SystemClock.elapsedRealtime())
                startSpecifier()
            }
        }

        private fun startSpecifier() {
            if (closed.get()) return
            try {
                if (SystemClock.elapsedRealtime() >= invitation.expiresAt) failed("EXPIRED")
                else specifier = joinSpecifier()
            } catch (error: DirectPlatformFailure) { failed(error.code) }
            catch (_: SecurityException) { failed("PERMISSION_REQUIRED") }
            catch (_: RuntimeException) { failed("JOIN_UNAVAILABLE") }
        }

        override fun close() {
            if (!closed.compareAndSet(false, true)) return
            handler.post { releaseP2p() }
        }
    }

    private fun requestSpecifier(invitation: DirectInvitation, originalInternet: DirectInternetRoute,
                                 ready: (PhoneDirectNetwork) -> Unit, failed: (String) -> Unit,
                                 recheck: (Boolean) -> Unit): Closeable {
        val manager = checkNotNull(manager)
        recheck(false)
        val policy = DirectInternetPolicy(originalInternet,
            Build.VERSION.SDK_INT >= 31 && wifi?.isStaConcurrencyForLocalOnlyConnectionsSupported == true)
        val requestCellular = originalInternet.cellular || mobileDataEnabled()
        if (!requestCellular && !policy.canJoin(cellularReady = false)) throw DirectPlatformFailure("INTERNET_CONFLICT")
        val candidates = invitation.endpoints
        val gate = Any()
        var closed = false
        var decided = false
        var hotspotRequested = false
        var selected: Network? = null
        var owner: PhoneDirectNetwork? = null
        val handler = Handler(Looper.getMainLooper())
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) {
                val route = synchronized(gate) {
                    if (closed || owner != null) return
                    val name = properties.interfaceName ?: return
                    val link = properties.directProperties()
                    val endpoints = candidates.filter { DirectSocketBinding.allows(it, link) }
                    if (endpoints.isEmpty()) return
                    networks.reserveDirect(network, name)
                    val binding = DirectSocketBinding({ manager.getLinkProperties(network)?.directProperties() }, network::bindSocket)
                    selected = network
                    object : PhoneDirectNetwork {
                        private val released = AtomicBoolean()
                        override val endpoints = endpoints
                        override fun dial(endpoint: InetSocketAddress) = connectLanTls(tls(), endpoint, isolated = binding)
                        override fun close() {
                            if (!released.compareAndSet(false, true)) return
                            binding.close()
                        }
                    }.also { owner = it }
                }
                ready(route)
                recheck(false)
            }

            override fun onUnavailable() = failed("JOIN_UNAVAILABLE")

            override fun onLost(network: Network) {
                if (synchronized(gate) { !closed && selected == network }) failed("LINK_LOST")
            }
        }
        val specifier = WifiNetworkSpecifier.Builder().setSsid(invitation.ssid).setWpa2Passphrase(invitation.password)
            .apply {
                // Some ROMs treat "preferred" as an exclusive scan list. Never guess a
                // channel: use only a matching, recent BSS or let the system scan all bands.
                if (Build.VERSION.SDK_INT >= 34 && wifi?.is5GHzBandSupported == true) runCatching {
                    val now = SystemClock.elapsedRealtimeNanos() / 1000
                    val match = wifi.scanResults.firstOrNull {
                        it.wifiSsid?.toString() == "\"" + invitation.ssid + "\"" &&
                            it.frequency in 5000..5895 && now - it.timestamp in 0..1_000_000L
                    }
                    if (match != null && wifi.maxNumberOfChannelsPerNetworkSpecifierRequest > 0)
                        setPreferredChannelsFrequenciesMhz(intArrayOf(match.frequency))
                }
            }.build()
        val hotspotRequest = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).setNetworkSpecifier(specifier).build()
        fun startHotspot(cellularReady: Boolean) {
            val error = synchronized(gate) {
                if (closed) return
                if (decided) {
                    if (!hotspotRequested) return
                    return@synchronized null
                }
                decided = true
                if (!policy.canJoin(cellularReady)) "INTERNET_CONFLICT"
                else try {
                    val remaining = (invitation.expiresAt - SystemClock.elapsedRealtime()).coerceAtMost(120_000)
                    if (remaining <= 0) return@synchronized "EXPIRED"
                    manager.requestNetwork(hotspotRequest, callback, remaining.toInt())
                    hotspotRequested = true
                    null
                } catch (_: SecurityException) { "PERMISSION_REQUIRED" }
                catch (_: RuntimeException) { "JOIN_UNAVAILABLE" }
            }
            if (error != null) failed(error) else recheck(cellularReady)
        }
        val cellularTimeout = Runnable { startHotspot(cellularReady = false) }
        val cellularCallback = object : ConnectivityManager.NetworkCallback() {
            override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) &&
                    caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) {
                    handler.removeCallbacks(cellularTimeout)
                    startHotspot(cellularReady = true)
                } else recheck(false)
            }

            override fun onLost(network: Network) = recheck(false)

            override fun onUnavailable() {
                handler.removeCallbacks(cellularTimeout)
                startHotspot(cellularReady = false)
            }
        }
        val release = Closeable {
            val (route, network) = synchronized(gate) {
                if (closed) return@Closeable
                closed = true
                (owner to selected).also { owner = null; selected = null }
            }
            route?.close()
            handler.removeCallbacks(cellularTimeout)
            runCatching { manager.unregisterNetworkCallback(callback) }
            network?.let(networks::releaseDirect)
            if (requestCellular) runCatching { manager.unregisterNetworkCallback(cellularCallback) }
        }
        try {
            if (requestCellular) {
                val cellularRequest = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_CELLULAR)
                    .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).build()
                if (manager.hasInternetOn(NetworkCapabilities.TRANSPORT_CELLULAR)) {
                    manager.requestNetwork(cellularRequest, cellularCallback, handler)
                    startHotspot(cellularReady = true)
                } else {
                    synchronized(gate) {
                        manager.requestNetwork(cellularRequest, cellularCallback, handler)
                        handler.postDelayed(cellularTimeout, CELLULAR_WAIT_MS)
                    }
                }
            } else startHotspot(cellularReady = false)
        }
        catch (error: RuntimeException) { release.close(); throw error }
        return release
    }

    private fun mobileDataEnabled(): Boolean {
        if (!context.packageManager.hasSystemFeature(PackageManager.FEATURE_TELEPHONY)) return false
        return try { context.getSystemService(TelephonyManager::class.java)?.isDataEnabled == true }
        catch (_: SecurityException) { true } // Let the system decide whether it can provide a cellular network.
        catch (_: UnsupportedOperationException) { false }
    }

    private fun NetworkCapabilities.hasValidatedInternet(): Boolean =
        hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) && hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)

    private fun ConnectivityManager.internetRoute(): DirectInternetRoute {
        val caps = getNetworkCapabilities(activeNetwork) ?: return DirectInternetRoute(wifi = false, validated = false)
        val hasInternet = caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
        return DirectInternetRoute(
            wifi = hasInternet && caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI),
            validated = caps.hasValidatedInternet(),
            cellular = hasInternet && caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR),
            vpn = caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN),
        )
    }

    private fun LinkProperties.directProperties() = DirectLinkProperties(
        linkAddresses.mapNotNull { it.address as? Inet4Address },
        routes.mapNotNull { route ->
            val prefix = route.destination
            val address = prefix.address as? Inet4Address ?: return@mapNotNull null
            if (route.`interface` == interfaceName && !route.hasGateway()) DirectPrefix(address, prefix.prefixLength) else null
        },
    )

    companion object {
        internal const val INTERNET_GRACE_MS = 10_000L
        internal const val CELLULAR_WAIT_MS = 2_500L
        fun supports(context: Context): Boolean = Build.VERSION.SDK_INT >= 29 &&
            context.getSystemService(ConnectivityManager::class.java) != null &&
            context.packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI)
    }
}
