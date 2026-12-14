package org.phonebridge.platform

import java.util.ArrayDeque

internal data class NotificationSample(
    val key: String,
    val packageName: String,
    val appName: String,
    val sender: String?,
    val text: String?,
    val messageTime: Long?,
    val postedAt: Long,
)

internal data class ForwardedNotification(
    val appId: String,
    val appName: String,
    val sender: String?,
    val preview: String?,
    val otp: String?,
    val suppressPopup: Boolean,
    val testId: String? = null,
)

internal data class PreparedNotification(
    val key: String,
    val messageTime: Long?,
    val digest: ByteArray,
    val hasOtp: Boolean,
    val observedAt: Long,
    val contentTime: Long,
    val forwarded: ForwardedNotification,
)

internal class NotificationPolicy {
    private data class Seen(
        val messageTime: Long?,
        val lastDigest: ByteArray,
        val digestsAtTime: List<ByteArray>,
        val hasOtp: Boolean,
        val firstSeenAt: Long,
        val firstContentTime: Long,
    )

    private val seen = LinkedHashMap<String, Seen>(128, 0.75f, true)
    // Tracks keys first observed without an extracted OTP (e.g. lockscreen redaction) without locking dedup.
    private val observedUnextracted = LinkedHashMap<String, Pair<Long, Long>>(128, 0.75f, true)

    @Synchronized
    fun accept(sample: NotificationSample, now: Long, suppressPopup: Boolean): ForwardedNotification? {
        val prepared = prepare(sample, now, suppressPopup) ?: return null
        commit(prepared)
        return prepared.forwarded
    }

    @Synchronized
    fun prepare(sample: NotificationSample, now: Long, suppressPopup: Boolean): PreparedNotification? {
        val sender = sample.sender?.trim()?.takeIf(String::isNotEmpty)?.fitUtf8(512)
        val text = sample.text?.trim()?.takeIf(String::isNotEmpty)?.fitUtf8(12_288)
        val digest = java.security.MessageDigest.getInstance("SHA-256").apply {
            update(sender.orEmpty().toByteArray(Charsets.UTF_8))
            update(0.toByte())
            update(text.orEmpty().toByteArray(Charsets.UTF_8))
        }.digest()
        val previous = seen[sample.key]
        val messageTime = sample.messageTime?.takeIf { it > 0 }
        val lastTime = previous?.messageTime
        val sameTime = messageTime != null && messageTime == lastTime
        if (previous != null) {
            if (lastTime != null && messageTime != null) {
                if (messageTime < lastTime || sameTime &&
                    previous.digestsAtTime.any { it.contentEquals(digest) }
                ) return null
            } else if (previous.lastDigest.contentEquals(digest)) {
                return null
            }
        }

        val contentTime = minOf(sample.postedAt, messageTime ?: sample.postedAt)
        val freshWindow = contentTime in (now - OTP_WINDOW_MS)..now
        val isNewMessageOnSameKey = previous != null && lastTime != null && messageTime != null && messageTime > lastTime
        val priorUnextracted: Pair<Long, Long>? = when {
            previous != null -> if (!previous.hasOtp) previous.firstSeenAt to previous.firstContentTime else null
            else -> observedUnextracted[sample.key]
        }
        val unlockWindow = priorUnextracted != null &&
            now >= priorUnextracted.first &&
            now - priorUnextracted.first <= UNLOCK_OTP_WINDOW_MS &&
            contentTime <= now &&
            priorUnextracted.first - contentTime <= OTP_WINDOW_MS
        val otp = text?.takeIf { freshWindow || unlockWindow }?.let(::extractOtp)

        if (otp == null && freshWindow) {
            if (priorUnextracted == null || isNewMessageOnSameKey) {
                observedUnextracted[sample.key] = now to contentTime
                if (observedUnextracted.size > 1024) {
                    observedUnextracted.remove(observedUnextracted.entries.first().key)
                }
            }
        }

        val forwarded = ForwardedNotification(
            appId = sample.packageName.fitUtf8(255),
            appName = sample.appName.ifBlank { sample.packageName }.fitUtf8(256),
            sender = sender,
            preview = if (otp == null && text != null && otpCue.containsMatchIn(text)) null else text,
            otp = otp,
            suppressPopup = suppressPopup,
        )
        return PreparedNotification(
            key = sample.key,
            messageTime = messageTime,
            digest = digest,
            hasOtp = otp != null,
            observedAt = now,
            contentTime = contentTime,
            forwarded = forwarded,
        )
    }

    @Synchronized
    fun commit(prepared: PreparedNotification) {
        val previous = seen[prepared.key]
        val lastTime = previous?.messageTime
        val sameTime = prepared.messageTime != null && prepared.messageTime == lastTime
        val digestsAtTime = when {
            sameTime -> checkNotNull(previous).digestsAtTime.takeLast(MAX_DIGESTS_AT_TIME - 1) + prepared.digest
            prepared.messageTime == null -> previous?.digestsAtTime.orEmpty()
            else -> listOf(prepared.digest)
        }
        val isNewMessageOnSameKey = previous != null && lastTime != null && prepared.messageTime != null && prepared.messageTime > lastTime
        val continuingUnextracted = previous != null && !previous.hasOtp && !isNewMessageOnSameKey
        val tracked = observedUnextracted[prepared.key]
        val firstSeenAt = when {
            continuingUnextracted -> previous.firstSeenAt
            !isNewMessageOnSameKey && tracked != null -> tracked.first
            else -> prepared.observedAt
        }
        val firstContentTime = when {
            continuingUnextracted -> previous.firstContentTime
            !isNewMessageOnSameKey && tracked != null -> tracked.second
            else -> prepared.contentTime
        }
        seen[prepared.key] = Seen(
            messageTime = prepared.messageTime ?: lastTime,
            lastDigest = prepared.digest,
            digestsAtTime = digestsAtTime,
            hasOtp = prepared.hasOtp,
            firstSeenAt = firstSeenAt,
            firstContentTime = firstContentTime,
        )
        if (prepared.hasOtp) {
            observedUnextracted.remove(prepared.key)
        }
        if (seen.size > 1024) seen.remove(seen.entries.first().key)
    }

