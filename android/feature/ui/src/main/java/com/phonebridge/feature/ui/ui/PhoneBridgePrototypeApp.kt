package com.phonebridge.feature.ui.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.ScrollState
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.launch
import com.phonebridge.feature.ui.contracts.*
import com.phonebridge.feature.ui.ui.components.*
import com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import com.phonebridge.feature.ui.viewmodel.AppFilterMode
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController
import kotlin.math.roundToInt

/**
 * Root Compose entry aligned with contracts/ui/ui-v1.schema.json and Plan B (2026-12-02).
 * Hosted by Sol's android/app/ MainActivity.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PhoneBridgePrototypeApp(
    navigation: Int = 0,
    controller: PhoneBridgeUiController,
    onOpenSystemPermission: (permissionKey: String) -> Unit = {},
    onPickFilesRequested: () -> Unit,
    onRequestQrScan: (() -> Unit)? = null,
    qrScannerContent: (@Composable (onQrDecoded: (String) -> Unit, onCameraDenied: () -> Unit) -> Unit)? = null,
    bootEnabled: Boolean = false,
    onBootEnabledChange: ((Boolean) -> Unit)? = null,
    setupStep: SetupStep? = null,
    onSetupStepChange: ((SetupStep?) -> Unit)? = null,
    onRequestMissingPermissions: () -> Unit = {},
    currentVersion: String = "",
    onOpenUserGuide: (() -> Unit)? = null,
    notificationTestStatus: NotificationTestStatus = NotificationTestStatus(),
    onNotificationTest: ((String?) -> Unit)? = null,
    onPickMediaRequested: () -> Unit = onPickFilesRequested
) {
    val liveState by controller.uiState.collectAsState()
    val binding = liveState.snapshot.binding
    val names = rememberComputerNames(binding.bindingId)
    val uiState = liveState.withComputerAlias(names.alias)
    val appearance = rememberStylePreference()

    PhoneBridgeTheme(style = appearance.current()) {
        val palette = LocalPhoneBridgePalette.current
        var source by androidx.compose.runtime.saveable.rememberSaveable(uiState.snapshot.binding.bindingId) {
            mutableStateOf<String?>(null)
        }
        val testCard: (@Composable () -> Unit)? = if (uiState.snapshot.binding.phase == BindingPhase.BOUND && onNotificationTest != null) {
            { NotificationTestCard(notificationTestStatus, uiState.snapshot.android.appFilters, source,
                { source = it }, { onNotificationTest(source) }) }
        } else null

        if (setupStep != null && onSetupStepChange != null) {
            FirstRunGuide(setupStep, uiState, controller, onSetupStepChange, onRequestMissingPermissions,
                onOpenSystemPermission, bootEnabled, onBootEnabledChange, testCard)
            return@PhoneBridgeTheme
        }

        var panel by androidx.compose.runtime.saveable.rememberSaveable(uiState.selectedTab, navigation) { mutableStateOf<Panel?>(null) }
        var direct by androidx.compose.runtime.saveable.rememberSaveable(navigation) { mutableStateOf(false) }
        var renaming by androidx.compose.runtime.saveable.rememberSaveable(binding.bindingId, uiState.selectedTab) {
            mutableStateOf(false)
        }
        if (renaming && binding.phase == BindingPhase.BOUND) {
            ComputerNameDialog(binding.peerDeviceName, names.alias, { renaming = false }) { alias ->
                names.save(alias)
                renaming = false
            }
        }
        val pairing = uiState.selectedTab == AndroidNavTab.PAIRING &&
            uiState.snapshot.binding.phase !in listOf(BindingPhase.BOUND, BindingPhase.UNBOUND)
        val current = if (pairing) Panel.PAIR else panel
        val back = {
            if (pairing) controller.cancelPairing()
            panel = null
        }
        androidx.activity.compose.BackHandler(enabled = current != null) { back() }
        if (direct) DirectDialog(uiState, controller, onOpenSystemPermission) { direct = false }
        Scaffold(
            modifier = Modifier.imePadding(),
            containerColor = palette.bgCanvas,
            topBar = {
                if (current != null) {
                    Row(Modifier.fillMaxWidth().statusBarsPadding().padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                        TextButton(onClick = back) { Text("‹  返回") }
                        Text(current.title, color = palette.textPrimary, fontSize = 18.sp, fontWeight = FontWeight.Bold)
                    }
                } else if (uiState.selectedTab != AndroidNavTab.DASHBOARD) {
                    PageHeader(uiState.selectedTab, controller)
                }
            },
            bottomBar = {
                if (current == null) Box(modifier = Modifier.background(palette.bgCanvas).windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Horizontal))) {
                    PillNav(
                        selectedTab = uiState.selectedTab,
                        onSelectTab = { controller.selectTab(it) }
                    )
                }
            }
        ) { innerPadding ->
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .background(palette.bgCanvas)
                    .padding(innerPadding)
                    .consumeWindowInsets(innerPadding)
            ) {
                when (current) {
                    Panel.PAIR -> PairingTab(uiState, controller, onOpenSystemPermission, onRequestQrScan, qrScannerContent)
                    Panel.PERMISSIONS -> PermissionsTab(uiState, controller, onOpenSystemPermission)
                    Panel.FILTERS -> NotificationsAndFilterTab(uiState, controller)
                    Panel.AUDIO, Panel.TEST -> Column(
                        Modifier.verticalScroll(rememberScrollState()).padding(18.dp),
                        verticalArrangement = Arrangement.spacedBy(14.dp)
                    ) {
                        ContextualBanners(uiState, controller::dismissOperationFeedback, Modifier)
                        if (current == Panel.AUDIO) {
                            uiState.snapshot.audio?.let { DashboardAudioCard(it, uiState, controller) }
                                ?: Text("请先连接支持音频控制的电脑")
                        } else if (testCard != null) testCard()
                        else Button(onClick = { controller.selectTab(AndroidNavTab.PAIRING) }) { Text("先配对电脑") }
                    }
                    null -> when (uiState.selectedTab) {
                        AndroidNavTab.DASHBOARD -> DashboardTab(
                            uiState,
                            controller,
                            onPickFilesRequested,
                            onPickMediaRequested,
                            onOpenSystemPermission,
                        ) { direct = true }
                        AndroidNavTab.TRANSFERS -> TransferTimeline(uiState, controller,
                            SendActions(onPickFilesRequested, onPickMediaRequested) { controller.sendCurrentClipboard() })
                        else -> Hub(currentVersion, uiState, controller, { panel = it }, { direct = true }, appearance::select,
                            bootEnabled, onBootEnabledChange, onOpenUserGuide,
                            onSetupStepChange?.let { change -> { change(SetupStep.PERMISSIONS) } },
                            renameComputer = { renaming = true },
                            openSystemPermission = onOpenSystemPermission)
                    }
                }
            }
        }

        if (uiState.showOverwriteConfirmDialog) {
            AlertDialog(
                onDismissRequest = { controller.dismissOverwriteDialog() },
                containerColor = palette.bgSurface,
                titleContentColor = palette.textPrimary,
                textContentColor = palette.textSecondary,
                title = { Text("确认更换绑定电脑", fontWeight = FontWeight.SemiBold) },
                text = {
                    Text("新绑定提交前将保留当前连接；提交后将关闭旧连接、废止旧密钥与断点，并清空待确认队列。")
                },
                confirmButton = {
                    SpecularButton(
                        onClick = { controller.confirmOverwriteQr() },
                        height = 40.dp,
                        cornerRadius = 10.dp
                    ) {
                        Text("扫码覆盖", color = palette.accentOnPrimary, fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
                    }
                },
                dismissButton = {
                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        TextButton(onClick = { controller.confirmOverwriteManual() }) {
                            Text("手输覆盖", color = palette.accentText)
                        }
                        TextButton(onClick = { controller.dismissOverwriteDialog() }) {
                            Text("取消", color = palette.textSecondary)
                        }
                    }
                }
            )
        }
    }
}

internal val AndroidDerivedUiState.hasContextualBanners: Boolean
    get() = showOperationFeedback || showVersionIncompatibleBanner || showLiveServiceDisconnectedBanner ||
        showBluetoothOnlyBanner || showPermissionDegradedBanner

@Composable
internal fun ContextualBanners(
    uiState: AndroidDerivedUiState,
    onDismissFeedback: () -> Unit,
    modifier: Modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
    onOpenSystemPermission: ((String) -> Unit)? = null
) {
    if (!uiState.hasContextualBanners) return
    val palette = LocalPhoneBridgePalette.current

    Column(
        modifier = modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        if (uiState.showOperationFeedback) {
            OperationFeedbackBanner(
                accepted = uiState.operationFeedbackAccepted,
                errorCode = uiState.operationFeedbackErrorCode,
                message = uiState.operationFeedbackMessage,
                onDismiss = onDismissFeedback
            )
        }
        if (uiState.showVersionIncompatibleBanner) {
            BannerCard(
                text = uiState.snapshot.binding.protocolNotice,
                bg = palette.errorBg,
                border = palette.errorBorder,
                fg = palette.errorFg,
                showWarningIcon = true
            )
        }
        if (uiState.showLiveServiceDisconnectedBanner) {
            BannerCard(
                text = uiState.snapshot.serviceStatusText,
                bg = palette.infoBg,
                border = palette.infoBorder,
                fg = palette.infoFg,
                showWarningIcon = false
            )
        }
        if (uiState.showBluetoothOnlyBanner) {
            BannerCard(
                text = uiState.bluetoothBannerText,
                bg = palette.warningBg,
                border = palette.warningBorder,
                fg = palette.warningFg,
                showWarningIcon = true
            )
        }
        if (uiState.showPermissionDegradedBanner) {
            if (onOpenSystemPermission != null && uiState.showNotificationAccessQuickActions) {
                NotificationAccessPromptBanner(
                    summary = uiState.snapshot.permissions.otpVisibilitySummary.ifBlank { "需要开启通知使用权。" },
                    onOpenAccess = { onOpenSystemPermission(PermissionKey.NOTIFICATION_ACCESS.name) },
                    onOpenAppInfo = { onOpenSystemPermission("app_details") },
                    onOpenAppList = { onOpenSystemPermission("app_list") },
                )
            } else {
                BannerCard(
                    text = uiState.snapshot.permissions.otpVisibilitySummary,
                    bg = palette.warningBg,
                    border = palette.warningBorder,
                    fg = palette.warningFg,
                    showWarningIcon = true
                )
            }
        }
    }
}

@Composable
private fun NotificationAccessPromptBanner(
    summary: String,
    onOpenAccess: () -> Unit,
    onOpenAppInfo: () -> Unit,
    onOpenAppList: () -> Unit,
) {
    val palette = LocalPhoneBridgePalette.current
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(14.dp))
            .background(palette.warningBg)
            .border(1.dp, palette.warningBorder, RoundedCornerShape(14.dp))
            .padding(horizontal = 14.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            IconWarningTriangle(tint = palette.warningFg, size = 18.dp)
            Spacer(Modifier.width(10.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = summary,
                    color = palette.warningFg,
                    fontSize = 13.sp,
                    lineHeight = 18.sp,
                    fontWeight = FontWeight.SemiBold
                )
                Text(
                    text = "若提示受限，先点开启触发提示，再点解除应用限制。",
                    color = palette.warningFg.copy(alpha = 0.85f),
                    fontSize = 11.5.sp,
                    lineHeight = 16.sp
                )
            }
        }
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Button(
                onClick = onOpenAccess,
                modifier = Modifier.weight(1f),
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 8.dp)
            ) {
                Text("开启通知使用权", fontSize = 12.5.sp, fontWeight = FontWeight.SemiBold)
            }
            OutlinedButton(
                onClick = onOpenAppInfo,
                modifier = Modifier.weight(1f),
                border = BorderStroke(1.dp, palette.warningBorder),
                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 8.dp)
            ) {
                Text("解除应用限制", color = palette.warningFg, fontSize = 12.5.sp, fontWeight = FontWeight.SemiBold)
            }
        }
        TextButton(
            onClick = onOpenAppList,
            contentPadding = PaddingValues(horizontal = 2.dp, vertical = 0.dp)
        ) {
            Text("右上角没有“更多”？打开应用管理列表进入", color = palette.warningFg, fontSize = 12.sp)
        }
    }
}

@Composable
private fun OperationFeedbackBanner(
    accepted: Boolean,
    errorCode: UiErrorCode,
    message: String,
    onDismiss: () -> Unit
) {
    val palette = LocalPhoneBridgePalette.current
    val isCanceledNotice = accepted && message.contains("已取消")
    val bg = when {
        !accepted -> palette.errorBg
        isCanceledNotice -> palette.warningBg
        else -> palette.successBg
    }
    val border = when {
        !accepted -> palette.errorBorder
        isCanceledNotice -> palette.warningBorder
        else -> palette.successBorder
    }
    val fg = when {
        !accepted -> palette.errorFg
        isCanceledNotice -> palette.warningFg
        else -> palette.successFg
    }

    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(14.dp))
            .background(bg)
            .border(1.dp, border, RoundedCornerShape(14.dp))
            .padding(horizontal = 14.dp, vertical = 11.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        if (accepted && !isCanceledNotice) {
            IconCheckCircle(tint = fg, size = 18.dp)
        } else {
            IconWarningTriangle(tint = fg, size = 18.dp)
        }
        Spacer(Modifier.width(10.dp))
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = message,
                color = fg,
                fontSize = 12.5.sp,
                lineHeight = 18.sp,
                fontWeight = FontWeight.SemiBold
            )
            if (!accepted && errorCode != UiErrorCode.NONE) {
                Spacer(Modifier.height(2.dp))
                Text(
                    text = errorCode.name,
                    color = fg.copy(alpha = 0.8f),
                    fontSize = 11.sp,
                    fontFamily = FontFamily.Monospace
                )
            }
        }
        Spacer(Modifier.width(8.dp))
        Text(
            text = "关闭",
            color = fg,
            fontSize = 12.sp,
            fontWeight = FontWeight.Medium,
            modifier = Modifier
                .clip(RoundedCornerShape(6.dp))
                .clickable(onClick = onDismiss)
                .padding(horizontal = 6.dp, vertical = 2.dp)
        )
    }
}

@Composable
private fun BannerCard(
    text: String,
    bg: Color,
    border: Color,
    fg: Color,
    showWarningIcon: Boolean
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(14.dp))
            .background(bg)
            .border(1.dp, border, RoundedCornerShape(14.dp))
            .padding(horizontal = 14.dp, vertical = 11.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        if (showWarningIcon) {
            IconWarningTriangle(tint = fg, size = 18.dp)
            Spacer(Modifier.width(10.dp))
        }
        Text(
            text = text,
            color = fg,
            fontSize = 12.5.sp,
            lineHeight = 18.sp,
            fontWeight = FontWeight.Medium
        )
    }
}

@Composable
internal fun phoneBridgeSwitchColors(): SwitchColors {
    val palette = LocalPhoneBridgePalette.current
    return SwitchDefaults.colors(
        checkedThumbColor = palette.accentOnPrimary,
        checkedTrackColor = palette.accentMicro,
        checkedBorderColor = palette.accentMicro,
        uncheckedThumbColor = palette.textMuted,
        uncheckedTrackColor = palette.bgWell,
        uncheckedBorderColor = palette.borderStrong,
        disabledCheckedThumbColor = palette.accentOnPrimary.copy(alpha = 0.6f),
        disabledCheckedTrackColor = palette.accentMicro.copy(alpha = 0.35f),
        disabledCheckedBorderColor = palette.accentMicro.copy(alpha = 0.35f),
        disabledUncheckedThumbColor = palette.textMuted.copy(alpha = 0.45f),
        disabledUncheckedTrackColor = palette.bgWell.copy(alpha = 0.5f),
        disabledUncheckedBorderColor = palette.borderHairline
    )
}

@Composable
private fun NotificationTestCard(
    status: NotificationTestStatus, apps: List<AppFilterEntry>, source: String?,
    select: (String?) -> Unit, send: () -> Unit,
) {
    val palette = LocalPhoneBridgePalette.current
    var menu by remember { mutableStateOf(false) }
    MagicBentoTile(modifier = Modifier.fillMaxWidth(), cornerRadius = 18.dp, contentPadding = 14.dp) {
        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text("通知转发测试", fontWeight = FontWeight.SemiBold, color = palette.textPrimary)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Button(onClick = send, enabled = !status.running) {
                    Text(if (status.running) "测试中…" else "发送测试通知")
                }
                Box {
                    TextButton(onClick = { menu = true }, enabled = !status.running) {
                        Text("筛选规则：" + (apps.find { it.packageName == source }?.displayName ?: "仅测链路"),
                            maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                    DropdownMenu(expanded = menu, onDismissRequest = { menu = false },
                        modifier = Modifier.heightIn(max = 300.dp)) {
                        DropdownMenuItem(text = { Text("仅测链路") }, onClick = { select(null); menu = false })
                        apps.forEach { app ->
                            DropdownMenuItem(text = { Text(app.displayName + if (app.enabled) "" else "（转发已关）") },
                                onClick = { select(app.packageName); menu = false })
                        }
                    }
                }
            }
            if (status.message.isNotEmpty()) Text(status.message, color = palette.textSecondary, fontSize = 13.sp)
        }
    }
}

@Composable
private fun DashboardTab(
    uiState: AndroidDerivedUiState,
    controller: PhoneBridgeUiController,
    onPickFilesRequested: () -> Unit,
    onPickMediaRequested: () -> Unit,
    onOpenSystemPermission: (String) -> Unit,
    openDirect: () -> Unit
) {
    val style = LocalPhoneStyle.current
    val actions = SendActions(
        files = onPickFilesRequested,
        media = onPickMediaRequested,
        clipboard = { controller.sendCurrentClipboard() }
    )
    Column(Modifier.fillMaxSize()) {
        LazyColumn(
            modifier = Modifier.weight(1f).fillMaxWidth(),
            contentPadding = PaddingValues(bottom = 16.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp)
        ) {
            item(key = "connection") {
                HomeHeader(uiState, controller, actions, openDirect)
            }
            if (uiState.hasContextualBanners) {
                item(key = "dashboard-feedback") {
                    ContextualBanners(
                        uiState = uiState,
                        onDismissFeedback = controller::dismissOperationFeedback,
                        modifier = Modifier.padding(horizontal = 16.dp),
                        onOpenSystemPermission = onOpenSystemPermission,
                    )
                }
            }
            item(key = "dashboard-transfers") {
                HomeTransfers(uiState, controller, actions)
            }
        }
        if (style == PhoneStyle.PAPER) PaperComposer(uiState, controller, actions)
    }
}

@Composable
private fun DashboardAudioCard(
    audio: AudioState,
    uiState: AndroidDerivedUiState,
    controller: PhoneBridgeUiController
) {
    val palette = LocalPhoneBridgePalette.current

    MagicBentoTile(
        modifier = Modifier.fillMaxWidth(),
        cornerRadius = 18.dp,
        contentPadding = 14.dp
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = "手机音频播到电脑",
                        color = palette.textPrimary,
                        fontSize = 14.5.sp,
                        fontWeight = FontWeight.SemiBold
                    )
                    Text(
                        text = when (audio.actual) {
                            AudioActualState.PLAYING_READY -> "已就绪 · 实时输出"
                            AudioActualState.WAITING_FOR_DEVICE -> "等待设备连接"
                            AudioActualState.OPENING -> "正在建立通道"
                            AudioActualState.ERROR -> "通道异常"
                            AudioActualState.OFF -> "已关闭"
                        },
                        color = palette.accentText,
                        fontSize = 12.sp
                    )
                }
                Switch(
                    checked = audio.desiredEnabled,
                    enabled = uiState.canToggleRemoteAudio,
                    onCheckedChange = { controller.setRemoteAudioEnabled(it) },
                    colors = phoneBridgeSwitchColors()
                )
            }

            if (uiState.showRemoteAudioVolumeUnavailableNotice) {
                Spacer(Modifier.height(8.dp))
                BannerCard(
                    text = "此设备的手机音量暂不可单独控制 — 已保留音频开关",
                    bg = palette.warningBg,
                    border = palette.warningBorder,
                    fg = palette.warningFg,
                    showWarningIcon = true
                )
            }

            Spacer(Modifier.height(10.dp))

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(12.dp))
                    .background(palette.bgWell)
                    .border(1.dp, palette.borderHairline, RoundedCornerShape(12.dp))
                    .padding(horizontal = 12.dp, vertical = 6.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                ElasticSlider(
                    value = audio.volume,
                    onValueChange = { controller.setRemoteAudioVolume(it) },
                    enabled = uiState.canControlRemoteVolume,
                    modifier = Modifier.weight(1f)
                )
                Spacer(Modifier.width(10.dp))
                RollingCounter(
                    value = audio.volume,
                    suffix = "%",
                    color = palette.textPrimary,
                    fontSize = 12.5.sp,
                    modifier = Modifier.widthIn(min = 38.dp)
                )
                Spacer(Modifier.width(6.dp))
                TextButton(
                    onClick = { controller.setRemoteAudioMuted(!audio.muted) },
                    enabled = uiState.canControlRemoteVolume,
                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 4.dp)
                ) {
                    Text(
                        text = if (audio.muted) "恢复" else "静音",
                        fontSize = 12.sp,
                        color = if (audio.muted) palette.warningFg else palette.accentText
                    )
                }
            }
        }
    }
}

@Composable
internal fun TransferItemRow(
    tx: TransferState,
    onCancel: () -> Unit,
    onDeleteRecord: () -> Unit,
    onReselect: () -> Unit = {}
) {
    val palette = LocalPhoneBridgePalette.current
    val pct = tx.displayPercent
    val batchSummary = if (tx.batchCount < 2) null else buildString {
        append("已完成 ${tx.batchCompleted}/${tx.batchCount} 项 · ${formatBytes(tx.batchBytes)}")
        tx.batchTotal?.let { append(" / ${formatBytes(it)}") }
        tx.batchElapsedMs?.let { append(" · 共 ${"%.1f".format(it / 1000.0)} 秒") }
    }

    Box(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(12.dp))
            .background(palette.bgWell)
            .border(1.dp, palette.borderHairline, RoundedCornerShape(12.dp))
            .padding(horizontal = 12.dp, vertical = 10.dp)
    ) {
        if (tx.phase == TransferPhase.COMPLETED) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier.weight(1f)
                ) {
                    IconCheckCircle(tint = palette.successFg, size = 18.dp)
                    Spacer(Modifier.width(9.dp))
                    Column {
                        Text(
                            text = tx.displayName,
                            color = palette.textPrimary,
                            fontSize = 13.sp,
                            fontWeight = FontWeight.Medium,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                        Text(
                            text = listOfNotNull("${formatBytes(tx.totalBytes ?: tx.bytesTransferred)} · ${tx.completedOutcomeText}", batchSummary).joinToString("\n"),
                            color = palette.textSecondary,
                            fontSize = 11.sp
                        )
                    }
                }
                Spacer(Modifier.width(8.dp))
                Text(
                    text = tx.completedBadgeText,
                    color = palette.accentText,
                    fontSize = 11.5.sp,
                    fontWeight = FontWeight.Medium
                )
                DeleteTransferRecordButton(onDeleteRecord)
            }
        } else {
            Column(modifier = Modifier.fillMaxWidth()) {
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        modifier = Modifier.weight(1f)
                    ) {
                        IconDocument(tint = palette.textSecondary, size = 16.dp)
                        Spacer(Modifier.width(8.dp))
                        Text(
                            text = tx.displayName,
                            color = palette.textPrimary,
                            fontSize = 13.sp,
                            fontWeight = FontWeight.Medium,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                    Spacer(Modifier.width(8.dp))
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        if (tx.canCancel) {
                            Spacer(Modifier.width(8.dp))
                            Text(
                                text = "取消",
                                color = palette.textSecondary,
                                fontSize = 12.sp,
                                modifier = Modifier
                                    .clip(RoundedCornerShape(6.dp))
                                    .clickable(onClick = onCancel)
                                    .padding(horizontal = 4.dp, vertical = 2.dp)
                            )
                        }
                        if (tx.needsReselect) {
                            Spacer(Modifier.width(8.dp))
                            Text(
                                text = "重新选择",
                                color = palette.accentText,
                                fontSize = 12.sp,
                                fontWeight = FontWeight.SemiBold,
                                modifier = Modifier
                                    .clip(RoundedCornerShape(6.dp))
                                    .clickable(onClick = onReselect)
                                    .padding(horizontal = 4.dp, vertical = 2.dp)
                            )
                        }
                        if (tx.canDeleteRecord) DeleteTransferRecordButton(onDeleteRecord)
                    }
                }

                Spacer(Modifier.height(8.dp))

                batchSummary?.let { Text(it, color = palette.textSecondary, fontSize = 12.sp) }
                val active = tx.phase == TransferPhase.IN_PROGRESS
                val sizeText = tx.totalBytes?.let { "${formatBytes(tx.bytesTransferred)} / ${formatBytes(it)}" }
                    ?: "已传 ${formatBytes(tx.bytesTransferred)}"
                Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                    Text(sizeText, Modifier.weight(1f), color = palette.textSecondary, fontSize = 12.sp)
                    if (tx.totalBytes != null && tx.totalBytes > 0) {
                        Text("$pct%", Modifier.padding(start = 8.dp), color = palette.accentText,
                            fontSize = 13.sp, fontFamily = FontFamily.Monospace, fontWeight = FontWeight.SemiBold)
                    }
                }
                Spacer(Modifier.height(5.dp))
                val bar = Modifier.fillMaxWidth().height(7.dp).clip(CircleShape)
                val tint = when (tx.phase) {
                    TransferPhase.FAILED -> palette.errorFg
                    TransferPhase.PAUSED_BLUETOOTH_ONLY, TransferPhase.PAUSED_DISCONNECTED -> palette.warningFg
                    else -> palette.accentText
                }
                key(tx.id) {
                    TransferProgressBar(
                        fraction = if (active && (tx.totalBytes == null || tx.checkingPrefix)) null else tx.progressFraction,
                        color = tint,
                        trackColor = palette.borderHairline,
                        modifier = bar,
                    )
                }
                if (active) {
                    val details = buildList {
                        tx.transportLabel?.let { add(it) }
                        when {
                            tx.userPaused -> add("已暂停")
                            tx.verifying -> add("正在校验文件")
                            tx.checkingPrefix -> add("正在恢复传输 · 校验已传的 ${formatBytes(tx.bytesTransferred)}")
                            tx.totalBytes == tx.bytesTransferred -> add("等待校验完成")
                            tx.bytesPerSecond > 0 -> {
                                add("${formatBytes(tx.bytesPerSecond)}/s")
                                (if (tx.batchCount > 1) tx.batchTotal else tx.totalBytes)?.let { total ->
                                    val sent = if (tx.batchCount > 1) tx.batchBytes else tx.bytesTransferred
                                    val seconds = kotlin.math.ceil((total - sent).coerceAtLeast(0L).toDouble() / tx.bytesPerSecond).toLong()
                                    add(if (seconds >= 60) "约剩 ${seconds / 60} 分 ${seconds % 60} 秒" else "约剩 $seconds 秒")
                                }
                            }
                            else -> add("正在传输 · 测速中")
                        }
                    }
                    Text(details.joinToString(" · "), Modifier.padding(top = 5.dp),
                        color = palette.textSecondary, fontSize = 12.sp)
                }

                if (tx.phase != TransferPhase.IN_PROGRESS) {
                    Spacer(Modifier.height(5.dp))
                    Text(
                        text = tx.statusReason,
                        color = if (tx.phase == TransferPhase.FAILED) palette.errorFg else palette.warningFg,
                        fontSize = 11.5.sp
                    )
                }
            }
        }
    }
}

@Composable
private fun DeleteTransferRecordButton(onClick: () -> Unit) {
    TextButton(onClick = onClick, contentPadding = PaddingValues(horizontal = 6.dp)) {
        Text("删除记录", color = LocalPhoneBridgePalette.current.textSecondary, fontSize = 12.sp)
    }
}

@Composable
private fun PairingTab(
    uiState: AndroidDerivedUiState,
    controller: PhoneBridgeUiController,
    onOpenSystemPermission: (String) -> Unit,
    onRequestQrScan: (() -> Unit)? = null,
    qrScannerContent: (@Composable (onQrDecoded: (String) -> Unit, onCameraDenied: () -> Unit) -> Unit)? = null
) {
    val palette = LocalPhoneBridgePalette.current
    val binding = uiState.snapshot.binding

    val stepNodes = listOf(
        StepperNode(
            label = "伴侣关联",
            completed = binding.companionAssociated,
            active = !binding.companionAssociated && binding.phase != BindingPhase.UNBOUND
        ),
        StepperNode(
            label = "蓝牙配对",
            completed = binding.bluetoothPaired,
            active = binding.companionAssociated && !binding.bluetoothPaired
        ),
        StepperNode(
            label = "身份验证",
            completed = binding.rfcommIdentityVerified,
            active = (binding.companionAssociated && binding.bluetoothPaired && !binding.rfcommIdentityVerified)
                || binding.phase == BindingPhase.PAIRING_MANUAL
                || binding.phase == BindingPhase.PENDING_COMMIT
        )
    )

    val stepperStatus = when {
        binding.companionAssociated && binding.bluetoothPaired && binding.rfcommIdentityVerified -> "已完成"
        binding.phase == BindingPhase.PENDING_COMMIT -> "正在提交"
        binding.phase == BindingPhase.PAIRING_QR || binding.phase == BindingPhase.PAIRING_MANUAL -> "正在验证"
        binding.phase == BindingPhase.BOUND -> "等待关联"
        else -> "待配对"
    }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 6.dp, bottom = 16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        if (uiState.hasContextualBanners) item { ContextualBanners(uiState, controller::dismissOperationFeedback, Modifier) }
        // React Bits Stepper Progress Card
        item {
            PairingStepper(
                title = "配对进度",
                statusLabel = stepperStatus,
                steps = stepNodes
            )
        }


        // Overwrite-in-progress notice (old binding stays usable before atomic commit)
        if (uiState.isOverwriteInProgressBannerVisible) {
            item {
                BannerCard(
                    text = "换机进行中：新绑定提交前，当前电脑「${binding.peerDeviceName}」仍保持可用；取消或中断不会影响旧绑定。",
                    bg = palette.infoBg,
                    border = palette.infoBorder,
                    fg = palette.infoFg,
                    showWarningIcon = false
                )
            }
        }

        // Pending Commit Card
        if (binding.phase == BindingPhase.PENDING_COMMIT) {
            item {
                MagicBentoTile(
                    modifier = Modifier.fillMaxWidth(),
                    cornerRadius = 18.dp,
                    contentPadding = 16.dp
                ) {
                    Column(modifier = Modifier.fillMaxWidth()) {
                        Text(
                            text = "正在等待双方原子确认新绑定…",
                            color = palette.accentText,
                            fontSize = 15.5.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                        Spacer(Modifier.height(6.dp))
                        Text(
                            text = "新身份正在最终提交中；提交完成前旧绑定仍保持可用，提交完成后仅新电脑可接收通知，旧连接与待发队列将自动清理。",
                            color = palette.textSecondary,
                            fontSize = 12.sp,
                            lineHeight = 18.sp
                        )
                        Spacer(Modifier.height(12.dp))
                        Box(
                            modifier = Modifier.fillMaxWidth(),
                            contentAlignment = Alignment.CenterEnd
                        ) {
                            TextButton(onClick = { controller.cancelPairing() }) {
                                Text("取消换机", color = palette.textSecondary, fontSize = 12.5.sp)
                            }
                        }
                    }
                }
            }
        }

        // Manual 8-Digit CodeSlots Card (matches Frame 03)
        if (binding.phase == BindingPhase.PAIRING_MANUAL) {
            item {
                MagicBentoTile(
                    modifier = Modifier.fillMaxWidth(),
                    cornerRadius = 18.dp,
                    contentPadding = 16.dp
                ) {
                    Column(modifier = Modifier.fillMaxWidth()) {
                        Text(
                            text = "手输 8 位配对码",
                            color = palette.textPrimary,
                            fontSize = 15.5.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                        Spacer(Modifier.height(4.dp))
                        Text(
                            text = "在电脑上开启手输配对，再输入它显示的八位码。",
                            color = palette.textSecondary,
                            fontSize = 12.sp
                        )

                        if (uiState.isLiveMode) {
                            PairingTransportOptions(uiState, controller, onOpenSystemPermission)
                        }

                        if (uiState.usePairingLanFallback) {
                            if (binding.lanCandidates.isNotEmpty()) {
                                Spacer(Modifier.height(10.dp))
                                Text(
                                    text = "已发现的局域网电脑（点击填入）",
                                    color = palette.textMuted,
                                    fontSize = 11.5.sp
                                )
                                Spacer(Modifier.height(6.dp))
                                Row(
                                    modifier = Modifier.horizontalScroll(rememberScrollState()),
                                    horizontalArrangement = Arrangement.spacedBy(6.dp)
                                ) {
                                    binding.lanCandidates.forEach { candidate ->
                                        FilterChip(
                                            selected = uiState.manualAddressInput == candidate,
                                            onClick = { controller.selectLanCandidate(candidate) },
                                            label = { Text(candidate, fontSize = 11.5.sp, fontFamily = FontFamily.Monospace) }
                                        )
                                    }
                                }
                            }

                            Spacer(Modifier.height(12.dp))

                            // Recessed Host Address Field
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clip(RoundedCornerShape(10.dp))
                                    .background(palette.bgWell)
                                    .border(1.dp, palette.borderHairline, RoundedCornerShape(10.dp))
                                    .padding(horizontal = 12.dp, vertical = 10.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = "电脑服务地址：",
                                    color = palette.textSecondary,
                                    fontSize = 12.sp
                                )
                                Box(modifier = Modifier.weight(1f)) {
                                    if (uiState.manualAddressInput.isEmpty()) {
                                        Text(
                                            text = "如 192.168.137.1:49152",
                                            color = palette.textMuted,
                                            fontSize = 12.sp,
                                            fontFamily = FontFamily.Monospace
                                        )
                                    }
                                    BasicTextField(
                                        value = uiState.manualAddressInput,
                                        onValueChange = { controller.updateManualAddress(it) },
                                        singleLine = true,
                                        cursorBrush = SolidColor(palette.accentMicro),
                                        textStyle = TextStyle(
                                            color = palette.textPrimary,
                                            fontSize = 12.5.sp,
                                            fontFamily = FontFamily.Monospace
                                        ),
                                        modifier = Modifier.fillMaxWidth()
                                    )
                                }
                                IconEditPencil(tint = palette.textMuted, size = 14.dp)
                            }

                        }

                        Spacer(Modifier.height(16.dp))

                        // React Bits 4+4 CodeSlots
                        CodeSlots(
                            value = uiState.manualCode,
                            onValueChange = controller::updateManualCode
                        )

                        Spacer(Modifier.height(10.dp))
                        val attemptsColor = when {
                            binding.remainingManualAttempts <= 0 -> palette.errorFg
                            binding.remainingManualAttempts < 5 -> palette.warningFg
                            else -> palette.textSecondary
                        }
                        Text(
                            text = if (binding.remainingManualAttempts <= 0) {
                                "尝试次数已耗尽（0 / 5），请在电脑端刷新配对窗口"
                            } else {
                                "剩余可尝试 ${binding.remainingManualAttempts} / 5 次"
                            },
                            color = attemptsColor,
                            fontSize = 12.sp,
                            modifier = Modifier.align(Alignment.CenterHorizontally)
                        )

                        binding.expiresInSeconds?.let { sec ->
                            Spacer(Modifier.height(4.dp))
                            Text(
                                text = if (sec > 0) "临时窗口有效 · ${sec} 秒" else "配对窗口已过期，请在电脑端刷新",
                                color = if (sec > 0) palette.accentText else palette.warningFg,
                                fontSize = 11.5.sp,
                                modifier = Modifier.align(Alignment.CenterHorizontally)
                            )
                        }

                        Spacer(Modifier.height(18.dp))

                        SpecularButton(
                            onClick = { controller.submitManualPairing() },
                            enabled = uiState.canSubmitManualPairing,
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            IconLock(tint = palette.accentIconOnPrimary, size = 16.dp)
                            Spacer(Modifier.width(8.dp))
                            Text(
                                text = "确认配对与绑定",
                                color = palette.accentOnPrimary,
                                fontSize = 14.sp,
                                fontWeight = FontWeight.SemiBold
                            )
                        }

                        Spacer(Modifier.height(10.dp))

                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.Center
                        ) {
                            TextButton(onClick = { controller.requestStartQrPairing() }) {
                                Text("返回摄像头扫码模式", color = palette.textSecondary, fontSize = 12.5.sp)
                            }
                            TextButton(onClick = { controller.cancelPairing() }) {
                                Text("取消", color = palette.textMuted, fontSize = 12.5.sp)
                            }
                        }
                    }
                }
            }
        }

        // Offline QR Scanner Card
        if (binding.phase == BindingPhase.PAIRING_QR) {
            item {
                MagicBentoTile(
                    modifier = Modifier.fillMaxWidth(),
                    cornerRadius = 18.dp,
                    contentPadding = 16.dp
                ) {
                    Column(modifier = Modifier.fillMaxWidth()) {
                        Text(
                            text = "扫码建立安全绑定",
                            color = palette.textPrimary,
                            fontSize = 15.5.sp,
                            fontWeight = FontWeight.SemiBold
                        )
                        Spacer(Modifier.height(4.dp))
                        Text(
                            text = "在电脑上开启扫码配对，选择连接方式后扫描二维码。",
                            color = palette.textSecondary,
                            fontSize = 12.sp
                        )

                        if (uiState.isLiveMode) {
                            PairingTransportOptions(uiState, controller, onOpenSystemPermission)
                        }

                        Spacer(Modifier.height(14.dp))

                        if (uiState.canScanPairingQr) {
                            // Viewfinder Frame: mounts real inline camera scanner when provided in LIVE mode
                            Box(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .height(if (qrScannerContent != null) 220.dp else 156.dp)
                                    .clip(RoundedCornerShape(14.dp))
                                    .background(palette.bgWell)
                                    .border(1.dp, palette.borderHairline, RoundedCornerShape(14.dp)),
                                contentAlignment = Alignment.Center
                            ) {
                                if (qrScannerContent != null) {
                                    qrScannerContent(
                                        { payload -> controller.submitQrPairing(payload) },
                                        { controller.handleCameraPermissionDenied() }
                                    )
                                } else {
                                    Canvas(modifier = Modifier.size(116.dp)) {
                                        val w = size.width
                                        val h = size.height
                                        val c = 22.dp.toPx()
                                        val stroke = Stroke(width = 2.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
                                        val brackets = Path().apply {
                                            moveTo(0f, c); lineTo(0f, 0f); lineTo(c, 0f)
                                            moveTo(w - c, 0f); lineTo(w, 0f); lineTo(w, c)
                                            moveTo(w, h - c); lineTo(w, h); lineTo(w - c, h)
                                            moveTo(c, h); lineTo(0f, h); lineTo(0f, h - c)
                                        }
                                        drawPath(brackets, color = palette.accentMicro, style = stroke)
                                    }
                                    Column(horizontalAlignment = Alignment.CenterHorizontally) {
                                        IconQrFrame(tint = palette.accentText, size = 28.dp)
                                        Spacer(Modifier.height(8.dp))
                                        Text(
                                            text = "对准电脑端配对二维码",
                                            color = palette.textSecondary,
                                            fontSize = 12.sp
                                        )
                                    }
                                }
                            }
                        }

                        binding.expiresInSeconds?.let { sec ->
                            Spacer(Modifier.height(8.dp))
                            Text(
                                text = if (sec > 0) "临时窗口有效 · ${sec} 秒" else "配对窗口已过期，请在电脑端刷新二维码",
                                color = if (sec > 0) palette.accentText else palette.warningFg,
                                fontSize = 11.5.sp,
                                modifier = Modifier.align(Alignment.CenterHorizontally)
                            )
                        }

                        Spacer(Modifier.height(14.dp))

                        if (onRequestQrScan != null) {
                            SpecularButton(
                                onClick = onRequestQrScan,
                                enabled = uiState.canScanPairingQr,
                                modifier = Modifier.fillMaxWidth()
                            ) {
                                IconQrFrame(tint = palette.accentIconOnPrimary, size = 16.dp)
                                Spacer(Modifier.width(8.dp))
                                Text(
                                    text = "启动相机扫描二维码",
                                    color = palette.accentOnPrimary,
                                    fontSize = 14.sp,
                                    fontWeight = FontWeight.SemiBold
                                )
                            }
                            Spacer(Modifier.height(8.dp))
                        }

                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            OutlinedButton(
                                onClick = { controller.requestStartManualPairing() },
                                border = BorderStroke(1.dp, palette.borderHairline),
                                shape = RoundedCornerShape(12.dp),
                                modifier = Modifier.weight(1f)
                            ) {
                                Text("手输 8 位配对码", color = palette.textPrimary, fontSize = 12.5.sp)
                            }
                        }

                        Box(
                            modifier = Modifier.fillMaxWidth(),
                            contentAlignment = Alignment.Center
                        ) {
                            TextButton(onClick = { controller.cancelPairing() }) {
                                Text("取消", color = palette.textMuted, fontSize = 12.5.sp)
                            }
                        }
                    }
                }
            }
        }

        // Device Summary / Entry Actions Card
        if (binding.phase == BindingPhase.BOUND || binding.phase == BindingPhase.UNBOUND) {
            item {
                MagicBentoTile(
                    modifier = Modifier.fillMaxWidth(),
                    cornerRadius = 18.dp,
                    contentPadding = 16.dp
                ) {
                    Column(modifier = Modifier.fillMaxWidth()) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.Top
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = binding.peerDeviceName,
                                    color = palette.textPrimary,
                                    fontSize = 16.sp,
                                    fontWeight = FontWeight.SemiBold,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                if (binding.peerFingerprintShort.isNotEmpty()) {
                                    Spacer(Modifier.height(4.dp))
                                    Text(
                                        text = "设备指纹：${binding.peerFingerprintShort}",
                                        color = palette.textSecondary,
                                        fontSize = 12.sp,
                                        fontFamily = FontFamily.Monospace
                                    )
                                }
                                if (binding.phase == BindingPhase.BOUND) {
                                    val statusDotColor = when {
                                        uiState.snapshot.link.manuallyDisconnected -> palette.textMuted
                                        uiState.snapshot.link.mode == LinkMode.LAN_FULL -> palette.successFg
                                        uiState.snapshot.link.mode == LinkMode.BLUETOOTH_ONLY -> palette.warningFg
                                        else -> palette.accentMicro
                                    }
                                    Spacer(Modifier.height(6.dp))
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        Box(
                                            modifier = Modifier
                                                .size(6.dp)
                                                .clip(CircleShape)
                                                .background(statusDotColor)
                                        )
                                        Spacer(Modifier.width(6.dp))
                                        Text(
                                            text = uiState.manualConnectionStatusLabel,
                                            color = palette.textSecondary,
                                            fontSize = 11.5.sp
                                        )
                                    }
                                }
                            }

                            if (binding.phase == BindingPhase.BOUND) {
                                Spacer(Modifier.width(10.dp))
                                val isReconnectAction = uiState.snapshot.link.manuallyDisconnected
                                val isCancelWaitAction = !isReconnectAction && uiState.snapshot.link.mode == LinkMode.DISCONNECTED
                                val btnBg = when {
                                    isReconnectAction -> palette.accentSoftBg
                                    isCancelWaitAction -> palette.warningBg
                                    else -> palette.errorBg
                                }
                                val btnBorder = when {
                                    isReconnectAction -> palette.accentBorder
                                    isCancelWaitAction -> palette.warningBorder
                                    else -> palette.errorBorder
                                }
                                val btnFg = when {
                                    isReconnectAction -> palette.accentText
                                    isCancelWaitAction -> palette.warningFg
                                    else -> palette.errorFg
                                }
                                Box(
                                    modifier = Modifier
                                        .height(34.dp)
                                        .clip(RoundedCornerShape(10.dp))
                                        .background(btnBg)
                                        .border(1.dp, btnBorder, RoundedCornerShape(10.dp))
                                        .clickable(
                                            enabled = uiState.canToggleManualConnection,
                                            onClick = { controller.toggleManualConnection() }
                                        )
                                        .padding(horizontal = 12.dp),
                                    contentAlignment = Alignment.Center
                                ) {
                                    Text(
                                        text = uiState.manualConnectionActionLabel,
                                        color = if (uiState.canToggleManualConnection) btnFg else palette.textMuted,
                                        fontSize = 12.sp,
                                        fontWeight = FontWeight.SemiBold,
                                        maxLines = 1
                                    )
                                }
                            }
                        }

                        Spacer(Modifier.height(14.dp))

                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            SpecularButton(
                                onClick = { controller.requestStartQrPairing() },
                                height = 44.dp,
                                cornerRadius = 12.dp,
                                modifier = Modifier.weight(1f)
                            ) {
                                IconQrFrame(tint = palette.accentIconOnPrimary, size = 16.dp)
                                Spacer(Modifier.width(6.dp))
                                Text(
                                    text = if (binding.phase == BindingPhase.BOUND) "更换电脑" else "扫码配对",
                                    color = palette.accentOnPrimary,
                                    fontSize = 13.5.sp,
                                    fontWeight = FontWeight.SemiBold
                                )
                            }

                            OutlinedButton(
                                onClick = { controller.requestStartManualPairing() },
                                border = BorderStroke(1.dp, palette.borderHairline),
                                shape = RoundedCornerShape(12.dp),
                                modifier = Modifier
                                    .weight(1f)
                                    .height(44.dp)
                            ) {
                                Text("手输配对码", color = palette.textPrimary, fontSize = 13.5.sp)
                            }
                        }

                        if (binding.phase == BindingPhase.BOUND) {
                            Spacer(Modifier.height(10.dp))
                            Row(
                                modifier = Modifier.horizontalScroll(rememberScrollState()),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                Box(
                                    modifier = Modifier
                                        .clip(RoundedCornerShape(8.dp))
                                        .background(if (binding.companionAssociated) palette.successBg else palette.warningBg)
                                        .padding(horizontal = 8.dp, vertical = 3.dp)
                                ) {
                                    Text(
                                        text = if (binding.companionAssociated) "当前电脑已伴侣关联" else "当前电脑未伴侣关联",
                                        color = if (binding.companionAssociated) palette.successFg else palette.warningFg,
                                        fontSize = 11.sp,
                                        fontWeight = FontWeight.SemiBold
                                    )
                                }
                                Box(
                                    modifier = Modifier
                                        .clip(RoundedCornerShape(8.dp))
                                        .background(if (binding.bluetoothPaired) palette.successBg else palette.bgWell)
                                        .border(1.dp, palette.borderHairline, RoundedCornerShape(8.dp))
                                        .padding(horizontal = 8.dp, vertical = 3.dp)
                                ) {
                                    Text(
                                        text = if (binding.bluetoothPaired) "系统蓝牙已配对" else "系统蓝牙未配对",
                                        color = if (binding.bluetoothPaired) palette.successFg else palette.textSecondary,
                                        fontSize = 11.sp
                                    )
                                }
                            }
                            if (!binding.companionAssociated) {
                                Spacer(Modifier.height(6.dp))
                                Text(
                                    text = "换机后旧伴侣关联不自动沿用，请为当前电脑完成系统伴侣关联。",
                                    color = palette.textSecondary,
                                    fontSize = 11.5.sp
                                )
                            }
                            Spacer(Modifier.height(8.dp))
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween
                            ) {
                                TextButton(onClick = { controller.completeBluetoothAndCompanionSteps() }) {
                                    Text(
                                        text = if (binding.companionAssociated) "重新选择伴侣设备" else "完成蓝牙/伴侣关联",
                                        color = palette.accentText,
                                        fontSize = 12.5.sp
                                    )
                                }
                                TextButton(onClick = { controller.unbindDevice() }) {
                                    Text("解除绑定", color = palette.errorFg, fontSize = 12.5.sp)
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun PairingTransportOptions(
    uiState: AndroidDerivedUiState,
    controller: PhoneBridgeUiController,
    onOpenSystemPermission: (String) -> Unit
) {
    val palette = LocalPhoneBridgePalette.current
    val binding = uiState.snapshot.binding
    val manual = binding.phase == BindingPhase.PAIRING_MANUAL
    val needsNewWindow = binding.isWindowExpired || (manual && binding.remainingManualAttempts <= 0)
    val canChoose = uiState.snapshot.hostConnected
    val selected = uiState.selectedPairingBluetoothRef != null
    Spacer(Modifier.height(10.dp))
    if (needsNewWindow) {
        TextButton(onClick = {
            val result = if (manual) controller.requestStartManualPairing() else controller.requestStartQrPairing()
            if (result.accepted) controller.setPairingLanFallback(false)
        }, enabled = canChoose) { Text("电脑重新开窗后重试") }
        return
    }
    if (uiState.usePairingLanFallback) {
        Text(
            "请让手机和电脑接入同一局域网或热点，再使用电脑显示的地址或二维码。",
            color = palette.textSecondary,
            fontSize = 12.sp
        )
        if (uiState.snapshot.permissions.isExplicitlyDenied(PermissionKey.LOCAL_NETWORK)) {
            TextButton(onClick = {
                if (controller.openPermissionEntry(PermissionKey.LOCAL_NETWORK).accepted) {
                    onOpenSystemPermission(PermissionKey.LOCAL_NETWORK.name)
                }
            }) { Text("授权局域网访问") }
        }
        TextButton(onClick = { controller.setPairingLanFallback(false) }) { Text("返回蓝牙配对") }
    } else {
        Text(
            if (selected) {
                "已选择 ${binding.selectedBluetoothDeviceName ?: "蓝牙电脑"}，请继续完成应用绑定。"
            } else {
                "请打开两端蓝牙，让电脑可被发现，然后选择电脑。同一 Wi-Fi 可用于备用配对。"
            },
            color = palette.textSecondary,
            fontSize = 12.sp
        )
        Button(
            onClick = {
                val result = controller.selectPairingBluetoothDevice()
                if (result.errorCode == UiErrorCode.PERMISSION_REQUIRED &&
                    controller.openPermissionEntry(PermissionKey.BLUETOOTH_NEARBY).accepted) {
                    onOpenSystemPermission(PermissionKey.BLUETOOTH_NEARBY.name)
                }
            },
            enabled = canChoose,
            modifier = Modifier.fillMaxWidth().padding(top = 6.dp)
        ) {
            Text(if (selected) "重新选择蓝牙电脑" else "选择蓝牙电脑")
        }
        TextButton(onClick = { controller.setPairingLanFallback(true) }, enabled = canChoose) {
            Text("使用局域网配对")
        }
    }
}

@Composable
private fun PermissionsTab(
    uiState: AndroidDerivedUiState,
    controller: PhoneBridgeUiController,
    onOpenSystemPermission: (String) -> Unit
) {
    val palette = LocalPhoneBridgePalette.current
    val perms = uiState.snapshot.permissions
    val grantedCount = perms.items.count { it.granted }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 6.dp, bottom = 16.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        if (uiState.hasContextualBanners) item { ContextualBanners(uiState, controller::dismissOperationFeedback, Modifier) }
        item {
            val binding = uiState.snapshot.binding
            val otpBadgeText = when (perms.otpVisibility) {
                OtpVisibilityMode.TIMELY -> "OTP 及时可见"
                OtpVisibilityMode.PLATFORM_REDACTED -> "OTP 平台遮盖"
                OtpVisibilityMode.DELAYED -> "OTP 延迟到达"
                OtpVisibilityMode.RESTRICTED -> "OTP 权限受限"
                null -> "OTP 待检测"
            }
            val (otpBg, otpFg) = when (perms.otpVisibility) {
                OtpVisibilityMode.TIMELY -> palette.successBg to palette.successFg
                OtpVisibilityMode.PLATFORM_REDACTED, OtpVisibilityMode.DELAYED -> palette.warningBg to palette.warningFg
                else -> palette.errorBg to palette.errorFg
            }
            MagicBentoTile(
                modifier = Modifier.fillMaxWidth(),
                cornerRadius = 18.dp,
                contentPadding = 16.dp
            ) {
                Column(modifier = Modifier.fillMaxWidth()) {
                    CompactReadinessStepper(
                        grantedCount = grantedCount,
                        totalCount = perms.items.size
                    )
                    Spacer(Modifier.height(10.dp))
                    Row(
                        modifier = Modifier.horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Box(
                            modifier = Modifier
                                .clip(RoundedCornerShape(8.dp))
                                .background(if (binding.companionAssociated) palette.successBg else palette.warningBg)
                                .padding(horizontal = 8.dp, vertical = 3.dp)
                        ) {
                            Text(
                                text = if (binding.phase == BindingPhase.BOUND && binding.companionAssociated) {
                                    "伴侣关联：已关联（当前电脑）"
                                } else {
                                    "伴侣关联：未关联"
                                },
                                color = if (binding.phase == BindingPhase.BOUND && binding.companionAssociated) {
                                    palette.successFg
                                } else {
                                    palette.warningFg
                                },
                                fontSize = 11.sp,
                                fontWeight = FontWeight.SemiBold
                            )
                        }
                        Box(
                            modifier = Modifier
                                .clip(RoundedCornerShape(8.dp))
                                .background(otpBg)
                                .padding(horizontal = 8.dp, vertical = 3.dp)
                        ) {
                            Text(
                                text = otpBadgeText,
                                color = otpFg,
                                fontSize = 11.sp,
                                fontWeight = FontWeight.SemiBold
                            )
                        }
                        Box(
                            modifier = Modifier
                                .clip(RoundedCornerShape(8.dp))
                                .background(palette.bgWell)
                                .border(1.dp, palette.borderHairline, RoundedCornerShape(8.dp))
                                .padding(horizontal = 8.dp, vertical = 3.dp)
                        ) {
                            Text(
                                text = perms.smsCoverageNote,
                                color = palette.textSecondary,
                                fontSize = 11.sp
                            )
                        }
                    }
                    Spacer(Modifier.height(10.dp))
                    Text(
                        text = perms.otpVisibilitySummary,
                        color = palette.textSecondary,
                        fontSize = 12.5.sp,
                        lineHeight = 18.sp
                    )
                }
            }
        }

        itemsIndexed(perms.items, key = { _, item -> item.key.name }) { index, item ->
            AnimatedListRow(index = index) {
                MagicBentoTile(
                    modifier = Modifier.fillMaxWidth(),
                    cornerRadius = 16.dp,
                    contentPadding = 14.dp
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.Top
                    ) {
                        val iconTint = when (item.severity) {
                            PermissionSeverity.OK -> palette.accentText
                            PermissionSeverity.DEGRADED -> palette.warningFg
                            PermissionSeverity.BLOCKED -> palette.errorFg
                        }

                        Box(modifier = Modifier.padding(top = 2.dp)) {
                            when (item.key) {
                                PermissionKey.LOCAL_NETWORK -> IconWifi(tint = iconTint, size = 18.dp)
                                PermissionKey.BLUETOOTH_NEARBY,
                                PermissionKey.WINDOWS_BLUETOOTH -> IconBluetooth(tint = iconTint, size = 18.dp)
                                PermissionKey.NOTIFICATION_ACCESS -> IconBell(tint = iconTint, size = 18.dp)
                                else -> IconShieldCheck(tint = iconTint, size = 18.dp)
                            }
                        }

                        Spacer(Modifier.width(12.dp))

                        Column(modifier = Modifier.weight(1f)) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = item.title,
                                    color = palette.textPrimary,
                                    fontSize = 13.5.sp,
                                    fontWeight = FontWeight.SemiBold,
                                    modifier = Modifier.weight(1f)
                                )
                                if (item.key != PermissionKey.SMS) {
                                    Spacer(Modifier.width(8.dp))
                                    val (pillBg, pillFg) = when (item.severity) {
                                        PermissionSeverity.OK -> palette.successBg to palette.successFg
                                        PermissionSeverity.DEGRADED -> palette.warningBg to palette.warningFg
                                        PermissionSeverity.BLOCKED -> palette.errorBg to palette.errorFg
                                    }
                                    Box(
                                        modifier = Modifier
                                            .clip(RoundedCornerShape(8.dp))
                                            .background(pillBg)
                                            .padding(horizontal = 8.dp, vertical = 2.dp)
                                    ) {
                                        Text(
                                            text = item.statusLabel,
                                            color = pillFg,
                                            fontSize = 11.sp,
                                            fontWeight = FontWeight.SemiBold
                                        )
                                    }
                                }
                            }

                            if (item.detail.isNotBlank()) {
                                Spacer(Modifier.height(4.dp))
                                Text(
                                    text = item.detail,
                                    color = palette.textSecondary,
                                    fontSize = 12.sp,
                                    lineHeight = 17.sp
                                )
                            }

                            if (item.key == PermissionKey.SMS) {
                                Spacer(Modifier.height(4.dp))
                                Text(item.statusLabel, color = palette.textSecondary, fontSize = 12.sp)
                                Spacer(Modifier.height(6.dp))
                                Text(
                                    "1. 开启默认短信应用的通知与消息类别，并在系统锁屏通知设置中允许「显示通知内容」。\n" +
                                        "2. vivo OriginOS 等机型：打开「信息 App → 右上角设置 → 隐私保护」，关闭「锁屏时隐藏验证码 / 验证码安全保护」（关闭后验证码可能显示在锁屏上，请按需开启并用测试短信核对）。\n" +
                                        "3. Android 15 / 16 系统在锁屏期间仍可能遮盖敏感验证码；亮屏解锁后 5 分钟内收到系统重发明文时，PhoneBridge 会自动提取并补发验证码活卡。如需锁屏直发，可在电脑 USB 调试执行（可选）：",
                                    color = palette.textSecondary,
                                    fontSize = 12.sp,
                                    lineHeight = 17.sp
                                )
                                Spacer(Modifier.height(4.dp))
                                SelectionContainer {
                                    Text(
                                        "adb shell cmd appops set --user 0 org.phonebridge.app RECEIVE_SENSITIVE_NOTIFICATIONS allow",
                                        color = palette.textPrimary,
                                        fontSize = 11.sp,
                                        fontFamily = FontFamily.Monospace,
                                        lineHeight = 16.sp
                                    )
                                }
                                Spacer(Modifier.height(6.dp))
                                Text(
                                    "手动路径：系统设置 → 应用 → 默认短信应用 → 通知。",
                                    color = palette.textSecondary,
                                    fontSize = 12.sp
                                )
                            }

                            if (item.canOpenSystemEntry) {
                                val openEntry = {
                                    if (controller.openPermissionEntry(item.key).accepted && item.key != PermissionKey.SMS) {
                                        onOpenSystemPermission(item.key.name)
                                    }
                                }
                                if (item.key == PermissionKey.NOTIFICATION_ACCESS && !item.granted) {
                                    Spacer(Modifier.height(8.dp))
                                    NotificationAccessActions(
                                        openAccess = openEntry,
                                        openAppInfo = { onOpenSystemPermission("app_details") },
                                        openAppList = { onOpenSystemPermission("app_list") },
                                    )
                                } else {
                                    TextButton(onClick = openEntry) {
                                        Text(if (item.key == PermissionKey.SMS) "打开默认短信应用的通知设置" else item.actionLabel)
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun NotificationsAndFilterTab(
    uiState: AndroidDerivedUiState,
    controller: PhoneBridgeUiController
) {
    val palette = LocalPhoneBridgePalette.current
    val snap = uiState.snapshot

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 6.dp, bottom = 16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        if (uiState.hasContextualBanners) item { ContextualBanners(uiState, controller::dismissOperationFeedback, Modifier) }
        // App filter header + search & filter chips
        item {
            val totalCount = snap.android.appFilters.size
            val enabledCount = snap.android.appFilters.count { it.enabled }
            MagicBentoTile(
                modifier = Modifier.fillMaxWidth(),
                cornerRadius = 18.dp,
                contentPadding = 16.dp
            ) {
                Column(modifier = Modifier.fillMaxWidth()) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = "按应用转发通知",
                                color = palette.textPrimary,
                                fontSize = 14.5.sp,
                                fontWeight = FontWeight.SemiBold
                            )
                            Text(
                                text = "已允许 $enabledCount / $totalCount 个来源（支持无启动入口来源）",
                                color = palette.textMuted,
                                fontSize = 11.5.sp
                            )
                        }

                    }

                    Spacer(Modifier.height(10.dp))

                    Text(
                        "批量设置应用于全部来源。仅常用通讯与短信包括微信、QQ、企业微信、钉钉及当前默认短信应用中可过滤的来源。",
                        color = palette.textSecondary,
                        fontSize = 12.sp
                    )
                    Column(modifier = Modifier.fillMaxWidth()) {
                        listOf(
                            AppFilterPreset.ALL_ON to "全部开启",
                            AppFilterPreset.ALL_OFF to "全部关闭",
                            AppFilterPreset.COMMON_ONLY to "仅常用通讯与短信"
                        ).forEach { (preset, label) ->
                            OutlinedButton(
                                onClick = { controller.setAppFiltersBatch(preset) },
                                enabled = snap.hostConnected,
                                modifier = Modifier.fillMaxWidth()
                            ) { Text(label) }
                        }
                    }
                    Spacer(Modifier.height(10.dp))

                    // Search bar
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(10.dp))
                            .background(palette.bgWell)
                            .border(1.dp, palette.borderHairline, RoundedCornerShape(10.dp))
                            .padding(horizontal = 12.dp, vertical = 8.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Box(modifier = Modifier.weight(1f)) {
                            if (uiState.appFilterSearchQuery.isEmpty()) {
                                Text(
                                    text = "搜索应用名称或包名…",
                                    color = palette.textMuted,
                                    fontSize = 12.sp
                                )
                            }
                            BasicTextField(
                                value = uiState.appFilterSearchQuery,
                                onValueChange = { controller.updateAppFilterSearch(it) },
                                singleLine = true,
                                cursorBrush = SolidColor(palette.accentMicro),
                                textStyle = TextStyle(
                                    color = palette.textPrimary,
                                    fontSize = 12.5.sp
                                ),
                                modifier = Modifier.fillMaxWidth()
                            )
                        }
                        if (uiState.appFilterSearchQuery.isNotEmpty()) {
                            Text(
                                text = "清除",
                                color = palette.accentText,
                                fontSize = 11.5.sp,
                                modifier = Modifier
                                    .clickable { controller.updateAppFilterSearch("") }
                                    .padding(start = 8.dp)
                            )
                        }
                    }

                    Spacer(Modifier.height(8.dp))

                    Row(
                        modifier = Modifier.horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        AppFilterMode.entries.forEach { mode ->
                            FilterChip(
                                selected = uiState.appFilterMode == mode,
                                onClick = { controller.selectAppFilterMode(mode) },
                                label = { Text(mode.label, fontSize = 11.5.sp) }
                            )
                        }
                    }
                }
            }
        }

        val filteredApps = uiState.filteredAppFilters
        if (filteredApps.isEmpty()) {
            item {
                MagicBentoTile(
                    modifier = Modifier.fillMaxWidth(),
                    cornerRadius = 16.dp,
                    contentPadding = 16.dp
                ) {
                    Text(
                        text = if (snap.android.appFilters.isEmpty()) {
                            "暂无可配置的应用来源；开启通知使用权后将自动列举已安装应用与收到的通知来源。"
                        } else {
                            "没有匹配当前搜索或筛选条件的应用来源。"
                        },
                        color = palette.textSecondary,
                        fontSize = 12.sp
                    )
                }
            }
        } else {
            itemsIndexed(filteredApps, key = { _, app -> app.packageName }) { idx, app ->
                AnimatedListRow(index = idx) {
                    MagicBentoTile(
                        modifier = Modifier.fillMaxWidth(),
                        cornerRadius = 14.dp,
                        contentPadding = 12.dp
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                modifier = Modifier.weight(1f)
                            ) {
                                IconBell(
                                    tint = if (app.enabled) palette.accentText else palette.textMuted,
                                    size = 17.dp
                                )
                                Spacer(Modifier.width(12.dp))
                                Column {
                                    Text(
                                        text = app.displayName,
                                        color = palette.textPrimary,
                                        fontSize = 13.5.sp,
                                        fontWeight = FontWeight.Medium
                                    )
                                    Text(
                                        text = if (app.hasLauncherIcon) app.packageName else "${app.packageName} · 无启动入口",
                                        color = palette.textMuted,
                                        fontSize = 11.sp
                                    )
                                }
                            }
                            Switch(
                                checked = app.enabled,
                                onCheckedChange = { controller.toggleAppFilter(app.packageName, it) },
                                colors = phoneBridgeSwitchColors()
                            )
                        }
                    }
                }
            }
        }

        if (snap.recentSentSummaries.isNotEmpty()) {
            item {
                Text(
                    text = "最近转发记录",
                    color = palette.textSecondary,
                    fontSize = 12.sp,
                    fontWeight = FontWeight.Medium,
                    modifier = Modifier.padding(horizontal = 4.dp)
                )
            }
            itemsIndexed(snap.recentSentSummaries, key = { _, ev -> ev.messageId }) { idx, ev ->
                AnimatedListRow(index = idx) {
                    MagicBentoTile(
                        modifier = Modifier.fillMaxWidth(),
                        cornerRadius = 16.dp,
                        contentPadding = 14.dp
                    ) {
                        Column(modifier = Modifier.fillMaxWidth()) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween
                            ) {
                                Text(
                                    text = "${ev.appName} · ${ev.transportLabel}",
                                    color = palette.textPrimary,
                                    fontSize = 13.sp,
                                    fontWeight = FontWeight.SemiBold
                                )
                                Text(
                                    text = if (ev.acked) "已确认" else "等待中",
                                    color = if (ev.acked) palette.successFg else palette.warningFg,
                                    fontSize = 11.5.sp
                                )
                            }
                            Spacer(Modifier.height(4.dp))
                            Text(
                                text = ev.redactedNote,
                                color = palette.textSecondary,
                                fontSize = 12.sp
                            )
                        }
                    }
                }
            }
        }
    }
}

internal fun formatBytes(bytes: Long): String {
    if (bytes < 1024L) return "$bytes B"
    val kb = bytes / 1024.0
    if (kb < 1024.0) return String.format("%.1f KB", kb)
    val mb = kb / 1024.0
    return if (mb < 1024.0) String.format("%.1f MB", mb) else String.format("%.2f GB", mb / 1024.0)
}
