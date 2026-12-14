package org.phonebridge.platform

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PendingNotificationTestTest {
    @Test fun onlyMatchingReceiptResolvesPopupStatus() {
        for (outcome in listOf("DESKTOP_DND", "PHONE_UNLOCKED", "CARD_REQUESTED")) {
            val test = PendingNotificationTest("this-test", 15_000).apply { messageId = "message"; seq = 9 }
            assertNull(test.result("other", 9, "", ""))
            assertNull(test.result("message", 8, "", ""))
            assertNull(test.result("message", 9, "old-test", outcome))
            assertEquals("REGISTERED", test.result("message", 9, "", ""))
            assertNull(test.result("message", 9, "", ""))
            assertNull(test.result("message", 9, "this-test", "UNKNOWN"))
            assertEquals(outcome, test.result("message", 9, "this-test", outcome))
        }
    }
}
