package org.phonebridge.m0

import android.content.Intent
import com.phonebridge.feature.ui.contracts.*
import com.phonebridge.feature.ui.contracts.TransferPhase.*
import com.phonebridge.feature.ui.ui.ShareOpenMode
import org.junit.Assert.*
import org.junit.Test

class QueueNoticeTest {
    private val tx = TransferState("1", "batch", "movie.mp4", false, TransferDirection.OUTBOUND,
        50, 100, IN_PROGRESS, true, bytesPerSecond = 4096, canPause = true)
    private fun state(vararg rows: TransferState) = AndroidUiStateSnapshot(transfers = rows.toList())

    @Test fun preferenceRoundTrip() {
        val prefs = mutableMapOf<String, String>()
        fun settings() = ShareSettings(prefs::get) { k, v -> prefs[k] = v }
        assertEquals(ShareOpenMode.MINI_WINDOW, settings().mode)
        for (mode in ShareOpenMode.entries) {
            settings().actions().select(mode)
            assertEquals(mode.name, prefs["share_open_mode"])
            assertEquals(mode, settings().mode)
            for (action in listOf(Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE)) assertEquals(mode, shareMode(action, mode))
            for (action in listOf(Intent.ACTION_PROCESS_TEXT, SendToComputerActivity.ACTION_OVERLAY_DROP))
                assertEquals(ShareOpenMode.BACKGROUND_ONLY, shareMode(action, mode))
        }
    }

    @Test fun progressAndThrottle() {
        val q = QueueCoordinator()
        val first = q.update(state(tx), 0)!!
        assertEquals("正在发送 · 50%", first.title)
        assertEquals(500, first.progress)
        assertTrue(first.body.contains("/s"))
        assertEquals(listOf(QueueAction.PAUSE, QueueAction.CANCEL), first.actions)
        val next = state(tx.copy(bytesTransferred = 70))
        assertNull(q.update(next, 449))
        assertEquals(450L, q.wakeAt)
        assertEquals(700, q.update(next, 450)!!.progress)
        assertTrue(QueueAction.RESUME in q.update(state(tx.copy(userPaused = true)), 451)!!.actions)
        assertNull(q.update(state(tx.copy(establishing = true)), 452)!!.progress)
    }

    @Test fun privacyAndQueue() {
        val inbound = tx.copy(direction = TransferDirection.INBOUND, isClipboard = true, displayName = "secret", totalBytes = null)
        val q = QueueCoordinator()
        val first = q.update(state(inbound), 0)!!
        assertEquals("正在接收", first.title)
        assertNull(first.progress)
        val items = (2..7).map { inbound.copy(id = it.toString(), phase = if (it == 2) IN_PROGRESS else QUEUED, displayName = "图片") }
        val notice = q.update(state(inbound, *items.toTypedArray()), 1)!!
        assertFalse(notice.toString().contains("secret"))
        assertTrue(notice.body.contains("剪贴板文本"))
        assertTrue(notice.body.contains("5 项排队"))
        assertTrue(notice.lines[1].contains("剪贴板图片"))
        assertEquals(6, notice.lines.size)
        assertTrue(notice.lines.last().contains("进行中 2"))
    }

    @Test fun waitForDirect() {
        val q = QueueCoordinator()
        val waiting = state(tx.copy(phase = PAUSED_BLUETOOTH_ONLY, canPause = false))
            .copy(link = LinkState(LinkMode.BLUETOOTH_ONLY, WifiDirectState()))
        assertEquals(listOf(QueueAction.DIRECT, QueueAction.CANCEL), q.update(waiting, 1)!!.actions)
        assertTrue(q.update(state(tx.copy(phase = PAUSED_DISCONNECTED)), 2)!!.title.contains("等待重连"))
    }

    @Test fun receiptExpires() {
        for (end in listOf(COMPLETED, FAILED, CANCELED)) {
            val q = QueueCoordinator()
            q.update(state(tx), 0)
            val result = q.update(state(tx.copy(phase = end)), 1)!!
            assertTrue(result.title.contains(if (end == FAILED) "失败" else if (end == COMPLETED) "已完成" else "取消"))
            assertTrue(result.actions.isEmpty())
            assertNull(result.progress)
            assertNull(q.update(state(), 8000))
            assertFalse(q.update(state(), 8001)!!.openQueue)
        }
    }
}
