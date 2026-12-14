package com.phonebridge.feature.ui

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import com.phonebridge.feature.ui.contracts.TransferDirection
import com.phonebridge.feature.ui.contracts.TransferPhase
import com.phonebridge.feature.ui.contracts.TransferState
import com.phonebridge.feature.ui.ui.*
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PhoneBridgeThemeTest {
    @Test
    fun darkMaterialActionsHaveReadableLabelsAndOutlines() {
        val scheme = NightMaterialScheme
        assertContrast("outlined button label", scheme.primary, scheme.surface, 4.5f)
        assertContrast("outlined button border", scheme.outline, scheme.surface, 3f)
        assertContrast("filled button label", scheme.onPrimary, scheme.primary, 4.5f)
        assertContrast("selected filter label", scheme.onSecondaryContainer, scheme.secondaryContainer, 4.5f)
    }

    @Test
    fun explicitStyleWinsAcrossSystemChangesAndUnknownIdsAreSafe() {
        assertEquals(PhoneStyle.BAY, PhoneStyle.resolve(null, false))
        assertEquals(PhoneStyle.PULSE, PhoneStyle.resolve("unknown", true))
        listOf("bay", "pulse", "paper").zip(PhoneStyle.entries).forEach { (id, style) ->
            assertEquals(id, style.id)
            assertEquals(style, PhoneStyle.resolve(id, true))
            assertEquals(style, PhoneStyle.resolve(id, false))
        }
    }

    @Test
    fun styleLabelsAndControlsAreLegible() {
        PhoneStyle.entries.forEach { style ->
            val p = style.palette
            val scheme = p.materialScheme()
            assertContrast(style.id, p.textSecondary, p.bgCanvas, 4.5f)
            assertContrast(style.id, p.textMuted, p.bgSurface, 4.5f)
            assertContrast(style.id, scheme.primary, scheme.surface, 4.5f)
            assertContrast(style.id, scheme.onPrimary, scheme.primary, 4.5f)
            assertContrast(style.id, scheme.onSecondaryContainer, scheme.secondaryContainer, 4.5f)
            assertContrast(style.id, scheme.outline, scheme.surface, 3f)
        }
    }

    private val sending = TransferState("a", "batch", "文件", false, TransferDirection.OUTBOUND,
        85L, 100L, TransferPhase.IN_PROGRESS, true)

    @Test
    fun pulseFollowsRunningThenWaitingJobsAndReturnsToIdle() {
        val queued = sending.copy(id = "b", phase = TransferPhase.QUEUED)
        val completed = sending.copy(id = "c", phase = TransferPhase.COMPLETED)
        assertEquals(sending, listOf(queued, sending, completed).spotlight())
        assertEquals(queued, listOf(queued, completed).spotlight())
        assertNull(listOf(completed).spotlight())
        assertNull(emptyList<TransferState>().spotlight())
    }

    @Test
    fun homeDistinguishesDirectionVerificationAndUnknownSizes() {
        assertEquals("发送中", sending.shortStatus)
        assertEquals("接收中", sending.copy(direction = TransferDirection.INBOUND).shortStatus)
        assertEquals("校验中", sending.copy(checkingPrefix = true).shortStatus)
        assertEquals("等待校验", sending.copy(bytesTransferred = 100L).shortStatus)
        assertTrue(sending.measurable)
        assertFalse(sending.copy(checkingPrefix = true).measurable)
        assertFalse(sending.copy(totalBytes = null).measurable)
        assertFalse(sending.copy(totalBytes = 0L).measurable)
    }

    private fun assertContrast(label: String, foreground: Color, background: Color, minimum: Float) {
        val luminances = listOf(foreground.luminance(), background.luminance())
        val ratio = (luminances.max() + 0.05f) / (luminances.min() + 0.05f)
        assertTrue("$label contrast is $ratio, expected at least $minimum", ratio >= minimum)
    }
}
