package org.phonebridge.platform

import android.content.Context
import android.bluetooth.BluetoothDevice
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.util.AtomicFile
import org.json.JSONObject
import java.io.File
import java.io.Closeable
import java.io.FileNotFoundException
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Inet4Address
import java.net.NetworkInterface
import java.security.GeneralSecurityException
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLException

internal data class PairDecision(
    val tuple: PairTuple,
    val pcPin: String,
    val androidPin: String,
    val endpoints: List<InetSocketAddress>,
    val priorBindingId: String?,
    val committed: Boolean = false,
    val bluetoothLocator: String? = null,
)

internal data class PhoneSlots(val active: PairDecision? = null, val pending: PairDecision? = null)

internal class PhoneBindingStore(context: Context) {
    private val file = AtomicFile(File(context.noBackupFilesDir, "phonebridge-slots-v1.json"))
    @Volatile
    var slots = load()
        private set

    @Synchronized
    fun save(newSlots: PhoneSlots) {
        val json = JSONObject().put("active", newSlots.active?.let(::toJson))
            .put("pending", newSlots.pending?.let(::toJson))
        val output = file.startWrite()
        try {
            output.write(json.toString().toByteArray(Charsets.UTF_8))
            file.finishWrite(output)
            slots = newSlots
        } catch (error: IOException) {
            file.failWrite(output)
            throw error
        }
    }

    private fun load(): PhoneSlots {
        val data = try { file.readFully() } catch (_: FileNotFoundException) { return PhoneSlots() }
        val json = JSONObject(data.decodeToString())
        return PhoneSlots(json.optJSONObject("active")?.let(::fromJson), json.optJSONObject("pending")?.let(::fromJson))
    }

    private fun fromJson(json: JSONObject): PairDecision {
        val tuple = PairTuple(json.getString("sessionId"), json.getString("txId"), json.getString("bindingId"))
        val endpoints = json.getJSONArray("endpoints")
        return PairDecision(tuple, json.getString("pcPin"), json.getString("androidPin"),
            List(endpoints.length()) { PairWire.endpoint(endpoints.getString(it)) },
            if (json.has("priorBindingId")) json.getString("priorBindingId") else null, json.optBoolean("committed"),
            json.takeIf { it.has("bluetoothLocator") }?.getString("bluetoothLocator"))
    }

    private fun toJson(decision: PairDecision): JSONObject = JSONObject()
        .put("sessionId", decision.tuple.sessionId).put("txId", decision.tuple.txId).put("bindingId", decision.tuple.bindingId)
        .put("pcPin", decision.pcPin).put("androidPin", decision.androidPin)
        .put("endpoints", org.json.JSONArray(decision.endpoints.map(PairWire::endpointText)))
        .put("priorBindingId", decision.priorBindingId).put("committed", decision.committed)
        .put("bluetoothLocator", decision.bluetoothLocator)
}

internal class LocalNetworks(context: Context) {
    private val manager = context.getSystemService(ConnectivityManager::class.java)
    private val isolated = java.util.concurrent.ConcurrentHashMap<Network, String>()
    private val isolatedInterfaces = java.util.concurrent.ConcurrentHashMap.newKeySet<String>()

    fun reserveDirect(network: Network, interfaceName: String) { isolated[network] = interfaceName }
    fun releaseDirect(network: Network) { isolated.remove(network) }
    fun reserveDirectInterface(interfaceName: String) { isolatedInterfaces.add(interfaceName) }
    fun releaseDirectInterface(interfaceName: String) { isolatedInterfaces.remove(interfaceName) }

    @Suppress("DEPRECATION")
    fun path(endpoint: InetSocketAddress): LanSocketPath {
        val ip = endpoint.address
        if (ip.isLoopbackAddress) return LanSocketPath()
        val selected = connectedNetworks().firstOrNull { candidate ->
            manager.getLinkProperties(candidate)?.routes.orEmpty().any { route ->
                !route.isDefaultRoute && route.matches(ip)
            }
        }
        if (selected != null) return LanSocketPath(selected)
        // A tethering downstream can have a local interface without a ConnectivityManager Network.
        return LanDownstream.select(ip, downstream())
    }

    fun broadcasts(): List<LanBroadcast> {
        val routable = connectedNetworks().flatMap { network ->
            manager.getLinkProperties(network)?.linkAddresses.orEmpty().mapNotNull { link ->
                val address = link.address as? Inet4Address ?: return@mapNotNull null
                if (link.prefixLength !in 1..30) return@mapNotNull null
                LanBroadcast(address, link.prefixLength, network)
            }
        }
        return (routable + downstream().mapNotNull { it.broadcast() }).distinctBy { it.address to it.prefix }
    }

    @Suppress("DEPRECATION")
    private fun connectedNetworks(): List<Network> = manager.allNetworks.filter { candidate ->
        val caps = manager.getNetworkCapabilities(candidate)
        val interfaceName = manager.getLinkProperties(candidate)?.interfaceName
        candidate !in isolated.keys && (interfaceName == null || interfaceName !in isolatedInterfaces) &&
            caps != null && (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))
    }

    private fun downstream() = NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()
        .filter { it.isUp && it.name !in isolated.values && (it.name == null || it.name !in isolatedInterfaces) }
        .flatMap { nic -> nic.interfaceAddresses.mapNotNull { link ->
            LanDownstream.create(nic.name, link.address, link.networkPrefixLength.toInt())
        } }
}

