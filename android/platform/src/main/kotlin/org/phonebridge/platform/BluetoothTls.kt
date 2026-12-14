package org.phonebridge.platform

import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngineResult.HandshakeStatus
import javax.net.ssl.SSLEngineResult.Status
import javax.net.ssl.SSLException

/** TLS runs over the RFCOMM byte stream without creating a TCP connection. */
internal class BluetoothTls(
    context: SSLContext,
    private val carrierInput: InputStream,
    private val carrierOutput: OutputStream,
) {
    private val engine = context.createSSLEngine().apply {
        useClientMode = true
        enabledProtocols = arrayOf("TLSv1.2")
        enabledCipherSuites = supportedCipherSuites.filter {
            it.startsWith("TLS_ECDHE_ECDSA_WITH_AES_") && "_GCM_" in it
        }.toTypedArray()
    }
    private val encryptedInput = ByteBuffer.allocate(engine.session.packetBufferSize * 2).apply { limit(0) }
    private val encryptedOutput = ByteBuffer.allocate(engine.session.packetBufferSize)
    private val clearInput = ByteBuffer.allocate(engine.session.applicationBufferSize).apply { limit(0) }
    private val empty = ByteBuffer.allocate(0)
    val peerCertificate: java.security.cert.X509Certificate
        get() = engine.session.peerCertificates.single() as java.security.cert.X509Certificate

    fun clear() {
        clearInput.array().fill(0)
        encryptedInput.array().fill(0)
        encryptedOutput.array().fill(0)
    }

    fun handshake() {
        engine.beginHandshake()
        var status = engine.handshakeStatus
        while (status != HandshakeStatus.NOT_HANDSHAKING && status != HandshakeStatus.FINISHED) {
            status = when (status) {
                HandshakeStatus.NEED_TASK -> {
                    while (true) (engine.delegatedTask ?: break).run()
                    engine.handshakeStatus
                }
                HandshakeStatus.NEED_WRAP -> wrap(empty).handshakeStatus
                HandshakeStatus.NEED_UNWRAP -> {
                    val result = unwrap()
                    if (result.status == Status.CLOSED) throw SSLException("TLS peer closed during handshake")
                    result.handshakeStatus
                }
                else -> throw SSLException("Unexpected TLS handshake state")
            }
        }
        if (engine.session.localCertificates.isNullOrEmpty()) throw SSLException("Client identity was not used")
    }

    val input: InputStream = object : InputStream() {
        override fun read(): Int {
            val byte = ByteArray(1)
            return if (read(byte, 0, 1) < 0) -1 else byte[0].toInt() and 255
        }

        override fun read(bytes: ByteArray, offset: Int, count: Int): Int {
            if (count == 0) return 0
            while (!clearInput.hasRemaining()) {
                val result = try { unwrap() } catch (error: EOFException) { throw SSLException("Truncated TLS stream", error) }
                if (result.status == Status.CLOSED) return -1
                if (result.handshakeStatus != HandshakeStatus.NOT_HANDSHAKING) throw SSLException("Unexpected TLS renegotiation")
            }
            val read = minOf(count, clearInput.remaining())
            val start = clearInput.position()
            clearInput.get(bytes, offset, read)
            clearInput.array().fill(0, start, start + read)
            return read
        }
    }

    val output: OutputStream = object : OutputStream() {
        override fun write(value: Int) = write(byteArrayOf(value.toByte()))

        override fun write(bytes: ByteArray, offset: Int, count: Int) {
            val input = ByteBuffer.wrap(bytes, offset, count)
            while (input.hasRemaining()) {
                val result = wrap(input)
                if (result.handshakeStatus != HandshakeStatus.NOT_HANDSHAKING || result.bytesConsumed() == 0)
                    throw SSLException("Unexpected TLS write state")
            }
        }
    }

    private fun unwrap(): javax.net.ssl.SSLEngineResult {
        clearInput.clear()
        clearInput.array().fill(0)
        while (true) {
            val result = engine.unwrap(encryptedInput, clearInput)
            when (result.status) {
                Status.OK, Status.CLOSED -> { clearInput.flip(); return result }
                Status.BUFFER_OVERFLOW -> throw SSLException("TLS plaintext record too large")
                Status.BUFFER_UNDERFLOW -> {
                    encryptedInput.compact()
                    if (!encryptedInput.hasRemaining()) throw SSLException("TLS ciphertext record too large")
                    val read = carrierInput.read(encryptedInput.array(), encryptedInput.position(), encryptedInput.remaining())
                    if (read <= 0) throw EOFException("Bluetooth carrier closed")
                    encryptedInput.position(encryptedInput.position() + read)
                    encryptedInput.flip()
                }
            }
        }
    }

    private fun wrap(input: ByteBuffer): javax.net.ssl.SSLEngineResult {
        encryptedOutput.clear()
        val result = engine.wrap(input, encryptedOutput)
        if (result.status != Status.OK) throw SSLException("TLS write failed")
        if (encryptedOutput.position() > 0) carrierOutput.write(encryptedOutput.array(), 0, encryptedOutput.position())
        return result
    }
}
