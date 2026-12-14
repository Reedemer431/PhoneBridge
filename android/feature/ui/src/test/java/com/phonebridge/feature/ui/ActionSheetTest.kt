package com.phonebridge.feature.ui

import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.SheetValue
import com.phonebridge.feature.ui.ui.confirmSheetChange
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(ExperimentalMaterial3Api::class)
class ActionSheetTest {
    @Test
    fun dismissalRemovesSheetSynchronouslyAndSkipsTheHideAnimation() {
        var open = true
        val dismiss = { open = false }
        assertTrue(confirmSheetChange(SheetValue.Expanded, dismiss))
        assertTrue(open)
        assertFalse(confirmSheetChange(SheetValue.Hidden, dismiss))
        assertFalse(open)
    }
}
