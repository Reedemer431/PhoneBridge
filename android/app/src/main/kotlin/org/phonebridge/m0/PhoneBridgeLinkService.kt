package org.phonebridge.m0

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.os.IBinder
import android.os.SystemClock
import kotlinx.coroutines.*

class PhoneBridgeLinkService : Service() {
    private var live: AndroidLiveGateway? = null
    private var dropCapsule: DropCapsuleOverlay? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val gateway = AndroidLiveGateway.get(this)
        if (live == null) {
            manager.createNotificationChannel(NotificationChannel(CHANNEL, "PhoneBridge 连接", NotificationManager.IMPORTANCE_LOW))
            refresh(gateway, foreground = true)
            scope.launch { gateway.subscribeDirectV1().collect { refresh(gateway) } }
        }
        live = gateway
        if (!gateway.hasBinding()) {
            dropCapsule?.stop()
            dropCapsule = null
            gateway.setDropCapsuleObserver(null)
            stopSelf(startId)
            return START_NOT_STICKY
        }
        val overlay = dropCapsule ?: DropCapsuleOverlay(this, gateway).also {
            dropCapsule = it
            gateway.setDropCapsuleObserver { it.sync() }
            it.start()
        }
        overlay.sync()
        val notice = queue.current
        val id = intent?.getStringExtra("transfer")
        if (notice != null && id != null && notice.focus == id) {
            when (notice.actions.find { it.name == intent.action }) {
                QueueAction.PAUSE -> gateway.pauseTransfer(id, true)
                QueueAction.RESUME -> gateway.pauseTransfer(id, false)
                QueueAction.CANCEL -> gateway.cancelTransfer(id)
                QueueAction.DIRECT -> gateway.setWifiDirectEnabled(true)
                null -> Unit
            }
        }
        return START_STICKY
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val manager by lazy { getSystemService(NotificationManager::class.java) }
    private val queue = QueueCoordinator()
    private var timer: Job? = null

    private fun refresh(gateway: AndroidLiveGateway, foreground: Boolean = false) {
        val notice = queue.update(gateway.subscribeDirectV1().value, SystemClock.elapsedRealtime())
        timer?.cancel()
        timer = queue.wakeAt?.let { at ->
            scope.launch {
                delay(maxOf(1L, at - SystemClock.elapsedRealtime()))
                refresh(gateway)
            }
        }
        if (notice == null) return
        val flags = PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        val open = if (notice.openQueue) PendingIntent.getActivity(this, 31, transferIntent(), flags)
            else PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), flags)
        val builder = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_status_wave).setContentTitle(notice.title)
            .setContentText(notice.body).setContentIntent(open).setOngoing(true)
            .setOnlyAlertOnce(true).setVisibility(Notification.VISIBILITY_PRIVATE)
        if (notice.focus != null) {
            if (notice.progress == null) builder.setProgress(0, 0, true)
            else builder.setProgress(1000, notice.progress, false)
            val style = Notification.InboxStyle()
            notice.lines.forEach { style.addLine(it) }
            builder.setStyle(style)
            for (action in notice.actions) {
                val command = Intent(this, PhoneBridgeLinkService::class.java)
                    .setAction(action.name).putExtra("transfer", notice.focus)
                    .setIdentifier(notice.focus)
                val pending = PendingIntent.getService(this, action.ordinal, command, flags)
                builder.addAction(Notification.Action.Builder(null as android.graphics.drawable.Icon?, action.label, pending).build())
            }
        }
        if (foreground) startForeground(31, builder.build()) else manager.notify(31, builder.build())
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {
        scope.cancel()
        live?.setDropCapsuleObserver(null)
        dropCapsule?.stop()
        dropCapsule = null
        live?.releasePendingNotifications()
        live?.releaseTemporaryClipboard()
        live?.releaseDirect()
        live = null
        super.onDestroy()
    }

    private companion object { const val CHANNEL = "phonebridge.connection" }
}
