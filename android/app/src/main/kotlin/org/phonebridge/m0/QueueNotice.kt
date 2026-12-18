package org.phonebridge.m0

import com.phonebridge.feature.ui.contracts.*
import com.phonebridge.feature.ui.contracts.TransferPhase.*
import com.phonebridge.feature.ui.ui.*

internal enum class QueueAction(val label: String) {
    PAUSE("暂停"), RESUME("继续"), CANCEL("取消当前"), DIRECT("开启直连")
}

internal data class QueueNotice(
    val title: String,
    val body: String,
    val lines: List<String> = emptyList(),
    val focus: String? = null,
    val progress: Int? = null,
    val actions: List<QueueAction> = emptyList(),
    val openQueue: Boolean = true,
)

private fun activeNotice(state: AndroidUiStateSnapshot, active: List<TransferState>, done: Int): QueueNotice {
    val running = active.count { it.phase == IN_PROGRESS && !it.userPaused }
    val queued = active.count { it.phase == QUEUED }
    val focus = active.firstOrNull { it.phase == IN_PROGRESS } ?: active.firstOrNull { it.phase == QUEUED }
        ?: active.firstOrNull { it.phase == PAUSED_BLUETOOTH_ONLY } ?: active.first()
    val waiting = focus.phase == PAUSED_BLUETOOTH_ONLY || focus.phase == PAUSED_DISCONNECTED
    val count = active.size + done
    val progress = focus.queueProgress?.let { (it * 1000).toInt() }
    val title = when {
        waiting -> "传输队列已暂停（${focus.queueStatus} · ${active.size} 项）"
        count > 1 -> "传输队列（进行中 $running / 共 $count 项）"
        else -> focus.queueStatus
    }
    val others = queued - if (focus.phase == QUEUED) 1 else 0
    val body = listOf(focus.queueName, focus.queueRate, focus.transportLabel ?: state.link.queueLabel,
        when (focus.phase) {
            PAUSED_BLUETOOTH_ONLY -> "连接局域网或无线直连后继续"
            PAUSED_DISCONNECTED -> "重新连接电脑后继续"
            else -> if (others > 0) "另有 $others 项排队" else ""
        }).filter(String::isNotBlank).joinToString(" · ")
    val lines = (listOf(focus) + active.filter { it.id != focus.id }).take(5).map {
        "${it.queueDirection} · ${it.queueName.take(48)} · ${it.queueStatus}" +
            if (it.queueProgress != null) " ${it.displayPercent}%" else ""
    } + "队列共 $count 项 · 进行中 $running · 排队 $queued · 已完成 $done"
    val actions = buildList {
        if (focus.phase == PAUSED_BLUETOOTH_ONLY && state.link.mode == LinkMode.BLUETOOTH_ONLY &&
            state.link.direct?.supported == true) add(QueueAction.DIRECT)
        if (focus.canPause) add(if (focus.userPaused) QueueAction.RESUME else QueueAction.PAUSE)
        if (focus.canCancel) add(QueueAction.CANCEL)
    }
    return QueueNotice(title + if (progress == null) "" else " · ${focus.displayPercent}%", body,
        lines, focus.id, progress, actions)
}

internal class QueueCoordinator {
    private val round = mutableMapOf<String, TransferPhase>()
    private var receipt: QueueNotice? = null
    private var expires = 0L
    private var lastAt = 0L
    private var stages = emptyList<String>()
    private var binding: String? = null
    var current: QueueNotice? = null
        private set
    var wakeAt: Long? = null
        private set

    fun update(state: AndroidUiStateSnapshot, now: Long): QueueNotice? {
        wakeAt = null
        if (binding != state.binding.bindingId) {
            binding = state.binding.bindingId
            round.clear()
            receipt = null
        }
        val active = state.transfers.filterNot { it.phase.isTerminal }
        val nextStages = active.map {
            "${it.id}:${it.phase}:${it.userPaused}:${it.establishing}:${it.checkingPrefix}:${it.verifying}:${it.canPause}:${it.canCancel}:${it.transportLabel}:${it.totalBytes}"
        } + state.link.queueLabel
        active.forEach { round[it.id] = it.phase }
        state.transfers.filter { it.id in round }.forEach { round[it.id] = it.phase }
        if (active.isNotEmpty()) {
            receipt = null
            if (stages == nextStages && now - lastAt < 450) {
                wakeAt = lastAt + 450
                return null
            }
        } else if (round.isNotEmpty()) {
            val failed = round.values.count { it == FAILED }
            val canceled = round.values.count { it != COMPLETED && it != FAILED }
            receipt = when {
                failed > 0 -> QueueNotice("传输结束（失败 $failed 项）", "点击查看详情")
                canceled > 0 -> QueueNotice("传输结束（取消 $canceled 项）", "点击查看记录")
                else -> QueueNotice("已完成 ${round.size} 项传输", "点击查看记录")
            }
            round.clear()
            expires = now + 8000
        }
        if (now >= expires) receipt = null
        if (receipt != null) wakeAt = expires
        val next = if (active.isNotEmpty()) activeNotice(state, active, round.values.count { it == COMPLETED })
            else receipt ?: QueueNotice("PhoneBridge", if (state.link.mode == LinkMode.DISCONNECTED)
                "等待连接已绑定电脑" else "已连接 ${state.binding.peerDeviceName} · ${state.link.queueLabel}", openQueue = false)
        if (next == current && stages == nextStages) return null
        stages = nextStages
        lastAt = now
        current = next
        return next
    }
}
