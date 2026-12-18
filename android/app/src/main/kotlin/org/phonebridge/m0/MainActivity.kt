package org.phonebridge.m0

import android.Manifest
import androidx.compose.runtime.CompositionLocalProvider
import com.phonebridge.feature.ui.ui.DropCapsuleActions
import com.phonebridge.feature.ui.ui.LocalDropCapsule
import com.phonebridge.feature.ui.ui.LocalSharePreference
import com.phonebridge.feature.ui.ui.requestedTab
import com.phonebridge.feature.ui.ui.LocalReceiveLocation
import com.phonebridge.feature.ui.ui.ReceiveLocationActions
import org.phonebridge.platform.ReceiveLocation
import org.phonebridge.platform.LOCATION_ERROR
import android.content.ActivityNotFoundException
import android.content.ComponentName
import android.content.pm.PackageManager
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.enableEdgeToEdge
import androidx.activity.compose.setContent
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.getValue
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.activity.result.IntentSenderRequest
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.repeatOnLifecycle
import com.phonebridge.feature.ui.contracts.BindingPhase
import com.phonebridge.feature.ui.contracts.DataSourceMode
import com.phonebridge.feature.ui.contracts.LinkMode
import com.phonebridge.feature.ui.contracts.PermissionKey
import com.phonebridge.feature.ui.ui.PhoneBridgePrototypeApp
import com.phonebridge.feature.ui.ui.SetupStep
import com.phonebridge.feature.ui.ui.UserGuide
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.phonebridge.platform.NotificationProbeService
import android.view.DragEvent
import android.view.View

class MainActivity : ComponentActivity() {
    private val location by lazy { ReceiveLocation(applicationContext) }
    private var locationLabel by mutableStateOf("")
    private val directoryPicker = registerForActivityResult(object : ActivityResultContracts.OpenDocumentTree() {
        override fun createIntent(context: android.content.Context, input: Uri?) =
            super.createIntent(context, input).putExtra(Intent.EXTRA_LOCAL_ONLY, true)
    }) { tree ->
        if (tree != null) selectLocation(tree)
    }

    private fun selectLocation(tree: Uri?) {
        lifecycleScope.launch {
            val ok = withContext(Dispatchers.IO) { runCatching { location.choose(tree) }.isSuccess }
            locationLabel = location.label
            Toast.makeText(this@MainActivity, if (ok) "新文件将存入 $locationLabel" else LOCATION_ERROR, Toast.LENGTH_LONG).show()
        }
    }

    private lateinit var liveGateway: AndroidLiveGateway
    private val sharing by lazy { ShareSettings(this) }
    private var navigation by mutableStateOf(0)

    private fun navigate(intent: Intent) {
        val target = requestedTab(intent.getStringExtra(EXTRA_OPEN_TAB), setupStep != null)
        intent.removeExtra(EXTRA_OPEN_TAB)
        if (target != null) {
            navigation++
            controller.selectTab(target)
        }
    }

