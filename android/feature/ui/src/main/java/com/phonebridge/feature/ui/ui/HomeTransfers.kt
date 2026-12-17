package com.phonebridge.feature.ui.ui

import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.*
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.phonebridge.feature.ui.R
import com.phonebridge.feature.ui.contracts.*
import com.phonebridge.feature.ui.ui.components.*
import com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.style.TextAlign
import kotlin.math.cos
import kotlin.math.sin

// The gateway appends new transfers. Keep running jobs visible even after newer jobs finish.
internal fun List<TransferState>.spotlight(): TransferState? =
    firstOrNull { it.phase == TransferPhase.IN_PROGRESS } ?: firstOrNull { !it.phase.isTerminal }

internal val TransferState.measurable: Boolean
    get() = !checkingPrefix && (totalBytes ?: 0L) > 0

internal fun isDialTickLit(tick: Int, fraction: Float): Boolean {
    val progress = fraction.coerceIn(0f, 1f)
    return progress > 0f && tick <= progress * 100f + 1e-3f
}

@Composable
internal fun TransferProgressBar(
    fraction: Float?,
    color: Color,
    trackColor: Color,
    modifier: Modifier = Modifier,
) {
    if (fraction == null) {
        LinearProgressIndicator(
            modifier = modifier,
            color = color,
            trackColor = trackColor,
            gapSize = 0.dp,
            strokeCap = StrokeCap.Round,
        )
    } else {
        val animated by animateFloatAsState(fraction.coerceIn(0f, 1f), tween(220), label = "transfer-bar")
        val clamped = animated.coerceIn(0f, 1f)
        Box(
            modifier = modifier
                .background(trackColor, CircleShape)
                .semantics { progressBarRangeInfo = ProgressBarRangeInfo(clamped, 0f..1f) },
        ) {
            if (clamped > 0f) {
                Box(
                    Modifier
                        .fillMaxHeight()
                        .fillMaxWidth(clamped)
                        .background(color, CircleShape),
                )
            }
        }
    }
}

internal val TransferState.shortStatus: String
    get() = when (phase) {
        TransferPhase.IN_PROGRESS -> when {
            userPaused -> "已暂停"
            checkingPrefix -> "校验中"
            bytesTransferred == totalBytes -> "等待校验"
            direction == TransferDirection.INBOUND -> "接收中"
            else -> "发送中"
        }
        TransferPhase.COMPLETED -> completedBadgeText
        TransferPhase.QUEUED -> "排队中"
        TransferPhase.PAUSED_BLUETOOTH_ONLY, TransferPhase.PAUSED_DISCONNECTED -> "已暂停"
        TransferPhase.FAILED -> if (needsReselect) "需重选文件" else "传输失败"
        TransferPhase.CANCELED -> "已取消"
    }

private val TransferState.detail: String
    get() = when {
        phase == TransferPhase.IN_PROGRESS && !userPaused && !checkingPrefix && bytesPerSecond > 0 && bytesTransferred != totalBytes ->
            formatBytes(bytesPerSecond) + "/s"
        phase == TransferPhase.COMPLETED -> formatBytes(totalBytes ?: bytesTransferred)
        measurable -> formatBytes(bytesTransferred) + " / " + formatBytes(requireNotNull(totalBytes))
        else -> "已传 " + formatBytes(bytesTransferred)
    }

@Composable
internal fun HomeTransfers(state: AndroidDerivedUiState, controller: PhoneBridgeUiController, actions: SendActions) {
    val p = LocalPhoneBridgePalette.current
    val transfers = state.snapshot.transfers
    val active = transfers.spotlight()
    val open = { controller.selectTab(AndroidNavTab.TRANSFERS) }
    val style = LocalPhoneStyle.current
    Column(Modifier.fillMaxWidth().padding(horizontal = 20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
        if (style == PhoneStyle.PULSE) {
            PulseMeter(state, active)
            val shown = active ?: transfers.lastOrNull()
            if (shown != null) TransferPreview(shown, controller, actions) else EmptyPreview(state)
            Spacer(Modifier.height(4.dp))
            PulseSendButton(state, controller, actions)
        } else {
            val paper = style == PhoneStyle.PAPER
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Text(if (paper) "收发记录" else "最近传输", Modifier.weight(1f), fontSize = 18.sp,
                    fontWeight = FontWeight.Bold, color = p.textPrimary)
                TextButton(onClick = open) { Text("全部  ›", color = p.textSecondary) }
            }
            if (transfers.isEmpty()) EmptyPreview(state)
            else if (paper) {
                val recent = transfers.takeLast(5)
                val entries = if (active == null || active in recent) recent else recent.takeLast(4) + active
                entries.forEach { tx ->
                    val sent = tx.direction == TransferDirection.OUTBOUND
                    Column(Modifier.fillMaxWidth(), horizontalAlignment = if (sent) Alignment.End else Alignment.Start) {
                        Text(if (sent) "发往电脑" else "电脑发来", color = p.textSecondary, fontSize = 12.sp)
                        Spacer(Modifier.height(5.dp))
                        TransferPreview(tx, controller, actions, Modifier.fillMaxWidth(.89f))
                    }
                }
            } else {
                val latest = (listOfNotNull(active) + transfers.asReversed().take(3)).distinctBy { it.id }.take(3)
                Surface(shape = RoundedCornerShape(26.dp), color = p.bgSurface, shadowElevation = 2.dp) {
                    Column {
                        latest.forEachIndexed { index, tx ->
                            if (index > 0) HorizontalDivider(Modifier.padding(horizontal = 16.dp), color = p.borderHairline)
                            TransferPreview(tx, controller, actions)
                        }
                    }
                }
            }
        }
    }
}

