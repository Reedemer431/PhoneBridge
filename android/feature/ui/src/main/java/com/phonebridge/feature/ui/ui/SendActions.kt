package com.phonebridge.feature.ui.ui

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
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
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.phonebridge.feature.ui.contracts.BindingPhase
import com.phonebridge.feature.ui.ui.components.*
import com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.text.style.TextAlign

internal class SendActions(val files: () -> Unit, val media: () -> Unit, val clipboard: () -> Unit)

@Composable
private fun PhotoIcon(tint: Color) {
    Canvas(Modifier.size(24.dp)) {
        val u = size.width / 24
        drawRoundRect(tint, Offset(2*u,2*u), Size(20*u,20*u), CornerRadius(4*u), style = Stroke(2*u))
        drawCircle(tint, 2*u, Offset(8*u,8*u), style = Stroke(1.7f*u))
        drawLine(tint, Offset(5*u,21*u), Offset(16*u,10*u), 2*u, StrokeCap.Round)
        drawLine(tint, Offset(16*u,10*u), Offset(22*u,16*u), 2*u, StrokeCap.Round)
    }
}

@Composable
internal fun SendTiles(state: AndroidDerivedUiState, actions: SendActions) {
    val p = LocalPhoneBridgePalette.current
    Surface(shape = RoundedCornerShape(28.dp), color = p.bgSurface, shadowElevation = 4.dp) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 6.dp, vertical = 12.dp)) {
            SendTile("照片和视频", Color(0xFF7953EB), state.canSendFile, actions.media) { PhotoIcon(Color.White) }
            SendTile("发送文件", Color(0xFF1269E9), state.canSendFile, actions.files) { IconSendFile(Color.White, 24.dp) }
            SendTile("剪贴板", Color(0xFF009C90), state.canSendClipboard, actions.clipboard) { IconClipboard(Color.White, 24.dp) }
        }
    }
}

@Composable
private fun RowScope.SendTile(label: String, color: Color, enabled: Boolean, send: () -> Unit, icon: @Composable () -> Unit) {
    Column(
        Modifier.weight(1f).clip(RoundedCornerShape(18.dp)).clickable(enabled, role = Role.Button, onClick = send)
            .alpha(if (enabled) 1f else .55f).padding(vertical = 6.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        val fill = Brush.linearGradient(listOf(androidx.compose.ui.graphics.lerp(color, Color.White, .35f), color))
        Box(Modifier.size(52.dp).background(fill, RoundedCornerShape(17.dp)), contentAlignment = Alignment.Center) { icon() }
        Text(label, color = LocalPhoneBridgePalette.current.textPrimary, fontSize = 13.sp, lineHeight = 18.sp,
            fontWeight = FontWeight.SemiBold, textAlign = TextAlign.Center)
    }
}

@Composable
internal fun PaperComposer(state: AndroidDerivedUiState, controller: PhoneBridgeUiController, actions: SendActions) {
    val p = LocalPhoneBridgePalette.current
    var expanded by remember { mutableStateOf(false) }
    if (expanded) SendSheet(state, actions) { expanded = false }
    Surface(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 6.dp), shape = RoundedCornerShape(21.dp),
        color = p.bgSurface, border = BorderStroke(1.dp, p.borderHairline), shadowElevation = 2.dp) {
        Row(Modifier.padding(5.dp), verticalAlignment = Alignment.CenterVertically) {
            if (!state.canSendFile) {
                TextButton(onClick = { controller.selectTab(AndroidNavTab.PAIRING) }, modifier = Modifier.fillMaxWidth()) {
                    Text(if (state.snapshot.binding.phase == BindingPhase.BOUND) "查看设备连接" else "配对电脑后开始发送")
                }
            } else {
                IconButton(onClick = actions.files, modifier = Modifier.semantics { contentDescription = "发送文件" }) {
                    IconSendFile(p.textPrimary, 22.dp)
                }
                IconButton(onClick = actions.media, modifier = Modifier.semantics { contentDescription = "照片和视频" }) {
                    PhotoIcon(p.textPrimary)
                }
                VerticalDivider(Modifier.height(32.dp), color = p.borderHairline)
                TextButton(onClick = actions.clipboard, enabled = state.canSendClipboard, modifier = Modifier.weight(1f),
                    contentPadding = PaddingValues(horizontal = 4.dp)) {
                    IconClipboard(p.textPrimary, 18.dp)
                    Spacer(Modifier.width(4.dp))
                    Text("发剪贴板", fontSize = 14.sp, color = p.textPrimary)
                }
                FilledIconButton(onClick = { expanded = true }, shape = RoundedCornerShape(14.dp),
                    modifier = Modifier.semantics { contentDescription = "更多发送选项" }) { Text("+", fontSize = 22.sp) }
            }
        }
    }
}

@Composable
internal fun PulseSendButton(state: AndroidDerivedUiState, controller: PhoneBridgeUiController, actions: SendActions) {
    var expanded by remember { mutableStateOf(false) }
    if (expanded) SendSheet(state, actions) { expanded = false }
    Button(
        onClick = { if (state.canSendFile) expanded = true else controller.selectTab(AndroidNavTab.PAIRING) },
        modifier = Modifier.fillMaxWidth().heightIn(min = 58.dp)
    ) {
        Text(when {
            state.canSendFile -> "↑  发送到电脑"
            state.snapshot.binding.phase == BindingPhase.BOUND -> "查看设备连接"
            else -> "配对电脑"
        }, fontWeight = FontWeight.Bold, fontSize = 17.sp)
    }
}

@OptIn(ExperimentalMaterial3Api::class)
internal fun confirmSheetChange(target: SheetValue, dismiss: () -> Unit): Boolean {
    if (target != SheetValue.Hidden) return true
    // Remove the modal window now. Waiting for hide() would let the scrim eat the next tap.
    dismiss()
    return false
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
internal fun ActionSheet(dismiss: () -> Unit, content: @Composable ColumnScope.() -> Unit) {
    val latestDismiss by rememberUpdatedState(dismiss)
    val sheetState = rememberModalBottomSheetState(
        skipPartiallyExpanded = true,
        confirmValueChange = remember { { target -> confirmSheetChange(target, latestDismiss) } }
    )
    ModalBottomSheet(
        sheetState = sheetState,
        onDismissRequest = dismiss,
        properties = ModalBottomSheetProperties(shouldDismissOnBackPress = false),
        containerColor = LocalPhoneBridgePalette.current.bgSurface
    ) {
        BackHandler(onBack = dismiss)
        content()
    }
}

@Composable
internal fun SendSheet(state: AndroidDerivedUiState, actions: SendActions, dismiss: () -> Unit) {
    ActionSheet(dismiss) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 12.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text("发送到电脑", fontSize = 20.sp, fontWeight = FontWeight.Bold)
            Text(state.transferGuidanceText, color = LocalPhoneBridgePalette.current.textSecondary, fontSize = 13.sp)
            SendTiles(state, SendActions(
                files = { dismiss(); actions.files() },
                media = { dismiss(); actions.media() },
                clipboard = { dismiss(); actions.clipboard() }
            ))
            Spacer(Modifier.height(10.dp))
        }
    }
}
