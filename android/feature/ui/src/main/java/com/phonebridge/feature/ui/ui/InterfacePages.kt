package com.phonebridge.feature.ui.ui

import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.runtime.saveable.rememberSaveable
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
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.style.TextAlign
import kotlin.math.cos
import kotlin.math.sin


internal enum class Panel(val title: String) {
    PAIR("配对与设备管理"), PERMISSIONS("权限管理"), FILTERS("应用与转发记录"), AUDIO("电脑音频"), TEST("测试通知")
}

@Composable
private fun Group(content: @Composable ColumnScope.() -> Unit) {
    val p = LocalPhoneBridgePalette.current
    Surface(color = p.bgSurface, shape = RoundedCornerShape(if (LocalPhoneStyle.current == PhoneStyle.PAPER) 14.dp else 24.dp)) {
        Column(Modifier.fillMaxWidth().padding(horizontal = 14.dp), content = content)
    }
}

@Composable
private fun Rule() = HorizontalDivider(color = LocalPhoneBridgePalette.current.borderHairline)

@Composable
private fun Line(title: String, note: String = "", symbol: (@Composable () -> Unit)? = null,
                 click: (() -> Unit)? = null, tail: (@Composable () -> Unit)? = null) {
    val p = LocalPhoneBridgePalette.current
    Row(Modifier.fillMaxWidth().then(if (click == null) Modifier else Modifier.clickable(role = Role.Button, onClick = click))
        .heightIn(min = 62.dp).padding(vertical = 7.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(11.dp)) {
        symbol?.invoke()
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(3.dp)) {
            Text(title, color = p.textPrimary, fontWeight = FontWeight.SemiBold, fontSize = 15.sp, lineHeight = 20.sp,
                maxLines = 2, overflow = TextOverflow.Ellipsis)
            if (note.isNotBlank()) Text(note, color = p.textSecondary, fontSize = 12.sp, lineHeight = 17.sp)
        }
        tail?.invoke()
        if (click != null) Text("›", color = p.textSecondary, fontSize = 22.sp)
    }
}

@Composable
private fun Heading(title: String, action: String, click: () -> Unit) {
    val p = LocalPhoneBridgePalette.current
    Row(verticalAlignment = Alignment.CenterVertically) {
        Text(title, Modifier.weight(1f), fontWeight = FontWeight.Bold, fontSize = 24.sp, color = p.textPrimary)
        TextButton(onClick = click) { Text(action, color = p.accentText) }
    }
}

