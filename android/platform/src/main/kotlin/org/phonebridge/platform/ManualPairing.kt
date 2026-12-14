package org.phonebridge.platform

import org.bouncycastle.crypto.digests.SHA256Digest
import org.bouncycastle.crypto.ec.CustomNamedCurves
import org.bouncycastle.crypto.generators.HKDFBytesGenerator
import org.bouncycastle.crypto.generators.SCrypt
import org.bouncycastle.crypto.params.HKDFParameters
import org.bouncycastle.math.ec.FixedPointCombMultiplier
import org.bouncycastle.math.ec.ECPoint
import org.bouncycastle.util.BigIntegers
import java.math.BigInteger
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

internal object ManualPairing {
    private val group = CustomNamedCurves.getByName("secp256r1")
    private val m = group.curve.decodePoint(PairWire.unhex("02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f"))
    private val n = group.curve.decodePoint(PairWire.unhex("03d8bbd6c639c62937b04d997f38c3770719c629d7014d49a24b4f98baa1292b49"))

    fun confirm(tls: PairConnection, code: String, tx: String, session: String, nonce: ByteArray,
                androidPin: ByteArray, pcPin: ByteArray) {
        val attempt = start(code, session)
        tls.send("PAIR_SPAKE_A", null, "sessionId" to session, "txId" to tx,
            "point" to PairWire.encode(attempt.point))
        val reply = tls.read()
        reply.check("PAIR_SPAKE_B", tx, session)
        attempt.confirmations(reply.binary("point", 65), tx, session, nonce, androidPin, pcPin).use { proof ->
            tls.send("PAIR_CONFIRM_A", null, "sessionId" to session, "txId" to tx,
                "mac" to PairWire.encode(proof.a))
            val result = tls.read()
            result.check("PAIR_CONFIRM_B", tx, session)
            if (!MessageDigest.isEqual(result.binary("mac", 32), proof.b)) throw PairError("PAIR_REJECTED")
        }
    }

    fun start(code: String, session: String, testScalar: ByteArray? = null): Attempt {
        val password = PairWire.ascii(code)
        val sessionBytes = PairWire.idBytes(session)
        val derived = try {
            SCrypt.generate(password, PairWire.fields(PairWire.ascii("PhoneBridge/SPAKE2/w/1"), sessionBytes),
                16384, 8, 1, 32)
        } finally { password.fill(0) }
        val w = try { BigInteger(1, derived).mod(group.n) } finally { derived.fill(0) }
        if (w.signum() == 0) throw PairError("PAIR_REJECTED")
        val x = if (testScalar == null) BigIntegers.createRandomInRange(BigInteger.ONE, group.n.subtract(BigInteger.ONE), SecureRandom())
        else BigInteger(1, testScalar)
        val multiplier = FixedPointCombMultiplier()
        val publicShare = multiplier.multiply(group.g, x).add(multiplier.multiply(m, w))
        if (publicShare.isInfinity) throw PairError("PAIR_REJECTED")
        return Attempt(publicShare.getEncoded(false), x, w)
    }

    class Attempt(val point: ByteArray, private val x: BigInteger, private val w: BigInteger) {
        fun confirmations(serverPoint: ByteArray, tx: String, session: String, nonce: ByteArray,
                          androidPin: ByteArray, pcPin: ByteArray): Proof =
            finish(point, x, w, serverPoint, tx, session, nonce, androidPin, pcPin)
    }

    private fun finish(clientPoint: ByteArray, x: BigInteger, w: BigInteger,
                       serverPoint: ByteArray, tx: String, session: String, nonce: ByteArray,
                       androidPin: ByteArray, pcPin: ByteArray): Proof {
        if (serverPoint[0] != 4.toByte()) throw PairError("PAIR_REJECTED")
        val received = try { group.curve.decodePoint(serverPoint) } catch (_: IllegalArgumentException) { throw PairError("PAIR_REJECTED") }
        if (received.isInfinity) throw PairError("PAIR_REJECTED")
        val multiplier = FixedPointCombMultiplier()
        val unmasked = received.subtract(multiplier.multiply(n, w))
        if (unmasked.isInfinity) throw PairError("PAIR_REJECTED")
        val shared = multiplier.multiply(unmasked, x).getEncoded(false)
        val scalar = BigIntegers.asUnsignedByteArray(32, w)
        val a = PairWire.fields(PairWire.ascii("Android"), androidPin)
        val b = PairWire.fields(PairWire.ascii("Windows"), pcPin)
        val aad = PairWire.fields(PairWire.ascii("PhoneBridge/SPAKE2/1"), PairWire.idBytes(session), PairWire.idBytes(tx), nonce, a, b)
        val transcript = PairWire.fields(a, b, clientPoint, serverPoint, shared, scalar)
        val hash = PairWire.sha(transcript)
        val ka = hash.copyOfRange(16, 32)
        val keys = ByteArray(32)
        val key = ByteArray(16)
        try {
            HKDFBytesGenerator(SHA256Digest()).apply {
                init(HKDFParameters(ka, null, PairWire.ascii("ConfirmationKeys") + aad))
                generateBytes(keys, 0, keys.size)
            }
            keys.copyInto(key, 0, 0, 16)
            val confirmA = mac(key, transcript)
            keys.copyInto(key, 0, 16, 32)
            return Proof(confirmA, mac(key, transcript))
        } finally {
            for (secret in listOf(scalar, shared, transcript, hash, ka, keys, key)) secret.fill(0)
        }
    }

    class Proof(val a: ByteArray, val b: ByteArray) : AutoCloseable {
        override fun close() {
            a.fill(0)
            b.fill(0)
        }
    }

    private fun mac(key: ByteArray, transcript: ByteArray): ByteArray = Mac.getInstance("HmacSHA256").run {
        init(SecretKeySpec(key, "HmacSHA256"))
        doFinal(transcript)
    }
}
