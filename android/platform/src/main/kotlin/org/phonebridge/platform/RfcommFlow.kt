package org.phonebridge.platform

import java.util.concurrent.CompletableFuture

/** One sender per direction. Credit counts bytes already written to this stream, not queued frames. */
internal class RfcommFlow(val pipeline: Boolean) {
    val blockSize = if (pipeline) 16 * 1024 else 8 * 1024

    fun windowBlocks(audio: Boolean) = if (!pipeline) 1 else if (audio) 2 else 8

    fun canSend(written: Long, offset: Long, audio: Boolean): Boolean =
        written - offset < windowBlocks(audio) * blockSize

    fun acknowledges(written: Long, offset: Long, next: Long): Boolean =
        next > offset && next <= written && (pipeline || next == written)

    fun shouldReport(written: Long, offset: Long, size: Long?): Boolean =
        !pipeline || written == size || written - offset >= 32 * 1024
}

/** CANCEL can retract a waiting frame until the writer selects it. A started frame must finish. */
internal class RfcommBlock(val frame: ByteArray) {
    private var started = false
    private val done = CompletableFuture<Boolean>()
    val finished get() = done.isDone
    fun awaitWrite(): Boolean = done.get()

    @Synchronized fun begin(): Boolean {
        if (started || finished) return false
        started = true
        return true
    }

    @Synchronized fun cancel() {
        if (!started) complete(false)
    }

    fun complete(success: Boolean) {
        frame.fill(0)
        done.complete(success)
    }
}
