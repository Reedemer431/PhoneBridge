package org.phonebridge.platform

import android.net.InetAddresses
import android.util.JsonReader
import android.util.JsonToken
import org.json.JSONObject
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.io.StringReader
import java.net.Inet6Address
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.CodingErrorAction
import java.security.MessageDigest
import java.util.Base64

internal class PairError(val code: String, val remaining: Int? = null) : IOException(code)

internal data class PairTuple(val sessionId: String, val txId: String, val bindingId: String)

internal class PairWire private constructor(private val values: Map<String, Any>) {
    fun text(key: String): String = values[key] as? String ?: invalid()
    fun number(key: String): Long = values[key] as? Long ?: invalid()
    fun id(key: String): String = text(key).takeIf { uuid.matches(it) } ?: invalid()
    fun binary(key: String, length: Int): ByteArray = decode(text(key), length).takeIf { it.size == length } ?: invalid()
    fun tuple(): PairTuple = PairTuple(id("sessionId"), id("txId"), id("bindingId"))

    fun check(type: String, txId: String, sessionId: String? = null) {
        if (number("v") != 1L) throw PairError("PROTOCOL_VERSION_INCOMPATIBLE")
        if (id("txId") != txId) throw PairError("PAIR_REJECTED")
        if (text("type") == "PAIR_ERROR") {
            val code = text("code")
            val remaining = (values["remainingManualAttempts"] as? Long)?.takeIf { it in 0..4 }?.toInt()
            throw PairError(code, remaining)
        }
        if (text("type") != type || sessionId != null && id("sessionId") != sessionId) throw PairError("PAIR_REJECTED")
    }

