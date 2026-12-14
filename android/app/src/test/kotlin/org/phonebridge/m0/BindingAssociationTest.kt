package org.phonebridge.m0

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class BindingAssociationTest {
    @Test
    fun existingPairingLocatorResolvesAfterSystemUpgrade() {
        val address = "02:00:00:00:00:AB"
        assertTrue(matchesLocator("address:02:00:00:00:00:ab", 12, address))
        assertTrue(matchesLocator("id:12", 12, address))
        assertFalse(matchesLocator("id:13", 12, address))
        assertFalse(matchesLocator("address:02:00:00:00:00:AC", 12, address))
    }

    @Test
    fun systemAssociationAppliesOnlyToTheBindingThatSelectedIt() {
        val chosen = BindingAssociation("first-pc", 12, "02:00:00:00:00:01")
        assertTrue(chosen.matches("first-pc", 12, "02:00:00:00:00:01"))
        assertFalse(chosen.matches("second-pc", 12, "02:00:00:00:00:01"))
        assertFalse(chosen.matches("first-pc", 13, "02:00:00:00:00:01"))
        assertFalse(chosen.matches("first-pc", -1, null))
    }

    @Test
    fun legacyAssociationChecksTheSystemAddressWithinTheSameBinding() {
        val chosen = BindingAssociation("first-pc", -1, "02:00:00:00:00:AB")
        assertTrue(chosen.matches("first-pc", -1, "02:00:00:00:00:ab"))
        assertFalse(chosen.matches("first-pc", -1, "02:00:00:00:00:AC"))
        assertFalse(chosen.matches("second-pc", -1, "02:00:00:00:00:AB"))
    }
}
