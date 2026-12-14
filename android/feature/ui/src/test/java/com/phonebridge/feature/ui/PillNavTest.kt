package com.phonebridge.feature.ui

import androidx.compose.runtime.BroadcastFrameClock
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.unit.LayoutDirection
import com.phonebridge.feature.ui.ui.components.PillSlide
import com.phonebridge.feature.ui.ui.components.pillBounds
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class PillNavTest {
    @Test
    fun tappingAnotherTabReversesTheSlideBeforeTheOldTargetIsReached() = runTest {
        val clock = BroadcastFrameClock()
        val slide = PillSlide(0)
        fun frame(ms: Long) {
            testScheduler.runCurrent()
            clock.sendFrame(ms * 1_000_000)
            testScheduler.runCurrent()
        }

        val first = launch(clock) { slide.moveTo(3) }
        frame(0)
        frame(48)
        val interrupted = slide.value
        assertTrue(interrupted > 0f && interrupted < 3f)

        val second = launch(clock) { slide.moveTo(0) }
        testScheduler.runCurrent()
        assertTrue(first.isCancelled)
        assertEquals(interrupted, slide.value, .001f)
        frame(64)
        val reversed = slide.value
        assertTrue(reversed > 0f && reversed < interrupted)
        frame(80)
        assertTrue(slide.value < reversed)

        launch(clock) { slide.moveTo(2) }
        frame(96)
        assertTrue(second.isCancelled)
        frame(300)
        assertEquals(2f, slide.value, .001f)
    }

    @Test
    fun slidingAcrossTabsKeepsHeightAndVerticalPositionFixed() {
        val size = Size(320f, 50f)
        for (step in 0..6) {
            val x = step * 40f
            assertEquals(Rect(x, 0f, x + 80f, 50f), pillBounds(size, step / 2f, 1f, LayoutDirection.Ltr))
        }
    }

    @Test
    fun pulsePillFitsWiderSelectedTabInBothDirections() {
        val size = Size(452f, 60f)
        for (index in 0..3) {
            val x = index * 100f
            val expected = Rect(x, 0f, x + 152f, 60f)
            assertEquals(expected, pillBounds(size, index.toFloat(), 1.52f, LayoutDirection.Ltr))
            assertEquals(expected, pillBounds(size, 3f - index, 1.52f, LayoutDirection.Rtl))
        }
    }
}
