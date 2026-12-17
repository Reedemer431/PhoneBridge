package org.phonebridge.platform

import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothSocket
import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import java.io.Closeable
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.security.GeneralSecurityException
import java.util.ArrayDeque
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.Semaphore
import java.util.concurrent.TimeUnit
import com.phonebridge.feature.ui.contracts.UiCommandResult
import com.phonebridge.feature.ui.contracts.UiErrorCode
import com.phonebridge.feature.ui.contracts.WifiDirectState

internal class PhoneLanLink(
    private val context: Context,
    private val identity: (String) -> LanIdentity,
    private val networks: LocalNetworks,
    private val openWifiPrompt: (Boolean, (Boolean) -> Unit) -> Closeable,
    private val recoveredConfirmation: () -> Unit,
    private val ready: (PhoneRoute?) -> Unit,
    private val metrics: (LanMetrics) -> Unit,
    private val candidatesChanged: (List<String>) -> Unit,
    private val transfers: PhoneTransfers? = null,
    private val companionAddress: (String) -> String? = { null },
    private val directChanged: (WifiDirectState) -> Unit = {},
    private val bluetoothChanged: (Boolean) -> Unit = {},
    private val pairingAddress: (String) -> String? = { null },
    private val testReceipt: (String, String) -> Unit = { _, _ -> },
    private val computerNamed: (String, String) -> Unit = { _, _ -> },
) {
    private val worker = Executors.newSingleThreadExecutor()
    private val radioWorker = Executors.newSingleThreadExecutor()
    private val radioTimeout = Executors.newSingleThreadScheduledExecutor()
    private val connectionManager = context.getSystemService(ConnectivityManager::class.java)
    private val discovery = LanDiscovery(context, ::serviceChanged)
    private val udp = UdpLanDiscovery(networks)
    private val lastConnection = context.getSharedPreferences("last-lan-connection", Context.MODE_PRIVATE)
    private val wake = Semaphore(0)
    private val radioWake = Semaphore(0)
    @Volatile private var bluetoothEnabled = context.getSharedPreferences("connection_preferences", Context.MODE_PRIVATE)
        .getBoolean("bluetooth_backup", true)

    fun setBluetoothBackup(enabled: Boolean) {
        synchronized(gate) {
            bluetoothEnabled = enabled
            if (!enabled) radioSocket?.let { runCatching { it.close() } }
            signal()
        }
    }
    private val gate = Any()
    private val callback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) {
            if (!manuallyDisconnected) signal()
        }
        override fun onLost(network: Network) {
            synchronized(gate) { if (currentNetwork == network) lanSocket?.let { runCatching { it.close() } } }
            if (!manuallyDisconnected) signal()
        }
    }
    @Volatile private var bindingEpoch = 0L
    private val attempts = PhoneConnectionAttempts()
    private val manuallyDisconnected get() = attempts.paused
    val isManuallyDisconnected: Boolean get() = manuallyDisconnected
    private var decision: PairDecision? = null
    private var sender: LanNotificationSession? = null
    @Volatile private var direct: PhoneDirect? = null
    private var radioSocket: BluetoothSocket? = null
    private var lanSocket: Socket? = null
    private var currentNetwork: Network? = null
    private var started = false

    fun startDiscovery(forPairing: Boolean = false) = synchronized(gate) {
        if (forPairing || !manuallyDisconnected) discovery.start()
    }
    fun stopDiscovery() {
        discovery.stop()
    }
    fun pairingEndpoints(): List<InetSocketAddress> = discovery.pairing()
    fun udpPairingEndpoints(): List<InetSocketAddress> = udp.discover().map { it.pair }

    fun publishPairingFallback() {
        val endpoints = (discovery.pairing() + udpPairingEndpoints()).distinct()
        candidatesChanged(endpoints.map(PairWire::endpointText))
    }

    fun install(binding: PairDecision?) {
        val next: Long
        val sessionEpoch: Long
        synchronized(gate) {
            if (binding?.tuple == decision?.tuple) return
            sessionEpoch = ++bindingEpoch
            next = attempts.reset()
            direct?.close()
            direct = null
            radioSocket?.let { runCatching { it.close() } }
            radioSocket = null
            lanSocket?.let { runCatching { it.close() } }
            lanSocket = null
            sender?.close()
            sender = null
            currentNetwork = null
            decision = binding
            transfers?.install(binding?.tuple?.bindingId)
            if (binding == null || lastConnection.getString("binding", null) != binding.tuple.bindingId)
                lastConnection.edit().clear().apply()
            ready(null)
            bluetoothChanged(false)
            directChanged(WifiDirectState(supported = AndroidDirectPlatform.supports(context)))
            metrics(LanMetrics())
            signal()
            if (binding == null) return
            if (!started) {
                started = true
                val request = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                    .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET).build()
                runCatching { connectionManager.registerNetworkCallback(request, callback) }
            }
            installSession(sessionEpoch, checkNotNull(binding))
        }
        worker.execute { runLink(next, binding!!) }
        radioWorker.execute { runBluetooth(next, binding!!) }
    }

    private fun installSession(epoch: Long, binding: PairDecision) {
        var coordinator: PhoneDirect? = null
        val session = LanNotificationSession(binding.tuple.bindingId, { route ->
            if (epoch == bindingEpoch) {
                coordinator?.routeChanged(route)
                if (route?.kind != PhoneRoute.Kind.DIRECT && wake.availablePermits() == 0) wake.release()
                ready(if (manuallyDisconnected) null else route)
            }
        }, { stats -> if (epoch == bindingEpoch) metrics(stats) }, transfers, { id, hello ->
            if (epoch == bindingEpoch) {
                coordinator?.pathChanged(id, hello)
                bluetoothChanged(if (manuallyDisconnected) false else hello != null)
            }
        }, { id, payload ->
            if (epoch == bindingEpoch && !manuallyDisconnected && coordinator != null) coordinator?.receive(id, payload) else payload.fill(0)
        }, { testId, result -> if (epoch == bindingEpoch) testReceipt(testId, result) })
        val platform = AndroidDirectPlatform(context, networks, openWifiPrompt) {
            identity(binding.androidPin).clientContext(PairWire.unhex(binding.pcPin))
        }
        coordinator = PhoneDirect(platform, session, { if (epoch == bindingEpoch) directChanged(it) })
        sender = session
        direct = coordinator
    }

    private fun runLink(epoch: Long, binding: PairDecision) {
        val session = synchronized(gate) { if (attempts.isCurrent(epoch)) sender else null } ?: return
        var delay = 1L
        while (attempts.isCurrent(epoch)) {
            if (session.directRoute()?.kind == PhoneRoute.Kind.DIRECT) {
                wake.tryAcquire(2, TimeUnit.SECONDS)
                continue
            }
            var served = false
            val addresses = sequence {
                val last = lastConnection.getString("address", null)?.let {
                    runCatching { PairWire.endpoint(it) }.getOrNull()
                }
                if (last != null) yield(last)
                yieldAll(binding.endpoints.map { InetSocketAddress(it.address, BUSINESS_PORT) })
                yieldAll(discovery.business())
                yieldAll(udp.discover().map { it.business })
            }.distinct()
            for (address in addresses) {
                if (!attempts.isCurrent(epoch)) return
                if (session.directRoute()?.kind == PhoneRoute.Kind.DIRECT) break
                var socket: Socket? = null
                try {
                    val path = networks.path(address)
                    val ssl = connectLanTls(identity(binding.androidPin).clientContext(PairWire.unhex(binding.pcPin)), address, path) { raw ->
                        synchronized(gate) {
                            if (!attempts.isCurrent(epoch)) throw IOException("Connection attempt ended")
                            socket = raw
                            lanSocket = raw
                            currentNetwork = path.network
                        }
                    }
                    served = ssl.use {
                        session.run(ssl, onAuthenticated = {
                            if (attempts.isCurrent(epoch)) lastConnection.edit().putString("binding", binding.tuple.bindingId)
                                .putString("address", PairWire.endpointText(address)).apply()
                        }, canActivate = { attempts.isCurrent(epoch) }) { port ->
                            if (!attempts.isCurrent(epoch)) throw TransferFailure("LINK_UNAVAILABLE")
                            connectLanTls(identity(binding.androidPin).clientContext(PairWire.unhex(binding.pcPin)),
                                InetSocketAddress(address.address, port), path)
                        }
                    }
                    if (served) break
                } catch (_: IOException) {
                    // Try the next advertised address, still pinning the committed key.
                } catch (_: GeneralSecurityException) {
                    // Neither DNS-SD nor stale local addresses authorize business traffic.
                } catch (_: SecurityException) {
                    // LAN permission can be withheld independently of Bluetooth.
                } finally {
                    synchronized(gate) {
                        if (lanSocket === socket) {
                            lanSocket = null
                            currentNetwork = null
                        }
                    }
                }
            }
            if (!attempts.isCurrent(epoch)) return
            if (!served && session.directRoute() == null) recoveredConfirmation()
            val jitter = java.util.concurrent.ThreadLocalRandom.current().nextLong(0, 300)
            if (wake.tryAcquire(delay * 1000 + jitter, TimeUnit.MILLISECONDS)) delay = 1
            else delay = if (served) 1 else minOf(60, delay * 2)
        }
    }

    // Older installations already store the authenticated radio address per binding.
    fun knownComputerName(binding: PairDecision): String? {
        val id = binding.tuple.bindingId
        val address = lastConnection.getString("radio:$id", null)
            ?: binding.bluetoothLocator?.let(pairingAddress) ?: companionAddress(id)
        val device = address?.let {
            runCatching { context.getSystemService(BluetoothManager::class.java)?.adapter?.getRemoteDevice(it) }.getOrNull()
        }
        return device?.computerName() ?: lastConnection.getString("name:$id", null)
    }

    private fun BluetoothDevice.computerName(): String? =
        runCatching { name?.trim()?.takeIf { it.isNotEmpty() } }.getOrNull()

    private fun runBluetooth(epoch: Long, binding: PairDecision) {
        val session = synchronized(gate) { if (attempts.isCurrent(epoch)) sender else null } ?: return
        var delay = 1L
        while (attempts.isCurrent(epoch)) {
            if (!bluetoothEnabled) {
                radioWake.tryAcquire(5, TimeUnit.SECONDS)
                continue
            }
            val bindingId = binding.tuple.bindingId
            val addresses = listOfNotNull(companionAddress(bindingId),
                binding.bluetoothLocator?.let(pairingAddress), lastConnection.getString("radio:$bindingId", null)).distinct()
            val authenticated = addresses.any { address ->
                attempts.isCurrent(epoch) && connectBluetooth(epoch, binding, session, address)
            }
            val jitter = java.util.concurrent.ThreadLocalRandom.current().nextLong(0, 300)
            if (attempts.isCurrent(epoch)) {
                if (radioWake.tryAcquire(delay * 1000 + jitter, TimeUnit.MILLISECONDS)) delay = 1
                else delay = if (authenticated) 1 else minOf(5, delay * 2)
            }
        }
    }

    private fun connectBluetooth(epoch: Long, binding: PairDecision, session: LanNotificationSession, address: String): Boolean {
        var authenticated = false
        try {
            val adapter = context.getSystemService(BluetoothManager::class.java)?.adapter ?: return false
            if (!adapter.isEnabled) return false
            val device = adapter.getRemoteDevice(address)
            if (device.bondState != BluetoothDevice.BOND_BONDED) return false
            device.createRfcommSocketToServiceRecord(BLUETOOTH_SERVICE).use { socket ->
                synchronized(gate) {
                    if (!attempts.isCurrent(epoch) || !bluetoothEnabled) return false
                    radioSocket = socket
                }
                val deadline = radioTimeout.schedule({ runCatching { socket.close() } }, 15, TimeUnit.SECONDS)
                try {
                    socket.connect()
                    val tls = BluetoothTls(identity(binding.androidPin).clientContext(PairWire.unhex(binding.pcPin)),
                        socket.inputStream, socket.outputStream)
                    try {
                        tls.handshake()
                        session.runBluetooth(socket, tls.input, tls.output, { attempts.isCurrent(epoch) }) {
                            deadline.cancel(false)
                            authenticated = true
                            if (attempts.isCurrent(epoch)) {
                                val bindingId = binding.tuple.bindingId
                                val name = device.computerName()
                                val edit = lastConnection.edit().putString("binding", bindingId)
                                    .putString("radio:$bindingId", address)
                                if (name != null) edit.putString("name:$bindingId", name)
                                edit.apply()
                                if (name != null) computerNamed(bindingId, name)
                            }
                        }
                    } finally { tls.clear() }
                } finally {
                    deadline.cancel(false)
                    synchronized(gate) { if (radioSocket === socket) radioSocket = null }
                }
            }
        } catch (_: IOException) { }
        catch (_: GeneralSecurityException) { }
        catch (_: SecurityException) { }
        catch (_: IllegalArgumentException) { }
        return authenticated
    }

    fun retryConnection() {
        if (!manuallyDisconnected) signal()
    }

    fun setConnectionEnabled(bindingId: String, enabled: Boolean, allowLanDiscovery: Boolean): UiCommandResult {
        val next: Long
        val binding: PairDecision
        synchronized(gate) {
            binding = decision ?: return PhoneTransfers.failure(UiErrorCode.DEVICE_UNBOUND)
            if (binding.tuple.bindingId != bindingId) return PhoneTransfers.failure(UiErrorCode.SESSION_MISMATCH)
            val changed = attempts.setEnabled(enabled)
            val message = if (enabled) "正在连接已绑定的电脑。" else "已手动断开连接（保留绑定，已暂停自动重连）。"
            if (changed == null) return UiCommandResult.ok(UUID.randomUUID().toString(), message)
            if (!enabled) {
                direct?.disconnect()
                radioSocket?.let { runCatching { it.close() } }
                radioSocket = null
                lanSocket?.let { runCatching { it.close() } }
                lanSocket = null
                currentNetwork = null
                sender?.setPaused(true)
                stopDiscovery()
                ready(null)
                bluetoothChanged(false)
                directChanged(WifiDirectState(supported = AndroidDirectPlatform.supports(context)))
                signal()
                return UiCommandResult.ok(UUID.randomUUID().toString(), message)
            }
            next = changed
            sender?.setPaused(false)
            if (allowLanDiscovery) startDiscovery()
            signal()
        }
        worker.execute { runLink(next, binding) }
        radioWorker.execute { runBluetooth(next, binding) }
        return UiCommandResult.ok(UUID.randomUUID().toString(), "正在连接已绑定的电脑。")
    }

    fun enableDirect(enabled: Boolean): UiCommandResult = synchronized(gate) {
        if (manuallyDisconnected) PhoneTransfers.failure(UiErrorCode.LINK_UNAVAILABLE)
        else direct?.enable(enabled) ?: PhoneTransfers.failure(UiErrorCode.DEVICE_UNBOUND)
    }

    fun requestDirect(reason: String) { direct?.request(reason) }

    fun preparePicker() = if (manuallyDisconnected) null else direct?.preparePicker()
    fun warm() { if (!manuallyDisconnected) direct?.warm() }
    fun warmStart() = direct?.warmStart()

    fun requestTurbo(fallback: () -> Unit) { direct?.requestTurbo(fallback) ?: fallback() }

    fun enqueue(notification: ForwardedNotification, expectedBinding: String? = null): Int = synchronized(gate) {
        if (expectedBinding != null && decision?.tuple?.bindingId != expectedBinding) return -8
        sender?.enqueue(notification) ?: -11
    }

    private fun serviceChanged() {
        candidatesChanged(discovery.pairing().map(PairWire::endpointText))
        signal()
    }

    private fun signal() {
        if (wake.availablePermits() == 0) wake.release()
        if (radioWake.availablePermits() == 0) radioWake.release()
    }

    companion object {
        private val BLUETOOTH_SERVICE = UUID.fromString("daf0cab0-cf17-48d4-8666-133bddfc5305")
        const val BUSINESS_PORT = 42735
        const val PAIR_PORT = 42736
    }
}

