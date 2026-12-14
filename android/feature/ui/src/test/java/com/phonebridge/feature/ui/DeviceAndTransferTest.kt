package com.phonebridge.feature.ui

import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.unit.dp
import com.phonebridge.feature.ui.contracts.AndroidUiStateSnapshot
import com.phonebridge.feature.ui.contracts.BindingPhase
import com.phonebridge.feature.ui.contracts.BindingState
import com.phonebridge.feature.ui.ui.transferRowShape
import com.phonebridge.feature.ui.ui.withComputerAlias
import com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Test

class DeviceAndTransferTest {
    @Test
    fun transferGroupRoundsOnlyOutsideCornersIncludingSingleResults() {
        assertEquals(RoundedCornerShape(24.dp), transferRowShape(0, 0))
        assertEquals(RoundedCornerShape(topStart = 24.dp, topEnd = 24.dp), transferRowShape(0, 2))
        assertEquals(RoundedCornerShape(0.dp), transferRowShape(1, 2))
        assertEquals(RoundedCornerShape(bottomStart = 24.dp, bottomEnd = 24.dp), transferRowShape(2, 2))
    }

    @Test
    fun phoneAliasDoesNotOverwriteComputerIdentityOrSystemName() {
        val binding = BindingState(BindingPhase.BOUND, "pc-1", "DESKTOP-123")
        val live = AndroidDerivedUiState(snapshot = AndroidUiStateSnapshot(binding = binding))
        val renamed = live.withComputerAlias("书房电脑")
        assertEquals(binding.copy(peerDeviceName = "书房电脑"), renamed.snapshot.binding)
        assertEquals("DESKTOP-123", live.withComputerAlias(null).snapshot.binding.peerDeviceName)
        assertSame(live, live.withComputerAlias("   "))
        val unbound = AndroidDerivedUiState()
        assertSame(unbound, unbound.withComputerAlias("书房电脑"))
    }
}