    @Synchronized
    fun remove(key: String) {
        seen.remove(key)
        observedUnextracted.remove(key)
    }

    @Synchronized
    fun clear() {
        seen.clear()
        observedUnextracted.clear()
    }

    private fun extractOtp(text: String): String? {
        val normalized = text.map { if (it in '０'..'９') '0' + (it - '０') else it }.joinToString("")
        val matches = mutableListOf<String>()
        for (sentence in normalized.split(sentenceSeparator)) {
            val cues = otpCue.findAll(sentence).toList()
            if (cues.isEmpty()) continue
            for (number in digits.findAll(sentence)) {
                if (number.range.first > 0 && sentence[number.range.first - 1] in "-+￥¥$€") continue
                if (number.range.last + 1 < sentence.length && sentence[number.range.last + 1] in "-/:%元") continue
                val preceding = sentence.substring(maxOf(0, number.range.first - 24), number.range.first)
                if (unrelatedLabel.containsMatchIn(preceding)) continue
                if (cues.any { number.range.first - it.range.last <= 25 && it.range.first - number.range.last <= 25 }) {
                    matches.add(number.value)
                }
            }
        }
        return matches.singleOrNull()
    }

    internal companion object {
        const val MAX_DIGESTS_AT_TIME = 64
        const val OTP_WINDOW_MS = 59_999L
        const val UNLOCK_OTP_WINDOW_MS = 300_000L
        val sentenceSeparator = Regex("[。！？!?；;\\r\\n]")
        val otpCue = Regex("验证码|校验码|动态码|一次性密码|\\bOTP\\b|verification\\s+code|one[- ]time\\s+(?:code|password)", RegexOption.IGNORE_CASE)
        val digits = Regex("(?<![0-9])[0-9]{4,8}(?![0-9])")
        val unrelatedLabel = Regex("(?:订单(?:号|编号)?|手机号|电话|金额|日期|order(?:\\s+(?:number|id))?|phone|amount|date)\\s*(?:[：:#=]\\s*)?$", RegexOption.IGNORE_CASE)
    }
}

/**
 * Pure RAM-only short-lived buffer for notifications arriving while screen-off link recovery is in progress.
 * Bounded to 16 entries and 90s TTL; wiped immediately on unbind, binding change, manual disconnect, or exit.
 */
internal class PendingNotificationBuffer(
    private val maxEntries: Int = MAX_ENTRIES,
    private val ttlMs: Long = TTL_MS,
) {
    enum class FlushOutcome { EMPTY, WAITING_LINK, QUEUE_FULL, CLEARED }

    private data class Entry(
        val bindingId: String,
        val prepared: PreparedNotification,
        val bufferedAt: Long,
    )

    private val queue = ArrayDeque<Entry>()

    @Synchronized
    fun offer(bindingId: String, prepared: PreparedNotification, now: Long) {
        if (bindingId.isBlank()) return
        prune(bindingId, now)
        val duplicate = queue.any {
            it.prepared.key == prepared.key && it.prepared.digest.contentEquals(prepared.digest)
        }
        if (duplicate) return
        while (queue.size >= maxEntries) {
            queue.removeFirst()
        }
        queue.addLast(Entry(bindingId, prepared, now))
    }

    @Synchronized
    fun flush(
        currentBindingId: String?,
        now: Long,
        enqueue: (ForwardedNotification, String) -> Int,
        onCommitted: (PreparedNotification) -> Unit,
    ): FlushOutcome {
        if (currentBindingId.isNullOrBlank()) {
            queue.clear()
            return FlushOutcome.CLEARED
        }
        prune(currentBindingId, now)
        while (queue.isNotEmpty()) {
            val head = queue.peekFirst() ?: break
            when (enqueue(head.prepared.forwarded, head.bindingId)) {
                0 -> {
                    queue.removeFirst()
                    onCommitted(head.prepared)
                }
                -11 -> return FlushOutcome.WAITING_LINK
                -10 -> return FlushOutcome.QUEUE_FULL
                -8, -4 -> {
                    queue.clear()
                    return FlushOutcome.CLEARED
                }
                else -> {
                    queue.removeFirst()
                }
            }
        }
        return FlushOutcome.EMPTY
    }

    @Synchronized
    fun clear() {
        queue.clear()
    }

    @Synchronized
    fun size(now: Long): Int {
        prune(null, now)
        return queue.size
    }

    @Synchronized
    fun isEmpty(now: Long): Boolean = size(now) == 0

    private fun prune(expectedBinding: String?, now: Long) {
        val it = queue.iterator()
        while (it.hasNext()) {
            val item = it.next()
            val expired = now < item.bufferedAt || now - item.bufferedAt > ttlMs
            val wrongBinding = expectedBinding != null && item.bindingId != expectedBinding
            if (expired || wrongBinding) it.remove()
        }
    }

    companion object {
        const val MAX_ENTRIES = 16
        const val TTL_MS = 90_000L
    }
}

private fun String.fitUtf8(limit: Int): String {
    var offset = 0
    var bytes = 0
    while (offset < length) {
        val point = codePointAt(offset)
        bytes += when {
            point <= 0x7f -> 1
            point <= 0x7ff -> 2
            point <= 0xffff -> 3
            else -> 4
        }
        if (bytes > limit) break
        offset += Character.charCount(point)
    }
    return substring(0, offset)
}