    companion object {
        private val uuid = Regex("[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}")
        private val number = Regex("-?(0|[1-9][0-9]*)")
        private const val QR_PREFIX = "phonebridge:pair:v1:"

        fun read(input: InputStream, bluetooth: Boolean = false): PairWire {
            val frame = input.readLanControlFrame(bluetooth) ?: throw IOException("Closed pairing connection")
            if (frame[4] != 1.toByte()) invalid()
            return parse(frame.copyOfRange(5, frame.size), false)
        }

        private fun parse(bytes: ByteArray, qr: Boolean): PairWire = try {
            parseObject(bytes, qr)
        } catch (error: PairError) {
            throw error
        } catch (_: IOException) {
            invalid()
        } catch (_: IllegalStateException) {
            invalid()
        }

        private fun parseObject(bytes: ByteArray, qr: Boolean): PairWire {
            val source = Charsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString()
            if (source.startsWith('\uFEFF')) invalid()
            val fields = mutableMapOf<String, Any>()
            JsonReader(StringReader(source)).use { reader ->
                reader.beginObject()
                while (reader.hasNext()) {
                    val key = reader.nextName()
                    if (key in fields) invalid()
                    fields[key] = when (reader.peek()) {
                        JsonToken.STRING -> reader.nextString()
                        JsonToken.NUMBER -> reader.nextString().takeIf { number.matches(it) }?.toLongOrNull() ?: invalid()
                        JsonToken.BEGIN_ARRAY -> {
                            if (!qr || key != "lanCandidates") invalid()
                            val candidates = mutableListOf<String>()
                            reader.beginArray()
                            while (reader.hasNext()) {
                                if (candidates.size == 8 || reader.peek() != JsonToken.STRING) invalid()
                                val candidate = reader.nextString()
                                if (candidate in candidates) invalid()
                                candidates.add(candidate)
                            }
                            reader.endArray()
                            candidates
                        }
                        else -> invalid()
                    }
                }
                reader.endObject()
                if (reader.peek() != JsonToken.END_DOCUMENT) invalid()
            }
            return PairWire(fields)
        }

        fun write(output: OutputStream, type: String, tuple: PairTuple? = null, vararg fields: Pair<String, Any>,
                  bluetooth: Boolean = false) {
            val json = JSONObject().put("v", 1).put("type", type)
            if (tuple != null) json.put("sessionId", tuple.sessionId).put("txId", tuple.txId).put("bindingId", tuple.bindingId)
            fields.forEach { (key, value) -> json.put(key, value) }
            val bytes = json.toString().toByteArray(Charsets.UTF_8)
            if (bytes.size !in 1..(if (bluetooth) 8192 else 32_768)) invalid()
            output.write(ByteBuffer.allocate(5 + bytes.size).putInt(bytes.size + 1).put(1.toByte()).put(bytes).array())
        }

        fun qr(text: String): PairQr {
            if (!text.startsWith(QR_PREFIX) || text.length > 2750) invalid()
            val qr = parse(decode(text.removePrefix(QR_PREFIX), 2048), true)
            val required = setOf("v", "sessionId", "lanCandidates", "pcPin", "credential", "expiresAt")
            if (qr.values.keys != required && qr.values.keys != required + "bluetoothName") invalid()
            if ("bluetoothName" in qr.values) {
                val name = qr.text("bluetoothName")
                if (name.toByteArray(Charsets.UTF_8).size !in 1..64 || name.any(Char::isISOControl)) invalid()
            }
            if (qr.number("v") != 1L) throw PairError("PROTOCOL_VERSION_INCOMPATIBLE")
            val expires = qr.number("expiresAt")
            val now = System.currentTimeMillis() / 1000
            if (expires <= now) throw PairError("PAIR_WINDOW_EXPIRED")
            if (expires > now + 120) invalid()
            val pin = qr.text("pcPin")
            if (!pin.matches(Regex("[0-9a-f]{64}"))) invalid()
            @Suppress("UNCHECKED_CAST")
            val addresses = (qr.values["lanCandidates"] as? List<String>)?.map(::endpoint) ?: invalid()
            return PairQr(qr.id("sessionId"), addresses, unhex(pin), qr.binary("credential", 32), expires)
        }

        fun endpoint(address: String): InetSocketAddress {
            val host: String
            val portText: String
            if (address.startsWith("[")) {
                val closing = address.indexOf("]:")
                if (closing < 2) invalid()
                host = address.substring(1, closing)
                portText = address.substring(closing + 2)
            } else {
                if (address.count { it == ':' } != 1) invalid()
                host = address.substringBefore(':')
                portText = address.substringAfter(':')
            }
            if (!portText.matches(Regex("[0-9]{1,5}"))) invalid()
            val port = portText.toInt().takeIf { it in 1..65535 } ?: invalid()
            val ip = try { InetAddresses.parseNumericAddress(host) } catch (_: IllegalArgumentException) { invalid() }
            if ((ip is Inet6Address) != address.startsWith("[") || ip.isAnyLocalAddress || ip.isMulticastAddress) invalid()
            return InetSocketAddress(ip, port)
        }

        fun endpointText(endpoint: InetSocketAddress): String {
            val address = endpoint.address.hostAddress ?: invalid()
            return if (endpoint.address is Inet6Address) "[$address]:${endpoint.port}" else "$address:${endpoint.port}"
        }

        fun encode(bytes: ByteArray): String = Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
        fun hex(bytes: ByteArray): String = bytes.joinToString("") { "%02x".format(it) }
        fun unhex(text: String): ByteArray = ByteArray(text.length / 2) {
            text.substring(it * 2, it * 2 + 2).toInt(16).toByte()
        }
        fun idBytes(id: String): ByteArray = unhex(id.replace("-", ""))
        fun ascii(text: String): ByteArray = text.toByteArray(Charsets.US_ASCII)
        fun sha(bytes: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(bytes)
        fun fields(vararg fields: ByteArray): ByteArray {
            val buffer = ByteBuffer.allocate(fields.sumOf { 8 + it.size }).order(ByteOrder.LITTLE_ENDIAN)
            fields.forEach { buffer.putLong(it.size.toLong()); buffer.put(it) }
            return buffer.array()
        }

        private fun decode(encoded: String, limit: Int): ByteArray {
            if (encoded.isEmpty() || encoded.length > (limit * 4 + 2) / 3 || '=' in encoded) invalid()
            val bytes = try { Base64.getUrlDecoder().decode(encoded) } catch (_: IllegalArgumentException) { invalid() }
            if (bytes.size > limit || encode(bytes) != encoded) invalid()
            return bytes
        }

        private fun invalid(): Nothing = throw PairError("INVALID_FRAME")
    }
}

internal class PairConnection(val peer: java.security.cert.X509Certificate, private val input: InputStream,
                              private val output: OutputStream, private val bluetooth: Boolean = false) {
    fun read() = PairWire.read(input, bluetooth)
    fun send(type: String, tuple: PairTuple? = null, vararg fields: Pair<String, Any>) =
        PairWire.write(output, type, tuple, *fields, bluetooth = bluetooth)
}

internal data class PairQr(
    val sessionId: String,
    val addresses: List<InetSocketAddress>,
    val pcPin: ByteArray,
    val credential: ByteArray,
    val expiresAt: Long,
)
