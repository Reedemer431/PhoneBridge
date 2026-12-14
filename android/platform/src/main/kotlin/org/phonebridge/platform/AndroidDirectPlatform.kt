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
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.telephony.TelephonyManager
import java.io.Closeable
import java.io.IOException
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext

internal data class DirectLinkProperties(val addresses: List<Inet4Address>, val connected: List<DirectPrefix>)
internal data class DirectInternetRoute(val wifi: Boolean, val validated: Boolean, val cellular: Boolean = false)

internal class DirectInternetPolicy(private val original: DirectInternetRoute, private val supportsConcurrentWifi: Boolean) {
    fun canJoin(cellularReady: Boolean): Boolean = cellularReady || when {
        original.wifi -> supportsConcurrentWifi
        original.cellular -> !original.validated
        else -> true
    }

    fun interrupted(current: DirectInternetRoute, usingCellular: Boolean): Boolean =
        (original.validated || usingCellular) &&
            (!current.validated || (original.wifi && !usingCellular && !current.wifi))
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
    private val openWifiPrompt: ((Boolean) -> Unit) -> Closeable,
    private val tls: () -> SSLContext,
) : PhoneDirectPlatform {
    private val manager = context.getSystemService(ConnectivityManager::class.java)
    private val wifi = context.getSystemService(WifiManager::class.java)
    override val supported: Boolean = supports(context)

    override fun hasPermission(): Boolean {
        val permission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.NEARBY_WIFI_DEVICES else Manifest.permission.ACCESS_FINE_LOCATION
        return context.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED
    }

    override fun isWifiEnabled(): Boolean = wifi?.isWifiEnabled == true

    override fun requestWifiEnable(result: (Boolean) -> Unit): Closeable = openWifiPrompt(result)

    override fun request(invitation: DirectInvitation, ready: (PhoneDirectNetwork) -> Unit, failed: (String) -> Unit): Closeable {
        if (!supported) throw DirectPlatformFailure("NO_ADAPTER")
        if (!hasPermission()) throw DirectPlatformFailure("PERMISSION_REQUIRED")
        if (!isWifiEnabled()) throw DirectPlatformFailure("WIFI_OFF")
        val manager = checkNotNull(manager)
        val originalInternet = manager.internetRoute()
        val policy = DirectInternetPolicy(originalInternet,
            Build.VERSION.SDK_INT >= 31 && wifi?.isStaConcurrencyForLocalOnlyConnectionsSupported == true)
        val requestCellular = originalInternet.cellular || mobileDataEnabled()
        if (!requestCellular && !policy.canJoin(cellularReady = false)) throw DirectPlatformFailure("INTERNET_CONFLICT")
        val candidates = invitation.endpoints
        val gate = Any()
        var closed = false
        var decided = false
        var hotspotRequested = false
        var usingCellular = false
        var selected: Network? = null
        var owner: PhoneDirectNetwork? = null
        val handler = Handler(Looper.getMainLooper())
        val checkInternet = Runnable {
            val mobileRoute = synchronized(gate) {
                if (!closed && hotspotRequested && (originalInternet.validated || owner != null)) usingCellular else null
            } ?: return@Runnable
            if (policy.interrupted(manager.internetRoute(), mobileRoute)) failed("INTERNET_CONFLICT")
        }
        fun scheduleInternetCheck() = synchronized(gate) {
            if (!closed && hotspotRequested && !handler.hasCallbacks(checkInternet))
                handler.postDelayed(checkInternet, INTERNET_GRACE_MS)
            Unit
        }
        val internetCallback = object : ConnectivityManager.NetworkCallback() {
            override fun onLost(network: Network) = scheduleInternetCheck()
            override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) = scheduleInternetCheck()
        }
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
                scheduleInternetCheck()
            }

            override fun onUnavailable() = failed("JOIN_UNAVAILABLE")

            override fun onLost(network: Network) {
                if (synchronized(gate) { !closed && selected == network }) failed("LINK_LOST")
            }
        }
        val specifier = WifiNetworkSpecifier.Builder().setSsid(invitation.ssid).setWpa2Passphrase(invitation.password).build()
        val hotspotRequest = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).setNetworkSpecifier(specifier).build()
        fun startHotspot(cellularReady: Boolean) {
            val error = synchronized(gate) {
                if (closed) return
                if (decided) {
                    if (hotspotRequested && cellularReady) usingCellular = true
                    return
                }
                decided = true
                if (!policy.canJoin(cellularReady)) "INTERNET_CONFLICT"
                else try {
                    usingCellular = cellularReady
                    manager.requestNetwork(hotspotRequest, callback, 120_000)
                    hotspotRequested = true
                    null
                } catch (_: SecurityException) { "PERMISSION_REQUIRED" }
                catch (_: RuntimeException) { "JOIN_UNAVAILABLE" }
            }
            if (error != null) failed(error)
        }
        val cellularTimeout = Runnable { startHotspot(cellularReady = false) }
        val cellularCallback = object : ConnectivityManager.NetworkCallback() {
            override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) && caps.hasValidatedInternet()) {
                    handler.removeCallbacks(cellularTimeout)
                    startHotspot(cellularReady = true)
                }
                scheduleInternetCheck()
            }

            override fun onLost(network: Network) = scheduleInternetCheck()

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
            handler.removeCallbacks(checkInternet)
            handler.removeCallbacks(cellularTimeout)
            runCatching { manager.unregisterNetworkCallback(callback) }
            network?.let(networks::releaseDirect)
            if (originalInternet.validated || requestCellular) runCatching { manager.unregisterNetworkCallback(internetCallback) }
            if (requestCellular) runCatching { manager.unregisterNetworkCallback(cellularCallback) }
        }
        try {
            if (originalInternet.validated || requestCellular) manager.registerDefaultNetworkCallback(internetCallback, handler)
            if (requestCellular) {
                val cellularRequest = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_CELLULAR)
                    .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).build()
                synchronized(gate) {
                    manager.requestNetwork(cellularRequest, cellularCallback, handler)
                    handler.postDelayed(cellularTimeout, CELLULAR_WAIT_MS)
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
        private const val INTERNET_GRACE_MS = 2_000L
        private const val CELLULAR_WAIT_MS = 10_000L
        fun supports(context: Context): Boolean = Build.VERSION.SDK_INT >= 29 &&
            context.getSystemService(ConnectivityManager::class.java) != null &&
            context.packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI)
    }
}
