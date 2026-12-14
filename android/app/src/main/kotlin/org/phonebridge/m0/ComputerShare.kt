package org.phonebridge.m0

import android.app.Person
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.content.pm.ShortcutInfo
import android.content.pm.ShortcutManager
import android.graphics.drawable.Icon
import android.os.Build
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.atomic.AtomicInteger

internal data class ComputerTarget(
    val id: String,
    val label: String,
    val displayName: String = label.removePrefix("发送到 "),
)

internal fun computerDisplayName(name: String, alias: String?): String {
    val raw = alias?.takeIf { it.isNotBlank() } ?: name.ifBlank { "我的电脑" }
    return raw.filterNot(Char::isISOControl).ifBlank { "我的电脑" }
}

internal fun computerTarget(binding: String, name: String, alias: String?): ComputerTarget? {
    if (binding.isBlank()) return null
    val id = MessageDigest.getInstance("SHA-256").digest(binding.toByteArray()).take(16)
        .joinToString("") { "%02x".format(it) }
    val display = computerDisplayName(name, alias)
    return ComputerTarget("pc-$id", "发送到 $display", display)
}

internal fun shareMatches(origin: String, current: String, shortcut: String?): Boolean =
    origin.isNotBlank() && current == origin &&
        (shortcut == null || computerTarget(origin, "", null)?.id == shortcut)

internal fun processTextInput(text: CharSequence?): Pair<List<Nothing>, String?> =
    shareInputs(emptyList(), text?.toString(), emptyList())

internal class ComputerShare(
    private val context: Context,
    private val refresh: () -> Unit,
    private val onTargetChanged: (String, String) -> Unit = { _, _ -> },
) {
    private val names = context.getSharedPreferences("computer_names", Context.MODE_PRIVATE)
    private val listener = SharedPreferences.OnSharedPreferenceChangeListener { _, _ -> refresh() }
    private var last: ComputerTarget? = null

    init { names.registerOnSharedPreferenceChangeListener(listener) }

    fun displayName(binding: String, systemName: String): String =
        computerDisplayName(systemName, if (binding.isBlank()) null else names.getString(binding, null))

    @Synchronized fun sync(binding: String, name: String, active: String) {
        // The previous binding stays active while a replacement is pending.
        val retired = names.all.keys.filter { it != active }
        if (retired.isNotEmpty()) names.edit().apply { retired.forEach { remove(it) } }.apply()
        val target = computerTarget(binding, name, names.getString(binding, null))
        onTargetChanged(binding, target?.displayName ?: "")
        val manager = context.getSystemService(ShortcutManager::class.java) ?: return
        val stale = manager.dynamicShortcuts.map { it.id }.filter { it.startsWith("pc-") && it != target?.id }
        if (stale.isNotEmpty()) {
            manager.removeDynamicShortcuts(stale)
            if (Build.VERSION.SDK_INT >= 30) manager.removeLongLivedShortcuts(stale)
        }
        if (target == null) { last = null; return }
        if (last == target && manager.dynamicShortcuts.any { it.id == target.id }) return
        val shortcut = ShortcutInfo.Builder(context, target.id)
            .setShortLabel(target.label)
            .setLongLabel(target.label)
            .setRank(0)
            .setLongLived(true)
            .setPerson(Person.Builder().setName(target.displayName).build())
            .setIcon(Icon.createWithResource(context, R.drawable.ic_notification_large))
            .setCategories(setOf("org.phonebridge.m0.SEND_TO_COMPUTER"))
            .setIntent(Intent(context, MainActivity::class.java).setAction(Intent.ACTION_VIEW))
            .build()
        val published = if (Build.VERSION.SDK_INT >= 30) {
            runCatching { manager.pushDynamicShortcut(shortcut); true }.getOrDefault(false)
        } else {
            manager.addDynamicShortcuts(listOf(shortcut))
        }
        if (published) last = target
    }
}

// Each selected source owns one reference, plus one for the capture operation.
internal class ShareGrant(private val release: () -> Unit) {
    private val count = AtomicInteger(1)
    fun retain() { count.incrementAndGet() }
    fun close() { if (count.decrementAndGet() == 0) runCatching(release) }
}

internal fun <T> shareInputs(uris: List<T>, extras: String?, clipText: List<String>): Pair<List<T>, String?> {
    val unique = uris.distinct()
    val text = extras?.takeIf { it.isNotEmpty() }
        ?: clipText.filter { it.isNotEmpty() }.joinToString("\n").ifEmpty { null }
    require(unique.size + (if (text == null) 0 else 1) in 1..64)
    return unique to text
}

/** In-memory one-shot handoff table for overlay drag events awaiting Activity permission binding. */
internal class PendingDropStore<T>(private val ttlMs: Long = 10_000L) {
    private data class Entry<T>(val bindingId: String, val payload: T, val expiresAt: Long)

    private val entries = LinkedHashMap<String, Entry<T>>()

    @Synchronized
    fun put(bindingId: String, payload: T, now: Long): String {
        prune(now)
        if (entries.size >= 8) entries.remove(entries.entries.first().key)
        val token = UUID.randomUUID().toString()
        entries[token] = Entry(bindingId, payload, now + ttlMs)
        return token
    }

    @Synchronized
    fun take(token: String, now: Long): Pair<String, T>? {
        prune(now)
        val entry = entries.remove(token) ?: return null
        return entry.bindingId to entry.payload
    }

    @Synchronized
    fun clear() {
        entries.clear()
    }

    @Synchronized
    fun size(now: Long): Int {
        prune(now)
        return entries.size
    }

    private fun prune(now: Long) {
        val it = entries.entries.iterator()
        while (it.hasNext()) {
            if (it.next().value.expiresAt <= now) it.remove()
        }
    }
}