// Transitions are serialized by PhoneLanLink's gate. Workers read the current attempt without taking it.
internal class PhoneConnectionAttempts {
    private data class State(val epoch: Long, val paused: Boolean)
    @Volatile private var state = State(0, false)
    val paused: Boolean get() = state.paused

    fun reset(): Long = advance(paused = false)

    fun setEnabled(enabled: Boolean): Long? = if (enabled == paused) advance(paused = !enabled) else null

    fun isCurrent(attempt: Long): Boolean = state.let { !it.paused && it.epoch == attempt }

    private fun advance(paused: Boolean): Long {
        val next = State(state.epoch + 1, paused)
        state = next
        return next.epoch
    }
}

@Suppress("DEPRECATION")
private class LanDiscovery(context: Context, private val changed: () -> Unit) {
    private val nsd = context.getSystemService(NsdManager::class.java)
    private val multicast = if (Build.VERSION.SDK_INT < 33)
        context.getSystemService(WifiManager::class.java)?.createMulticastLock("phonebridge-discovery")?.apply {
            setReferenceCounted(false)
        }
    else null
    private val gate = Any()
    private val addresses = mutableMapOf<Pair<String, String>, List<InetSocketAddress>>()
    private val available = mutableSetOf<Pair<String, String>>()
    private val queued = ArrayDeque<NsdServiceInfo>()
    private var resolving = false
    private val started = mutableMapOf<String, NsdManager.DiscoveryListener>()