@Composable
internal fun EmptyPreview(state: AndroidDerivedUiState) {
    val p = LocalPhoneBridgePalette.current
    val paper = LocalPhoneStyle.current == PhoneStyle.PAPER
    Surface(shape = RoundedCornerShape(22.dp), color = p.bgSurface, modifier = Modifier.fillMaxWidth()) {
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            if (paper) Image(painterResource(R.drawable.pb_sunset), null, Modifier.fillMaxWidth().height(110.dp),
                contentScale = ContentScale.Crop)
            Column(Modifier.padding(18.dp), horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(6.dp)) {
                if (!paper) IconSwapArrows(p.accentText, 24.dp)
                Text("暂无传输记录", color = p.textPrimary, fontWeight = FontWeight.SemiBold)
                Text(if (state.canSendFile) "收发的文件和剪贴板会显示在这里" else state.transferGuidanceText,
                    color = p.textSecondary, fontSize = 13.sp, lineHeight = 19.sp, textAlign = TextAlign.Center)
            }
        }
    }
}

@Composable
internal fun ReceivedActions(tx: TransferState, controller: PhoneBridgeUiController) {
    if (tx.canOpenReceived) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 12.dp), horizontalArrangement = Arrangement.End) {
            TextButton({ controller.openReceivedFile(tx.id) }) { Text("打开文件") }
            TextButton({ controller.openReceivedFolder(tx.id) }) { Text("跳转存储位置") }
        }
    }
}

@Composable
internal fun TransferPreview(tx: TransferState, controller: PhoneBridgeUiController, actions: SendActions, modifier: Modifier = Modifier.fillMaxWidth()) {
    val p = LocalPhoneBridgePalette.current
    val paper = LocalPhoneStyle.current == PhoneStyle.PAPER
    var details by androidx.compose.runtime.saveable.rememberSaveable(tx.id) { mutableStateOf(false) }
    if (details) ActionSheet(dismiss = { details = false }) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(20.dp), verticalArrangement = Arrangement.spacedBy(15.dp)) {
            Text(tx.directionLabel + " · " + tx.shortStatus, color = p.accentText)
            Text(tx.displayName, color = p.textPrimary, fontSize = 21.sp, fontWeight = FontWeight.Bold)
            TransferItemRow(tx, { controller.cancelTransfer(tx.id) },
                { details = false; controller.deleteTransferRecord(tx.id) }, { details = false; actions.files() })
            ReceivedActions(tx, controller)
            if (tx.canPause) Button(onClick = { controller.togglePause(tx) }, modifier = Modifier.fillMaxWidth()) {
                Text(if (tx.userPaused) "继续传输" else "暂停传输")
            }
            TextButton(onClick = { details = false }) { Text("完成") }
        }
    }
    val active = tx.phase == TransferPhase.IN_PROGRESS
    val tint = when {
        tx.phase == TransferPhase.FAILED -> p.errorFg
        tx.isClipboard -> p.successFg
        tx.displayName.endsWith(".pdf", true) -> Color(0xFFE76955)
        else -> p.accentText
    }
    val shape = if (paper) RoundedCornerShape(
        topStart = if (tx.direction == TransferDirection.INBOUND) 3.dp else 18.dp,
        topEnd = if (tx.direction == TransferDirection.OUTBOUND) 3.dp else 18.dp,
        bottomEnd = 18.dp, bottomStart = 18.dp
    ) else RoundedCornerShape(22.dp)
    Surface(modifier, shape = shape, color = p.bgSurface, shadowElevation = if (paper) 2.dp else 0.dp) {
        Row(Modifier.clickable(role = Role.Button, onClickLabel = "传输详情", onClick = { details = true }).padding(14.dp),
            verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            Box(Modifier.size(45.dp).background(tint.copy(.12f), RoundedCornerShape(14.dp)), contentAlignment = Alignment.Center) {
                if (tx.isClipboard) IconClipboard(tint, 22.dp) else IconDocument(tint, 22.dp)
            }
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(tx.displayName, fontSize = 15.sp, fontWeight = FontWeight.Bold,
                    maxLines = 2, overflow = TextOverflow.Ellipsis, color = p.textPrimary)
                Text(tx.shortStatus + (if (tx.canPause && tx.measurable) " " + tx.displayPercent + "%" else "") + " · " + tx.detail, fontSize = 12.sp, lineHeight = 17.sp,
                    color = if (tx.phase == TransferPhase.FAILED) p.errorFg else p.textSecondary)
                if (active) {
                    val track = Modifier.fillMaxWidth().height(5.dp).clip(CircleShape)
                    key(tx.id) {
                        TransferProgressBar(
                            fraction = if (tx.measurable) tx.progressFraction else null,
                            color = p.accentText,
                            trackColor = p.borderHairline,
                            modifier = track,
                        )
                    }
                }
            }
            if (tx.canPause) {
                IconButton(onClick = { controller.togglePause(tx) }, modifier = Modifier.background(tint.copy(.12f), CircleShape)) {
                    Text(if (tx.userPaused) "▶" else "Ⅱ", color = tint, fontWeight = FontWeight.Bold,
                        modifier = Modifier.semantics { contentDescription = if (tx.userPaused) "继续传输" else "暂停传输" })
                }
            } else Text(if (active && tx.measurable) tx.displayPercent.toString() + "%" else "›",
                fontSize = if (active && tx.measurable) 13.sp else 24.sp, color = p.accentText)
        }
    }
}

