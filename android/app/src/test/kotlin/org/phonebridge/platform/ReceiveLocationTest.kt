package org.phonebridge.platform

import org.junit.Assert.*
import org.junit.Test

class ReceiveLocationTest {
    @Test fun resumePinsBothMediaStoreAndCustomTrees() {
        assertNull(pinnedTree(true, null, "new"))
        assertEquals("old", pinnedTree(true, "old", null))
        assertEquals("new", pinnedTree(false, "old", "new"))
        assertEquals("内部存储/文档", locationLabel("primary:文档"))
        assertEquals("下载/PhoneBridge", locationLabel(null))
    }

    @Test fun safPublishWaitsForLengthAndDigestAndFailsClosedOnRevocation() {
        var published = 0
        assertThrows(TransferFailure::class.java) {
            publishVerified(4, 5, "expected", { error("short object") }) { published++ }
        }
        assertThrows(TransferFailure::class.java) {
            publishVerified(5, 5, "expected", { "changed" }) { published++ }
        }
        assertThrows(SecurityException::class.java) {
            publishVerified(5, 5, "expected", { throw SecurityException() }) { published++ }
        }
        assertEquals(0, published)
        publishVerified(5, 5, "expected", { "expected" }) { published++ }
        assertEquals(1, published)
    }

    @Test fun resumeRequiresFullMatchingPrefix() {
        assertEquals(5L, checkpointOffset(5, 9, "digest") { "digest" })
        assertEquals(0L, checkpointOffset(5, 9, "digest") { "changed" })
        assertEquals(0L, checkpointOffset(5, 3, "digest") { error("short file") })
        assertThrows(SecurityException::class.java) {
            checkpointOffset(5, 5, "digest") { throw SecurityException() }
        }
    }
}