    fun start() {
        for (type in listOf(PAIR, BUSINESS)) {
            val registration = listener(type)
            synchronized(gate) {
                if (type in started) continue
                multicast?.let { lock -> if (!lock.isHeld) runCatching { lock.acquire() } }
                started[type] = registration
            }
            try { nsd.discoverServices(type, NsdManager.PROTOCOL_DNS_SD, registration) }
            catch (_: SecurityException) { synchronized(gate) { started.remove(type) } }
            catch (_: IllegalArgumentException) { synchronized(gate) { started.remove(type) } }
        }
    }

    fun stop() {
        val listeners = synchronized(gate) {
            val active = started.values.toList()
            started.clear()
            available.clear()
            queued.clear()
            addresses.clear()
            multicast?.let { lock -> if (lock.isHeld) runCatching { lock.release() } }
            active
        }
        listeners.forEach { runCatching { nsd.stopServiceDiscovery(it) } }
        if (listeners.isNotEmpty()) changed()
    }

    fun pairing(): List<InetSocketAddress> = addressesFor(PAIR)
    fun business(): List<InetSocketAddress> = addressesFor(BUSINESS)

    private fun addressesFor(type: String): List<InetSocketAddress> = synchronized(gate) {
        addresses.filterKeys { it.first == type }.values.flatten().distinct().take(32)
    }

