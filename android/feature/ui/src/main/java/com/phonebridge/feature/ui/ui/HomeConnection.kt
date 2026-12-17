package com.phonebridge.feature.ui.ui

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.Role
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
import androidx.compose.ui.platform.LocalDensity

@Composable
internal fun HomeHeader(state: AndroidDerivedUiState, controller: PhoneBridgeUiController, actions: SendActions, openDirect: () -> Unit) {
    val style = LocalPhoneStyle.current
    val p = LocalPhoneBridgePalette.current
    val openDevice = { controller.selectTab(AndroidNavTab.PAIRING) }

    Box(Modifier.fillMaxWidth()) {
        if (style == PhoneStyle.BAY) {
            Box(Modifier.matchParentSize()) {
                Image(painterResource(R.drawable.pb_coast), null, Modifier.fillMaxSize(), contentScale = ContentScale.FillBounds)
                Box(Modifier.fillMaxSize().background(Brush.verticalGradient(
                    0.55f to Color.Transparent, 0.89f to p.bgCanvas)))
                Box(Modifier.fillMaxSize().background(Brush.horizontalGradient(
                    0f to p.bgCanvas.copy(.78f), 0.44f to p.bgCanvas.copy(.46f), 0.70f to Color.Transparent)))
            }
        }
        Column {
            PageHeader(AndroidNavTab.DASHBOARD, controller)
            Column(Modifier.padding(horizontal = 20.dp)) {
                when (style) {
                    PhoneStyle.BAY -> {
                        Spacer(Modifier.height(12.dp))
                        Column(Modifier.fillMaxWidth(.68f).clip(RoundedCornerShape(14.dp))
                            .clickable(role = Role.Button, onClick = openDevice).padding(4.dp),
                            verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Row(Modifier.background(Color.White.copy(.82f), CircleShape).padding(horizontal = 11.dp, vertical = 5.dp),
                                verticalAlignment = Alignment.CenterVertically) {
                                StatusDot(state.canSendFile)
                                Text(state.connectionTitle, color = if (state.canSendFile) p.successFg else p.textSecondary,
                                    fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
                            }
                            DeviceName(state, 28)
                            LinkLabel(state)
                        }
                        Spacer(Modifier.height(12.dp))
                        DirectButton(state, openDirect)
                        Spacer(Modifier.height(26.dp))
                        SendTiles(state, actions)
                    }
                    PhoneStyle.PULSE, PhoneStyle.PAPER -> {
                        val paper = style == PhoneStyle.PAPER
                        if (paper) HorizontalDivider(color = p.borderHairline)
                        Spacer(Modifier.height(10.dp))
                        val shape = RoundedCornerShape(32.dp)
                        val shell = if (paper) Modifier else Modifier.clip(shape).background(Color.Black)
                            .border(1.dp, p.borderHairline, shape).padding(5.dp)
                        BoxWithConstraints(Modifier.fillMaxWidth().then(shell)) {
                            val device: @Composable (Modifier) -> Unit = { modifier ->
                                Column(modifier.clip(RoundedCornerShape(14.dp)).clickable(role = Role.Button, onClick = openDevice)
                                    .heightIn(min = 48.dp).padding(horizontal = if (paper) 0.dp else 12.dp),
                                    verticalArrangement = Arrangement.Center) {
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        if (!paper) StatusDot(state.canSendFile)
                                        DeviceName(state, if (paper) 21 else 15)
                                    }
                                    if (paper) LinkLabel(state)
                                }
                            }
                            if (maxWidth < 254.dp || LocalDensity.current.fontScale > 1.3f) {
                                Column(Modifier.padding(horizontal = 12.dp, vertical = 6.dp)) {
                                    device(Modifier.fillMaxWidth())
                                    DirectButton(state, openDirect)
                                }
                            } else {
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    device(Modifier.weight(1f))
                                    DirectButton(state, openDirect)
                                }
                            }
                        }
                        if (paper) {
                            Spacer(Modifier.height(12.dp))
                            HorizontalDivider(color = p.borderHairline)
                        }
                    }
                }
            }
        }
    }
}

private val AndroidDerivedUiState.connectionTitle: String
    get() = when {
        snapshot.binding.phase != BindingPhase.BOUND -> "待配对"
        canSendFile -> "已连接"
        else -> "未连接"
    }

@Composable
private fun StatusDot(online: Boolean) {
    val p = LocalPhoneBridgePalette.current
    Box(Modifier.size(8.dp).background(if (online) p.successFg else p.textMuted, CircleShape))
    Spacer(Modifier.width(7.dp))
}

