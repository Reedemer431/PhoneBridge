package org.phonebridge.platform

/** Events are delivered on the native session worker. The listener owns each ByteArray. */
fun interface SessionListener {
    fun onEventV1(kind: Int, link: Int, pathId: Long, payload: ByteArray)
}

/** The platform service owns the session and calls authenticatedV1 after peer verification. */
object NativeSession {
    const val ABI_VERSION_V1 = 0x00010000

    init {
        System.loadLibrary("phonebridge_android")
    }

    external fun abiVersionV1(): Int
    external fun createV1(bindingId: ByteArray, outHandle: LongArray): Int
    external fun createTransferV1(bindingId: ByteArray, links: Int, outHandle: LongArray): Int
    external fun createDirectV1(bindingId: ByteArray, links: Int, outHandle: LongArray): Int
    external fun registerV1(handle: Long, listener: SessionListener): Int
    external fun authenticatedV1(handle: Long, link: Int, pathId: Long): Int
    external fun disconnectV1(handle: Long, link: Int, pathId: Long): Int
    external fun receiveV1(handle: Long, link: Int, pathId: Long, frame: ByteArray): Int
    external fun queueTransferFrameV1(handle: Long, link: Int, pathId: Long, frame: ByteArray): Int
    external fun queueDirectFrameV1(handle: Long, pathId: Long, frame: ByteArray): Int
    external fun enqueueNotificationV1(handle: Long, bodyJson: ByteArray): Int
    external fun tickV1(handle: Long): Int
    external fun unregisterV1(handle: Long): Int
    external fun destroyV1(handle: Long): Int
}
