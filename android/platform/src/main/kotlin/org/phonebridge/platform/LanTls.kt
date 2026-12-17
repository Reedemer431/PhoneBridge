package org.phonebridge.platform

import android.net.Network
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.math.BigInteger
import java.net.InetSocketAddress
import java.net.Socket
import java.security.KeyPairGenerator
import java.security.KeyStoreException
import java.security.KeyStore
import java.security.MessageDigest
import java.security.Principal
import java.security.PrivateKey
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec
import java.util.Date
import javax.net.ssl.KeyManager
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngine
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509ExtendedKeyManager
import javax.net.ssl.X509TrustManager
import javax.security.auth.x500.X500Principal

internal class LanIdentity private constructor(
    val certificate: X509Certificate,
    private val privateKey: PrivateKey,
) {
    val fingerprint: ByteArray
        get() = fingerprint(certificate)

    fun clientContext(expectedPeer: ByteArray?): SSLContext {
        require(expectedPeer == null || expectedPeer.size == 32)
        val peer = expectedPeer?.copyOf()
        val keyManager = object : X509ExtendedKeyManager() {
            override fun getClientAliases(keyType: String, issuers: Array<out Principal>?): Array<String>? =
                if (keyType == "EC") arrayOf(alias) else null
            override fun chooseClientAlias(keyType: Array<out String>, issuers: Array<out Principal>?, socket: Socket?): String? =
                alias.takeIf { "EC" in keyType }
            override fun chooseEngineClientAlias(keyType: Array<out String>, issuers: Array<out Principal>?, engine: SSLEngine?): String? =
                alias.takeIf { "EC" in keyType }
            override fun getServerAliases(keyType: String, issuers: Array<out Principal>?): Array<String>? = null
            override fun chooseServerAlias(keyType: String, issuers: Array<out Principal>?, socket: Socket?): String? = null
            override fun getCertificateChain(name: String?): Array<X509Certificate>? =
                if (name == alias) arrayOf(certificate) else null
            override fun getPrivateKey(name: String?): PrivateKey? = if (name == alias) privateKey else null
        }
        val trust = object : X509TrustManager {
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                throw CertificateException("Client certificate on a server path")
            }
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                val presented = chain?.singleOrNull() ?: throw CertificateException("Expected one peer certificate")
                presented.checkValidity()
                val keyUsage = presented.keyUsage
                if (keyUsage != null && (keyUsage.isEmpty() || !keyUsage[0])) throw CertificateException("Peer cannot sign")
                val purposes = presented.extendedKeyUsage
                if (purposes != null && "1.3.6.1.5.5.7.3.1" !in purposes && "2.5.29.37.0" !in purposes)
                    throw CertificateException("Peer cannot serve as a TLS endpoint")
                if (!validPublicKey(presented) || (peer != null && !MessageDigest.isEqual(peer, fingerprint(presented)))) {
                    throw CertificateException("Peer identity mismatch")
                }
            }
        }
        return SSLContext.getInstance("TLS").apply { init(arrayOf<KeyManager>(keyManager), arrayOf<TrustManager>(trust), null) }
    }

    fun signProof(input: ByteArray): ByteArray = java.security.Signature.getInstance("SHA256withECDSA").run {
        initSign(privateKey)
        update(input)
        sign()
    }

    companion object {
        private const val alias = "phonebridge-lan-identity-v2"
        private const val legacyAlias = "phonebridge-lan-identity-v1"

        @Synchronized
        fun load(bindingPin: String? = null): LanIdentity {
            val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            if (bindingPin != null) {
                for (name in listOf(alias, legacyAlias)) {
                    val entry = store.getEntry(name, null) as? KeyStore.PrivateKeyEntry ?: continue
                    val cert = entry.certificate as X509Certificate
                    if (PairWire.hex(fingerprint(cert)) == bindingPin) return LanIdentity(cert, entry.privateKey)
                }
                throw KeyStoreException("No local identity for the saved binding")
            }
            if (!store.containsAlias(alias)) {
                val now = System.currentTimeMillis()
                val spec = KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY)
                    .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                    // Conscrypt signs its already computed TLS digest with NONEwithECDSA.
                    .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256,
                        KeyProperties.DIGEST_SHA384, KeyProperties.DIGEST_SHA512)
                    .setCertificateSubject(X500Principal("CN=PhoneBridge Android"))
                    .setCertificateSerialNumber(BigInteger(127, java.security.SecureRandom()).setBit(0))
                    .setCertificateNotBefore(Date(now - 24L * 3_600_000))
                    .setCertificateNotAfter(Date(now + 3650L * 24 * 3_600_000))
                    .build()
                KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
                    initialize(spec)
                    generateKeyPair()
                }
            }
            val entry = store.getEntry(alias, null) as KeyStore.PrivateKeyEntry
            return LanIdentity(entry.certificate as X509Certificate, entry.privateKey)
        }

        fun fingerprint(certificate: X509Certificate): ByteArray =
            MessageDigest.getInstance("SHA-256").digest(certificate.publicKey.encoded)

        private val p256Prefix = android.util.Base64.decode("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgA=", android.util.Base64.DEFAULT)

        private fun validPublicKey(certificate: X509Certificate): Boolean {
            val encoded = certificate.publicKey.encoded
            return certificate.publicKey.algorithm == "EC" && encoded.size == p256Prefix.size + 65 &&
                encoded[p256Prefix.size] == 4.toByte() && encoded.copyOfRange(0, p256Prefix.size).contentEquals(p256Prefix)
        }
    }
}

