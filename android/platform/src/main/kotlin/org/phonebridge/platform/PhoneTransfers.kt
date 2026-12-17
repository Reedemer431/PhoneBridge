package org.phonebridge.platform

import android.content.Context
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.os.SystemClock
import android.system.ErrnoException
import android.system.OsConstants
import com.phonebridge.feature.ui.contracts.TransferDirection
import com.phonebridge.feature.ui.contracts.TransferPhase
import com.phonebridge.feature.ui.contracts.TransferState
import com.phonebridge.feature.ui.contracts.UiCommandResult
import com.phonebridge.feature.ui.contracts.UiErrorCode
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.net.SocketException
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocket

internal class PhoneTransfers(
    context: Context,
    private val receiveClipboard: (String, ByteArray) -> Unit,
    private val changed: (List<TransferState>) -> Unit,
    private val terminal: (UiCommandResult) -> Unit,
    private val requestDirect: (String) -> Unit = {},
    private val requestTurbo: (() -> Unit) -> Unit = { it() },
    private val warmStart: () -> Long? = { null },
) {
    private val gate = java.lang.Object()
    private val downloads = PhoneDownloads(context)
    private val audio = context.getSystemService(AudioManager::class.java)
    private val timer = Executors.newSingleThreadScheduledExecutor()
    private val dispatch = Executors.newSingleThreadExecutor()
    // URI providers can block. Keep control dispatch and both directions' data workers free.
    private val preparation = Executors.newFixedThreadPool(2)
    private var preparing = 0
    private val data = Executors.newFixedThreadPool(4)
    // Separate from the readers so two duplex transfers cannot starve their own writers.
    private val tlsWriters = Executors.newFixedThreadPool(2)
    private val items = ArrayList<Item>()
    private var binding: String? = null
    private val routes = mutableMapOf<Long, Route>()
    private val highSpeed get() = routes.values.firstOrNull { !it.small && it.capable }
    private val bluetooth get() = routes.values.firstOrNull { it.small && it.capable }
    private fun routeFor(size: Long?) = selectRoute(size, highSpeed, bluetooth)

    // Share one deadline per radio path. Late timer and failure callbacks cannot release a newer race.
    private fun startTurbo(radio: Route, total: Long?) {
        if (highSpeed != null || !turboEligible(total, radio.hello) || radio.race != null) return
        val now = SystemClock.elapsedRealtime()
        val race = TurboRace(warmStart() ?: now)
        if (!race.waiting(now)) return
        radio.race = race
        val fallback: () -> Unit = {
            synchronized(gate) {
                if (routes[radio.path] === radio && radio.race === race) {
                    radio.race = null
                    pump()
                }
            }
        }
        timer.schedule({ fallback() }, race.remaining(now), TimeUnit.MILLISECONDS)
        requestTurbo(fallback)
    }

    private fun waitingForTurbo(item: Item): Boolean {
        if (item.link != null || item.offered || highSpeed != null) return false
        val race = item.turboRace ?: return false
        // A later batch must never restart an earlier batch's 6.5 s deadline.
        return bluetooth?.race === race && race.waiting(SystemClock.elapsedRealtime())
    }
    private class IdleStream(val item: Item, val route: Route, val port: Int, val socket: SSLSocket) {
        var expiry: java.util.concurrent.ScheduledFuture<*>? = null
    }
    private val idle = mutableMapOf<Pair<Boolean, String>, IdleStream>()

    private fun closeIdle(matches: (IdleStream) -> Boolean) {
        for (entry in idle.values.filter(matches)) {
            idle.remove(entry.item.inbound to entry.item.batch)
            entry.expiry?.cancel(false)
            runCatching { entry.socket.close() }
        }
    }

    // Called under gate before FINISH / COMMITTED can make a sibling runnable.
    private fun park(link: Route, item: Item) {
        if (!link.batchStream || item.index + 1 >= item.count) return
        val socket = checkNotNull(item.socket)
        val entry = IdleStream(item, link, socket.port, socket)
        item.socket = null
        item.parked = true
        idle[item.inbound to item.batch] = entry
        entry.expiry = timer.schedule({
            synchronized(gate) { closeIdle { it === entry } }
        }, 25, TimeUnit.SECONDS)
    }

    private val inbound = mutableSetOf<Item>()
    private val outbound = mutableSetOf<Item>()

    private fun canShare(active: Item, link: Route, batch: String, rank: Int): Boolean =
        link.priority && active.link === link && active.batch != batch &&
            (priority(active.clipboard, active.batchSize) == 3) != (rank == 3)

    fun install(id: String?) = synchronized(gate) {
        if (binding == id) return@synchronized
        binding = id
        closeIdle { true }
        routes.clear()
        inbound.clear()
        outbound.clear()
        for (item in items) {
            item.discard = true
            stopSending(item)
            item.socket?.let { runCatching { it.close() } }
            if (!item.busy && !item.publishing) clean(item)
        }
        items.clear()
        if (id != null) downloads.history(id).forEach { file ->
            add(Item(file.batch, file.id, file.name, file.mime, file.size, null, 0, 1, true, false, true).apply {
                phase = TransferPhase.COMPLETED
                savedLocation = ReceiveLocation.label(file.tree)
                hash = file.hash
                written = file.size
                offset = file.size
            })
        }
        publish()
    }

    fun connected(id: String, path: Long, hello: LanHello, send: (ByteArray) -> Int,
                  dial: ((Int) -> SSLSocket)?, drop: () -> Unit, writeBlock: ((RfcommBlock) -> Boolean)? = null,
                  kind: PhoneRoute.Kind = if (writeBlock == null) PhoneRoute.Kind.LAN else PhoneRoute.Kind.RFCOMM) {
        dispatch.execute {
            synchronized(gate) {
                if (binding != id) return@synchronized
                routes[path] = Route(id, path, hello, send, dial, drop, writeBlock, kind)
                if (highSpeed != null) bluetooth?.race = null
                markLargeBatchesPaused()
                pump()
                publish()
            }
        }
    }

    fun disconnected(id: String, path: Long) {
        dispatch.execute {
            synchronized(gate) {
                if (binding != id || routes.remove(path) == null) return@synchronized
                closeIdle { it.route.path == path }
                inbound.removeAll { it.link?.path == path }
                outbound.removeAll { it.link?.path == path }
                for (item in items.filter { !it.terminal && it.link?.path == path }) {
                    item.link = null
                    stopSending(item)
                    item.smallOfferPath = 0
                    item.accepted = false
                    item.socket?.let { runCatching { it.close() } }
                    if (item.publishing) continue
                    if (item.clipboard && item.phase == TransferPhase.IN_PROGRESS) end(item, TransferPhase.FAILED, UiErrorCode.LINK_UNAVAILABLE)
                    else if (item.phase == TransferPhase.IN_PROGRESS) {
                        item.phase = TransferPhase.PAUSED_DISCONNECTED
                        item.reason = UiErrorCode.LINK_UNAVAILABLE
                        if (item.inbound) {
                            item.offset = item.written
                            item.resume = null
                            if (item.stage != null) checkpoint(item)
                        }
                    }
                }
                markLargeBatchesPaused()
                pump()
                publish()
            }
        }
    }

    private fun markLargeBatchesPaused() {
        if (highSpeed != null || bluetooth == null) return
        items.filter { it.link == null && !it.terminal && !it.publishing && !smallEligible(it) }.forEach {
            it.phase = TransferPhase.PAUSED_BLUETOOTH_ONLY
            it.reason = UiErrorCode.LAN_REQUIRED
        }
        if (items.any { it.phase == TransferPhase.PAUSED_BLUETOOTH_ONLY }) requestDirect("PAUSED_BATCH")
    }

    fun rejection(): UiCommandResult? = synchronized(gate) {
        when {
            binding == null -> failure(UiErrorCode.DEVICE_UNBOUND)
            routes.isEmpty() -> failure(UiErrorCode.LINK_UNAVAILABLE)
            highSpeed == null && bluetooth == null -> failure(UiErrorCode.UNSUPPORTED_FEATURE)
            else -> null
        }
    }

    fun enqueue(
        count: Int,
        expectedBinding: String? = null,
        preparationLease: Closeable? = null,
        onPrepared: ((Boolean) -> Unit)? = null,
        load: (Int) -> PhoneTransferSource,
    ): UiCommandResult = synchronized(gate) {
        rejection()?.let { runCatching { preparationLease?.close() }; return@synchronized it }
        if (expectedBinding != null && expectedBinding != binding) {
            runCatching { preparationLease?.close() }
            return@synchronized failure(UiErrorCode.SESSION_MISMATCH)
        }
        if (count !in 1..64) {
            runCatching { preparationLease?.close() }
            return@synchronized failure(UiErrorCode.INVALID_ARGUMENT)
        }
        if (preparing + count + items.count { !it.inbound && !it.terminal } > 128) {
            runCatching { preparationLease?.close() }
            return@synchronized failure(UiErrorCode.QUEUE_FULL)
        }
        preparing += count
        val origin = binding
        val preflightSmall = highSpeed == null && bluetooth != null
        val batch = UUID.randomUUID().toString()
        try {
            preparation.execute {
                var expectsDirect = false
                val sources = ArrayList<PhoneTransferSource>(count)
                try {
                    for (index in 0 until count) sources += load(index)
                    val (lengths, total) = preflight(sources, preflightSmall)
                    synchronized(gate) {
                        if (origin == binding) {
                            if (items.count { !it.inbound && !it.terminal } + count > 128) throw TransferFailure("QUEUE_FULL")
                            if (count > 1 && sources.any { it.clipboard }) throw TransferFailure("INVALID_ARGUMENT")
                            val radio = bluetooth
                            val paused = radio != null && routeFor(total) == null
                            if (paused && "WIFI_DIRECT_BOOTSTRAP" !in checkNotNull(radio).hello.capabilities)
                                throw TransferFailure("BLUETOOTH_SIZE_LIMIT_EXCEEDED")
                            if (radio != null) startTurbo(radio, total)
                            val wait = radio?.takeIf { highSpeed == null && turboEligible(total, it.hello) }?.race
                            sources.forEachIndexed { index, source ->
                                add(Item(batch, UUID.randomUUID().toString(), source.name, source.mime, lengths[index], total,
                                    index, count, source.seekable, source.clipboard, false, source).apply {
                                    turboRace = wait
                                    if (paused) { phase = TransferPhase.PAUSED_BLUETOOTH_ONLY; reason = UiErrorCode.LAN_REQUIRED }
                                })
                            }
                            sources.clear()
                            pump()
                            publish()
                            expectsDirect = paused || wait != null
                            if (paused) requestDirect("LARGE_BATCH")
                        }
                    }
                } catch (error: Exception) {
                    synchronized(gate) {
                        if (origin == binding) terminal(failure(errorCode(error)))
                    }
                } finally {
                    synchronized(gate) { preparing -= count }
                    sources.forEach { runCatching { it.close() } }
                    runCatching { preparationLease?.close() }
                    onPrepared?.invoke(expectsDirect)
                }
            }
        } catch (error: RuntimeException) {
            preparing -= count
            runCatching { preparationLease?.close() }
            throw error
        }
        UiCommandResult.ok(batch, "正在准备文件")
    }

    fun pause(id: String, paused: Boolean): UiCommandResult = synchronized(gate) {
        val item = items.firstOrNull { it.id == id && it.canPause }
            ?: return@synchronized failure(UiErrorCode.LINK_UNAVAILABLE)
        item.userPaused = paused
        gate.notifyAll()
        publish()
        UiCommandResult.ok(item.batch, if (paused) "已暂停发送" else "已继续发送")
    }

    fun cancel(id: String): UiCommandResult = synchronized(gate) {
        val item = items.firstOrNull { it.id == id && !it.terminal }
            ?: return@synchronized failure(UiErrorCode.CARD_EXPIRED)
        if (item.publishing) return@synchronized UiCommandResult.ok(item.batch, "正在提交收件结果")
        item.cancelRequested = true
        stopSending(item)
        item.socket?.let { socket -> dispatch.execute { runCatching { socket.close() } } }
        send(item, "CANCEL", "body" to body(UiErrorCode.CANCELED))
        if (item.inbound || !item.offered)
            end(item, TransferPhase.CANCELED, UiErrorCode.CANCELED)
        UiCommandResult.ok(item.batch, "已请求取消")
    }

    fun received(owner: String, id: String): PhoneDownloads.Saved? = synchronized(gate) {
        if (owner != binding) return@synchronized null
        val item = items.singleOrNull { it.id == id && it.inbound && !it.clipboard && !it.recordDeleted &&
            it.phase == TransferPhase.COMPLETED } ?: return@synchronized null
        downloads.receipt(owner, item.batch, id)
    }

    fun deleteRecord(id: String): UiCommandResult = synchronized(gate) {
        val item = items.firstOrNull { it.id == id } ?: return@synchronized failure(UiErrorCode.CARD_EXPIRED)
        if (!item.terminal) return@synchronized UiCommandResult.fail(UiErrorCode.INVALID_ARGUMENT, "只能删除已结束的传输记录。")
        if (!item.recordDeleted) {
            // Keep the terminal outcome for duplicate wire frames and for the rest of the batch.
            if (item.inbound && !item.clipboard && item.phase == TransferPhase.COMPLETED) {
                try { downloads.hide(requireNotNull(binding), item.batch, id) }
                catch (_: Exception) { return@synchronized failure(UiErrorCode.PLATFORM_ERROR) }
            }
            item.recordDeleted = true
            publish()
        }
        UiCommandResult.ok(item.batch, "已删除传输记录")
    }

    fun control(id: String, path: Long, frame: ByteArray) {
        dispatch.execute {
            synchronized(gate) {
                val link = routes[path]
                if (link?.binding != id || link.path != path || !link.capable) return@synchronized
                val message = TransferWire.parse(frame)
                val batch = message.getString("batchId")
                val transferId = message.optString("transferId").ifEmpty { null }
                val item = items.firstOrNull { it.id == transferId && it.batch == batch }
                if (item?.link != null && item.link !== link && !item.terminal) return@synchronized
                if (item?.terminal == true) item.link = link
                try {
                    when (message.getString("type")) {
                        "OFFER" -> if (link.small) collectSmallOffer(link, message, batch, requireNotNull(transferId))
                            else receiveOffer(link, message, batch, requireNotNull(transferId), item)
                        "ACCEPT" -> if (item != null && !item.inbound && link.small && item.smallOfferPath == path &&
                            (item.terminal || item.cancelRequested)) {
                            send(item, "CANCEL", "body" to body(UiErrorCode.CANCELED))
                        } else if (item != null && !item.inbound && !item.terminal && !item.busy && !item.cancelRequested &&
                            item.waitingAccept && (if (link.small) item.smallOfferPath == path && !item.accepted else item in outbound)) {
                            item.waitingAccept = false
                            val offset = message.nonnegative("offset") ?: throw TransferFailure("INVALID_FRAME")
                            if (item.size?.let { offset > it } == true) throw TransferFailure("INVALID_FRAME")
                            if (offset > 0 && !item.seekable) {
                                offer(item, restart = true)
                            } else {
                                item.offset = offset
                                item.written = offset
                                item.prefix = message.optString("prefixSha256")
                                item.accepted = true
                                if (link.small && item in outbound) startSmallSend(link, item)
                                else if (!link.small && !link.batchStream && item.size == 0L) finish(item, PairWire.hex(TransferWire.digest().digest()))
                            }
                        }
                        "DATA_GRANT" -> if (!link.small && item != null && !item.busy && item.accepted && (item.size != 0L || link.batchStream) &&
                            (item in inbound || item in outbound)) openData(link, item, message)
                        "PROGRESS" -> if (item != null && item in outbound) {
                            val offset = message.nonnegative("offset") ?: throw TransferFailure("INVALID_FRAME")
                            if (if (link.small) link.flow.acknowledges(item.written, item.offset, offset)
                                else offset > item.offset && offset <= item.written) {
                                item.offset = offset
                                gate.notifyAll()
                                publish()
                            }
                        }
                        "FINISH" -> if (item?.inbound == true) {
                            if (item.phase == TransferPhase.COMPLETED) committed(item)
                            else if (!item.terminal && !item.cancelRequested &&
                                (item in inbound || (link.small && item.accepted && inbound.isEmpty()))) {
                                inbound.add(item)
                                item.finishSize = message.nonnegative("sizeBytes")
                                item.hash = message.getString("sha256")
                                completeReceive(item)
                            }
                        }
                        "COMMITTED" -> if (item != null && item in outbound) {
                            val matches = item.hash != null && item.written == message.nonnegative("sizeBytes") &&
                                item.hash == message.getString("sha256")
                            end(item, if (matches) TransferPhase.COMPLETED else TransferPhase.FAILED,
                                if (matches) UiErrorCode.NONE else UiErrorCode.HASH_MISMATCH)
                        }
                        "TRANSFER_QUERY" -> answerQuery(link, batch, requireNotNull(transferId), item)
                        "TRANSFER_STATUS" -> if (item != null && !item.inbound && !item.terminal && item.link === link &&
                            (item in outbound || item.cancelRequested && item.offered)) {
                            val status = message.getString("status")
                            if (item.cancelRequested && status == "UNKNOWN") {
                                end(item, TransferPhase.CANCELED, UiErrorCode.CANCELED)
                            } else if (item.cancelRequested && status == "PENDING") {
                                send(item, "CANCEL", "body" to body(UiErrorCode.CANCELED))
                            } else when (status) {
                                "PENDING", "UNKNOWN" -> offer(item)
                                "CANCELED" -> end(item, TransferPhase.CANCELED, UiErrorCode.CANCELED)
                                "FAILED" -> end(item, TransferPhase.FAILED, code(message))
                            }
                        }
                        "REJECT", "CANCEL" -> for (job in items.filter { it.batch == batch && (transferId == null || it.id == transferId) &&
                            (it.link == null || it.link === link || it.terminal) }) {
                            job.link = link
                            if (job.inbound && job.phase == TransferPhase.COMPLETED) committed(job)
                            else if (!job.terminal && !job.publishing) {
                                val error = code(message)
                                end(job, if (error == UiErrorCode.CANCELED) TransferPhase.CANCELED else TransferPhase.FAILED, error)
                                if (job.inbound && error == UiErrorCode.CANCELED) send(job, "TRANSFER_STATUS", "status" to "CANCELED")
                            }
                        }
                    }
                } catch (error: Exception) {
                    val reason = errorCode(error)
                    if (item == null && reason == UiErrorCode.PERMISSION_REQUIRED) terminal(failure(reason))
                    if (item != null && !item.terminal) fail(item, reason)
                    else if (message.getString("type") == "OFFER")
                        send(link, batch, transferId, "REJECT", "body" to body(reason))
                    else if (message.getString("type") == "TRANSFER_QUERY")
                        send(link, batch, transferId, "TRANSFER_STATUS", "status" to "FAILED", "body" to body(reason))
                }
            }
        }
    }

    private fun collectSmallOffer(link: Route, message: JSONObject, batch: String, id: String) {
        val size = message.nonnegative("totalBytes") ?: throw TransferFailure("INVALID_FRAME")
        val total = message.nonnegative("batchTotalBytes") ?: throw TransferFailure("INVALID_FRAME")
        val count = message.getInt("itemCount")
        val index = message.getInt("itemIndex")
        val pending = link.offers
        val invalid = count !in 1..64 || index !in 0 until count || size > total ||
            pending.any { it.id == id || it.index == index || it.count != count || it.total != total }
        if (pending.any { it.batch != batch } || items.any { it.inbound && it.accepted && !it.terminal && it.batch != batch }) {
            send(link, batch, null, "REJECT", "body" to body(UiErrorCode.QUEUE_FULL)); return
        }
        if (invalid || size > SMALL_LIMIT || total > SMALL_LIMIT) {
            pending.clear()
            val reason = if (size > SMALL_LIMIT || total > SMALL_LIMIT) UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED else UiErrorCode.INVALID_FRAME
            link.rejected.add(batch)
            send(link, batch, null, "REJECT", "body" to body(reason)); return
        }
        if (batch in link.rejected) return
        pending.add(SmallOffer(batch, id, index, count, size, total, message))
        if (pending.size != count) return
        val offers = pending.sortedBy(SmallOffer::index)
        pending.clear()
        if (offers.sumOf(SmallOffer::size) != total) {
            link.rejected.add(batch)
            send(link, batch, null, "REJECT", "body" to body(UiErrorCode.INVALID_FRAME)); return
        }
        try {
            offers.forEach { offer -> receiveOffer(link, offer.message, batch, offer.id,
                items.firstOrNull { it.id == offer.id && it.batch == batch }) }
        } catch (error: Exception) {
            val reason = errorCode(error)
            if (reason == UiErrorCode.PERMISSION_REQUIRED) terminal(failure(reason))
            send(link, batch, null, "REJECT", "body" to body(reason))
            items.filter { it.inbound && it.batch == batch && !it.terminal }.forEach { end(it, TransferPhase.FAILED, reason) }
        }
    }

    private fun checkpoint(item: Item) {
        if (item.checkpointing) return
        val stage = checkNotNull(item.stage)
        item.checkpointing = true
        data.execute {
            val result = runCatching { synchronized(stage) { stage.size to stage.checkpoint() } }
            synchronized(gate) {
                item.checkpointing = false
                if (item.discard || item.terminal) {
                    if (!item.busy) clean(item)
                    return@synchronized
                }
                val checkpoint = result.getOrNull()
                if (checkpoint == null) fail(item, UiErrorCode.PLATFORM_ERROR)
                else {
                    item.offset = checkpoint.first
                    item.written = checkpoint.first
                    item.prefix = checkpoint.second
                    resumeAfterWrite(item)
                }
            }
        }
    }

    private fun resumeAfterWrite(item: Item) {
        if (item.busy || item.checkpointing || item.terminal || item.discard) return
        val resume = item.resume
        item.resume = null
        resume?.invoke()
    }

    private fun receiveOffer(link: Route, msg: JSONObject, batch: String, id: String, known: Item?) {
        if (known?.phase == TransferPhase.COMPLETED) { committed(known); return }
        if (known == null) {
            val (status, receipt) = downloads.status(link.binding, batch, id)
            if (status == "COMMITTED" && receipt != null) {
                send(link, batch, id, "COMMITTED", "sizeBytes" to receipt.size, "sha256" to receipt.hash)
                return
            }
            if (status == "FAILED") throw TransferFailure("PLATFORM_ERROR")
        }
        val restart = msg.optBoolean("restart")
        val batchSize = msg.nonnegative("batchTotalBytes")
        val clip = msg.getString("kind") == "CLIPBOARD"
        val rank = priority(clip, batchSize)
        if (inbound.any { !(it === known && restart) && !canShare(it, link, batch, rank) } ||
            items.any { it.inbound && it.accepted && !it.terminal && it.link !== link } || known?.terminal == true ||
            (known?.busy == true && known.link != null) || known?.resume != null || known?.publishing == true || (known == null && items.count { it.inbound && !it.terminal } >= 128)) {
            send(link, batch, id, "REJECT", "body" to body(UiErrorCode.QUEUE_FULL))
            return
        }
        val size = msg.nonnegative("totalBytes")
        val count = msg.getInt("itemCount")
        val index = msg.getInt("itemIndex")
        if (count !in 1..64 || items.any { it.inbound && it.batch == batch && it !== known &&
                (it.count != count || it.index == index || it.batchSize != batchSize) })
            throw TransferFailure("INVALID_FRAME")
        val mime = msg.getString("mimeType")
        val seekable = msg.getBoolean("seekable")
        val name = if (clip) { if (mime == "image/png") "图片" else "文本" }
            else TransferWire.safeName(msg.getString("displayName"))
        if (clip && (size == null || size > CLIP_LIMIT)) throw TransferFailure("INVALID_FRAME")
        val item = known ?: Item(batch, id, name, mime, size, batchSize, index, count, seekable, clip, true).also {
            if (clip) it.clip = ByteArrayOutputStream()
            else {
                it.stage = downloads.open(link.binding, batch, id, name, mime, size)
                it.savedLocation = it.stage?.label
            }
            it.offset = it.stage?.size ?: 0
            add(it)
        }
        if (!item.inbound || item.name != name || item.mime != mime || item.size != size || item.batchSize != batchSize ||
            item.index != index || item.count != count || item.seekable != seekable || item.clipboard != clip)
            throw TransferFailure("INVALID_FRAME")
        item.link = link
        item.finishSize = null
        item.accepted = false
        item.dataFinished = false
        item.phase = TransferPhase.IN_PROGRESS
        item.reason = UiErrorCode.NONE
        if (!link.small) inbound.add(item)
        item.resume = resume@{
            if (!current(link, item)) return@resume
            try {
                if (restart && !clip) { item.stage?.truncate(0); item.offset = 0 }
                item.written = item.offset
                item.accepted = true
                item.dataFinished = item.offset == size && !link.batchStream
                if (item.offset == 0L) send(item, "ACCEPT", "offset" to 0L)
                else send(item, "ACCEPT", "offset" to item.offset, "prefixSha256" to item.prefix)
                publish()
            } catch (error: Exception) { fail(item, errorCode(error)) }
        }
        if (item.offset > 0 && item.prefix == null) checkpoint(item)
        resumeAfterWrite(item)
    }

    private fun answerQuery(link: Route, batch: String, id: String, item: Item?) {
        if (item?.inbound == true && item.phase == TransferPhase.COMPLETED) { committed(item); return }
        if (item == null) {
            val (status, receipt) = downloads.status(link.binding, batch, id)
            if (receipt != null) send(link, batch, id, "COMMITTED", "sizeBytes" to receipt.size, "sha256" to receipt.hash)
            else if (status == "FAILED") send(link, batch, id, "TRANSFER_STATUS", "status" to status,
                "body" to body(UiErrorCode.PLATFORM_ERROR))
            else send(link, batch, id, "TRANSFER_STATUS", "status" to status)
            return
        }
        when (item.phase) {
            TransferPhase.CANCELED -> send(link, batch, id, "TRANSFER_STATUS", "status" to "CANCELED")
            TransferPhase.FAILED -> send(link, batch, id, "TRANSFER_STATUS", "status" to "FAILED", "body" to body(item.reason))
            else -> send(link, batch, id, "TRANSFER_STATUS", "status" to "PENDING")
        }
    }

    private fun pump() {
        while (outbound.size < 2) {
            val item = items.asSequence().filter { candidate ->
                if (candidate.inbound || candidate.terminal || candidate.busy || candidate in outbound ||
                    waitingForTurbo(candidate)) return@filter false
                val route = candidate.link ?: routeFor(candidate.batchSize) ?: return@filter false
                if (routes[route.path] !== route) return@filter false
                items.none { it.batch == candidate.batch && it.busy && !it.terminal } &&
                    outbound.all { canShare(it, route, candidate.batch, priority(candidate.clipboard, candidate.batchSize)) }
            }.minByOrNull {
                if (it.smallOfferPath != 0L || idle.containsKey(false to it.batch)) 0 else priority(it.clipboard, it.batchSize)
            } ?: return
            val link = item.link ?: checkNotNull(routeFor(item.batchSize))
            item.link = link
            outbound.add(item)
            item.phase = TransferPhase.IN_PROGRESS
            item.reason = UiErrorCode.NONE
            if (link.small && item.accepted && item.smallOfferPath == link.path && !item.cancelRequested) startSmallSend(link, item)
            else if (item.offered && item.smallOfferPath != link.path) send(item, "TRANSFER_QUERY")
            else if (item.smallOfferPath != link.path) offer(item)
            publish()
        }
    }

    private fun offer(item: Item, restart: Boolean = false) {
        val link = item.link ?: return
        val batch = items.filter { !it.inbound && it.batch == item.batch && !it.excluded }
        if (smallEligible(item) && batch.none { it.offered } && batch.any { it.terminal }) {
            // Only a whole, already eligible batch may be edited before its first declaration.
            batch.filter { it.terminal }.forEach { it.excluded = true }
            val active = batch.filterNot { it.excluded }
            val total = active.sumOf { checkNotNull(it.size) }
            active.forEachIndexed { index, part ->
                part.index = index
                part.count = active.size
                part.batchSize = total
            }
        }
        if (link.small && !restart) {
            // Once any LAN OFFER was sent, the original indices, lengths and count are immutable.
            // Canceled slots also replay their declarations and answer any ACCEPT with CANCEL.
            batch.filter { !it.excluded && it.smallOfferPath != link.path }.forEach {
                it.link = link
                it.smallOfferPath = link.path
                sendOffer(it, false)
            }
        } else sendOffer(item, restart)
    }

    private fun sendOffer(item: Item, restart: Boolean) {
        item.offered = true
        item.waitingAccept = true
        item.accepted = false
        val fields = mutableListOf<Pair<String, Any?>>("itemIndex" to item.index, "itemCount" to item.count,
            "kind" to if (item.clipboard) "CLIPBOARD" else "FILE", "mimeType" to item.mime,
            "totalBytes" to item.size, "batchTotalBytes" to item.batchSize, "seekable" to item.seekable)
        if (!item.clipboard) fields += "displayName" to item.name
        if (restart) fields += "restart" to true
        send(item, "OFFER", *fields.toTypedArray())
    }

    private fun openData(link: Route, item: Item, grant: JSONObject) {
        val port = grant.getInt("port")
        val token = grant.getString("token")
        val expires = SystemClock.elapsedRealtime() + grant.getInt("ttlSeconds") * 1000L
        closeIdle { it.item.inbound == item.inbound && it.item.batch != item.batch &&
            !canShare(it.item, link, item.batch, priority(item.clipboard, item.batchSize)) }
        val previous = idle.remove(item.inbound to item.batch)
        previous?.expiry?.cancel(false)
        if (previous != null && (previous.route !== link || previous.port != port || !link.batchStream ||
            previous.item.phase != TransferPhase.COMPLETED || previous.item.count != item.count ||
            previous.item.index >= item.index || previous.item.batchSize != item.batchSize)) {
            runCatching { previous.socket.close() }
            throw TransferFailure("SESSION_MISMATCH")
        }
        item.accepted = false
        item.busy = true
        item.parked = false
        data.execute {
            try {
                val socket = previous?.socket ?: checkNotNull(link.dial)(port)
                try {
                    synchronized(gate) {
                        if (!current(link, item) || SystemClock.elapsedRealtime() >= expires)
                            throw TransferFailure("LINK_UNAVAILABLE")
                        item.socket = socket
                    }
                    socket.soTimeout = 30_000
                    socket.outputStream.write(TransferWire.frame("DATA_OPEN", link.binding, link.hello,
                        item.batch, item.id, "token" to token))
                    val response = socket.inputStream.readLanControlFrame()?.let(TransferWire::parse)
                        ?: throw EOFException()
                    if (response.getInt("v") != 1 || response.getString("type") != "DATA_OPEN_OK" ||
                        response.getString("bindingId") != link.binding || response.getString("batchId") != item.batch ||
                        response.getString("transferId") != item.id || response.getString("senderEpoch") != link.hello.receiverEpoch ||
                        response.getString("receiverEpoch") != link.hello.senderEpoch) throw TransferFailure("SESSION_MISMATCH")
                    if (item.inbound) readData(link, item, socket) else writeData(link, item, socket)
                } finally {
                    if (!item.parked) runCatching { socket.close() }
                }
            } catch (error: Exception) {
                synchronized(gate) {
                    if (current(link, item)) {
                        if (!item.cancelRequested) {
                            if (error is SocketException || error is EOFException ||
                                error is javax.net.ssl.SSLException || errorCode(error) == UiErrorCode.LINK_UNAVAILABLE) {
                                if (!link.priority) link.drop()
                                else timer.schedule({
                                    synchronized(gate) {
                                        if (current(link, item) && !item.cancelRequested && !item.busy &&
                                            !item.publishing && !item.parked) fail(item, UiErrorCode.LINK_UNAVAILABLE)
                                    }
                                }, 1500, TimeUnit.MILLISECONDS)
                            } else fail(item, errorCode(error))
                        }
                    }
                }
            } finally {
                synchronized(gate) {
                    item.busy = false
                    item.socket = null
                    resumeAfterWrite(item)
                    if (item.terminal || item.discard) clean(item)
                    pump()
                }
            }
        }
    }

    private fun startSmallSend(link: Route, item: Item) {
        item.busy = true
        data.execute {
            try { writeData(link, item, null) }
            catch (error: Exception) { synchronized(gate) { if (current(link, item)) fail(item, errorCode(error)) } }
            finally {
                synchronized(gate) {
                    item.busy = false
                    item.pendingBlock = null
                    if (item.terminal || item.discard) clean(item)
                    pump()
                }
            }
        }
    }

    fun block(id: String, path: Long, frame: ByteArray) {
        dispatch.execute {
            try {
                synchronized(gate) {
                    val link = routes[path]?.takeIf { it.binding == id && it.small && it.capable } ?: return@synchronized
                    val header = java.nio.ByteBuffer.wrap(frame, 5, 24)
                    val transfer = UUID(header.long, header.long).toString()
                    val offset = header.long
                    val item = items.firstOrNull { it.link === link && it.id == transfer && it.inbound && it.accepted }
                    // Already-started frames can cross a CANCEL on the opposite direction of the stream.
                    if (item?.cancelRequested == true || item?.phase == TransferPhase.FAILED) return@synchronized
                    if (item == null || item.terminal || item.publishing || (inbound.isNotEmpty() && item !in inbound)) {
                        link.drop(); return@synchronized
                    }
                    inbound.add(item)
                    val size = frame.size - 29
                    try {
                        if (offset != item.written || item.written > checkNotNull(item.size) - size) throw TransferFailure("INVALID_FRAME")
                        if (item.clipboard) item.clip!!.write(frame, 29, size)
                        else item.stage!!.write(offset, frame.copyOfRange(29, frame.size), size)
                        item.written += size
                        item.dataFinished = item.written == item.size
                        if (link.flow.shouldReport(item.written, item.offset, item.size)) {
                            item.offset = item.written
                            send(item, "PROGRESS", "offset" to item.offset)
                            publish()
                        }
                        completeReceive(item)
                    } catch (error: Exception) { fail(item, errorCode(error)) }
                }
            } finally { frame.fill(0) }
        }
    }

    private fun stopSending(item: Item) {
        item.pendingBlock?.cancel()
        gate.notifyAll()
    }

    private fun bluetoothAudioActive() = runCatching {
        audio?.isMusicActive == true && audio.getDevices(AudioManager.GET_DEVICES_OUTPUTS).any {
            it.type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP || it.type == AudioDeviceInfo.TYPE_BLE_HEADSET ||
                it.type == AudioDeviceInfo.TYPE_BLE_SPEAKER || it.type == AudioDeviceInfo.TYPE_BLE_BROADCAST
        }
    }.getOrDefault(false)

    private fun awaitCredit(link: Route, item: Item, audioActive: Boolean, drain: Boolean): Boolean {
        synchronized(gate) {
            var previous = item.offset
            var deadline = SystemClock.elapsedRealtime() + 15_000
            while (current(link, item) && !item.cancelRequested) {
                if (if (drain) item.written == item.offset else link.flow.canSend(item.written, item.offset, audioActive))
                    return true
                if (item.offset != previous) {
                    previous = item.offset
                    deadline = SystemClock.elapsedRealtime() + 15_000
                }
                val remaining = deadline - SystemClock.elapsedRealtime()
                if (remaining <= 0) break
                gate.wait(remaining)
            }
            if (!current(link, item) || item.cancelRequested) return false
        }
        link.drop()
        return false
    }

    private fun writeData(link: Route, item: Item, socket: SSLSocket?) {
        val source = item.source ?: throw TransferFailure("SOURCE_RESELECT_REQUIRED")
        val hash = TransferWire.digest()
        var offset = item.offset
        source.open().use { input ->
            if (offset > 0) {
                synchronized(gate) {
                    if (!current(link, item)) return
                    item.checkingOn = link
                    publish()
                }
                try { TransferWire.verifyResumePrefix(input, offset, item.prefix, hash) }
                finally {
                    synchronized(gate) {
                        item.checkingOn = null
                        publish()
                    }
                }
            }
            val id = UUID.fromString(item.id)
            val output = socket?.outputStream
            var frame = ByteArray(TransferWire.HEADER_SIZE + if (link.small) link.flow.blockSize else TransferWire.BLOCK)
            var spare = if (link.small) null else ByteArray(frame.size)
            var writing: java.util.concurrent.Future<*>? = null
            fun drain() {
                val pending = writing ?: return
                // Future.cancel is not a completion barrier. Always wait for the writer to let
                // go before clearing/reusing a buffer, including when interrupted during shutdown.
                var interrupted = false
                try {
                    while (true) {
                        try { pending.get(); return }
                        catch (_: InterruptedException) { interrupted = true }
                        catch (failure: java.util.concurrent.ExecutionException) { throw failure.cause ?: failure }
                    }
                } finally {
                    writing = null
                    if (interrupted) Thread.currentThread().interrupt()
                }
            }
            try {
                while (true) {
                    synchronized(gate) { if (!current(link, item) || item.cancelRequested) return }
                    val cursor = TransferWire.readBlockPayload(input, frame, fill = true)
                    if (cursor > 0) hash.update(frame, TransferWire.HEADER_SIZE, cursor)
                    drain()
                    if (cursor == 0) break
                    val audioActive = link.small && bluetoothAudioActive()
                    if (link.small && !awaitCredit(link, item, audioActive, drain = false)) return
                    val frameSize = TransferWire.HEADER_SIZE + cursor
                    var block: RfcommBlock? = null
                    while (true) {
                        val paused = synchronized(gate) {
                            if (!current(link, item) || item.cancelRequested) return
                            if (item.userPaused && (link.small || link.supportsPause)) true
                            else {
                                item.written = Math.addExact(offset, cursor.toLong())
                                if (item.size?.let { item.written > it } == true) throw TransferFailure("SOURCE_CHANGED")
                                TransferWire.writeBlockHeader(frame, id, offset, cursor)
                                if (link.small) {
                                    block = RfcommBlock(frame.copyOf(frameSize))
                                    item.pendingBlock = block
                                }
                                false
                            }
                        }
                        if (!paused) break
                        if (!link.small) {
                            TransferWire.writeBlockHeader(frame, id, offset, 0)
                            checkNotNull(output).write(frame, 0, TransferWire.HEADER_SIZE)
                        }
                        synchronized(gate) {
                            if (current(link, item) && item.userPaused && !item.cancelRequested) gate.wait(2500)
                        }
                    }
                    if (link.small) {
                        if (link.writeBlock?.invoke(checkNotNull(block)) != true) return
                        if (audioActive) Thread.sleep(10)
                    } else {
                        val outgoing = frame
                        frame = checkNotNull(spare)
                        spare = outgoing
                        writing = tlsWriters.submit { checkNotNull(output).write(outgoing, 0, frameSize) }
                    }
                    offset += cursor
                }
            } finally {
                try { drain() } finally { frame.fill(0); spare?.fill(0) }
            }
        }
        if (item.size?.let { offset != it } == true) throw TransferFailure("SOURCE_CHANGED")
        if (link.small && !awaitCredit(link, item, audioActive = false, drain = true)) return
        if (link.batchStream) {
            val end = ByteArray(TransferWire.HEADER_SIZE)
            TransferWire.writeBlockHeader(end, UUID.fromString(item.id), offset, 0)
            end[4] = 4
            checkNotNull(socket).outputStream.write(end)
        }
        synchronized(gate) {
            if (!current(link, item) || item.cancelRequested) return
            item.written = offset
            park(link, item)
            finish(item, PairWire.hex(hash.digest()))
        }
    }

    private fun readData(link: Route, item: Item, socket: SSLSocket) {
        val id = UUID.fromString(item.id)
        val input = DataInputStream(socket.inputStream)
        val bytes = ByteArray(TransferWire.BLOCK)
        val frame = ByteArray(TransferWire.HEADER_SIZE)
        var offset = item.offset
        while (link.batchStream || offset != item.size) {
            val count = TransferWire.read(input, frame, id, offset, bytes, link.supportsPause, link.batchStream)
            if (count == -2) break
            if (count == 0 && link.batchStream) throw EOFException()
            if (count < 0) {
                synchronized(gate) {
                    if (!current(link, item)) return
                    if (!item.userPaused) { item.userPaused = true; item.offset = offset; publish() }
                }
                continue
            }
            if (count == 0) break
            synchronized(gate) {
                if (!current(link, item)) return
                if (item.userPaused) { item.userPaused = false; publish() }
                val limit = minOf(item.size ?: Long.MAX_VALUE, item.finishSize ?: Long.MAX_VALUE)
                if (offset > limit - count) throw TransferFailure("INVALID_FRAME")
                if (item.clipboard) item.clip!!.write(bytes, 0, count)
            }
            // Busy keeps the stage alive until finally. A slow provider must not
            // block other transfers or the control dispatcher on the shared gate.
            if (!item.clipboard) {
                val stage = checkNotNull(item.stage)
                synchronized(stage) {
                    if (item.link !== link) return
                    stage.write(offset, bytes, count)
                }
            }
            synchronized(gate) {
                if (!current(link, item)) return
                offset += count
                item.written = offset
                if (offset != item.size && offset - item.offset >= progressStepBytes(item.size)) {
                    item.offset = offset
                    send(item, "PROGRESS", "offset" to offset)
                    publish()
                }
            }
        }
        synchronized(gate) {
            if (!current(link, item)) return
            item.offset = offset
            park(link, item)
            item.dataFinished = true
            send(item, "PROGRESS", "offset" to offset)
            completeReceive(item)
        }
    }

    private fun completeReceive(item: Item) {
        val size = item.finishSize ?: return
        val hash = item.hash ?: return
        if (!item.dataFinished || item.terminal || item.publishing) return
        if (size != item.written || item.size?.let { it != size } == true) { fail(item, UiErrorCode.HASH_MISMATCH); return }
        item.publishing = true
        data.execute {
            var reason = UiErrorCode.NONE
            try {
                if (item.clipboard) {
                    val bytes = item.clip!!.toByteArray()
                    if (PairWire.hex(TransferWire.digest().digest(bytes)) != hash) throw TransferFailure("HASH_MISMATCH")
                    receiveClipboard(item.mime, bytes)
                } else item.stage!!.publish(size, hash)
            } catch (error: Exception) { reason = errorCode(error) }
            synchronized(gate) {
                item.publishing = false
                if (item.discard || item.terminal) { clean(item); return@synchronized }
                if (reason != UiErrorCode.NONE) fail(item, reason)
                else {
                    end(item, TransferPhase.COMPLETED, UiErrorCode.NONE)
                    committed(item)
                }
            }
        }
    }

    private fun finish(item: Item, hash: String) {
        item.hash = hash
        send(item, "FINISH", "sizeBytes" to item.written, "sha256" to hash)
    }

    private fun committed(item: Item) = send(item, "COMMITTED", "sizeBytes" to item.written, "sha256" to item.hash)
    private fun send(item: Item, type: String, vararg fields: Pair<String, Any?>) {
        item.link?.let { send(it, item.batch, item.id, type, *fields) }
    }
    private fun send(link: Route, batch: String, item: String?, type: String, vararg fields: Pair<String, Any?>) {
        if (!link.capable || routes[link.path] !== link) return
        // The phone can observe active Bluetooth playback even when Windows cannot
        // attribute the sink's audio session. Only advertise credit on a negotiated path.
        val frame = if (link.flow.pipeline && (type == "ACCEPT" || type == "PROGRESS"))
            TransferWire.frame(type, link.binding, link.hello, batch, item, *fields,
                "windowBlocks" to link.flow.windowBlocks(bluetoothAudioActive()))
        else TransferWire.frame(type, link.binding, link.hello, batch, item, *fields)
        val status = link.send(frame)
        if (status != 0) link.drop()
    }

    private fun fail(item: Item, reason: UiErrorCode) {
        send(item, "CANCEL", "body" to body(reason))
        end(item, TransferPhase.FAILED, reason)
    }

    private fun end(item: Item, phase: TransferPhase, reason: UiErrorCode) {
        if (item.terminal) return
        stopSending(item)
        item.ended = SystemClock.elapsedRealtime()
        item.phase = phase
        item.reason = reason
        if (phase == TransferPhase.COMPLETED) item.offset = item.written
        if (phase != TransferPhase.COMPLETED) closeIdle { it.item === item }
        if (!item.inbound && items.none { it.batch == item.batch && !it.terminal })
            closeIdle { it.item.batch == item.batch && !it.item.inbound }
        item.socket?.let { runCatching { it.close() } }
        if (!item.busy && !item.publishing) clean(item)
        inbound.remove(item)
        outbound.remove(item)
        publish()
        if (!item.inbound) {
            val batch = items.filter { !it.inbound && it.batch == item.batch }
            if (batch.all(Item::terminal)) {
                val failed = batch.firstOrNull { it.phase != TransferPhase.COMPLETED }
                terminal(if (failed == null) UiCommandResult.ok(item.batch, "已发送到电脑") else failure(failed.reason))
            }
        } else terminal(if (phase == TransferPhase.COMPLETED) UiCommandResult.ok("inbound-${item.id}",
            if (item.clipboard) "已接收剪贴板" else "已存入 ${item.savedLocation}") else failure(reason))
        pump()
    }

    private fun current(link: Route, item: Item) = item.link === link && routes[link.path] === link && !item.terminal && !item.discard
    private fun smallEligible(item: Item) = item.batchSize?.let { it <= SMALL_LIMIT } == true

    private fun clean(item: Item) {
        if (item.checkpointing) return
        item.resume = null
        runCatching { item.source?.close() }
        item.source = null
        runCatching {
            if (item.phase == TransferPhase.COMPLETED) item.stage?.close() else item.stage?.discard()
        }
        item.stage = null
        item.clip = null
    }

    private fun add(item: Item) {
        items.add(item)
        if (items.size > 128) {
            val done = items.firstOrNull { candidate -> candidate.terminal && candidate.batch != item.batch &&
                idle.values.none { it.item.batch == candidate.batch } &&
                items.none { it.batch == candidate.batch && (!it.terminal || it.busy || it.publishing) } }
            if (done != null) items.removeAll { it.batch == done.batch && it.inbound == done.inbound }
        }
    }

    private fun publish() {
        val batches = items.filterNot { it.excluded }.groupBy { it.inbound to it.batch }
        changed(items.filterNot { it.recordDeleted }.map { item ->
            val view = item.view()
            if (item.count < 2 || item.excluded) return@map view
            val parts = batches.getValue(item.inbound to item.batch)
            val done = parts.size == item.count && parts.all { it.terminal }
            if (if (done) parts.maxBy { it.ended } !== item else item.phase != TransferPhase.IN_PROGRESS)
                return@map view
            view.copy(batchCount = item.count, batchCompleted = parts.count { it.phase == TransferPhase.COMPLETED },
                batchBytes = parts.fold(0L) { n, x -> n + minOf(Long.MAX_VALUE - n, x.offset) },
                batchTotal = item.batchSize,
                batchElapsedMs = if (done) parts.maxOf { it.ended } - parts.minOf { it.created } else null)
        })
    }

    private data class Route(val binding: String, val path: Long, val hello: LanHello, val send: (ByteArray) -> Int,
                             val dial: ((Int) -> SSLSocket)?, val drop: () -> Unit, val writeBlock: ((RfcommBlock) -> Boolean)?,
                             val kind: PhoneRoute.Kind) {
        val small = writeBlock != null
        val flow = RfcommFlow(small && "RFCOMM_PIPELINE_V1" in hello.capabilities)
        var race: TurboRace? = null
        val batchStream = !small && "LAN_BATCH_STREAM_V1" in hello.capabilities
        val priority = !small && "LAN_PRIORITY_V1" in hello.capabilities
        val supportsPause = "LAN_PAUSE_V1" in hello.capabilities
        val capable = (if (small) "RFCOMM_SMALL_TRANSFER" else "LAN_TRANSFER") in hello.capabilities
        val offers = ArrayList<SmallOffer>()
        val rejected = LinkedHashSet<String>()
    }

    private data class SmallOffer(val batch: String, val id: String, val index: Int, val count: Int,
                                 val size: Long, val total: Long, val message: JSONObject)

    private class Item(val batch: String, val id: String, val name: String, val mime: String, val size: Long?,
                       var batchSize: Long?, var index: Int, var count: Int, val seekable: Boolean,
                       val clipboard: Boolean, val inbound: Boolean, var source: PhoneTransferSource? = null) {
        var link: Route? = null
        var turboRace: TurboRace? = null
        var userPaused = false
        val canPause: Boolean get() = !inbound && !clipboard && !cancelRequested && phase == TransferPhase.IN_PROGRESS &&
            (link?.small == true || link?.supportsPause == true) && (size == null || written < size)
        var savedLocation: String? = null
        var stage: PhoneDownloads.Stage? = null
        var clip: ByteArrayOutputStream? = null
        var socket: SSLSocket? = null
        var parked = false
        var prefix: String? = null
        var hash: String? = null
        var written = 0L
        var offset = 0L
        var finishSize: Long? = null
        var offered = false
        var waitingAccept = false
        var excluded = false
        var accepted = false
        var smallOfferPath = 0L
        var pendingBlock: RfcommBlock? = null
        var busy = false
        var dataFinished = false
        var publishing = false
        var cancelRequested = false
        var discard = false
        var recordDeleted = false
        var phase = TransferPhase.QUEUED
        var reason = UiErrorCode.NONE
        val terminal get() = phase.isTerminal
        val created = SystemClock.elapsedRealtime()
        var ended = 0L
        var checkpointing = false
        var resume: (() -> Unit)? = null
        var checkingOn: Route? = null
        private var sampledPath: Long? = null
        private var sampleTime = 0L
        private var sampleBytes = 0L
        private var rate = 0L

        fun view(): TransferState {
            val active = link.takeIf { phase == TransferPhase.IN_PROGRESS }
            val checking = active != null && (active === checkingOn || checkpointing)
            val path = active?.path.takeUnless { checking || userPaused }
            val now = SystemClock.elapsedRealtime()
            if (path == null || path != sampledPath || offset < sampleBytes) {
                rate = 0
                sampleBytes = offset
                sampleTime = now
                sampledPath = path
            } else if (now - sampleTime >= 1000) {
                rate = ((offset - sampleBytes) * 1000.0 / (now - sampleTime)).toLong()
                sampleBytes = offset
                sampleTime = now
            }
            val transport = when (active?.kind) {
                PhoneRoute.Kind.LAN -> "局域网"
                PhoneRoute.Kind.DIRECT -> "无线直连"
                PhoneRoute.Kind.RFCOMM -> "蓝牙"
                null -> null
            }
            return TransferState(id, batch, name, clipboard,
                if (inbound) TransferDirection.INBOUND else TransferDirection.OUTBOUND,
                offset, size, phase, !terminal && !publishing, reason,
                establishing = !terminal && turboRace?.waiting(now) == true && link == null, verifying = publishing,
                transportLabel = transport, bytesPerSecond = rate, checkingPrefix = checking, canPause = canPause,
                savedLocation = savedLocation, userPaused = userPaused && active != null && (inbound || canPause))
        }
    }

    internal class TurboRace(private val start: Long) {
        fun remaining(now: Long) = (TURBO_WAIT_MS - (now - start)).coerceIn(0L, TURBO_WAIT_MS)
        fun waiting(now: Long): Boolean = remaining(now) > 0
    }

    companion object {
        const val TURBO_DIRECT_THRESHOLD = 256L * 1024
        const val TURBO_WAIT_MS = 6_500L
        internal fun priority(clipboard: Boolean, total: Long?): Int = when {
            clipboard -> 1
            total == null || total > SMALL_LIMIT -> 3
            total < TURBO_DIRECT_THRESHOLD -> 1
            else -> 2
        }

        internal fun turboEligible(size: Long?, hello: LanHello) =
            size != null && size in TURBO_DIRECT_THRESHOLD..SMALL_LIMIT && "WIFI_DIRECT_BOOTSTRAP" in hello.capabilities

        internal fun <T> selectRoute(size: Long?, highSpeed: T?, bluetooth: T?): T? =
            highSpeed ?: if (size != null && size <= SMALL_LIMIT) bluetooth else null

        const val CLIP_LIMIT = 64 * 1024 * 1024
        const val SMALL_LIMIT = 5L * 1024 * 1024
        private const val MIN_PROGRESS_STEP = 256L * 1024L
        private const val MAX_PROGRESS_STEP = 2L * 1024L * 1024L
        private const val UNKNOWN_PROGRESS_STEP = 512L * 1024L

        internal fun progressStepBytes(totalBytes: Long?): Long =
            if (totalBytes != null && totalBytes > 0L) (totalBytes / 50L).coerceIn(MIN_PROGRESS_STEP, MAX_PROGRESS_STEP)
            else UNKNOWN_PROGRESS_STEP

        internal fun preflight(sources: List<PhoneTransferSource>, bluetooth: Boolean): Pair<List<Long?>, Long?> {
            val lengths = sources.map(PhoneTransferSource::length).toMutableList()
            var known = lengths.filterNotNull().fold(0L, Math::addExact)
            if (bluetooth && known <= SMALL_LIMIT) {
                for (index in lengths.indices.filter { lengths[it] == null }) {
                    val size = sources[index].probeLength(SMALL_LIMIT - known)
                    if (size > SMALL_LIMIT - known) break
                    known += size
                    lengths[index] = size
                }
            }
            return lengths to known.takeIf { lengths.all { it != null } }
        }

        fun failure(code: UiErrorCode): UiCommandResult {
            val text = when (code) {
                UiErrorCode.DEVICE_UNBOUND -> "请先绑定电脑"
                UiErrorCode.LINK_UNAVAILABLE -> "连接已断开"
                UiErrorCode.UNSUPPORTED_FEATURE -> "对端未协商传输能力"
                UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED -> "整批内容超过蓝牙 5 MiB 上限，请连接局域网后重试"
                UiErrorCode.HASH_MISMATCH -> "收件校验失败"
                UiErrorCode.NO_SPACE -> "设备存储空间不足"
                UiErrorCode.PERMISSION_REQUIRED -> LOCATION_ERROR
                UiErrorCode.SESSION_MISMATCH -> "设备已变化，请重新分享"
                UiErrorCode.SOURCE_CHANGED -> "源文件已变化"
                UiErrorCode.SOURCE_RESELECT_REQUIRED -> "请重新选择源文件"
                UiErrorCode.CLIPBOARD_EMPTY -> "剪贴板为空"
                UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT -> "剪贴板格式不支持"
                UiErrorCode.CLIPBOARD_BUSY -> "剪贴板暂不可用"
                UiErrorCode.CANCELED -> "已取消传输"
                UiErrorCode.QUEUE_FULL -> "传输队列已满"
                else -> "传输未完成"
            }
            return UiCommandResult.fail(code, text)
        }

        private fun body(code: UiErrorCode) = JSONObject().put("code", code.name).put("retryable", false)
        private fun code(msg: JSONObject) = parseCode(msg.optJSONObject("body")?.optString("code"))
        private fun parseCode(code: String?): UiErrorCode =
            UiErrorCode.entries.firstOrNull { it.name == code && it != UiErrorCode.NONE } ?: UiErrorCode.PLATFORM_ERROR
        private fun errorCode(error: Exception): UiErrorCode {
            if (error is TransferFailure) return parseCode(error.code)
            if (generateSequence<Throwable>(error) { it.cause }.any { it is ErrnoException && it.errno == OsConstants.ENOSPC })
                return UiErrorCode.NO_SPACE
            if (error is SecurityException) return UiErrorCode.PERMISSION_REQUIRED
            return UiErrorCode.PLATFORM_ERROR
        }
    }
}
