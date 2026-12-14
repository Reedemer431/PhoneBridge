package org.phonebridge.m0

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.os.IBinder

class PhoneBridgeLinkService : Service() {
    private var live: AndroidLiveGateway? = null
    private var dropCapsule: DropCapsuleOverlay? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val notifications = getSystemService(NotificationManager::class.java)
        notifications.createNotificationChannel(NotificationChannel(CHANNEL, "PhoneBridge 连接", NotificationManager.IMPORTANCE_LOW))
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        startForeground(31, Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_status_wave).setContentTitle("PhoneBridge")
            .setContentText("设备连接服务").setContentIntent(open).setOngoing(true)
            .setVisibility(Notification.VISIBILITY_PRIVATE).build())
        val gateway = AndroidLiveGateway.get(this)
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
        return START_STICKY
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {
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