    private fun listener(type: String) = object : NsdManager.DiscoveryListener {
        override fun onDiscoveryStarted(serviceType: String) = Unit
        override fun onDiscoveryStopped(serviceType: String) {
            synchronized(gate) { if (started[type] === this) started.remove(type) }
        }
        override fun onStartDiscoveryFailed(serviceType: String, error: Int) = onDiscoveryStopped(serviceType)
        override fun onStopDiscoveryFailed(serviceType: String, error: Int) = onDiscoveryStopped(serviceType)
        override fun onServiceFound(info: NsdServiceInfo) {
            synchronized(gate) {
                if (started[type] !== this) return
                if (available.size >= 32 || !available.add(type to info.serviceName)) return
                queued.add(info)
            }
            resolve()
        }
        override fun onServiceLost(info: NsdServiceInfo) {
            synchronized(gate) {
                if (started[type] !== this) return
                available.remove(type to info.serviceName)
                addresses.remove(type to info.serviceName)
            }
            changed()
        }
    }

    private fun resolve() {
        val info = synchronized(gate) {
            if (resolving) return
            val next = queued.poll() ?: return
            resolving = true
            next
        }
        try {
            nsd.resolveService(info, object : NsdManager.ResolveListener {
                override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) =
                    resolved(info, emptyList())

                override fun onServiceResolved(serviceInfo: NsdServiceInfo) {
                    val hosts = if (Build.VERSION.SDK_INT >= 34) serviceInfo.hostAddresses else listOfNotNull(serviceInfo.host)
                    val result = if (serviceInfo.port in 1..65535) hosts.map { InetSocketAddress(it, serviceInfo.port) }
                    else emptyList()
                    resolved(info, result)
                }
            })
        } catch (_: SecurityException) { resolved(info, emptyList()) }
        catch (_: IllegalArgumentException) { resolved(info, emptyList()) }
    }

    private fun resolved(info: NsdServiceInfo, result: List<InetSocketAddress>) {
        synchronized(gate) {
            val key = info.serviceType.trimEnd('.') to info.serviceName
            if (key in available && result.isNotEmpty()) addresses[key] = result
            else available.remove(key)
            resolving = false
        }
        changed()
        resolve()
    }

    private companion object {
        const val PAIR = "_pb-pair._tcp"
        const val BUSINESS = "_phonebridge._tcp"
    }
}
