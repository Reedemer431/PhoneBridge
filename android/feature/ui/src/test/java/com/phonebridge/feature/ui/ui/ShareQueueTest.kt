package com.phonebridge.feature.ui.ui

import com.phonebridge.feature.ui.contracts.*
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import org.junit.Assert.*
import org.junit.Test

class ShareQueueTest {
    @Test fun navigationHonorsSetup() {
        assertEquals(AndroidNavTab.TRANSFERS, requestedTab("TRANSFERS", false))
        assertNull(requestedTab("TRANSFERS", true))
        assertNull(requestedTab("OTHER", false))
    }

    @Test fun showActiveAndOwnResultsOnly() {
        val own = TransferState("1", "mine", "secret", true, TransferDirection.OUTBOUND,
            100, 100, TransferPhase.COMPLETED, false)
        val active = own.copy(id = "2", operationId = "other", phase = TransferPhase.QUEUED)
        assertEquals(listOf(active, own), listOf(own, active, own.copy(operationId = "old")).shareRows("mine"))
        assertEquals("剪贴板文本", own.queueName)
        assertEquals("剪贴板图片", own.copy(displayName = "图片").queueName)
    }
}
