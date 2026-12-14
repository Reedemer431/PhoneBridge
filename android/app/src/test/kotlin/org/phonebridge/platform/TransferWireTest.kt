package org.phonebridge.platform

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.DataInputStream
import java.io.EOFException
import java.util.UUID

class TransferWireTest {
    private val id = UUID.fromString("12345678-9abc-4def-8123-456789abcdef")

    @Test fun preservesBinaryUuidAndOffsetAboveFourGib() {
        val payload = byteArrayOf(0, 12, -1)
        val offset = 4294967313L
        val frame = ByteArray(TransferWire.HEADER_SIZE) + payload
        TransferWire.writeBlockHeader(frame, id, offset, payload.size)
        assertEquals("0000001c02123456789abc4def8123456789abcdef0000000100000011",
            PairWire.hex(frame.copyOfRange(0, 29)))
        val value = ByteArray(3)
        assertEquals(payload.size, TransferWire.read(DataInputStream(frame.inputStream()), ByteArray(29), id, offset, value))
        assertArrayEquals(payload, value)
    }

    @Test fun pauseRequiresNegotiationAndExactCheckpoint() {
        val frame = ByteArray(TransferWire.HEADER_SIZE)
        TransferWire.writeBlockHeader(frame, id, 42, 0)
        fun decode(enabled: Boolean, checkpoint: Long) = TransferWire.read(
            DataInputStream(frame.inputStream()), ByteArray(29), id, checkpoint, ByteArray(1024), enabled)
        assertEquals(-1, decode(true, 42))
        assertThrows(TransferFailure::class.java) { decode(false, 42) }
        assertThrows(TransferFailure::class.java) { decode(true, 41) }
        frame[5] = 0
        assertThrows(TransferFailure::class.java) { decode(true, 42) }
    }

    @Test fun rejectsWrongOffsetAndStrandedPayload() {
        val frame = ByteArray(TransferWire.HEADER_SIZE) + byteArrayOf(7, 9)
        TransferWire.writeBlockHeader(frame, id, 3, 2)
        assertThrows(TransferFailure::class.java) {
            TransferWire.read(DataInputStream(frame.inputStream()), ByteArray(29), id, 4, ByteArray(2))
        }
        assertThrows(EOFException::class.java) {
            TransferWire.read(DataInputStream(frame.copyOf(frame.size - 1).inputStream()),
                ByteArray(29), id, 3, ByteArray(2))
        }
    }

    @Test fun combinesPartialReadsAndFlushesTheShortFinalBlock() {
        val bytes = ByteArray(11) { it.toByte() }
        val frame = ByteArray(TransferWire.HEADER_SIZE + 8)
        val input = object : ByteArrayInputStream(bytes) {
            override fun read(buffer: ByteArray, offset: Int, length: Int) =
                super.read(buffer, offset, minOf(length, 3))
        }
        assertEquals(8, TransferWire.readBlockPayload(input, frame, fill = true))
        assertArrayEquals(bytes.copyOfRange(0, 8), frame.copyOfRange(TransferWire.HEADER_SIZE, frame.size))
        assertEquals(3, TransferWire.readBlockPayload(input, frame, fill = true))
        assertArrayEquals(bytes.copyOfRange(8, 11), frame.copyOfRange(TransferWire.HEADER_SIZE, TransferWire.HEADER_SIZE + 3))
        assertEquals(0, TransferWire.readBlockPayload(input, frame, fill = true))
    }

    @Test fun checkpointHashUsesExactPrefix() {
        val bytes = "abc余下".toByteArray(Charsets.UTF_8)
        assertEquals("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            TransferWire.hashPrefix(bytes.inputStream(), 3L))
        assertEquals("SOURCE_CHANGED", assertThrows(TransferFailure::class.java) {
            TransferWire.hashPrefix(bytes.inputStream(), bytes.size + 1L)
        }.code)
    }

    @Test fun resumesFromSameStreamWithCompleteFileDigest() {
        val bytes = ByteArray(512 * 1024 + 3) { (it * 31).toByte() }
        val expectedFileHash = TransferWire.digest().digest(bytes)
        for (offset in listOf(0, bytes.size * 4 / 5, bytes.size)) {
            val input = object : ByteArrayInputStream(bytes) {
                override fun read(buffer: ByteArray, offset: Int, length: Int) =
                    super.read(buffer, offset, minOf(length, 8191))
            }
            val prefix = if (offset == 0) null else PairWire.hex(TransferWire.digest().digest(bytes.copyOf(offset)))
            val fileHash = TransferWire.digest()
            TransferWire.verifyResumePrefix(input, offset.toLong(), prefix, fileHash)
            assertEquals(bytes.size - offset, input.available())
            fileHash.update(input.readBytes())
            assertArrayEquals(expectedFileHash, fileHash.digest())
        }
    }

    @Test fun rejectsChangedOrTruncatedResumePrefixBeforeReadingSuffix() {
        val prefix = PairWire.hex(TransferWire.digest().digest("abc".toByteArray()))
        val changed = "axc-tail".byteInputStream()
        assertEquals("SOURCE_CHANGED", assertThrows(TransferFailure::class.java) {
            TransferWire.verifyResumePrefix(changed, 3, prefix, TransferWire.digest())
        }.code)
        assertEquals("-tail", changed.readBytes().decodeToString())
        assertEquals("SOURCE_CHANGED", assertThrows(TransferFailure::class.java) {
            TransferWire.verifyResumePrefix("ab".byteInputStream(), 3, prefix, TransferWire.digest())
        }.code)
    }

    @Test fun foreignDisplayNameCannotIntroduceAPathOrUnpairedUnicode() {
        assertEquals("_.._file.txt", TransferWire.safeName("../..\\file.txt"))
        assertEquals("received-file", TransferWire.safeName(".. "))
        val name = TransferWire.safeName("x".repeat(59) + "🌱.txt")
        assertEquals("x".repeat(59), name)
    }
}
