package org.phonebridge.m0

import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.util.Log
import org.phonebridge.platform.PhoneBindingStore

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED || !isEnabled(context)) return
        runCatching {
            val slots = PhoneBindingStore(context).slots
            if (slots.active != null || slots.pending != null)
                context.startForegroundService(Intent(context, PhoneBridgeLinkService::class.java))
        }.onFailure { Log.w("PhoneBridge", "开机恢复连接服务失败", it) }
    }

    companion object {
        fun isEnabled(context: Context): Boolean =
            context.packageManager.getComponentEnabledSetting(ComponentName(context, BootReceiver::class.java)) ==
                PackageManager.COMPONENT_ENABLED_STATE_ENABLED

        fun setEnabled(context: Context, enable: Boolean) {
            val state = if (enable) PackageManager.COMPONENT_ENABLED_STATE_ENABLED else PackageManager.COMPONENT_ENABLED_STATE_DISABLED
            context.packageManager.setComponentEnabledSetting(ComponentName(context, BootReceiver::class.java),
                state, PackageManager.DONT_KILL_APP)
        }
    }
}
