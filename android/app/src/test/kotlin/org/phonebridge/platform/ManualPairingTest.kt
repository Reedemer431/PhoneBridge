package org.phonebridge.platform

import com.google.gson.JsonParser
import org.junit.Assert.assertEquals
import org.junit.Test
import java.io.File
import java.util.Base64

class ManualPairingTest {
    @Test
    fun clientDerivesContractSharesAndConfirmations() {
        val vector = File(System.getProperty("phonebridge.pairingVectors")).reader().use {
            JsonParser.parseReader(it).asJsonObject
        }
        val tls = vector.getAsJsonObject("tls")
        val androidPin = PairWire.unhex(tls.getAsJsonObject("android")["pin"].asString)
        val pcPin = PairWire.unhex(tls.getAsJsonObject("windows")["pin"].asString)
        val frames = vector.getAsJsonObject("frames")
        val decoder = Base64.getUrlDecoder()
        for (entry in vector.getAsJsonArray("manualAttempts")) {
            val attempt = entry.asJsonObject
            val prefix = attempt["prefix"].asString
            val input = attempt.getAsJsonObject("input")
            val session = input["sessionId"].asString
            val client = ManualPairing.start(input["phoneCode"].asString, session, PairWire.unhex(input["xHex"].asString))
            assertEquals(frames.getAsJsonObject(prefix + "A")["point"].asString, PairWire.encode(client.point))
            client.confirmations(decoder.decode(frames.getAsJsonObject(prefix + "B")["point"].asString),
                input["txId"].asString, session, decoder.decode(input["nonce"].asString), androidPin, pcPin).use { proof ->
                assertEquals(frames.getAsJsonObject(prefix + "Ca")["mac"].asString, PairWire.encode(proof.a))
                if (prefix == "ok")
                    assertEquals(frames.getAsJsonObject(prefix + "Cb")["mac"].asString, PairWire.encode(proof.b))
            }
        }
    }
}