@Composable
internal fun Hub(currentVersion: String, state: AndroidDerivedUiState, controller: PhoneBridgeUiController, open: (Panel) -> Unit,
                 direct: () -> Unit, selectStyle: (PhoneStyle) -> Unit, boot: Boolean, changeBoot: ((Boolean) -> Unit)?,
                 guide: (() -> Unit)?, setup: (() -> Unit)?, renameComputer: () -> Unit,
                 openSystemPermission: (String) -> Unit) {
    val p = LocalPhoneBridgePalette.current
    val snap = state.snapshot
    val bound = snap.binding.phase == BindingPhase.BOUND
    val preferences = snap.android
    val isDevice = state.selectedTab == AndroidNavTab.PAIRING
    val isSettings = state.selectedTab == AndroidNavTab.PERMISSIONS
    var updates by remember(isSettings) { mutableStateOf(false) }
    if (updates) UpdateSheet(currentVersion) { updates = false }
    val wifi: @Composable () -> Unit = {
        Line("无线直连", symbol = { IconChannelLan(p.accentText, 19.dp) }, click = direct) {
            Text(if (state.showWifiDirectCard) state.wifiDirectPhaseBadgeText else "未开启",
                color = p.textSecondary, fontSize = 12.sp)
        }
    }
    LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(19.dp, 10.dp, 19.dp, 24.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)) {
        if (!isSettings) item {
            if (isDevice) Heading("我的电脑", "＋ 配对") { controller.requestStartQrPairing() }
            else Heading("通知转发", "测试通知") { open(Panel.TEST) }
        }
        if (state.hasContextualBanners) item { ContextualBanners(state, controller::dismissOperationFeedback, Modifier) }
        when {
            isSettings -> {
                item { StyleSelector(selectStyle) }
                item { LocationRow() }
                item { Group {
                    Line("配对与设备", symbol = { IconQrFrame(p.accentText, 19.dp) }, click = { controller.selectTab(AndroidNavTab.PAIRING) })
                    Rule()
                    Line("通知转发", symbol = { IconBell(p.accentText, 19.dp) }, click = { controller.selectTab(AndroidNavTab.NOTIFICATIONS) })
                    Rule()
                    wifi()
                } }
                item { Text("连接偏好", color = p.textSecondary, fontSize = 14.sp) }
                item { Group {
                    if (changeBoot != null) {
                        Line("开机后自动连接") { Switch(boot, changeBoot, colors = phoneBridgeSwitchColors()) }
                        Rule()
                    }
                    Line("蓝牙连接", "优先同步通知，也可在没有高速连接时传输文件与剪贴板") {
                        Switch(preferences.bluetoothBackup, { controller.setBluetoothBackup(it) }, colors = phoneBridgeSwitchColors())
                    }
                    LocalSharePreference.current?.let { pref ->
                        var choosing by remember { mutableStateOf(false) }
                        Rule()
                        Line("系统分享后打开方式", "${pref.current.title} · ${pref.current.note}", click = { choosing = true })
                        if (choosing) ActionSheet({ choosing = false }) {
                            ShareOpenMode.entries.forEach { mode ->
                                Line(mode.title, mode.note, click = {
                                    pref.select(mode)
                                    choosing = false
                                }) { if (pref.current == mode) Text("已选") }
                            }
                        }
                    }
                    LocalDropCapsule.current?.let { capsule ->
                        Rule()
                        Line(
                            "顶部灵动投递胶囊（全局拖拽直达）",
                            when {
                                capsule.enabled && capsule.overlayGranted -> "已开启 · 跨应用拖拽图文到顶部松手直发电脑"
                                capsule.overlayGranted -> "仅已绑定且连接服务运行时挂载 1×1 透明探针，拖出内容即展开"
                                else -> "跨应用全局拖拽直达电脑，开启需授予悬浮窗权限"
                            },
                        ) {
                            Switch(
                                checked = capsule.enabled && capsule.overlayGranted,
                                onCheckedChange = capsule.onToggle,
                                colors = phoneBridgeSwitchColors(),
                            )
                        }
                    }
                } }
                item { Group {
                    Line("权限管理", symbol = { IconShieldCheck(p.accentText, 19.dp) }, click = { open(Panel.PERMISSIONS) })
                    if (setup != null) { Rule(); Line("首次使用引导", click = setup) }
                    if (guide != null) { Rule(); Line("使用说明", click = guide) }
                    if (currentVersion.isNotBlank()) {
                        Rule()
                        Line("检查更新", "当前版本 $currentVersion · 点击查询 GitHub 最新正式版",
                            click = { updates = true })
                    }
                } }
            }
            isDevice -> {
                item { Group {
                    if (bound) {
                        Line(snap.binding.peerDeviceName, state.manualConnectionStatusLabel, click = renameComputer) {
                            Text("修改名称", color = p.accentText, fontSize = 14.sp)
                        }
                    } else {
                        Line("配对一台电脑", "扫码或输入 8 位配对码",
                            { IconQrFrame(p.accentText, 24.dp) }, { open(Panel.PAIR) })
                    }
                } }
                item { Text("连接方式", color = p.textSecondary, fontSize = 14.sp) }
                item { Group {
                    Line("局域网", symbol = { IconWifi(p.accentText, 19.dp) }) {
                        Text(if (snap.link.mode == LinkMode.LAN_FULL && !snap.link.isDirectReady) "使用中" else "未使用",
                            color = p.textSecondary, fontSize = 12.sp)
                    }
                    Rule()
                    wifi()
                    Rule()
                    Line("蓝牙", symbol = { IconBluetooth(p.accentText, 19.dp) }, click = { open(Panel.PAIR) }) {
                        Text(when {
                            snap.link.mode == LinkMode.BLUETOOTH_ONLY -> "使用中"
                            snap.link.bluetoothStandbyReady -> "通知通道已连接"
                            !preferences.bluetoothBackup -> "已关闭"
                            snap.binding.bluetoothPaired -> "已配对"
                            else -> "未配对"
                        }, color = p.textSecondary, fontSize = 12.sp)
                    }
                } }
                item { Button(onClick = { if (bound) controller.toggleManualConnection() else controller.requestStartQrPairing() },
                    enabled = !bound || state.canToggleManualConnection, modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
                    Text(if (bound) state.manualConnectionActionLabel else "扫码配对")
                } }
                item { Group {
                    if (snap.audio != null) { Line("电脑音频", click = { open(Panel.AUDIO) }); Rule() }
                    Line(if (bound) "设备管理" else "手输配对码", click = {
                        if (bound) open(Panel.PAIR) else controller.requestStartManualPairing()
                    })
                } }
            }
            else -> {
                val granted = snap.permissions.isGranted(PermissionKey.NOTIFICATION_ACCESS)
                item { Group {
                    Line("同步到电脑", if (granted) "通知使用权已开启" else "需要通知使用权", { IconBell(p.accentText, 20.dp) }) {
                        Switch(preferences.notificationForwarding, { controller.setForwarding(it) }, colors = phoneBridgeSwitchColors())
                    }
                    if (!granted) {
                        Rule()
                        Box(Modifier.padding(vertical = 12.dp)) {
                            NotificationAccessActions(
                                openAccess = { openSystemPermission(PermissionKey.NOTIFICATION_ACCESS.name) },
                                openAppInfo = { openSystemPermission("app_details") },
                                openAppList = { openSystemPermission("app_list") },
                            )
                        }
                    }
                    Rule()
                    Line("手机使用中暂停弹窗", "亮屏解锁时，电脑不弹出消息") {
                        Switch(preferences.suppressWhenPhoneUnlocked, { controller.setSuppressWhenScreenUnlocked(it) },
                            colors = phoneBridgeSwitchColors())
                    }
                } }
                item { Row(verticalAlignment = Alignment.CenterVertically) {
                    Text("允许转发的应用", Modifier.weight(1f), color = p.textSecondary, fontSize = 14.sp)
                    TextButton(onClick = { open(Panel.FILTERS) }) { Text("筛选与记录  ›") }
                } }
                item { Group {
                    val apps = preferences.appFilters
                    if (apps.isEmpty()) Line("暂无应用来源", "开启通知使用权后会自动列出应用")
                    apps.take(6).forEachIndexed { index, app ->
                        if (index > 0) Rule()
                        Line(app.displayName, symbol = { IconBell(if (app.enabled) p.accentText else p.textMuted, 20.dp) }) {
                            Switch(app.enabled, { controller.toggleAppFilter(app.packageName, it) }, colors = phoneBridgeSwitchColors())
                        }
                    }
                    if (apps.size > 6) { Rule(); Line("所有应用（" + apps.size + "）", click = { open(Panel.FILTERS) }) }
                } }
            }
        }
    }
}

