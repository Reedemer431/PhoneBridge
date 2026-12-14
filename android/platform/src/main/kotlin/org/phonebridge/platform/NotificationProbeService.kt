package org.phonebridge.platform

import android.content.ComponentName
import android.service.notification.NotificationListenerService
import android.service.notification.StatusBarNotification

// Keep the component name so an existing notification-access grant still applies after upgrade.
class NotificationProbeService : NotificationListenerService() {
    override fun onListenerConnected() {
        connected = true
        sink?.onAccessChanged()
    }

    override fun onListenerDisconnected() {
        connected = false
        sink?.onAccessChanged()
        requestRebind(ComponentName(this, NotificationProbeService::class.java))
    }

    override fun onNotificationPosted(sbn: StatusBarNotification) {
        if (connected) sink?.onPosted(sbn)
    }

    override fun onNotificationRemoved(sbn: StatusBarNotification) {
        sink?.onRemoved(sbn.key)
    }

    override fun onDestroy() {
        connected = false
        sink?.onAccessChanged()
        super.onDestroy()
    }

    internal interface Sink {
        fun onPosted(notification: StatusBarNotification)
        fun onRemoved(key: String)
        fun onAccessChanged()
    }

    companion object {
        @Volatile
        var connected: Boolean = false
            private set

        @Volatile
        internal var sink: Sink? = null
    }
}
