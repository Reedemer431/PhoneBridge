package org.phonebridge.m0

import org.junit.Assert.*
import org.junit.Test
import org.phonebridge.platform.PhoneTransferSource
import org.phonebridge.platform.PhoneTransfers

class ComputerShareTest {
    @Test fun boundShortcutTracksAliasAndRejectsRetiredBinding() {
        assertNull(computerTarget("", "PC", "old"))
        val first = checkNotNull(computerTarget("a", "PC", null))
        assertEquals("发送到 PC", first.label)
        assertEquals("PC", first.displayName)
        assertEquals(first.copy(label = "发送到 家用", displayName = "家用"), computerTarget("a", "PC", "家用"))
        assertEquals("我的电脑", computerDisplayName("", "\u0000\u0007"))
        assertTrue(shareMatches("a", "a", first.id))
        assertFalse(shareMatches("b", "b", first.id))
        assertFalse(shareMatches("a", "b", null))
        assertFalse(shareMatches("", "", null))
    }

    @Test fun mixedDropDeduplicatesAndKeepsSelectionOrder() {
        assertEquals(listOf("b", "a") to "xy", shareInputs(listOf("b", "a", "b"), "xy", listOf("xy")))
        assertEquals("a\nb", shareInputs(emptyList<String>(), null, listOf("a", "b")).second)
        assertThrows(IllegalArgumentException::class.java) { shareInputs((1..64).toList(), "extra", emptyList()) }
        assertThrows(IllegalArgumentException::class.java) { shareInputs(emptyList<String>(), "", emptyList()) }
    }

    @Test fun processTextAcceptsNonEmptySelectionAndRejectsEmpty() {
        assertEquals(emptyList<Nothing>() to "选中文字", processTextInput("选中文字"))
        assertThrows(IllegalArgumentException::class.java) { processTextInput("") }
        assertThrows(IllegalArgumentException::class.java) { processTextInput(null) }
    }

    @Test fun dropCapsulePolicyAndPromptEnforceGuards() {
        assertTrue(shouldMountDropCapsule(enabled = true, overlayGranted = true, serviceRunning = true, bindingId = "bind-1"))
        assertFalse(shouldMountDropCapsule(enabled = false, overlayGranted = true, serviceRunning = true, bindingId = "bind-1"))
        assertFalse(shouldMountDropCapsule(enabled = true, overlayGranted = false, serviceRunning = true, bindingId = "bind-1"))
        assertFalse(shouldMountDropCapsule(enabled = true, overlayGranted = true, serviceRunning = false, bindingId = "bind-1"))
        assertFalse(shouldMountDropCapsule(enabled = true, overlayGranted = true, serviceRunning = true, bindingId = ""))

        assertTrue(shouldAcceptGlobalDrag(hasLocalState = false, mimeTypeCount = 1, bindingId = "bind-1"))
        assertFalse(shouldAcceptGlobalDrag(hasLocalState = true, mimeTypeCount = 1, bindingId = "bind-1"))
        assertFalse(shouldAcceptGlobalDrag(hasLocalState = false, mimeTypeCount = 0, bindingId = "bind-1"))
        assertFalse(shouldAcceptGlobalDrag(hasLocalState = false, mimeTypeCount = 1, bindingId = ""))

        assertEquals("松手发送到 书房电脑", dropCapsulePrompt("书房电脑", hovered = false))
        assertEquals("松开立即发送到 书房电脑", dropCapsulePrompt("书房电脑", hovered = true))
        assertEquals("松手发送到 我的电脑", dropCapsulePrompt(" \u0000 ", hovered = false))
    }

    @Test fun pendingDropStoreIsOneShotBoundedAndExpires() {
        val store = PendingDropStore<String>(ttlMs = 10_000L)
        val first = store.put("bind-1", "payload-1", now = 1_000L)
        assertEquals(1, store.size(1_000L))
        assertEquals("bind-1" to "payload-1", store.take(first, 5_000L))
        assertNull(store.take(first, 5_000L))

        val expiring = store.put("bind-1", "payload-2", now = 1_000L)
        assertNull(store.take(expiring, 11_000L))

        val tokens = (1..10).map { store.put("bind-1", "item-$it", now = 20_000L) }
        assertEquals(8, store.size(20_000L))
        assertNull(store.take(tokens.first(), 20_000L))
        assertEquals("bind-1" to "item-10", store.take(tokens.last(), 20_000L))
        store.clear()
        assertEquals(0, store.size(20_000L))
    }

    @Test fun dragGrantSurvivesCaptureAndPauseAndReleasesOnce() {
        var released = 0
        val grant = ShareGrant { released++ }
        val sources = List(2) {
            grant.retain()
            PhoneTransferSource.sharedText(ByteArray(2_621_441)).withRelease(grant::close)
        }
        grant.close()
        assertEquals(5_242_882L, PhoneTransfers.preflight(sources, true).second)
        sources.first().close()
        sources.first().close()
        assertEquals(0, released)
        sources.last().close()
        assertEquals(1, released)
    }
}
