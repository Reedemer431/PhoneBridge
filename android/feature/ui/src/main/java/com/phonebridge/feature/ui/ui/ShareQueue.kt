package com.phonebridge.feature.ui.ui

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.phonebridge.feature.ui.contracts.*
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab

enum class ShareOpenMode(val title: String, val note: String) {
    MINI_WINDOW("小窗打开", "在当前应用上方查看进度（默认）"),
    OPEN_APP("跳转应用", "打开传输记录页"),
    BACKGROUND_ONLY("仅后台", "静默入队，在通知栏查看");

    companion object {
        fun parse(value: String?) = entries.find { it.name == value } ?: MINI_WINDOW
    }
}

class SharePreference(val current: ShareOpenMode, val select: (ShareOpenMode) -> Unit)
val LocalSharePreference = staticCompositionLocalOf<SharePreference?> { null }

fun requestedTab(value: String?, inSetup: Boolean) =
    AndroidNavTab.TRANSFERS.takeIf { !inSetup && value == it.name }

val LinkState.queueLabel: String
    get() = when {
        direct?.isInFlight == true -> "正在建立直连…"
        direct?.isReady == true -> "无线直连就绪"
        mode == LinkMode.LAN_FULL -> "局域网"
        mode == LinkMode.BLUETOOTH_ONLY -> "蓝牙待命"
        else -> "等待重连"
    }

val TransferState.queueName: String
    get() = if (!isClipboard) displayName else if (displayName == "图片") "剪贴板图片" else "剪贴板文本"

val TransferState.queueDirection get() = if (direction == TransferDirection.INBOUND) "接收" else "发送"
val TransferState.queueRate get() = if (bytesPerSecond > 0 && !userPaused) formatBytes(bytesPerSecond) + "/s" else ""
val TransferState.queueProgress get() = if (measurable && !establishing) progressFraction else null
val TransferState.queueStatus: String
    get() = when {
        phase == TransferPhase.COMPLETED -> "已完成"
        phase == TransferPhase.CANCELED -> "已取消"
        phase == TransferPhase.FAILED -> "失败"
        phase == TransferPhase.PAUSED_BLUETOOTH_ONLY -> "等待高速连接"
        phase == TransferPhase.PAUSED_DISCONNECTED -> "等待重连"
        userPaused -> "已暂停"
        establishing -> "正在准备高速连接…"
        verifying -> "正在校验"
        checkingPrefix -> "正在检查断点"
        phase == TransferPhase.QUEUED -> "排队中"
        else -> "正在$queueDirection"
    }

fun List<TransferState>.shareRows(batch: String): List<TransferState> =
    filter { !it.phase.isTerminal || (batch.isNotEmpty() && it.operationId == batch) }
        .sortedBy { it.phase.isTerminal }

@Composable
fun ShareWindow(snapshot: AndroidUiStateSnapshot, batch: String, preference: SharePreference,
                expand: () -> Unit, dismiss: () -> Unit, pause: (String, Boolean) -> Unit, cancel: (String) -> Unit) {
    PhoneBridgeTheme {
        val rows = snapshot.transfers.shareRows(batch)
        val own = rows.filter { it.operationId == batch }
        Box(Modifier.fillMaxSize().background(Color.Black.copy(alpha = .36f)).safeDrawingPadding(),
            contentAlignment = Alignment.Center) {
            Box(Modifier.matchParentSize().clickable(onClick = dismiss))
            Surface(Modifier.widthIn(max = 472.dp).fillMaxWidth().padding(16.dp), shape = RoundedCornerShape(24.dp)) {
                Column(Modifier.verticalScroll(rememberScrollState()).padding(18.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(snapshot.binding.peerDeviceName, style = MaterialTheme.typography.titleLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Surface(shape = RoundedCornerShape(16.dp), color = MaterialTheme.colorScheme.primaryContainer) {
                        Text(snapshot.link.queueLabel, Modifier.padding(horizontal = 10.dp, vertical = 4.dp))
                    }
                    Row {
                        TextButton(onClick = expand) { Text("展开全屏") }
                        TextButton(onClick = dismiss) { Text("后台运行") }
                    }
                    if (own.size > 1) Text("已完成 ${own.count { it.phase == TransferPhase.COMPLETED }}/${own.size}")
                    if (rows.isEmpty()) Text("暂无进行中的传输")
                    rows.forEach { tx ->
                        HorizontalDivider()
                        Text(tx.queueName, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        Text(listOf(tx.queueStatus, if (tx.measurable) "${tx.displayPercent}%" else "", tx.queueRate)
                            .filter(String::isNotEmpty).joinToString(" · "), style = MaterialTheme.typography.bodySmall)
                        if (!tx.phase.isTerminal) {
                            TransferProgressBar(tx.queueProgress, MaterialTheme.colorScheme.primary,
                                MaterialTheme.colorScheme.surfaceVariant, Modifier.fillMaxWidth().height(7.dp))
                            Row {
                                if (tx.canPause) TextButton(onClick = { pause(tx.id, !tx.userPaused) }) {
                                    Text(if (tx.userPaused) "继续" else "暂停")
                                }
                                if (tx.canCancel) TextButton(onClick = { cancel(tx.id) }) { Text("取消") }
                            }
                        }
                    }
                    HorizontalDivider()
                    Text("下次分享", style = MaterialTheme.typography.labelMedium)
                    Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        ShareOpenMode.entries.forEach { mode ->
                            FilterChip(preference.current == mode, { preference.select(mode) }, { Text(mode.title) })
                        }
                    }
                }
            }
        }
    }
}
