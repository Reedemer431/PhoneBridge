package org.phonebridge.platform

import android.app.KeyguardManager
import android.app.Notification
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.PowerManager
import android.service.notification.StatusBarNotification
import androidx.core.app.NotificationCompat
import com.phonebridge.feature.ui.contracts.AppFilterPreset
import java.util.Locale

internal const val LEGACY_ANDROID_PACKAGE = "org.phonebridge.m0"

internal fun isSelfOrLegacyPackage(packageName: String, currentPackageName: String): Boolean =
    packageName == currentPackageName || packageName == LEGACY_ANDROID_PACKAGE

internal fun shouldCaptureNotificationPackage(
    source: String,
    currentPackageName: String,
    testId: String?,
    isEnabled: (String) -> Boolean,
): Boolean = when {
    testId != null -> source == currentPackageName
    isSelfOrLegacyPackage(source, currentPackageName) -> false
    else -> isEnabled(source)
}

internal fun normalizePreparedNotification(prepared: PreparedNotification, testId: String?): PreparedNotification =
    if (testId == null) prepared
    else prepared.copy(forwarded = prepared.forwarded.copy(appId = LEGACY_ANDROID_PACKAGE, testId = testId))

internal data class NotificationSource(val packageName: String, val label: String, val hasLauncher: Boolean, val enabled: Boolean)

internal class NotificationCapture(private val context: Context) {
    private val prefs = context.getSharedPreferences("notification-settings", Context.MODE_PRIVATE)
    private val power = context.getSystemService(PowerManager::class.java)
    private val keyguard = context.getSystemService(KeyguardManager::class.java)
    private val policy = NotificationPolicy()
    private val observedPackages = linkedSetOf<String>()
    private val filters by lazy {
        val database = NotificationFilterDatabase(context)
        val legacy = prefs.all.mapNotNull { (key, value) ->
            if (key.startsWith("source:") && value is Boolean) key.removePrefix("source:") to value else null
        }.toMap()
        NotificationFilters(legacy + database.read(), database::write)
    }

    var suppressWhenUnlocked: Boolean
        get() = prefs.getBoolean("suppress-unlocked", false)
        set(value) { prefs.edit().putBoolean("suppress-unlocked", value).apply() }

    @Synchronized
    fun setEnabled(packageName: String, enabled: Boolean): Boolean {
        if (sources().none { it.packageName == packageName }) return false
        filters.update(mapOf(packageName to enabled))
        return true
    }

    @Synchronized
    fun setBatch(preset: AppFilterPreset, sms: String?): List<NotificationSource> {
        if (sms != null) observePackage(sms)
        val sources = sources()
        val target = filters.batch(sources.mapTo(linkedSetOf()) { it.packageName }, preset, sms)
        filters.update(target)
        return sources.map { it.copy(enabled = target.getValue(it.packageName)) }
    }

    @Synchronized
    fun observePackage(packageName: String): Boolean =
        !isSelfOrLegacyPackage(packageName, context.packageName) &&
            observedPackages.size < 1024 && observedPackages.add(packageName)

    @Synchronized
    fun sources(): List<NotificationSource> {
        val launcher = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        val visible = context.packageManager.queryIntentActivities(launcher, 0)
            .mapTo(mutableSetOf()) { it.activityInfo.packageName }
        return (visible + observedPackages + filters.settings.keys)
            .filterNot { isSelfOrLegacyPackage(it, context.packageName) }
            .map { NotificationSource(it, label(it), it in visible, isEnabled(it)) }
            .sortedBy { it.label.lowercase(Locale.ROOT) }
    }

    @Synchronized
    fun capture(post: StatusBarNotification, testId: String? = null): ForwardedNotification? {
        val prepared = prepare(post, testId) ?: return null
        policy.commit(prepared)
        return prepared.forwarded
    }

    @Synchronized
    fun prepare(post: StatusBarNotification, testId: String? = null): PreparedNotification? {
        val source = post.packageName
        observePackage(source)
        if (!shouldCaptureNotificationPackage(source, context.packageName, testId, ::isEnabled)) return null
        val notification = post.notification
        val extras = notification.extras ?: android.os.Bundle.EMPTY
        val ignored = Notification.FLAG_ONGOING_EVENT or Notification.FLAG_NO_CLEAR or Notification.FLAG_GROUP_SUMMARY
        if (notification.category == Notification.CATEGORY_CALL || notification.flags and ignored != 0 ||
            extras.getBoolean(Notification.EXTRA_PROGRESS_INDETERMINATE) ||
            extras.getInt(Notification.EXTRA_PROGRESS_MAX) > extras.getInt(Notification.EXTRA_PROGRESS)
        ) return null

        val latest = latestMessagingMessage(notification)
        val title = extras.getCharSequence(Notification.EXTRA_TITLE)?.toString()
        val text = latest?.text?.toString() ?: extras.getCharSequence(Notification.EXTRA_BIG_TEXT)?.toString()
            ?: extras.getCharSequence(Notification.EXTRA_TEXT)?.toString()
        val sender = latest?.person?.name?.toString() ?: title?.takeUnless { it == text }
        val prepared = policy.prepare(
            NotificationSample(post.key, source, label(source), sender, text, latest?.timestamp, post.postTime),
            System.currentTimeMillis(),
            suppressWhenUnlocked && power.isInteractive && !keyguard.isKeyguardLocked,
        ) ?: return null
        return normalizePreparedNotification(prepared, testId)
    }

    @Synchronized
    fun commit(prepared: PreparedNotification) = policy.commit(prepared)

    fun remove(key: String) = policy.remove(key)
    fun clear() = policy.clear()

    @Synchronized fun isEnabled(packageName: String): Boolean = filters.settings[packageName] ?: true

    private fun label(packageName: String): String = try {
        val manager = context.packageManager
        manager.getApplicationLabel(manager.getApplicationInfo(packageName, 0)).toString()
    } catch (_: PackageManager.NameNotFoundException) {
        packageName
    }
}

internal fun latestMessagingMessage(notification: Notification): NotificationCompat.MessagingStyle.Message? =
    NotificationCompat.MessagingStyle.extractMessagingStyleFromNotification(notification)?.messages
        ?.withIndex()?.maxWithOrNull(compareBy({ it.value.timestamp }, { it.index }))?.value