@Composable
private fun DeviceName(state: AndroidDerivedUiState, size: Int) {
    val p = LocalPhoneBridgePalette.current
    val bound = state.snapshot.binding.phase == BindingPhase.BOUND
    Row(verticalAlignment = Alignment.CenterVertically) {
        Text(if (bound) state.snapshot.binding.peerDeviceName.ifBlank { "我的电脑" } else "配对电脑",
            Modifier.weight(1f, fill = false), fontSize = size.sp, lineHeight = (size + 6).sp, fontWeight = FontWeight.Bold,
            maxLines = 1, overflow = TextOverflow.Ellipsis, color = p.textPrimary)
        Spacer(Modifier.width(6.dp))
        IconChevronDown(p.textPrimary, 15.dp)
    }
}

@Composable
internal fun LinkLabel(state: AndroidDerivedUiState) {
    val p = LocalPhoneBridgePalette.current
    val link = state.snapshot.link
    val label = when {
        state.snapshot.binding.phase != BindingPhase.BOUND -> "点击配对电脑"
        !state.snapshot.hostConnected -> "服务未连接"
        !state.snapshot.binding.protocolCompatible -> "版本不兼容"
        link.isDirectReady -> if (link.bluetoothStandbyReady) "直连传输 · 蓝牙通知" else "无线直连"
        link.mode == LinkMode.BLUETOOTH_ONLY -> "蓝牙"
        link.mode == LinkMode.LAN_FULL -> if (link.bluetoothStandbyReady && link.supportsLanTransfer) "局域网传输 · 蓝牙通知" else "局域网"
        else -> state.manualConnectionStatusLabel
    }
    Row(verticalAlignment = Alignment.CenterVertically) {
        if (link.mode == LinkMode.BLUETOOTH_ONLY) IconBluetooth(p.textSecondary, 16.dp) else IconWifi(p.textSecondary, 16.dp)
        Spacer(Modifier.width(6.dp))
        Text(label, color = p.textSecondary, fontSize = 13.sp, lineHeight = 18.sp)
    }
}

@Composable
private fun DirectButton(state: AndroidDerivedUiState, onClick: () -> Unit) {
    val p = LocalPhoneBridgePalette.current
    val paper = LocalPhoneStyle.current == PhoneStyle.PAPER
    val shape = RoundedCornerShape(if (paper) 12.dp else 28.dp)
    Row(
        Modifier.clip(shape).background(if (paper) p.bgSurface else if (p.isDark) p.accentSoftBg else Color.White.copy(.9f))
            .border(1.dp, if (paper) p.accentBorder else Color.Transparent, shape)
            .clickable(role = Role.Button, onClick = onClick).heightIn(min = 48.dp).padding(horizontal = 14.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        IconChannelLan(p.accentText, 17.dp)
        Spacer(Modifier.width(7.dp))
        Text(when {
            state.snapshot.link.isDirectReady -> "直连已开启"
            state.snapshot.link.direct?.isInFlight == true -> "直连中"
            else -> "无线直连"
        }, color = p.accentText, fontSize = 14.sp, fontWeight = FontWeight.Medium)
    }
}

@Composable
internal fun DirectDialog(state: AndroidDerivedUiState, controller: PhoneBridgeUiController, openPermission: (String) -> Unit, dismiss: () -> Unit) {
    val paired = state.snapshot.binding.phase == BindingPhase.BOUND
    AlertDialog(
        onDismissRequest = dismiss,
        title = { Text("无线直连", fontWeight = FontWeight.Bold) },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                LinkLabel(state)
                if (state.showWifiDirectCard) {
                    Text(state.wifiDirectPhaseBadgeText, color = MaterialTheme.colorScheme.primary)
                    Text(state.wifiDirectStatusText)
                } else {
                    Text(if (!paired) "先配对一台电脑，再开启无线直连。" else "当前连接暂不支持无线直连，请检查两端版本和设备连接。")
                }
            }
        },
        confirmButton = {
            when {
                paired && state.canToggleManualConnection && !state.isManualConnectionEnabled -> 
                    Button(onClick = { controller.toggleManualConnection() }) { Text(state.manualConnectionActionLabel) }
                !state.showWifiDirectCard -> Button(onClick = { dismiss(); controller.selectTab(AndroidNavTab.PAIRING) }) {
                    Text(if (paired) "查看设备" else "配对电脑")
                }
                state.showWifiDirectPermissionAction -> Button(onClick = {
                    dismiss()
                    openPermission(PermissionKey.BLUETOOTH_NEARBY.name)
                }) { Text("去授权") }
                state.canTriggerWifiDirectAction -> Button(onClick = { controller.triggerWifiDirectPrimaryAction() }) {
                    Text(state.wifiDirectActionButtonText)
                }
            }
        },
        dismissButton = { TextButton(onClick = dismiss) { Text("关闭") } }
    )
}
