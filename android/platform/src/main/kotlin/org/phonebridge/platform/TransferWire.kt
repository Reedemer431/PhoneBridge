package org.phonebridge.platform

import org.json.JSONObject
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.util.UUID

internal object TransferWire {
    const val BLOCK = 256 * 1024
    const val HEADER_SIZE = 29

    fun frame(type: String, binding: String, hello: LanHello, batch: String, item: String?,
              vararg fields: Pair<String, Any?>): ByteArray {
        val json = JSONObject()
            .put("v", 1).put("type", type).put("bindingId", binding)
            .put("senderEpoch", hello.senderEpoch).put("receiverEpoch", hello.receiverEpoch)
            .put("batchId", batch)
        if (item != null) json.put("transferId", item)
        fields.forEach { (key, value) -> json.put(key, value ?: JSONObject.NULL) }
        val text = json.toString().toByteArray(Charsets.UTF_8)
        require(text.size <= 32768)
        return ByteBuffer.allocate(text.size + 5).putInt(text.size + 1).put(1).put(text).array()
    }

    fun parse(frame: ByteArray) = JSONObject(frame.decodeToString(5))

    fun writeBlockHeader(frame: ByteArray, id: UUID, offset: Long, count: Int) {
        ByteBuffer.wrap(frame).putInt(HEADER_SIZE - Int.SIZE_BYTES + count).put(if (count == 0) 3 else 2)
            .putLong(id.mostSignificantBits).putLong(id.leastSignificantBits).putLong(offset)
    }

    fun readBlockPayload(input: InputStream, frame: ByteArray, fill: Boolean): Int {
        val capacity = frame.size - HEADER_SIZE
        var size = 0
        do {
            val count = input.read(frame, HEADER_SIZE + size, capacity - size)
            if (count < 0) return size
            if (count == 0) {
                val byte = input.read()
                if (byte < 0) return size
                frame[HEADER_SIZE + size++] = byte.toByte()
            } else size += count
        } while (fill && size < capacity)
        return size
    }

    fun read(input: DataInputStream, header: ByteArray, id: UUID, offset: Long, bytes: ByteArray, allowPause: Boolean = false, allowEnd: Boolean = false): Int {
        val first = input.read()
        if (first < 0) return 0
        header[0] = first.toByte()
        input.readFully(header, 1, header.size - 1)
        val data = ByteBuffer.wrap(header)
        val count = data.int - (HEADER_SIZE - Int.SIZE_BYTES)
        val kind = data.get().toInt()
        val pause = allowPause && kind == 3 && count == 0
        val end = allowEnd && kind == 4 && count == 0
        if ((!pause && !end && (count !in 1..bytes.size || kind != 2)) ||
            data.long != id.mostSignificantBits || data.long != id.leastSignificantBits || data.long != offset
        ) throw TransferFailure("INVALID_FRAME")
        if (end) return -2
        if (pause) return -1 // negotiated pause heartbeat, not EOF
        input.readFully(bytes, 0, count)
        return count
    }

    fun digest(): MessageDigest = MessageDigest.getInstance("SHA-256")

    fun hashPrefix(input: InputStream, offset: Long, fileHash: MessageDigest? = null): String {
        val prefixHash = digest()
        var left = offset
        val buffer = ByteArray(128 * 1024)
        while (left > 0) {
            val count = input.read(buffer, 0, minOf(left, buffer.size.toLong()).toInt())
            if (count < 0) throw TransferFailure("SOURCE_CHANGED")
            prefixHash.update(buffer, 0, count)
            fileHash?.update(buffer, 0, count)
            left -= count
        }
        return PairWire.hex(prefixHash.digest())
    }

    fun verifyResumePrefix(input: InputStream, offset: Long, expected: String?, fileHash: MessageDigest) {
        if (offset > 0 && hashPrefix(input, offset, fileHash) != expected)
            throw TransferFailure("SOURCE_CHANGED")
    }

    fun safeName(name: String): String =
        name.take(60).map { char ->
            if (char.isISOControl() || char in "\\/:*?\"<>|" ||
                char in '\u202a'..'\u202e' || char in '\u2066'..'\u2069') '_' else char
        }.joinToString("").trimEnd { it.isHighSurrogate() }.trim(' ', '.').ifBlank { "received-file" }
}

internal class TransferFailure(val code: String) : IOException(code)
internal fun JSONObject.nonnegative(key: String): Long? {
    if (isNull(key)) return null
    val value = get(key)
    val exact = when (value) {
        is Long -> value
        is Int -> value.toLong()
        else -> throw TransferFailure("INVALID_FRAME")
    }
    if (exact < 0) throw TransferFailure("INVALID_FRAME")
    return exact
}