@Composable
private fun LocationRow() {
    val location = LocalReceiveLocation.current ?: return
    var settings by rememberSaveable { mutableStateOf(false) }
    Group { Line("文件保存位置", location.label, click = { settings = true }) }
    if (settings) ActionSheet(dismiss = { settings = false }) {
        Column(Modifier.fillMaxWidth().padding(20.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text("文件保存位置", fontWeight = FontWeight.Bold, fontSize = 20.sp)
            Text(location.label)
            Text("只影响新接收的文件。暂停和续传任务继续使用原目录。", fontSize = 13.sp)
            Button({ settings = false; location.choose() }, Modifier.fillMaxWidth()) { Text("更改目录") }
            TextButton({ settings = false; location.reset() }) { Text("恢复默认位置（下载/PhoneBridge）") }
        }
    }
}

data class ReceiveLocationActions(val label: String, val choose: () -> Unit, val reset: () -> Unit)
val LocalReceiveLocation = staticCompositionLocalOf<ReceiveLocationActions?> { null }

data class DropCapsuleActions(val enabled: Boolean, val overlayGranted: Boolean, val onToggle: (Boolean) -> Unit)
val LocalDropCapsule = staticCompositionLocalOf<DropCapsuleActions?> { null }

@Composable
internal fun TransferTimeline(state: AndroidDerivedUiState, controller: PhoneBridgeUiController, actions: SendActions) {
    val p = LocalPhoneBridgePalette.current
    var filter by rememberSaveable { mutableStateOf<TransferDirection?>(null) }
    var send by rememberSaveable { mutableStateOf(false) }
    if (send) SendSheet(state, actions) { send = false }
    val tasks = state.snapshot.transfers.asReversed().filter { filter == null || it.direction == filter }
        .sortedBy { it.phase.isTerminal }
    Column(Modifier.fillMaxSize().padding(horizontal = 19.dp), verticalArrangement = Arrangement.spacedBy(14.dp)) {
        Heading("传输记录", "＋ 发送") { send = true }
        LocationRow()
        Row(Modifier.fillMaxWidth().background(p.bgWell, RoundedCornerShape(16.dp)).padding(4.dp)) {
            listOf(null to "全部", TransferDirection.OUTBOUND to "已发出", TransferDirection.INBOUND to "已收到")
                .forEach { (key, title) ->
                    val selected = key == filter
                    val shape = RoundedCornerShape(13.dp)
                    Text(title, Modifier.weight(1f).clip(shape).background(if (selected) p.bgSurface else Color.Transparent)
                        .clickable(role = Role.Tab) { filter = key }.padding(vertical = 10.dp),
                        textAlign = TextAlign.Center, color = if (selected) p.textPrimary else p.textSecondary,
                        fontSize = 14.sp, fontWeight = if (selected) FontWeight.Bold else FontWeight.Normal)
                }
        }
        key(filter) {
            LazyColumn(Modifier.weight(1f)) {
                if (state.hasContextualBanners) item {
                    ContextualBanners(state, controller::dismissOperationFeedback, Modifier.padding(bottom = 12.dp))
                }
                if (tasks.isEmpty()) item { EmptyPreview(state) }
                itemsIndexed(tasks, key = { _, tx -> tx.id }) { index, tx ->
                    val shape = transferRowShape(index, tasks.lastIndex)
                    Column(Modifier.animateItem().clip(shape).background(p.bgSurface)) {
                        if (index > 0) HorizontalDivider(Modifier.padding(horizontal = 14.dp), color = p.borderHairline)
                        TransferPreview(tx, controller, actions)
                        ReceivedActions(tx, controller)
                    }
                }
            }
        }
    }
}

internal fun transferRowShape(index: Int, lastIndex: Int): RoundedCornerShape {
    val top = if (index == 0) 24.dp else 0.dp
    val bottom = if (index == lastIndex) 24.dp else 0.dp
    return RoundedCornerShape(topStart = top, topEnd = top, bottomStart = bottom, bottomEnd = bottom)
}