@Composable
private fun PulseMeter(state: AndroidDerivedUiState, tx: TransferState?) {
    val p = LocalPhoneBridgePalette.current
    val percent = tx?.takeIf { it.measurable }?.displayPercent
    val value = when {
        percent != null -> percent.toString() + "%"
        tx != null -> "···"
        state.canSendFile -> "已就绪"
        else -> "待连接"
    }
    BoxWithConstraints(Modifier.fillMaxWidth(), contentAlignment = Alignment.Center) {
        val compact = maxWidth < 294.dp || LocalDensity.current.fontScale > 1.25f
        val diameter = maxWidth.coerceAtMost(286.dp)
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            Box(Modifier.size(diameter), contentAlignment = Alignment.Center) {
                val dialProgress by key(tx?.id) {
                    animateFloatAsState(
                        if (percent != null) tx.progressFraction else 0f, tween(240), label = "transfer-progress"
                    )
                }
                val showMarker = (tx != null && !tx.phase.isTerminal) || dialProgress > 0f
                PulseDial(dialProgress, Modifier.fillMaxSize(), showMarker = showMarker)
                Column(Modifier.fillMaxWidth(.68f), horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    if (!compact) Text(tx?.shortStatus ?: "传输状态", color = p.accentText, fontSize = 14.sp)
                    Text(value, color = p.textPrimary, fontSize = if (compact) 22.sp else if (percent == null) 32.sp else 54.sp,
                        lineHeight = if (compact) 30.sp else 62.sp, fontWeight = FontWeight.Bold, textAlign = TextAlign.Center)
                    if (!compact && tx != null) Text(tx.detail, color = p.textSecondary, fontSize = 14.sp, textAlign = TextAlign.Center)
                }
                if (!compact) Box(Modifier.align(Alignment.BottomCenter).padding(bottom = 9.dp)) { LinkLabel(state) }
            }
            if (compact) LinkLabel(state)
        }
    }
}

@Composable
internal fun PulseDial(fraction: Float, modifier: Modifier, showMarker: Boolean = fraction > 0f) {
    val accent = PhoneStyle.PULSE.palette.accentText
    Canvas(modifier) {
        val r = size.minDimension / 2
        val start = 138.6f
        val sweep = 262.8f
        val progress = fraction.coerceIn(0f, 1f)
        fun point(degrees: Float, radius: Float): Offset {
            val angle = Math.toRadians(degrees.toDouble())
            return center + Offset(cos(angle).toFloat(), sin(angle).toFloat()) * (radius*r)
        }
        drawCircle(Brush.radialGradient(listOf(Color(0xFF18171A), Color(0xFF241E18), Color.Transparent), radius = r))
        for (tick in 0..100) {
            val angle = start + sweep*tick/100
            val lit = isDialTickLit(tick, progress)
            val end = point(angle, if (tick % 5 == 0) .96f else .91f)
            val base = point(angle, .78f)
            if (lit) drawLine(accent.copy(.14f), base, end, .044f*r, StrokeCap.Round)
            drawLine(if (lit) accent else Color(0xFF514940), base, end, .018f*r, StrokeCap.Round)
        }
        val origin = center - Offset(.73f*r,.73f*r)
        val box = Size(1.46f*r,1.46f*r)
        drawArc(Color(0xFF393530), start, sweep, false, origin, box, style = Stroke(.009f*r))
        if (progress > 0f) {
            drawArc(accent, start, sweep*progress, false, origin, box, style = Stroke(.009f*r))
        }
        if (showMarker) {
            val marker = point(start + sweep*progress, .73f)
            drawCircle(accent.copy(.2f), .065f*r, marker)
            drawCircle(accent, .032f*r, marker)
        }
    }
}