internal fun connectLanTls(context: SSLContext, endpoint: InetSocketAddress, path: LanSocketPath = LanSocketPath(),
                           isolated: DirectSocketBinding? = null, connectTimeoutMs: Int = 3_000,
                           onSocket: (Socket) -> Unit = {}): SSLSocket {
    val raw = if (isolated != null) Socket() else path.socket()
    try {
        onSocket(raw)
        raw.tcpNoDelay = true
        raw.sendBufferSize = 4 * 1024 * 1024
        raw.receiveBufferSize = 4 * 1024 * 1024
        raw.soTimeout = 5_000
        if (isolated == null) path.connect(raw, endpoint, 3_000) else isolated.connect(raw, endpoint, connectTimeoutMs)
        val tls = context.socketFactory.createSocket(raw, endpoint.hostString, endpoint.port, true) as SSLSocket
        tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
        tls.enabledCipherSuites = tls.supportedCipherSuites.filter {
            it.startsWith("TLS_AES_") || it == "TLS_CHACHA20_POLY1305_SHA256" ||
                it.startsWith("TLS_ECDHE_ECDSA_WITH_AES_") && "_GCM_" in it
        }.toTypedArray()
        tls.startHandshake()
        if (tls.session.localCertificates.isNullOrEmpty()) throw IOException("Client identity was not used")
        return tls
    } catch (error: Exception) {
        raw.close()
        throw error
    }
}

internal fun InputStream.readLanControlFrame(rfcomm: Boolean = false): ByteArray? {
    val first = read()
    if (first < 0) return null
    val header = ByteArray(5)
    header[0] = first.toByte()
    readExactly(header, 1)
    val length = java.nio.ByteBuffer.wrap(header).int
    val control = header[4] == 1.toByte() && length in 2..(if (rfcomm) 8193 else 32769)
    // The authenticated Rust path enforces the smaller limit when the peer did not echo the extension.
    val data = rfcomm && header[4] == 2.toByte() && length in 26..16409
    if (!control && !data) throw IOException("Invalid control frame")
    val frame = header.copyOf(length + 4)
    try { readExactly(frame, 5) }
    catch (error: IOException) { if (rfcomm) frame.fill(0); throw error }
    return frame
}

private fun InputStream.readExactly(bytes: ByteArray, start: Int) {
    var offset = start
    while (offset < bytes.size) {
        val count = read(bytes, offset, bytes.size - offset)
        if (count < 0) throw EOFException("Incomplete LAN control frame")
        offset += count
    }
}
