package org.phonebridge.platform

import android.content.Context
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
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.net.SocketException
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocket

internal class PhoneTransfers(
    context: Context,
    private val receiveClipboard: (String, ByteArray) -> Unit,
    private val changed: (List<TransferState>) -> Unit,
    private val terminal: (UiCommandResult) -> Unit,
    private val requestDirect: (String) -> Unit = {},
) {
    private val gate = java.lang.Object()
    private val downloads = PhoneDownloads(context)
    private val dispatch = Executors.newSingleThreadExecutor()
    private val data = Executors.newFixedThreadPool(2)
    private val items = ArrayList<Item>()
    private var binding: String? = null
    private val routes = mutableMapOf<Long, Route>()
    private val highSpeed get() = routes.values.firstOrNull { !it.small && it.capable }
    private val bluetooth get() = routes.values.firstOrNull { it.small && it.capable }
    private fun routeFor(size: Long?) = if (size != null && size <= SMALL_LIMIT) bluetooth ?: highSpeed else highSpeed
    private var inbound: Item? = null
    private var outbound: Item? = null

    fun install(id: String?) = synchronized(gate) {
        if (binding == id) return@synchronized
        binding = id
        routes.clear()
        inbound = null
        outbound = null
        for (item in items) {
            item.discard = true
            item.awaitProgress?.complete(false)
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
                  dial: ((Int) -> SSLSocket)?, drop: () -> Unit, writeBlock: ((ByteArray) -> Boolean)? = null,
                  kind: PhoneRoute.Kind = if (writeBlock == null) PhoneRoute.Kind.LAN else PhoneRoute.Kind.RFCOMM) {
        dispatch.execute {
            synchronized(gate) {
                if (binding != id) return@synchronized
                routes[path] = Route(id, path, hello, send, dial, drop, writeBlock, kind)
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
                if (inbound?.link?.path == path) inbound = null
                if (outbound?.link?.path == path) outbound = null
                for (item in items.filter { !it.terminal && it.link?.path == path }) {
                    item.link = null
                    item.awaitProgress?.complete(false)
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
                            runCatching { item.stage?.checkpoint() }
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

    fun enqueue(count: Int, expectedBinding: String? = null, load: (Int) -> PhoneTransferSource): UiCommandResult = synchronized(gate) {
        rejection()?.let { return@synchronized it }
        if (expectedBinding != null && expectedBinding != binding) return@synchronized failure(UiErrorCode.SESSION_MISMATCH)
        if (count !in 1..64) return@synchronized failure(UiErrorCode.INVALID_ARGUMENT)
        val origin = binding
        val preflightSmall = highSpeed == null && bluetooth != null
        val batch = UUID.randomUUID().toString()
        dispatch.execute {
            val sources = ArrayList<PhoneTransferSource>(count)
            try {
                for (index in 0 until count) sources += load(index)
                val (lengths, total) = preflight(sources, preflightSmall)
                synchronized(gate) {
                    if (origin == binding) {
                        if (items.count { !it.terminal } + count > 64) throw TransferFailure("QUEUE_FULL")
                        if (count > 1 && sources.any { it.clipboard }) throw TransferFailure("INVALID_ARGUMENT")
                        val radio = bluetooth
                        val paused = radio != null && routeFor(total) == null
                        if (paused && "WIFI_DIRECT_BOOTSTRAP" !in checkNotNull(radio).hello.capabilities)
                            throw TransferFailure("BLUETOOTH_SIZE_LIMIT_EXCEEDED")
                        sources.forEachIndexed { index, source ->
                            add(Item(batch, UUID.randomUUID().toString(), source.name, source.mime, lengths[index], total,
                                index, count, source.seekable, source.clipboard, false, source).apply {
                                if (paused) { phase = TransferPhase.PAUSED_BLUETOOTH_ONLY; reason = UiErrorCode.LAN_REQUIRED }
                            })
                        }
                        sources.clear()
                        pump()
                        publish()
                        if (paused) requestDirect("LARGE_BATCH")
                    }
                }
            } catch (error: Exception) {
                synchronized(gate) {
                    if (origin == binding) terminal(failure(errorCode(error)))
                }
            } finally { sources.forEach { runCatching { it.close() } } }
        }
        UiCommandResult.ok(batch, "正在发送")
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
        gate.notifyAll()
        item.awaitProgress?.complete(false)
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
                        "ACCEPT" -> if (item != null && !item.inbound && !item.terminal && !item.busy &&
                            (if (link.small) item.smallOfferPath == path && !item.accepted else item == outbound)) {
                            val offset = message.nonnegative("offset") ?: throw TransferFailure("INVALID_FRAME")
                            if (item.size?.let { offset > it } == true) throw TransferFailure("INVALID_FRAME")
                            if (offset > 0 && !item.seekable) {
                                offer(item, restart = true)
                            } else {
                                item.offset = offset
                                item.prefix = message.optString("prefixSha256")
                                item.accepted = true
                                if (link.small && item == outbound) startSmallSend(link, item)
                                else if (!link.small && item.size == 0L) finish(item, PairWire.hex(TransferWire.digest().digest()))
                            }
                        }
                        "DATA_GRANT" -> if (!link.small && item != null && !item.busy && item.accepted && item.size != 0L &&
                            (item == inbound || item == outbound)) openData(link, item, message)
                        "PROGRESS" -> if (item != null && item == outbound) {
                            val offset = message.nonnegative("offset") ?: throw TransferFailure("INVALID_FRAME")
                            if (offset > item.offset && offset <= item.written && (!link.small || offset == item.written)) {
                                item.offset = offset
                                item.awaitProgress?.complete(true)
                                publish()
                            }
                        }
                        "FINISH" -> if (item?.inbound == true) {
                            if (item.phase == TransferPhase.COMPLETED) committed(item)
                            else if (item == inbound || (link.small && item.accepted && inbound == null)) {
                                inbound = item
                                item.finishSize = message.nonnegative("sizeBytes")
                                item.hash = message.getString("sha256")
                                completeReceive(item)
                            }
                        }
                        "COMMITTED" -> if (item != null && item == outbound) {
                            val matches = item.hash != null && item.written == message.nonnegative("sizeBytes") &&
                                item.hash == message.getString("sha256")
                            end(item, if (matches) TransferPhase.COMPLETED else TransferPhase.FAILED,
                                if (matches) UiErrorCode.NONE else UiErrorCode.HASH_MISMATCH)
                        }
                        "TRANSFER_QUERY" -> answerQuery(link, batch, requireNotNull(transferId), item)
                        "TRANSFER_STATUS" -> if (item != null && item == outbound) {
                            val status = message.getString("status")
                            if (item.cancelRequested && status != "CANCELED") {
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
        if ((inbound != null && !(inbound == known && restart)) ||
            items.any { it.inbound && it.accepted && !it.terminal && it.link !== link } || known?.terminal == true ||
            known?.busy == true || known?.publishing == true || items.count { !it.terminal } >= 64) {
            send(link, batch, id, "REJECT", "body" to body(UiErrorCode.QUEUE_FULL))
            return
        }
        val size = msg.nonnegative("totalBytes")
        val batchSize = msg.nonnegative("batchTotalBytes")
        val count = msg.getInt("itemCount")
        val index = msg.getInt("itemIndex")
        val mime = msg.getString("mimeType")
        val clip = msg.getString("kind") == "CLIPBOARD"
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
        if (restart && !clip) { item.stage?.truncate(0); item.offset = 0 }
        item.link = link
        item.written = item.offset
        item.finishSize = null
        item.accepted = true
        item.dataFinished = item.offset == size
        item.phase = TransferPhase.IN_PROGRESS
        item.reason = UiErrorCode.NONE
        if (!link.small) inbound = item
        val prefix = if (item.offset > 0) item.stage?.checkpoint() else null
        if (prefix == null) send(item, "ACCEPT", "offset" to item.offset)
        else send(item, "ACCEPT", "offset" to item.offset, "prefixSha256" to prefix)
        publish()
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
        if (outbound != null) return
        val item = items.firstOrNull { !it.inbound && !it.terminal && !it.busy && routeFor(it.batchSize) != null } ?: return
        val link = item.link ?: checkNotNull(routeFor(item.batchSize))
        item.link = link
        outbound = item
        item.phase = TransferPhase.IN_PROGRESS
        item.reason = UiErrorCode.NONE
        if (link.small && item.accepted && item.smallOfferPath == link.path) startSmallSend(link, item)
        else if (item.offered && item.smallOfferPath != link.path) send(item, "TRANSFER_QUERY")
        else if (item.smallOfferPath != link.path) offer(item)
        publish()
    }

    private fun offer(item: Item, restart: Boolean = false) {
        val link = item.link ?: return
        if (link.small && !restart) {
            items.filter { !it.inbound && it.batch == item.batch && it.smallOfferPath != link.path }.forEach {
                it.link = link
                it.smallOfferPath = link.path
                sendOffer(it, false)
            }
        } else sendOffer(item, restart)
    }

    private fun sendOffer(item: Item, restart: Boolean) {
        item.offered = true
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
        item.accepted = false
        item.busy = true
        data.execute {
            try {
                checkNotNull(link.dial)(port).use { socket ->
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
                }
            } catch (error: Exception) {
                synchronized(gate) {
                    if (current(link, item)) {
                        if (error is SocketException || error is EOFException || error is javax.net.ssl.SSLException ||
                            errorCode(error) == UiErrorCode.LINK_UNAVAILABLE) link.drop()
                        else fail(item, errorCode(error))
                    }
                }
            } finally {
                synchronized(gate) {
                    item.busy = false
                    item.socket = null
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
                    item.awaitProgress = null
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
                    val item = items.firstOrNull {
                        it.link === link && it.id == transfer && it.inbound && it.accepted && !it.terminal && !it.publishing
                    }
                    if (item == null || (inbound != null && inbound != item)) { link.drop(); return@synchronized }
                    inbound = item
                    val size = frame.size - 29
                    try {
                        if (offset != item.written || item.written > checkNotNull(item.size) - size) throw TransferFailure("INVALID_FRAME")
                        if (item.clipboard) item.clip!!.write(frame, 29, size)
                        else item.stage!!.write(offset, frame.copyOfRange(29, frame.size), size)
                        item.written += size
                        item.offset = item.written
                        item.dataFinished = item.written == item.size
                        send(item, "PROGRESS", "offset" to item.written)
                        publish()
                        completeReceive(item)
                    } catch (error: Exception) { fail(item, errorCode(error)) }
                }
            } finally { frame.fill(0) }
        }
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
            val frame = ByteArray(TransferWire.HEADER_SIZE + if (link.small) 8192 else TransferWire.BLOCK)
            val output = socket?.outputStream
            val id = UUID.fromString(item.id)
            while (true) {
                // Pause only at a block boundary, leaving cancellation and the control path responsive.
                while (synchronized(gate) {
                    if (!current(link, item) || item.cancelRequested) return
                    item.userPaused && (link.small || link.supportsPause)
                }) {
                    if (!link.small) {
                        TransferWire.writeBlockHeader(frame, id, offset, 0)
                        checkNotNull(output).write(frame, 0, TransferWire.HEADER_SIZE)
                    }
                    synchronized(gate) {
                        if (current(link, item) && item.userPaused && !item.cancelRequested) gate.wait(2500)
                    }
                }
                val cursor = TransferWire.readBlockPayload(input, frame, fill = !link.small)
                if (cursor == 0) break
                val progress = if (link.small) CompletableFuture<Boolean>() else null
                synchronized(gate) {
                    if (!current(link, item) || item.cancelRequested) return
                    item.written = Math.addExact(offset, cursor.toLong())
                    if (item.size?.let { item.written > it } == true) throw TransferFailure("SOURCE_CHANGED")
                    item.awaitProgress = progress
                }
                TransferWire.writeBlockHeader(frame, id, offset, cursor)
                val frameSize = TransferWire.HEADER_SIZE + cursor
                if (progress != null) {
                    if (link.writeBlock?.invoke(frame.copyOf(frameSize)) != true) return
                    val confirmed = try { progress.get(15, TimeUnit.SECONDS) }
                        catch (_: java.util.concurrent.TimeoutException) { link.drop(); return }
                    if (!confirmed) return
                    Thread.sleep(12)
                } else checkNotNull(output).write(frame, 0, frameSize)
                hash.update(frame, TransferWire.HEADER_SIZE, cursor)
                offset += cursor
            }
        }
        synchronized(gate) {
            if (!current(link, item) || item.cancelRequested) return
            if (item.size?.let { offset != it } == true) throw TransferFailure("SOURCE_CHANGED")
            item.written = offset
            finish(item, PairWire.hex(hash.digest()))
        }
    }

    private fun readData(link: Route, item: Item, socket: SSLSocket) {
        val id = UUID.fromString(item.id)
        val input = DataInputStream(socket.inputStream)
        val bytes = ByteArray(TransferWire.BLOCK)
        val frame = ByteArray(TransferWire.HEADER_SIZE)
        var offset = item.offset
        while (offset != item.size) {
            val count = TransferWire.read(input, frame, id, offset, bytes, link.supportsPause)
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
                if (item.clipboard) item.clip!!.write(bytes, 0, count) else item.stage!!.write(offset, bytes, count)
                offset += count
                item.written = offset
                if (offset - item.offset >= 4 * 1024 * 1024) {
                    item.offset = offset
                    send(item, "PROGRESS", "offset" to offset)
                    publish()
                }
            }
        }
        synchronized(gate) {
            if (!current(link, item)) return
            item.offset = offset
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
        val status = link.send(TransferWire.frame(type, link.binding, link.hello, batch, item, *fields))
        if (status != 0) link.drop()
    }

    private fun fail(item: Item, reason: UiErrorCode) {
        send(item, "CANCEL", "body" to body(reason))
        end(item, TransferPhase.FAILED, reason)
    }

    private fun end(item: Item, phase: TransferPhase, reason: UiErrorCode) {
        if (item.terminal) return
        item.awaitProgress?.complete(false)
        item.phase = phase
        item.reason = reason
        if (phase == TransferPhase.COMPLETED) item.offset = item.written
        item.socket?.let { runCatching { it.close() } }
        if (!item.busy && !item.publishing) clean(item)
        if (inbound == item) inbound = null
        if (outbound == item) outbound = null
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
            val done = items.firstOrNull { it.terminal && items.none { other -> other.batch == it.batch && !other.terminal } }
            if (done != null) items.remove(done)
        }
    }

    private fun publish() = changed(items.filterNot { it.recordDeleted }.map(Item::view))

    private data class Route(val binding: String, val path: Long, val hello: LanHello, val send: (ByteArray) -> Int,
                             val dial: ((Int) -> SSLSocket)?, val drop: () -> Unit, val writeBlock: ((ByteArray) -> Boolean)?,
                             val kind: PhoneRoute.Kind) {
        val small = writeBlock != null
        val supportsPause = "LAN_PAUSE_V1" in hello.capabilities
        val capable = (if (small) "RFCOMM_SMALL_TRANSFER" else "LAN_TRANSFER") in hello.capabilities
        val offers = ArrayList<SmallOffer>()
        val rejected = LinkedHashSet<String>()
    }

    private data class SmallOffer(val batch: String, val id: String, val index: Int, val count: Int,
                                 val size: Long, val total: Long, val message: JSONObject)

    private class Item(val batch: String, val id: String, val name: String, val mime: String, val size: Long?,
                       val batchSize: Long?, val index: Int, val count: Int, val seekable: Boolean,
                       val clipboard: Boolean, val inbound: Boolean, var source: PhoneTransferSource? = null) {
        var link: Route? = null
        var userPaused = false
        val canPause: Boolean get() = !inbound && !clipboard && !cancelRequested && phase == TransferPhase.IN_PROGRESS &&
            (link?.small == true || link?.supportsPause == true) && (size == null || written < size)
        var savedLocation: String? = null
        var stage: PhoneDownloads.Stage? = null
        var clip: ByteArrayOutputStream? = null
        var socket: SSLSocket? = null
        var prefix: String? = null
        var hash: String? = null
        var written = 0L
        var offset = 0L
        var finishSize: Long? = null
        var offered = false
        var accepted = false
        var smallOfferPath = 0L
        var awaitProgress: CompletableFuture<Boolean>? = null
        var busy = false
        var dataFinished = false
        var publishing = false
        var cancelRequested = false
        var discard = false
        var recordDeleted = false
        var phase = TransferPhase.QUEUED
        var reason = UiErrorCode.NONE
        val terminal get() = phase.isTerminal
        var checkingOn: Route? = null
        private var sampledPath: Long? = null
        private var sampleTime = 0L
        private var sampleBytes = 0L
        private var rate = 0L

        fun view(): TransferState {
            val active = link.takeIf { phase == TransferPhase.IN_PROGRESS }
            val checking = active != null && active === checkingOn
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
                transportLabel = transport, bytesPerSecond = rate, checkingPrefix = checking, canPause = canPause,
                savedLocation = savedLocation, userPaused = userPaused && active != null && (inbound || canPause))
        }
    }

    companion object {
        const val CLIP_LIMIT = 64 * 1024 * 1024
        const val SMALL_LIMIT = 5L * 1024 * 1024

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
                UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED -> "整批内容超过蓝牙传输额度"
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
