package org.phonebridge.platform

import android.os.SystemClock
import org.json.JSONObject
import org.json.JSONException
import java.io.Closeable
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.ArrayDeque
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocket

/** One native binding and replay window, shared by LAN and RFCOMM. */
internal class LanNotificationSession(
    private val bindingId: String,
    private val onReady: (PhoneRoute?) -> Unit,
    private val onMetrics: (LanMetrics) -> Unit,
    private val transfers: PhoneTransfers? = null,
    private val onBluetooth: (Long, LanHello?) -> Unit,
    private val onDirect: (Long, ByteArray) -> Unit,
    private val onTestReceipt: (String, String) -> Unit = { _, _ -> },
) : AutoCloseable, PhoneDirectControl {
    private val gate = Any()
    private val handle: Long
    private val clock = Executors.newSingleThreadScheduledExecutor()
    private var nextPathId = 0L
    private var lan: Path? = null
    private var bluetooth: Path? = null
    private var selected: Path? = null
    private var closed = false
    private var paused = false
    private val enqueued = ArrayDeque<Long>()
    private val pending = mutableMapOf<String, Long>()
    private var receiverEpoch: String? = null
    private var sent = 0
    private var resent = 0
    private var acknowledged = 0
    private var notificationTest: PendingNotificationTest? = null

    init {
        val version = NativeSession.abiVersionV1()
        check(version ushr 16 == NativeSession.ABI_VERSION_V1 ushr 16 && version >= NativeSession.ABI_VERSION_V1)
        val out = LongArray(1)
        val binding = bindingId.toByteArray(Charsets.UTF_8)
        val transferStatus = if (transfers == null) null else try {
            NativeSession.createDirectV1(binding, 3, out)
        } catch (_: UnsatisfiedLinkError) {
            try { NativeSession.createTransferV1(binding, 3, out) } catch (_: UnsatisfiedLinkError) { null }
        }
        check((transferStatus ?: NativeSession.createV1(binding, out)) == 0)
        handle = out[0]
        val status = NativeSession.registerV1(handle, ::onNativeEvent)
        if (status != 0) {
            NativeSession.destroyV1(handle)
            error("Unable to register notification listener ($status)")
        }
        clock.scheduleWithFixedDelay({
            synchronized(gate) {
                if (!closed) {
                    val now = SystemClock.elapsedRealtime()
                    if (notificationTest?.let { now >= it.expiresAt } == true) notificationTest = null
                    if (pending.entries.removeAll { it.value <= now }) publishMetrics()
                    while (enqueued.peekFirst()?.let { it <= now } == true) enqueued.removeFirst()
                    if (NativeSession.tickV1(handle) == -11) bluetooth?.stop()
                }
            }
        }, 200, 200, TimeUnit.MILLISECONDS)
    }

    fun run(socket: SSLSocket, direct: Boolean = false, onAuthenticated: () -> Unit = {},
            canActivate: () -> Boolean = { true },
            dial: ((Int) -> SSLSocket)? = null): Boolean = socket.use {
        socket.soTimeout = 5000
        runPath(socket, socket.inputStream, socket.outputStream, if (direct) PhoneRoute.Kind.DIRECT else PhoneRoute.Kind.LAN,
            dial, { socket.soTimeout = 0; onAuthenticated() }, canActivate)
    }

    fun runBluetooth(carrier: Closeable, input: InputStream, output: OutputStream,
                     canActivate: () -> Boolean, ready: () -> Unit) =
        runPath(carrier, input, output, PhoneRoute.Kind.RFCOMM, null, ready, canActivate)

    private fun runPath(carrier: Closeable, input: InputStream, output: OutputStream, kind: PhoneRoute.Kind,
                        dial: ((Int) -> SSLSocket)?, ready: () -> Unit, canActivate: () -> Boolean = { true }): Boolean {
        val path = synchronized(gate) {
            if (closed || paused || !canActivate() ||
                (kind == PhoneRoute.Kind.DIRECT && (lan?.kind == PhoneRoute.Kind.DIRECT || bluetooth?.hello == null)) ||
                (kind == PhoneRoute.Kind.LAN && lan?.kind == PhoneRoute.Kind.DIRECT)) return false
            val next = Path(++nextPathId, kind, carrier, dial)
            val status = NativeSession.authenticatedV1(handle, next.link, next.id)
            if (status != 0) return false
            val previous = path(next.link)
            if (next.link == LAN) lan = next else bluetooth = next
            previous?.stop()
            previous?.let { transfers?.disconnected(bindingId, it.id) }
            if (previous?.link == RFCOMM) onBluetooth(previous.id, null)
            select()
            next
        }
        val writer = Thread({ write(path, output) }, "phonebridge-control-write")
        writer.start()
        try {
            while (true) {
                val frame = input.readLanControlFrame(path.link == RFCOMM) ?: break
                try {
                    synchronized(gate) {
                        if (closed || paused || path(path.link) !== path) return path.hello != null
                        val hello = if (path.hello == null) {
                            val acknowledgement = readHelloAck(frame) ?: return false
                            if (!canActivate() || (kind == PhoneRoute.Kind.DIRECT && "LAN_TRANSFER" !in acknowledgement.capabilities)) return false
                            acknowledgement
                        } else null
                        if (NativeSession.receiveV1(handle, path.link, path.id, frame) != 0)
                            return path.hello != null
                        val test = notificationTest
                        if (test?.messageId != null && frame[4] == 1.toByte() && frame.containsAscii("\"ACK\"")) {
                            val ack = JSONObject(frame.decodeToString(5))
                            if (ack.optString("type") == "ACK") {
                                val result = test.result(ack.optString("messageId"), ack.optLong("seq"),
                                    ack.optString("testId"), ack.optString("popupResult"))
                                if (result != null) {
                                    onTestReceipt(test.id, result)
                                    if (result != "REGISTERED") notificationTest = null
                                }
                            }
                        }
                        if (hello != null) {
                            if (receiverEpoch != null && receiverEpoch != hello.receiverEpoch) {
                                enqueued.clear(); pending.clear()
                                val old = if (path.link == LAN) bluetooth else lan
                                if (old != null) {
                                    if (old.link == RFCOMM) { bluetooth = null; onBluetooth(old.id, null) } else lan = null
                                    old.stop()
                                    transfers?.disconnected(bindingId, old.id)
                                }
                                publishMetrics()
                            }
                            receiverEpoch = hello.receiverEpoch
                            path.hello = hello
                            if (path.link == RFCOMM) onBluetooth(path.id, hello)
                            transfers?.connected(bindingId, path.id, hello,
                                { NativeSession.queueTransferFrameV1(handle, path.link, path.id, it) }, path.dial, path::stop,
                                if (path.link == RFCOMM) path::writeBlock else null, kind)
                            select()
                            ready()
                        }
                    }
                } finally { if (path.link == RFCOMM) frame.fill(0) }
            }
        } finally {
            synchronized(gate) {
                if (path(path.link) === path) {
                    if (path.link == LAN) lan = null else bluetooth = null
                    if (!closed) {
                        NativeSession.disconnectV1(handle, path.link, path.id)
                        transfers?.disconnected(bindingId, path.id)
                        if (path.link == RFCOMM) onBluetooth(path.id, null)
                        select()
                    }
                }
                path.stop()
            }
            writer.join()
        }
        return path.hello != null
    }

    private fun path(link: Int) = if (link == LAN) lan else bluetooth

    private fun readHelloAck(frame: ByteArray): LanHello? {
        if (frame[4] != 1.toByte()) return null
        return try {
            val message = JSONObject(frame.decodeToString(5))
            if (message.optString("type") != "HELLO_ACK") return null
            val capabilities = message.getJSONArray("capabilities").let { List(it.length(), it::getString) }
            LanHello(message.getString("senderEpoch"), message.getString("receiverEpoch"), capabilities)
        } catch (_: JSONException) { null }
    }

    private fun select() {
        // A same-epoch RFCOMM reconnect is independent of the selected direct stream.
        val authenticatedLan = lan?.takeIf { it.hello != null }
        val next = authenticatedLan ?: bluetooth?.takeIf { it.hello != null }
        if (next === selected) return
        selected = next
        val route = next?.hello?.let { PhoneRoute(next.kind, it) }
        onReady(route)
        if (next != null) NativeSession.tickV1(handle)
    }

    override fun directRoute(): PhoneRoute? = synchronized(gate) {
        selected?.let { path -> path.hello?.let { PhoneRoute(path.kind, it) } }
    }

    override fun runDirect(socket: SSLSocket, authorize: () -> Boolean, dial: (Int) -> SSLSocket) =
        run(socket, direct = true, canActivate = authorize, dial = dial)

    override fun sendDirect(path: Long, hello: LanHello, id: String, type: String, field: String, value: String): Int {
        val payload = JSONObject().put("v", 1).put("type", type).put("bindingId", bindingId)
            .put("senderEpoch", hello.senderEpoch).put("receiverEpoch", hello.receiverEpoch)
            .put("requestId", id).put(field, value).toString().toByteArray()
        val frame = java.nio.ByteBuffer.allocate(payload.size + 5).putInt(payload.size + 1).put(1).put(payload).array()
        return queueDirect(path, frame)
    }

    private fun queueDirect(id: Long, payload: ByteArray): Int = synchronized(gate) {
        if (closed || bluetooth?.id != id) return -8
        try { NativeSession.queueDirectFrameV1(handle, id, payload) } catch (_: UnsatisfiedLinkError) { -12 }
    }

    fun enqueue(notification: ForwardedNotification): Int = synchronized(gate) {
        if (closed) return -4
        if (selected == null) return -11
        val payload = JSONObject().apply {
            put("appId", notification.appId); put("appName", notification.appName)
            put("sender", notification.sender); put("preview", notification.preview); put("otp", notification.otp)
            put("suppressPopup", notification.suppressPopup)
            put("testId", notification.testId)
        }.toString().toByteArray(Charsets.UTF_8)
        val status = NativeSession.enqueueNotificationV1(handle, payload)
        if (status == 0) {
            if (notification.testId != null) {
                notificationTest = PendingNotificationTest(notification.testId, SystemClock.elapsedRealtime() + 15_000)
            }
            enqueued.add(SystemClock.elapsedRealtime() + 60_000)
            publishMetrics()
            NativeSession.tickV1(handle)
        }
        status
    }

    fun setPaused(value: Boolean) {
        synchronized(gate) {
            if (closed || paused == value) return
            paused = value
            if (!paused) return
            val activeLan = lan
            val activeBt = bluetooth
            lan = null
            bluetooth = null
            activeLan?.let {
                NativeSession.disconnectV1(handle, it.link, it.id)
                transfers?.disconnected(bindingId, it.id)
                it.stop()
            }
            activeBt?.let {
                NativeSession.disconnectV1(handle, it.link, it.id)
                transfers?.disconnected(bindingId, it.id)
                onBluetooth(it.id, null)
                it.stop()
            }
            select()
        }
    }

    override fun close() {
        synchronized(gate) {
            if (closed) return
            closed = true
            lan?.stop(); bluetooth?.stop()
            selected = null
            onReady(null)
        }
        clock.shutdownNow()
        NativeSession.unregisterV1(handle)
        NativeSession.destroyV1(handle)
    }

    private fun onNativeEvent(kind: Int, link: Int, pathId: Long, payload: ByteArray) {
        synchronized(gate) {
            val path = path(link)
            if (kind == ACKED && !closed) {
                pending.remove(JSONObject(payload.decodeToString()).getString("messageId"))
                acknowledged++
                publishMetrics()
                return
            }
            if (!closed && path?.id == pathId) when (kind) {
                SEND -> {
                    if (path.enqueue(payload)) return
                    path.stop()
                }
                DIRECT -> { onDirect(pathId, payload); return }
                TRANSFER -> { transfers?.control(bindingId, pathId, payload); return }
                BLOCK -> { transfers?.block(bindingId, pathId, payload); return }
            }
            if (link == RFCOMM) payload.fill(0)
        }
    }

    private fun write(path: Path, output: OutputStream) {
        try {
            while (true) {
                val (frame, done) = path.next() ?: break
                try {
                    // Only notification frames need a managed parse. An offer can contain credentials.
                    if (done == null && frame.containsAscii("NOTIFICATION")) {
                        val message = JSONObject(frame.decodeToString(5))
                        synchronized(gate) {
                            if (closed || path(path.link) !== path) return
                            if (message.getString("type") == "NOTIFICATION") recordTransmission(message)
                        }
                    }
                    output.write(frame)
                    done?.complete(true)
                } finally {
                    if (done != null && !done.finished) done.complete(false)
                    if (path.link == RFCOMM) frame.fill(0)
                }
            }
        } catch (_: IOException) { }
        finally { path.stop() }
    }

    private fun recordTransmission(message: JSONObject) {
        val id = message.getString("messageId")
        val test = notificationTest
        if (test != null && message.optJSONObject("body")?.optString("testId") == test.id) {
            test.messageId = id
            test.seq = message.getLong("seq")
        }
        if (id in pending) resent++
        else pending[id] = enqueued.pollFirst() ?: (SystemClock.elapsedRealtime() + 60_000)
        sent++
        publishMetrics()
    }


    private fun ByteArray.containsAscii(value: String): Boolean = (5..size - value.length).any { start ->
        value.indices.all { index -> this[start + index] == value[index].code.toByte() }
    }

    private fun publishMetrics() = onMetrics(LanMetrics(enqueued.size + pending.size, sent, acknowledged, resent))

    internal class Path(val id: Long, val kind: PhoneRoute.Kind, val carrier: Closeable, val dial: ((Int) -> SSLSocket)?) {
        val link = if (kind == PhoneRoute.Kind.RFCOMM) RFCOMM else LAN
        var hello: LanHello? = null
        private val gate = Object()
        private val controls = ArrayDeque<ByteArray>()
        private var block: RfcommBlock? = null
        private var stopped = false

        fun enqueue(frame: ByteArray): Boolean = synchronized(gate) {
            if (stopped || controls.size >= 64) return false
            controls.add(frame); gate.notifyAll(); true
        }

        fun writeBlock(next: RfcommBlock): Boolean {
            synchronized(gate) {
                if (stopped || block?.finished == false || next.finished) {
                    next.cancel()
                    return false
                }
                block = next
                gate.notifyAll()
            }
            return next.awaitWrite()
        }

        fun next(): Pair<ByteArray, RfcommBlock?>? = synchronized(gate) {
            while (!stopped) {
                if (controls.isNotEmpty()) return controls.removeFirst() to null
                val pending = block
                block = null
                if (pending?.begin() == true) return pending.frame to pending
                gate.wait()
            }
            null
        }

        fun stop() {
            synchronized(gate) {
                if (stopped) return
                stopped = true
                if (link == RFCOMM) controls.forEach { it.fill(0) }
                controls.clear()
                block?.cancel()
                block = null
                gate.notifyAll()
            }
            runCatching { carrier.close() }
        }
    }

    private companion object {
        const val LAN = 1
        const val RFCOMM = 2
        const val SEND = 1
        const val ACKED = 3
        const val TRANSFER = 4
        const val BLOCK = 5
        const val DIRECT = 6
    }
}

internal data class PhoneRoute(val kind: Kind, val hello: LanHello) {
    enum class Kind { LAN, RFCOMM, DIRECT }
}
internal class PendingNotificationTest(val id: String, val expiresAt: Long) {
    var messageId: String? = null
    var seq = 0L
    private var registered = false

    fun result(message: String, sequence: Long, testId: String, outcome: String): String? {
        if (message != messageId || sequence != seq) return null
        if (testId == id && (outcome == "DESKTOP_DND" || outcome == "PHONE_UNLOCKED" || outcome == "CARD_REQUESTED"))
            return outcome
        if (testId.isNotEmpty() || registered) return null
        registered = true
        return "REGISTERED"
    }
}
internal data class LanHello(val senderEpoch: String, val receiverEpoch: String, val capabilities: List<String>)
internal data class LanMetrics(val pending: Int = 0, val sent: Int = 0, val acked: Int = 0, val resent: Int = 0)