internal class PhonePairing(
    private val store: PhoneBindingStore,
    private val networks: LocalNetworks,
    private val discovered: () -> List<InetSocketAddress>,
    private val udpPairing: () -> List<InetSocketAddress>,
    private val updated: (PhoneSlots) -> Unit,
    private val bluetoothDevice: (String) -> BluetoothDevice? = { null },
) {
    private val gate = Any()
    private var socket: Closeable? = null
    private var generation = 0L
    private val deadlineWorker = Executors.newSingleThreadScheduledExecutor()

    fun cancel() {
        synchronized(gate) {
            generation++
            runCatching { socket?.close() }
            socket = null
        }
    }

    fun forget() {
        synchronized(gate) {
            if (store.slots.pending != null) throw PairError("PAIR_REJECTED")
            cancel()
            persist(PhoneSlots())
        }
    }

    fun pairQr(text: String, overwrite: Boolean, bluetoothLocator: String? = null, allowLan: Boolean = true) {
        val qr = PairWire.qr(text)
        try {
            start("QR", if (allowLan) qr.addresses else emptyList(), bluetoothLocator, qr.pcPin, overwrite) { identity, tls, challenge, tx, session, androidPin, pcPin ->
                if (session != qr.sessionId || challenge.number("expiresAt") != qr.expiresAt) throw PairError("PAIR_REJECTED")
                val bytes = PairWire.fields(PairWire.ascii("PhoneBridge/QR-Proof/1"), PairWire.idBytes(session),
                    PairWire.idBytes(tx), challenge.binary("nonce", 32), androidPin, pcPin, PairWire.sha(qr.credential))
                tls.send("PAIR_QR_PROOF", null, "sessionId" to session, "txId" to tx,
                    "credential" to PairWire.encode(qr.credential), "clientCert" to PairWire.encode(identity.certificate.encoded),
                    "signature" to PairWire.encode(identity.signProof(bytes)))
            }
        } finally {
            qr.credential.fill(0)
        }
    }

    fun pairManual(address: InetSocketAddress?, code: String, overwrite: Boolean, bluetoothLocator: String? = null) {
        if (!code.matches(Regex("[0-9]{8}"))) throw PairError("INVALID_PAIRING_CODE")
        start("MANUAL", listOfNotNull(address), bluetoothLocator, null, overwrite) { _, tls, challenge, tx, session, androidPin, pcPin ->
            ManualPairing.confirm(tls, code, tx, session, challenge.binary("nonce", 32), androidPin, pcPin)
        }
    }

    private fun start(
        method: String, endpoints: List<InetSocketAddress>, bluetoothLocator: String?, pinnedPc: ByteArray?, overwrite: Boolean,
        prove: (LanIdentity, PairConnection, PairWire, String, String, ByteArray, ByteArray) -> Unit,
    ) {
        val prior: String?
        val attempt: Long
        synchronized(gate) {
            val slots = store.slots
            if (slots.pending != null || slots.active != null && !overwrite) throw PairError("PAIR_REJECTED")
            prior = slots.active?.tuple?.bindingId
            attempt = ++generation
        }
        val identity = LanIdentity.load()
        val tx = UUID.randomUUID().toString()
        connect(identity, attempt, endpoints.asSequence(), bluetoothLocator, pinnedPc) { tls, endpoint ->
            val pcPin = LanIdentity.fingerprint(tls.peer)
            val androidPin = identity.fingerprint
            tls.send("PAIR_OPEN", null, "txId" to tx, "method" to method)
            val challenge = tls.read()
            challenge.check("PAIR_CHALLENGE", tx)
            val session = challenge.id("sessionId")
            if (challenge.text("method") != method) throw PairError("PAIR_REJECTED")
            if (challenge.number("expiresAt") <= System.currentTimeMillis() / 1000) throw PairError("PAIR_WINDOW_EXPIRED")
            prove(identity, tls, challenge, tx, session, androidPin, pcPin)
            val prepare = tls.read()
            prepare.check("PAIR_PREPARE", tx, session)
            val decision = PairDecision(prepare.tuple(), PairWire.hex(pcPin), PairWire.hex(androidPin),
                (listOfNotNull(endpoint) + endpoints).distinct(), prior, bluetoothLocator = bluetoothLocator)
            synchronized(gate) {
                checkAttempt(attempt)
                if (store.slots.active?.tuple?.bindingId != prior || store.slots.pending != null)
                    throw PairError("PAIR_REJECTED")
                persist(store.slots.copy(pending = decision))
            }
            ready(tls, attempt, decision)
        }
    }

    fun recover() {
        val decision: PairDecision
        val attempt: Long
        synchronized(gate) {
            decision = store.slots.pending ?: store.slots.active ?: return
            attempt = ++generation
        }
        val identity = LanIdentity.load(decision.androidPin)
        val addresses = sequence {
            yieldAll(decision.endpoints)
            yieldAll(discovered())
            yieldAll(udpPairing())
        }.distinct()
        connect(identity, attempt, addresses, decision.bluetoothLocator, PairWire.unhex(decision.pcPin)) { tls, _ ->
            val tuple = decision.tuple
            tls.send("PAIR_STATUS", tuple)
            val state = tls.read()
            state.check("PAIR_STATE", tuple.txId, tuple.sessionId)
            if (state.tuple() != tuple) throw PairError("PAIR_REJECTED")
            when (state.text("state")) {
                "PREPARED" -> {
                    val prepare = tls.read()
                    prepare.check("PAIR_PREPARE", tuple.txId, tuple.sessionId)
                    if (prepare.tuple() != tuple) throw PairError("PAIR_REJECTED")
                    ready(tls, attempt, decision)
                }
                "COMMITTED" -> commit(tls, attempt, decision)
                "ABORTED" -> synchronized(gate) {
                    checkAttempt(attempt)
                    if (store.slots.pending?.tuple != tuple) throw PairError("PAIR_REJECTED")
                    persist(store.slots.copy(pending = null))
                }
                else -> throw PairError("INVALID_FRAME")
            }
        }
    }

    private fun ready(tls: PairConnection, attempt: Long, decision: PairDecision) {
        tls.send("PAIR_READY", decision.tuple)
        commit(tls, attempt, decision)
    }

    private fun commit(tls: PairConnection, attempt: Long, decision: PairDecision) {
        val tuple = decision.tuple
        val message = tls.read()
        message.check("PAIR_COMMIT", tuple.txId, tuple.sessionId)
        if (message.tuple() != tuple) throw PairError("PAIR_REJECTED")
        synchronized(gate) {
            checkAttempt(attempt)
            val slots = store.slots
            if (slots.active?.tuple != tuple) {
                if (slots.active?.tuple?.bindingId != decision.priorBindingId || slots.pending?.tuple != tuple)
                    throw PairError("PAIR_REJECTED")
                persist(PhoneSlots(active = decision.copy(committed = true)))
            }
        }
        tls.send("PAIR_COMMITTED", tuple)
    }

    private fun connect(
        identity: LanIdentity, attempt: Long, addresses: Sequence<InetSocketAddress>, bluetoothLocator: String?, expected: ByteArray?,
        operation: (PairConnection, InetSocketAddress?) -> Unit,
    ) {
        if (bluetoothLocator != null && connectBluetooth(identity, attempt, bluetoothLocator, expected) { operation(it, null) }) return
        for (address in addresses) {
            synchronized(gate) { checkAttempt(attempt) }
            val tls = try {
                connectLanTls(identity.clientContext(expected), address, networks.path(address))
            } catch (_: SSLException) { throw PairError("PAIR_REJECTED")
            } catch (_: IOException) { continue }
            catch (_: GeneralSecurityException) { throw PairError("PAIR_REJECTED") }
            withCarrier(attempt, tls) {
                operation(PairConnection(tls.session.peerCertificates.single() as X509Certificate,
                    tls.inputStream, tls.outputStream), address)
            }
            return
        }
        throw PairError("LINK_UNAVAILABLE")
    }

    private fun connectBluetooth(identity: LanIdentity, attempt: Long, locator: String, expected: ByteArray?,
                                 operation: (PairConnection) -> Unit): Boolean {
        val device = bluetoothDevice(locator) ?: return false
        val radio = try { device.createRfcommSocketToServiceRecord(PAIR_SERVICE) }
            catch (_: IOException) { return false }
            catch (_: SecurityException) { return false }
        return withCarrier(attempt, radio) {
            try { radio.connect() }
            catch (_: IOException) { return@withCarrier false }
            catch (_: SecurityException) { return@withCarrier false }
            val tls = BluetoothTls(identity.clientContext(expected), radio.inputStream, radio.outputStream)
            try {
                try { tls.handshake() }
                catch (_: SSLException) { throw PairError("PAIR_REJECTED") }
                operation(PairConnection(tls.peerCertificate, tls.input, tls.output, bluetooth = true))
                true
            } finally { tls.clear() }
        }
    }

    private fun <T> withCarrier(attempt: Long, carrier: Closeable, operation: () -> T): T = carrier.use {
        synchronized(gate) {
            checkAttempt(attempt)
            socket = carrier
        }
        val deadline = deadlineWorker.schedule({ runCatching { carrier.close() } }, 15, TimeUnit.SECONDS)
        try { operation() }
        finally {
            deadline.cancel(false)
            synchronized(gate) { if (socket === carrier) socket = null }
        }
    }

    private fun checkAttempt(attempt: Long) {
        if (attempt != generation) throw PairError("CANCELLED")
    }

    private fun persist(slots: PhoneSlots) {
        store.save(slots)
        updated(slots)
    }

    private companion object {
        val PAIR_SERVICE: UUID = UUID.fromString("dd3b8a9a-1cf5-4782-985f-55f4abdb730e")
    }
}
