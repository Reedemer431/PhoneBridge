package org.phonebridge.m0

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.content.ComponentName
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.service.notification.StatusBarNotification
import com.phonebridge.feature.ui.contracts.AndroidUiStateSnapshot
import com.phonebridge.feature.ui.contracts.BindingPhase
import com.phonebridge.feature.ui.contracts.LinkMode
import com.phonebridge.feature.ui.contracts.NotificationTestStatus
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import org.phonebridge.platform.ForwardedNotification
import org.phonebridge.platform.NotificationCapture
import org.phonebridge.platform.NotificationProbeService
import java.util.UUID

/** Attempts and their Android notification tags are scoped to one binding and live only in memory. */
internal class NotificationDeliveryTest(
    private val context: Context,
    private val snapshot: () -> AndroidUiStateSnapshot,
    private val capture: NotificationCapture,
    private val enqueue: (ForwardedNotification, String) -> Int,
) {
    private val manager = context.getSystemService(NotificationManager::class.java)
    private val main = Handler(Looper.getMainLooper())
    private val mutableStatus = MutableStateFlow(NotificationTestStatus())
    val status = mutableStatus.asStateFlow()
    private var attempt: String? = null
    private var binding = ""
    private var source: String? = null
    private var sourceName = ""
    private var captured = false
    private var registered = false

    fun start(packageName: String?) {
        if (attempt != null) return
        val state = snapshot()
        source = packageName
        sourceName = state.android.appFilters.find { it.packageName == packageName }?.displayName ?: "PhoneBridge"
        binding = state.binding.bindingId
        val problem = when {
            state.binding.phase != BindingPhase.BOUND -> "请先完成电脑配对。"
            state.link.mode == LinkMode.DISCONNECTED -> if (state.link.manuallyDisconnected)
                "连接已手动断开，请在「设备」页点「连接」后重试。" else "电脑尚未连接，请确认电脑端正在运行，连接后重试。"
            !manager.isNotificationListenerAccessGranted(ComponentName(context, NotificationProbeService::class.java)) ->
                "通知使用权未开启，请到手机「设置」页开启通知转发。"
            !NotificationProbeService.connected -> "通知使用权已开启，系统监听器尚未连接。请重新开启通知使用权后重试。"
            !manager.areNotificationsEnabled() -> "系统已关闭 PhoneBridge 的应用通知，请在系统应用设置中允许通知后重试。"
            packageName != null && !capture.isEnabled(packageName) -> "该应用的转发开关已关闭，请在手机「通知」页开启。"
            else -> null
        }
        if (problem != null) { show(problem); return }
        val id = UUID.randomUUID().toString()
        try {
            manager.createNotificationChannel(NotificationChannel(CHANNEL, "通知转发测试", NotificationManager.IMPORTANCE_DEFAULT))
            if (manager.getNotificationChannel(CHANNEL)?.importance == NotificationManager.IMPORTANCE_NONE) {
                show("系统已关闭「通知转发测试」通知类别，请在 PhoneBridge 的系统通知设置中开启。")
                return
            }
            attempt = id
            captured = false
            registered = false
            show("等待手机系统投递测试通知…", true)
            val notification = Notification.Builder(context, CHANNEL)
                .setSmallIcon(R.drawable.ic_status_wave).setContentTitle("PhoneBridge 通知测试")
                .setContentText("这是一条从手机发送到电脑的测试通知。").setTimeoutAfter(20_000).build()
            manager.notify(id, NOTIFICATION_ID, notification)
            main.postDelayed({ if (attempt == id) finish(timeoutMessage()) }, 15_000)
        } catch (_: SecurityException) { finish("系统拒绝发布测试通知，请检查 PhoneBridge 的应用通知权限。") }
    }

    fun onPosted(post: StatusBarNotification): Boolean {
        val id = attempt ?: return false
        if (post.packageName != context.packageName || post.id != NOTIFICATION_ID || post.tag != id ||
            post.notification.channelId != CHANNEL) return false
        if (captured) return true
        if (snapshot().binding.bindingId != binding) { reset(); return true }
        if (source?.let { !capture.isEnabled(it) } == true) {
            finish("该应用的转发开关已关闭，请在手机「通知」页开启。")
            return true
        }
        val body = capture.capture(post, id)
        if (body == null) { finish("手机监听器已收到通知，但通知内容被转发规则过滤。"); return true }
        captured = true
        when (enqueue(body, binding)) {
            0 -> show("手机已捕获通知，正在等待电脑回执…", true)
            -10 -> finish("手机的通知发送队列已满，请稍后重试。")
            -11, -8 -> finish("发送时连接或绑定已变化，请重新连接后重试。")
            else -> finish("通知未进入发送队列，请检查连接并重试。")
        }
        return true
    }

    fun receipt(id: String, result: String) = main.post {
        if (attempt != id || snapshot().binding.bindingId != binding) return@post
        when (result) {
            "REGISTERED" -> if (!registered) {
                registered = true
                show("电脑已收到，正在等待弹窗状态…", true)
                main.postDelayed({ if (attempt == id) finish(timeoutMessage()) }, 2500)
            }
            "DESKTOP_DND" -> finish("电脑已收到。电脑端已开启勿扰模式，请在托盘关闭勿扰后重试。")
            "PHONE_UNLOCKED" -> finish("电脑已收到。手机亮屏解锁时暂停弹窗已生效，可在手机「通知」页调整。")
            "CARD_REQUESTED" -> finish("电脑已收到，并已请求显示测试卡片。")
        }
    }

    fun bindingChanged() = main.post { if (snapshot().binding.bindingId != binding) reset() }

    private fun timeoutMessage() = when {
        registered -> "电脑已收到，但未返回弹窗状态。可在电脑最近通知中查看，并确认桌面端已更新。"
        !captured -> "手机监听器未在时限内收到测试通知，请检查通知使用权和系统通知设置。"
        snapshot().link.mode == LinkMode.DISCONNECTED -> "手机已捕获通知，连接随后断开，尚未收到电脑回执。请重连后重试。"
        else -> "手机已捕获通知，等待电脑回执超时。请检查电脑端是否在线后重试。"
    }

    private fun show(message: String, running: Boolean = false) {
        mutableStatus.value = NotificationTestStatus("$sourceName · $message", running)
    }

    private fun finish(message: String) {
        attempt?.let { manager.cancel(it, NOTIFICATION_ID) }
        attempt = null
        show(message)
    }

    private fun reset() {
        attempt?.let { manager.cancel(it, NOTIFICATION_ID) }
        attempt = null
        mutableStatus.value = NotificationTestStatus()
    }

    private companion object {
        const val CHANNEL = "notification-delivery-test"
        const val NOTIFICATION_ID = 7913
    }
}
