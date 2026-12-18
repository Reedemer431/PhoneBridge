package org.phonebridge.platform

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class NotificationPolicyTest {
    @Test fun ownForegroundQueueNeverReachesFilters() {
        val app = "org.phonebridge.app"
        assertFalse(shouldCaptureNotificationPackage(app, app, null) { error("must reject before reading content") })
    }

    private val now = 100_000L
    private val original = NotificationSample("key", "org.example.sms", "短信", "联系人", "验证码 ００２７１８", now, now)

    @Test
    fun repeatedUpdatesAreSuppressedButNewMessagesUsingTheSameKeyAreAccepted() {
        val policy = NotificationPolicy()
        assertEquals("002718", policy.accept(original, now, false)?.otp)
        assertNull(policy.accept(original.copy(postedAt = now + 10), now + 10, false))
        assertNull(policy.accept(original.copy(messageTime = now - 100), now, false))
        assertEquals("002718", policy.accept(original.copy(messageTime = now + 1, postedAt = now + 1), now + 1, false)?.otp)
        policy.remove(original.key)
        assertNotNull(policy.accept(original, now, false))
    }

    @Test
    fun differentMessagesWithTheSameSenderTimestampAreKeptAndTheirRepostsAreSuppressed() {
        val policy = NotificationPolicy()
        val first = original.copy(sender = "合成甲", text = "第一条")
        val second = original.copy(sender = "合成乙", text = "第二条", postedAt = now + 100)
        assertEquals("第一条", policy.accept(first, now, false)?.preview)
        assertEquals("第二条", policy.accept(second, now + 100, false)?.preview)
        assertNull(policy.accept(first.copy(postedAt = now + 200), now + 200, false))
        assertNull(policy.accept(second.copy(postedAt = now + 300), now + 300, false))
        assertNull(policy.accept(first.copy(messageTime = now - 1, text = "更早的更新"), now + 300, false))
    }

    @Test
    fun ambiguousMaskedAndStaleCodesProduceGenericCards() {
        for (message in listOf("验证码 002718 或 123456", "验证码 ******", "验证码 002718")) {
            val previous = if (message.endsWith("718")) now - 65_000 else now
            val result = NotificationPolicy().accept(original.copy(text = message, messageTime = previous), now, false)!!
            assertNull(result.otp)
            assertNull(result.preview)
        }
        val order = NotificationPolicy().accept(original.copy(text = "新订单 123456"), now, true)!!
        assertNull(order.otp)
        assertEquals("新订单 123456", order.preview)
        assertTrue(order.suppressPopup)
        assertFalse(NotificationPolicy().accept(original, now, false)!!.suppressPopup)
    }

    @Test
    fun androidByteLimitsDoNotSplitNonBmpCharacters() {
        val result = NotificationPolicy().accept(original.copy(sender = "a" + "🧪".repeat(128)), now, false)!!
        assertEquals(509, result.sender!!.toByteArray(Charsets.UTF_8).size)
        assertTrue(result.sender.endsWith("🧪"))
    }

    @Test
    fun lockscreenRedactedNotificationExtractsOtpWithinFiveMinutesAfterUnlock() {
        val policy = NotificationPolicy()
        val locked = original.copy(text = "敏感通知内容已隐藏")
        val first = policy.accept(locked, now, false)!!
        assertNull(first.otp)
        assertEquals("敏感通知内容已隐藏", first.preview)

        // 4 minutes later (> 60s, <= 5 min), unlocking reveals the plaintext OTP with original postTime.
        val unlockedAt = now + 240_000L
        val revealed = policy.accept(original.copy(text = "【银行】您的验证码 849201，5分钟内有效"), unlockedAt, false)!!
        assertEquals("849201", revealed.otp)

        // Once OTP was already extracted on this key, an update > 60s later with old messageTime must not re-extract.
        val afterExtracted = policy.accept(
            original.copy(text = "【银行】您的验证码 849201 已读"),
            unlockedAt + 70_000L,
            false,
        )!!
        assertNull(afterExtracted.otp)
        assertNull(afterExtracted.preview)

        // A brand-new masked SMS arriving later on the same key resets the 5-minute unlock reveal window.
        val nextArrival = unlockedAt + 100_000L
        val nextLocked = original.copy(text = "验证码 ******", postedAt = nextArrival, messageTime = nextArrival)
        val maskedResult = policy.accept(nextLocked, nextArrival, false)!!
        assertNull(maskedResult.otp)
        assertNull(maskedResult.preview)

        val nextUnlocked = policy.accept(
            original.copy(text = "验证码 991122", postedAt = nextArrival, messageTime = nextArrival),
            nextArrival + 299_000L,
            false,
        )!!
        assertEquals("991122", nextUnlocked.otp)
    }

    @Test
    fun unlockRevealRejectsExpiredFiveMinuteWindowAndOriginallyStaleMessages() {
        val expiredPolicy = NotificationPolicy()
        assertNull(expiredPolicy.accept(original.copy(text = "您有一条新短信"), now, false)!!.otp)
        val tooLate = expiredPolicy.accept(original.copy(text = "验证码 123456"), now + 300_001L, false)!!
        assertNull(tooLate.otp)
        assertNull(tooLate.preview)

        // An SMS that was already > 60s old when first seen locked must not be promoted on unlock.
        val base = 500_000L
        val stalePolicy = NotificationPolicy()
        val staleLocked = original.copy(text = "您有一条新短信", postedAt = base, messageTime = base - 120_000L)
        assertNull(stalePolicy.accept(staleLocked, base, false)!!.otp)
        val staleReveal = stalePolicy.accept(
            original.copy(text = "验证码 654321", postedAt = base, messageTime = base - 120_000L),
            base + 5_000L,
            false,
        )!!
        assertNull(staleReveal.otp)
        assertNull(staleReveal.preview)
    }

    @Test
    fun failedEnqueueDoesNotLockDedupAndPendingBufferFlushesRespectsCapTtlAndClear() {
        val policy = NotificationPolicy()
        val buffer = PendingNotificationBuffer()
        val binding = "binding-A"

        // Link down (-11): prepare without committing, buffer in RAM.
        val prepared = policy.prepare(original, now, false)!!
        assertEquals("002718", prepared.forwarded.otp)
        buffer.offer(binding, prepared, now)
        // Reposting before commit is not blocked by seen dedup table.
        assertNotNull(policy.prepare(original, now + 500L, false))
        // Duplicate identical (key, digest) is deduplicated inside the buffer.
        buffer.offer(binding, prepared, now + 500L)
        assertEquals(1, buffer.size(now + 500L))

        // While link still returns -11, item remains queued and uncommitted.
        assertEquals(
            PendingNotificationBuffer.FlushOutcome.WAITING_LINK,
            buffer.flush(binding, now + 1_000L, { _, _ -> -11 }, policy::commit),
        )
        assertEquals(1, buffer.size(now + 1_000L))
        assertNotNull(policy.prepare(original, now + 1_000L, false))

        // Link recovers: flush enqueues, commits dedup, and drains buffer.
        val sent = mutableListOf<ForwardedNotification>()
        assertEquals(
            PendingNotificationBuffer.FlushOutcome.EMPTY,
            buffer.flush(binding, now + 2_000L, { item, _ -> sent += item; 0 }, policy::commit),
        )
        assertEquals(1, sent.size)
        assertEquals("002718", sent.single().otp)
        assertEquals(0, buffer.size(now + 2_000L))
        // After commit, duplicate repost is suppressed.
        assertNull(policy.prepare(original, now + 2_500L, false))

        // Capacity bound (16) evicts oldest entries.
        for (i in 1..20) {
            val sample = original.copy(key = "k-$i", text = "消息 $i", postedAt = now + i, messageTime = now + i)
            buffer.offer(binding, policy.prepare(sample, now + i, false)!!, now + i)
        }
        assertEquals(16, buffer.size(now + 20L))
        val drained = mutableListOf<String>()
        assertEquals(
            PendingNotificationBuffer.FlushOutcome.EMPTY,
            buffer.flush(binding, now + 30L, { item, _ -> drained += item.preview!!; 0 }, policy::commit),
        )
        assertEquals(16, drained.size)
        assertEquals("消息 5", drained.first())
        assertEquals("消息 20", drained.last())

        // TTL expiry (90s) drops stale buffered notifications.
        val expiring = policy.prepare(original.copy(key = "ttl-key", text = "待发通知"), now + 100L, false)!!
        buffer.offer(binding, expiring, now + 100L)
        assertEquals(0, buffer.size(now + 90_101L))

        // Binding change clears pending items immediately without sending.
        val wrongBinding = policy.prepare(original.copy(key = "bind-key", text = "换绑前通知"), now + 100L, false)!!
        buffer.offer(binding, wrongBinding, now + 100L)
        val flushedWrong = mutableListOf<ForwardedNotification>()
        assertEquals(
            PendingNotificationBuffer.FlushOutcome.EMPTY,
            buffer.flush("binding-B", now + 200L, { item, _ -> flushedWrong += item; 0 }, policy::commit),
        )
        assertTrue(flushedWrong.isEmpty())

        // Uncommitted masked notification buffered while disconnected still enables 5-min unlock OTP reveal.
        val lockedUncommitted = original.copy(key = "offline-lock", text = "敏感通知内容已隐藏", postedAt = now, messageTime = now)
        val maskedPrepared = policy.prepare(lockedUncommitted, now, false)!!
        assertNull(maskedPrepared.forwarded.otp)
        // Never committed (e.g. expired from buffer while disconnected); unlock at +180s still extracts OTP!
        val unlockedLater = policy.prepare(
            lockedUncommitted.copy(text = "验证码 731905"),
            now + 180_000L,
            false,
        )!!
        assertEquals("731905", unlockedLater.forwarded.otp)
    }

    @Test
    fun legacyPackageIsExcludedFromCaptureAndTestNotificationNormalizesWireAppId() {
        val current = "org.phonebridge.app"
        assertTrue(isSelfOrLegacyPackage(current, current))
        assertTrue(isSelfOrLegacyPackage("org.phonebridge.m0", current))
        assertFalse(isSelfOrLegacyPackage("com.tencent.mm", current))

        val filteredSources = listOf(current, "org.phonebridge.m0", "com.tencent.mm", "org.example.sms")
            .filterNot { isSelfOrLegacyPackage(it, current) }
        assertEquals(listOf("com.tencent.mm", "org.example.sms"), filteredSources)

        assertFalse(shouldCaptureNotificationPackage(current, current, null) { true })
        assertFalse(shouldCaptureNotificationPackage("org.phonebridge.m0", current, null) { true })
        assertFalse(shouldCaptureNotificationPackage("org.phonebridge.m0", current, "test-1") { true })
        assertTrue(shouldCaptureNotificationPackage(current, current, "test-1") { false })
        assertTrue(shouldCaptureNotificationPackage("com.tencent.mm", current, null) { true })
        assertFalse(shouldCaptureNotificationPackage("com.tencent.mm", current, null) { false })

        val policy = NotificationPolicy()
        val testPrepared = policy.prepare(
            NotificationSample("test-key", current, "PhoneBridge", "PhoneBridge 通知测试", "这是一条测试通知。", now, now),
            now,
            false,
        )!!
        assertEquals(current, testPrepared.forwarded.appId)
        assertNull(testPrepared.forwarded.testId)

        val normalized = normalizePreparedNotification(testPrepared, "11111111-2222-3333-4444-555555555555")
        assertEquals("org.phonebridge.m0", normalized.forwarded.appId)
        assertEquals("11111111-2222-3333-4444-555555555555", normalized.forwarded.testId)

        val untouched = normalizePreparedNotification(testPrepared, null)
        assertEquals(current, untouched.forwarded.appId)
        assertNull(untouched.forwarded.testId)
    }
}
