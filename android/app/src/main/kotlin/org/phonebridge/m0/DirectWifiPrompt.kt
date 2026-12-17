package org.phonebridge.m0

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.Closeable
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

// A direct invitation can arrive on the link service's worker. Only a resumed activity opens the panel.
internal class DirectWifiPrompt(private val context: Context) {
    private val main = Handler(Looper.getMainLooper())
    private val wifi = context.getSystemService(WifiManager::class.java)
    private val notifications = context.getSystemService(NotificationManager::class.java)
    private val mutablePending = MutableStateFlow<String?>(null)
    val pending = mutablePending.asStateFlow()
    private var foregroundOwner: Any? = null
    private var showPanel: ((String) -> Unit)? = null
    val wifiOff get() = wifi?.isWifiEnabled == false
    private var active: Request? = null
    private val receiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            val request = active ?: return
            if (intent.action != WifiManager.WIFI_STATE_CHANGED_ACTION) return
            when (wifi?.wifiState) {
                WifiManager.WIFI_STATE_ENABLED -> complete(request, true)
                WifiManager.WIFI_STATE_DISABLED, WifiManager.WIFI_STATE_UNKNOWN ->
                    if (request.panelReturned) complete(request, false) else Unit
            }
        }
    }

    @Suppress("DEPRECATION")
    fun request(quiet: Boolean, result: (Boolean) -> Unit): Closeable {
        val request = Request(result)
        main.post {
            if (request.cancelled.get()) return@post
            if (wifi == null || wifi.isWifiEnabled) {
                request.result(wifi != null)
                return@post
            }
            active?.let(::clear)
            try {
                val filter = IntentFilter(WifiManager.WIFI_STATE_CHANGED_ACTION)
                if (Build.VERSION.SDK_INT >= 33) context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
                else context.registerReceiver(receiver, filter)
            } catch (_: SecurityException) {
                request.result(false)
                return@post
            }
            active = request
            when {
                wifi.isWifiEnabled -> complete(request, true)
                runCatching { wifi.setWifiEnabled(true) }.getOrDefault(false) -> {
                    main.postDelayed({
                        if (active === request && !request.cancelled.get()) {
                            if (wifi.isWifiEnabled) complete(request, true) else present(request, quiet)
                        }
                    }, 2_500)
                }
                else -> present(request, quiet)
            }
        }
        return Closeable {
            request.cancelled.set(true)
            main.post { clear(request) }
        }
    }

    private fun present(request: Request, quiet: Boolean) {
        if (quiet && foregroundOwner == null) return complete(request, false)
        mutablePending.value = request.id
        showPanel?.invoke(request.id)
        updateNotification()
    }

    fun resumed(owner: Any, launch: (String) -> Unit) {
        foregroundOwner = owner
        showPanel = launch
        pending.value?.let(launch)
        updateNotification()
    }

    fun paused(owner: Any) {
        if (foregroundOwner !== owner) return
        foregroundOwner = null
        showPanel = null
        updateNotification()
    }

    fun claimPanel(owner: Any, id: String): Boolean {
        val request = active ?: return false
        if (foregroundOwner !== owner || request.id != id || request.panelOpened || request.cancelled.get()) return false
        if (wifi?.isWifiEnabled == true) {
            complete(request, true)
            return false
        }
        request.panelOpened = true
        updateNotification()
        return true
    }

    fun panelClosed(id: String) {
        val request = active?.takeIf { it.id == id } ?: return
        request.panelReturned = true
        when (wifi?.wifiState) {
            WifiManager.WIFI_STATE_ENABLED -> complete(request, true)
            WifiManager.WIFI_STATE_ENABLING -> Unit
            else -> complete(request, false)
        }
    }

    private fun complete(request: Request, enabled: Boolean) {
        if (active !== request) return
        clear(request)
        if (!request.cancelled.get()) request.result(enabled)
    }

    private fun clear(request: Request) {
        if (active !== request) return
        active = null
        context.unregisterReceiver(receiver)
        mutablePending.value = null
        notifications?.cancel(NOTIFICATION_ID)
    }

    private fun updateNotification() {
        val manager = notifications ?: return
        val request = active
        if (request == null || request.cancelled.get() || request.panelOpened || foregroundOwner != null) {
            manager.cancel(NOTIFICATION_ID)
            return
        }
        if (!manager.areNotificationsEnabled()) return
        val openApp = Intent(context, MainActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        val reopen = PendingIntent.getActivity(context, NOTIFICATION_ID, openApp, PendingIntent.FLAG_IMMUTABLE)
        manager.createNotificationChannel(NotificationChannel(CHANNEL, "无线直连请求", NotificationManager.IMPORTANCE_HIGH))
        try {
            manager.notify(NOTIFICATION_ID, Notification.Builder(context, CHANNEL)
                .setSmallIcon(R.drawable.ic_status_wave)
                .setContentTitle("无线直连需要开启 Wi-Fi")
                .setContentText("点击打开系统面板，开启 Wi-Fi 后继续原连接。")
                .setContentIntent(reopen)
                .setAutoCancel(true)
                .setTimeoutAfter(120_000)
                .setVisibility(Notification.VISIBILITY_PRIVATE)
                .build())
        } catch (_: SecurityException) {
            // Notification permission may be revoked while waiting. Opening the app still brings up the panel.
        }
    }

    private class Request(val result: (Boolean) -> Unit) {
        val id: String = UUID.randomUUID().toString()
        val cancelled = AtomicBoolean()
        var panelOpened = false
        var panelReturned = false
    }

    private companion object {
        const val CHANNEL = "phonebridge.wifi-direct"
        const val NOTIFICATION_ID = 32
    }
}