    private lateinit var controller: PhoneBridgeUiController
    private var warmPicker: java.io.Closeable? = null
    private var filePickerBinding: String? = null
    private var filePickerMode: DataSourceMode? = null
    private val clipboardOwner = Any()
    private val wifiPromptOwner = Any()
    private var wifiPanelId: String? = null
    private var dropCapsuleEnabled by mutableStateOf(false)
    private var overlayPermissionGranted by mutableStateOf(false)
    private var pendingDropCapsuleEnable = false
    private val setupPrefs by lazy { getSharedPreferences("first-run", MODE_PRIVATE) }
    private var setupStep by mutableStateOf<SetupStep?>(null)
    private val filePicker = registerForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        val binding = filePickerBinding
        val mode = filePickerMode
        filePickerBinding = null
        filePickerMode = null
        try {
            if (uris.isEmpty() || mode == null || !::controller.isInitialized) return@registerForActivityResult
            if (uris.any { it.scheme != "content" }) {
                Toast.makeText(this, "无法读取选中的文件。", Toast.LENGTH_SHORT).show()
                return@registerForActivityResult
            }
            controller.submitPickedFiles(uris.map(Uri::toString), mode, binding)
        } finally {
            warmPicker?.close()
            warmPicker = null
        }
    }
    private val companionPicker = registerForActivityResult(ActivityResultContracts.StartIntentSenderForResult()) {
        if (::liveGateway.isInitialized) liveGateway.finishCompanion(it.resultCode, it.data)
    }
    private val scanner = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { result ->
        val payload = result.data?.getStringExtra(QrScanActivity.PAYLOAD)
        if (payload != null) controller.submitQrPairing(payload)
        else if (result.data?.getBooleanExtra(QrScanActivity.UNAVAILABLE, false) == true)
            controller.handleCameraPermissionDenied()
    }
    private val requestScanner = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) openScanner()
        else controller.handleCameraPermissionDenied()
        liveGateway.refresh()
    }
    private val permissionRequest = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) {
        if (::liveGateway.isInitialized) liveGateway.refresh()
    }
    private val wifiPanel = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        val id = wifiPanelId
        wifiPanelId = null
        if (::liveGateway.isInitialized && id != null) {
            liveGateway.directWifiPrompt.panelClosed(id)
            if (lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) {
                liveGateway.directWifiPrompt.pending.value?.let(::openDirectWifiPanel)
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        locationLabel = location.label
        filePickerBinding = savedInstanceState?.getString(FILE_PICKER_BINDING)
        filePickerMode = DataSourceMode.entries.firstOrNull { it.name == savedInstanceState?.getString(FILE_PICKER_MODE) }
        wifiPanelId = savedInstanceState?.getString(WIFI_PANEL_ID)
        pendingDropCapsuleEnable = savedInstanceState?.getBoolean(PENDING_DROP_CAPSULE) ?: false
        liveGateway = AndroidLiveGateway.get(this)
        dropCapsuleEnabled = liveGateway.isDropCapsuleEnabled()
        overlayPermissionGranted = Settings.canDrawOverlays(this)
        liveGateway.setClipboardFocus(clipboardOwner, hasWindowFocus())
        controller = PhoneBridgeUiController(
            liveGateway = liveGateway,
            scope = lifecycleScope,
        )
        val savedTab = savedInstanceState?.getString(SELECTED_TAB)
        AndroidNavTab.entries.firstOrNull { it.name == savedTab }?.let(controller::selectTab)
        restoreSetup(intent)
        navigate(intent)
        setContent {
            var bootEnabled by remember { mutableStateOf(BootReceiver.isEnabled(this)) }
            var showGuide by rememberSaveable(navigation) { mutableStateOf(false) }
            if (showGuide) {
                BackHandler { showGuide = false }
                UserGuide { showGuide = false }
                return@setContent
            }
            BackHandler(enabled = setupStep != null) {
                setSetupPage(if (setupStep == SetupStep.PAIRING) SetupStep.PERMISSIONS else null)
            }
            val currentTab = controller.uiState.collectAsState().value.selectedTab
            BackHandler(enabled = setupStep == null && currentTab != AndroidNavTab.DASHBOARD) {
                controller.selectTab(AndroidNavTab.DASHBOARD)
            }
            val storage = ReceiveLocationActions(locationLabel, {
                runCatching { directoryPicker.launch(location.selected?.let(Uri::parse)) }
                    .onFailure { Toast.makeText(this, "未找到系统文件选择器", Toast.LENGTH_SHORT).show() }
            }, { selectLocation(null) })
            val dropCapsule = DropCapsuleActions(
                enabled = dropCapsuleEnabled,
                overlayGranted = overlayPermissionGranted,
                onToggle = ::toggleDropCapsule,
            )
            CompositionLocalProvider(LocalReceiveLocation provides storage, LocalDropCapsule provides dropCapsule, LocalSharePreference provides sharing.actions()) {
                PhoneBridgePrototypeApp(
                    navigation = navigation,
                    currentVersion = androidx.compose.runtime.remember {
                        packageManager.getPackageInfo(packageName, 0).versionName.orEmpty()
                    },
                    controller = controller,
                    onOpenSystemPermission = ::openSystemPermission,
                    onPickFilesRequested = { requestFiles() },
                    onPickMediaRequested = { requestFiles(arrayOf("image/*", "video/*")) },
                    notificationTestStatus = liveGateway.deliveryTest.status.collectAsState().value,
                    onNotificationTest = liveGateway.deliveryTest::start,
                    onRequestQrScan = ::requestScan,
                    setupStep = setupStep,
                    onSetupStepChange = ::setSetupPage,
                    onOpenUserGuide = { showGuide = true },
                    onRequestMissingPermissions = ::requestSetupPermissions,
                    bootEnabled = bootEnabled,
                    onBootEnabledChange = { enabled ->
                        runCatching { BootReceiver.setEnabled(this, enabled) }.onFailure {
                            Toast.makeText(this, "无法更改开机自启动设置。", Toast.LENGTH_SHORT).show()
                        }
                        bootEnabled = BootReceiver.isEnabled(this)
                    },
                )
            }
        }
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    liveGateway.state.map { it.binding.phase in setOf(BindingPhase.BOUND, BindingPhase.PENDING_COMMIT) }
                        .distinctUntilChanged().collect { needsService ->
                            val service = Intent(this@MainActivity, PhoneBridgeLinkService::class.java)
                            if (needsService) runCatching { startForegroundService(service) }
                            else if (!liveGateway.hasBinding()) stopService(service)
                        }
                }
                launch {
                    liveGateway.pairingToasts.collect {
                        Toast.makeText(this@MainActivity, it.userMessage, Toast.LENGTH_LONG).show()
                    }
                }
                launch {
                    liveGateway.companionPicker.collect { sender ->
                        if (sender != null && liveGateway.consumeCompanionPicker(sender)) {
                            try { companionPicker.launch(IntentSenderRequest.Builder(sender).build()) }
                            catch (_: IllegalStateException) { liveGateway.finishCompanion(RESULT_CANCELED, null) }
                        }
                    }
                }
            }
        }
        window.decorView.setOnDragListener(View.OnDragListener { _, event ->
            when (event.action) {
                DragEvent.ACTION_DRAG_STARTED -> event.localState == null && event.clipDescription?.mimeTypeCount != 0
                DragEvent.ACTION_DROP -> handleDrop(event)
                else -> true
            }
        })
    }

    private fun toggleDropCapsule(enable: Boolean) {
        if (!enable) {
            pendingDropCapsuleEnable = false
            liveGateway.setDropCapsuleEnabled(false)
            dropCapsuleEnabled = false
            hint("已关闭顶部灵动投递胶囊")
            return
        }
        val granted = Settings.canDrawOverlays(this)
        overlayPermissionGranted = granted
        if (granted) {
            pendingDropCapsuleEnable = false
            liveGateway.setDropCapsuleEnabled(true)
            dropCapsuleEnabled = true
            if (liveGateway.hasBinding()) {
                runCatching { startForegroundService(Intent(this, PhoneBridgeLinkService::class.java)) }
                hint("已开启顶部灵动投递胶囊")
            } else {
                hint("已开启，绑定电脑后将在后台连接期间生效")
            }
            return
        }
        pendingDropCapsuleEnable = true
        val specific = Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION, Uri.parse("package:$packageName"))
        val opened = tryOpenSettings(specific) || tryOpenSettings(Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION))
        if (opened) {
            Toast.makeText(this, "请授予悬浮窗权限以启用顶部灵动投递胶囊", Toast.LENGTH_LONG).show()
        } else {
            pendingDropCapsuleEnable = false
            Toast.makeText(this, "无法打开系统悬浮窗设置，请在应用管理中手动授予悬浮窗权限。", Toast.LENGTH_LONG).show()
        }
    }

    private fun requestScan() {
        if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) openScanner()
        else requestScanner.launch(Manifest.permission.CAMERA)
    }

    private fun requestFiles(types: Array<String> = arrayOf("*/*")) {
        val (mode, binding) = controller.capturePickerBindingToken() ?: return
        if (filePickerBinding != null) return
        filePickerBinding = binding
        filePickerMode = mode
        try {
            if (mode == DataSourceMode.LIVE) warmPicker = liveGateway.preparePicker()
            filePicker.launch(types)
        } catch (_: android.content.ActivityNotFoundException) {
            warmPicker?.close()
            warmPicker = null
            filePickerBinding = null
            filePickerMode = null
            Toast.makeText(this, "无法打开系统文件选择器。", Toast.LENGTH_SHORT).show()
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        filePickerBinding?.let { outState.putString(FILE_PICKER_BINDING, it) }
        filePickerMode?.let { outState.putString(FILE_PICKER_MODE, it.name) }
        wifiPanelId?.let { outState.putString(WIFI_PANEL_ID, it) }
        outState.putBoolean(PENDING_DROP_CAPSULE, pendingDropCapsuleEnable)
        outState.putString(SELECTED_TAB, controller.uiState.value.selectedTab.name)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        restoreSetup(intent)
        navigate(intent)
    }

    private fun restoreSetup(intent: Intent) {
        val saved = setupPrefs.getString("step", null)
        setupStep = initialSetupStep(saved, liveGateway.hasBinding())
        if (saved == null && setupStep == null) setSetupPage(null)
    }

    private fun setSetupPage(step: SetupStep?) {
        setupPrefs.edit().putString("step", step?.name ?: "finished").apply()
        setupStep = step
    }

    override fun onPostResume() {
        super.onPostResume()
        if (setupStep == SetupStep.PERMISSIONS && !setupPrefs.contains("step") && !setupPrefs.getBoolean("permissionsRequested", false)) {
            setupPrefs.edit().putBoolean("permissionsRequested", true).apply()
            requestSetupPermissions()
        }
    }

    private fun requestSetupPermissions() {
        val missing = missingSetupPermissions(Build.VERSION.SDK_INT) {
            checkSelfPermission(it) == PackageManager.PERMISSION_GRANTED
        }
        if (missing.isNotEmpty()) permissionRequest.launch(missing.toTypedArray())
    }

    private fun hint(message: String) = Toast.makeText(this, message, Toast.LENGTH_SHORT).show()

    private fun handleDrop(event: DragEvent): Boolean {
        val clip = event.clipData ?: return false
        val inputs = runCatching {
            val items = List(clip.itemCount) { clip.getItemAt(it) }
            shareInputs(items.mapNotNull { it.uri }, null, items.mapNotNull { it.text?.toString() })
        }.getOrElse { hint("请拖入文字或最多 64 项文件"); return false }
        val origin = liveGateway.boundTargetBindingId()
        if (!shareMatches(origin, origin, null)) {
            hint("请先绑定电脑")
            return false
        }
        val permission = if (inputs.first.isEmpty()) null else
            runCatching { requestDragAndDropPermissions(event) }.getOrNull()
                ?: run { hint("未获得拖放读取权限，请使用系统分享"); return false }
        liveGateway.captureAndSubmitShareAsync(
            origin = origin,
            uris = inputs.first,
            text = inputs.second,
            shortcut = null,
            grant = ShareGrant { permission?.release() },
            fromDrop = true,
        )
        return true
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (::liveGateway.isInitialized) liveGateway.setClipboardFocus(clipboardOwner, hasFocus)
    }

    override fun onDestroy() {
        warmPicker?.close()
        if (::liveGateway.isInitialized) liveGateway.setClipboardFocus(clipboardOwner, false)
        super.onDestroy()
    }

    private fun openScanner() {
        scanner.launch(Intent(this, QrScanActivity::class.java))
    }

    override fun onResume() {
        super.onResume()
        sharing.reload()
        if (::liveGateway.isInitialized) {
            val granted = Settings.canDrawOverlays(this)
            overlayPermissionGranted = granted
            if (pendingDropCapsuleEnable) {
                pendingDropCapsuleEnable = false
                if (granted) {
                    liveGateway.setDropCapsuleEnabled(true)
                    if (liveGateway.hasBinding()) {
                        runCatching { startForegroundService(Intent(this, PhoneBridgeLinkService::class.java)) }
                        hint("已开启顶部灵动投递胶囊")
                    } else {
                        hint("已开启，绑定电脑后将在后台连接期间生效")
                    }
                } else {
                    hint("未授予悬浮窗权限，顶部灵动投递胶囊未开启")
                }
            } else {
                liveGateway.notifyDropCapsuleChanged()
            }
            dropCapsuleEnabled = liveGateway.isDropCapsuleEnabled()
            liveGateway.directWifiPrompt.resumed(wifiPromptOwner, ::openDirectWifiPanel)
            liveGateway.refresh()
        }
    }

    override fun onPause() {
        if (::liveGateway.isInitialized) liveGateway.directWifiPrompt.paused(wifiPromptOwner)
        super.onPause()
    }

    private fun openDirectWifiPanel(id: String) {
        if (wifiPanelId != null || !liveGateway.directWifiPrompt.claimPanel(wifiPromptOwner, id)) return
        wifiPanelId = id
        for (action in listOf(Settings.Panel.ACTION_WIFI, Settings.ACTION_WIFI_SETTINGS)) {
            try {
                wifiPanel.launch(Intent(action))
                return
            } catch (_: ActivityNotFoundException) {
                // Some Android builds only expose the full Wi-Fi settings activity.
            } catch (_: SecurityException) { }
        }
        wifiPanelId = null
        liveGateway.directWifiPrompt.panelClosed(id)
    }

    private fun tryOpenSettings(intent: Intent): Boolean = try {
        startActivity(intent)
        true
    } catch (_: ActivityNotFoundException) {
        false
    } catch (_: SecurityException) {
        false
    }

    private fun openNotificationAccess() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val listener = ComponentName(this, NotificationProbeService::class.java)
            val detail = Intent(Settings.ACTION_NOTIFICATION_LISTENER_DETAIL_SETTINGS)
                .putExtra(Settings.EXTRA_NOTIFICATION_LISTENER_COMPONENT_NAME, listener.flattenToString())
                .addFlags(NOTIFICATION_ACCESS_SETTINGS_FLAGS)
            if (tryOpenSettings(detail)) return
        }
        val fallback = Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)
            .addFlags(NOTIFICATION_ACCESS_SETTINGS_FLAGS)
        if (!tryOpenSettings(fallback)) {
            Toast.makeText(this, "请在系统设置中搜索「通知使用权」，选择 PhoneBridge。", Toast.LENGTH_LONG).show()
        }
    }

    private fun openAppDetailsSettings() {
        val details = Intent(
            Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
            Uri.fromParts("package", packageName, null),
        ).addFlags(APP_DETAILS_SETTINGS_FLAGS)
        if (tryOpenSettings(details)) {
            Toast.makeText(this, TOAST_APP_DETAILS_RESTRICTED, Toast.LENGTH_LONG).show()
        } else {
            Toast.makeText(this, "请打开系统设置 → 应用 → 应用管理 → PhoneBridge。", Toast.LENGTH_LONG).show()
        }
    }

    private fun openAppListSettings() {
        for (action in APP_LIST_SETTINGS_ACTIONS) {
            if (tryOpenSettings(Intent(action).addFlags(APP_LIST_SETTINGS_FLAGS))) {
                Toast.makeText(this, TOAST_APP_LIST_RESTRICTED, Toast.LENGTH_LONG).show()
                return
            }
        }
        Toast.makeText(this, "请打开系统设置 → 应用 → 应用管理 → PhoneBridge → 右上角“更多” → “解除应用限制”。", Toast.LENGTH_LONG).show()
    }

    private fun openSystemPermission(key: String) {
        when (key) {
            PermissionKey.SMS.name -> Unit // The live gateway opens the current default SMS application's notification settings.
            PermissionKey.NOTIFICATION_ACCESS.name, "notification_listener" -> openNotificationAccess()
            "app_details" -> openAppDetailsSettings()
            "app_list" -> openAppListSettings()
            PermissionKey.CAMERA.name -> permissionRequest.launch(arrayOf(Manifest.permission.CAMERA))
            PermissionKey.LOCAL_NETWORK.name -> if (Build.VERSION.SDK_INT >= 37)
                permissionRequest.launch(arrayOf(Manifest.permission.ACCESS_LOCAL_NETWORK))
            PermissionKey.BLUETOOTH_NEARBY.name -> permissionRequest.launch(nearbyPermissions(Build.VERSION.SDK_INT).toTypedArray())
            PermissionKey.FOREGROUND_NOTIFICATION.name -> if (Build.VERSION.SDK_INT >= 33)
                permissionRequest.launch(arrayOf(Manifest.permission.POST_NOTIFICATIONS))
            else startActivity(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, packageName))
            PermissionKey.BATTERY_OPTIMIZATION.name ->
                startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
            else -> openAppDetailsSettings()
        }
    }

    private companion object {
        const val FILE_PICKER_BINDING = "phonebridge.file-picker.binding"
        const val FILE_PICKER_MODE = "phonebridge.file-picker.mode"
        const val WIFI_PANEL_ID = "phonebridge.direct-wifi-panel"
        const val PENDING_DROP_CAPSULE = "phonebridge.drop-capsule.pending"
        const val SELECTED_TAB = "phonebridge.selected-tab"
    }
}
