package org.phonebridge.platform

import org.junit.Assert.*
import org.junit.Test

class PhoneConnectionAttemptsTest {
    @Test
    fun cancellingConnectionRejectsOldWorkersEvenAfterImmediateReconnect() {
        val attempts = PhoneConnectionAttempts()
        val connecting = attempts.reset()
        val mayFinishHandshake = { attempts.isCurrent(connecting) }
        assertTrue(mayFinishHandshake())
        assertNull(attempts.setEnabled(true))

        val stopped = checkNotNull(attempts.setEnabled(false))
        assertTrue(attempts.paused)
        assertFalse(mayFinishHandshake())
        assertFalse(attempts.isCurrent(stopped))
        assertNull(attempts.setEnabled(false))

        val reconnecting = checkNotNull(attempts.setEnabled(true))
        assertFalse(attempts.paused)
        assertFalse(mayFinishHandshake())
        assertTrue(attempts.isCurrent(reconnecting))
    }

    @Test
    fun bindingReplacementClearsPauseAndInvalidatesOldAttempts() {
        val attempts = PhoneConnectionAttempts()
        val former = attempts.reset()
        attempts.setEnabled(false)

        val replacement = attempts.reset()
        assertFalse(attempts.paused)
        assertFalse(attempts.isCurrent(former))
        assertTrue(attempts.isCurrent(replacement))
    }
}
