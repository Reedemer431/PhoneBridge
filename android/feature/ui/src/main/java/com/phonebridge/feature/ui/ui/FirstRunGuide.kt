package com.phonebridge.feature.ui.ui

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.Composable
import androidx.compose.runtime.key
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.phonebridge.feature.ui.contracts.BindingPhase
import com.phonebridge.feature.ui.contracts.PermissionKey
import com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController

enum class SetupStep { PERMISSIONS, PAIRING }

@Composable
internal fun NotificationAccessActions(
    openAccess: () -> Unit,
    openAppInfo: () -> Unit,
    openAppList: () -> Unit,
) {
    val palette = LocalPhoneBridgePalette.current
    Column(
        modifier = Modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Text(
            "允许 PhoneBridge 读取通知后，即可转发到已连接的电脑。若系统提示「部分功能已被限制」，请按以下顺序解除：",
            style = MaterialTheme.typography.bodySmall,
            color = palette.textSecondary,
        )
        Button(
            onClick = openAccess,
            modifier = Modifier.fillMaxWidth(),
        ) {
            Text("第 1 步：去开启通知使用权（若受限先触发提示）")
        }
        OutlinedButton(
            onClick = openAppInfo,
            modifier = Modifier.fillMaxWidth(),
        ) {
            Text("第 2 步：直达应用信息 · 解除应用限制")
        }
        Text(
            "在应用信息页点击右上角「更多」→「解除应用限制」或「允许受限设置」，完成后返回再点第 1 步开启即可。",
            style = MaterialTheme.typography.bodySmall,
            color = palette.textSecondary,
        )
        TextButton(
            onClick = openAppList,
            contentPadding = PaddingValues(horizontal = 4.dp, vertical = 2.dp),
        ) {
            Text("右上角没有“更多”？打开应用管理列表进入", color = palette.accentText)
        }
    }
}

@Composable
internal fun FirstRunGuide(
    step: SetupStep,
    ui: AndroidDerivedUiState,
    controller: PhoneBridgeUiController,
    changeStep: (SetupStep?) -> Unit,
    requestPermissions: () -> Unit,
    openSettings: (String) -> Unit,
    bootEnabled: Boolean,
    onBootEnabledChange: ((Boolean) -> Unit)?,
    testCard: (@Composable () -> Unit)? = null,
) {
    val palette = LocalPhoneBridgePalette.current
    val permissions = ui.snapshot.permissions
    val phase = ui.snapshot.binding.phase
    Surface(modifier = Modifier.fillMaxSize(), color = palette.bgCanvas, contentColor = palette.textPrimary) {
        val scrollState = key(step) { rememberScrollState() }
        Column(Modifier.safeDrawingPadding().verticalScroll(scrollState).padding(22.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(if (step == SetupStep.PERMISSIONS) "首次设置 · 1 / 2" else "首次设置 · 2 / 2",
                    modifier = Modifier.weight(1f), color = palette.accentText)
                TextButton(onClick = { changeStep(null) }) { Text("跳过引导") }
            }
            if (step == SetupStep.PERMISSIONS) {
                Text("设置手机权限", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold)
                Text("允许附近设备以发现电脑，相机用于扫描配对码。手机会按系统版本请求所需权限，也可以稍后在「设置」页调整。")
                val runtimeItems = permissions.items.filter { it.key in setOf(PermissionKey.BLUETOOTH_NEARBY,
                    PermissionKey.LOCAL_NETWORK, PermissionKey.FOREGROUND_NOTIFICATION, PermissionKey.CAMERA) }
                runtimeItems.forEach { item ->
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text(item.title, modifier = Modifier.weight(1f))
                        Text(item.statusLabel, color = if (item.granted) palette.successFg else palette.textSecondary)
                    }
                }
                if (runtimeItems.any { !it.granted }) {
                    OutlinedButton(onClick = requestPermissions) { Text("再次申请未授权的权限") }
                    TextButton(onClick = { openSettings("app_details") }) { Text("打开系统应用设置") }
                }
                HorizontalDivider()
                Text("转发手机通知", style = MaterialTheme.typography.titleMedium)
                if (permissions.isGranted(PermissionKey.NOTIFICATION_ACCESS)) {
                    Text("通知使用权已开启", color = palette.successFg)
                } else {
                    NotificationAccessActions(
                        openAccess = { openSettings(PermissionKey.NOTIFICATION_ACCESS.name) },
                        openAppInfo = { openSettings("app_details") },
                        openAppList = { openSettings("app_list") },
                    )
                }
                if (onBootEnabledChange != null) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f).padding(end = 8.dp)) {
                            Text("允许开机自启动", style = MaterialTheme.typography.titleMedium)
                            Text("手机重启解锁后自动连接已绑定的电脑。", color = palette.textSecondary)
                        }
                        Switch(checked = bootEnabled, onCheckedChange = onBootEnabledChange)
                    }
                }
                Button(onClick = { changeStep(SetupStep.PAIRING) }, modifier = Modifier.fillMaxWidth()) { Text("下一步：连接电脑") }
            } else {
                Text("连接 Windows 电脑", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold)
                if (phase == BindingPhase.UNBOUND) {
                    Text("在电脑上运行 PhoneBridge.Desktop.exe，进入「配对与设备」。两端选择相同的配对方式。")
                    Text("扫码配对", style = MaterialTheme.typography.titleMedium)
                    Text("电脑点「开启扫码配对」。手机选择蓝牙电脑，或在同一 Wi-Fi 下选「使用局域网配对」，再扫描电脑显示的二维码。")
                    Button(onClick = { if (controller.requestStartQrPairing().accepted) changeStep(null) },
                        modifier = Modifier.fillMaxWidth()) { Text("开始扫码配对") }
                    Text("手输配对码", style = MaterialTheme.typography.titleMedium)
                    Text("电脑点「切换手输 8 位配对码」。手机选好电脑后，输入电脑当前显示的八位数字。")
                    OutlinedButton(onClick = { if (controller.requestStartManualPairing().accepted) changeStep(null) },
                        modifier = Modifier.fillMaxWidth()) { Text("开始手输配对") }
                    ui.lastActionFeedback?.takeUnless { it.accepted }?.let { Text(it.userMessage, color = palette.errorFg) }
                } else {
                    Text(if (phase == BindingPhase.BOUND) "这台手机已绑定电脑，可在首页查看连接状态。"
                         else "已有配对正在进行，可返回「设备」页继续。")
                    testCard?.invoke()
                    Button(onClick = {
                        controller.selectTab(if (phase == BindingPhase.BOUND) AndroidNavTab.DASHBOARD else AndroidNavTab.PAIRING)
                        changeStep(null)
                    }) { Text(if (phase == BindingPhase.BOUND) "查看连接状态" else "继续配对") }
                }
                TextButton(onClick = { changeStep(SetupStep.PERMISSIONS) }) { Text("返回权限设置") }
            }
        }
    }
}
