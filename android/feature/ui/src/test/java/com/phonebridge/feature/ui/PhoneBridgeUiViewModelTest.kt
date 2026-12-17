package com.phonebridge.feature.ui

import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.input.TextFieldValue
import com.phonebridge.feature.ui.contracts.*
import com.phonebridge.feature.ui.data.LiveAndroidServiceUnavailableGateway
import com.phonebridge.feature.ui.data.SimulatedAndroidGateway
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import com.phonebridge.feature.ui.viewmodel.AppFilterMode
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController
import com.phonebridge.feature.ui.viewmodel.SimulatedFileBatchPreset
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.runTest
import org.junit.Assert.*
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class PhoneBridgeUiViewModelTest {

    private fun createController(scope: TestScope, startLive: Boolean = false): PhoneBridgeUiController {
        return PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = LiveAndroidServiceUnavailableGateway(),
            scope = scope.backgroundScope,
            startInLiveMode = startLive
        )
    }

    @Test
    fun liveManualPairingKeepsEditingStateAndSubmitsLeadingZeroOverBluetoothOnly() = runTest {
        val live = FakeConnectedLiveAndroidGateway()
        val controller = PhoneBridgeUiController(SimulatedAndroidGateway(), live, backgroundScope, true)
        controller.requestStartQrPairing()
        controller.handleCameraPermissionDenied()
        assertEquals(BindingPhase.PAIRING_MANUAL, controller.uiState.value.snapshot.binding.phase)

        val composing = TextFieldValue("00123456", TextRange(2, 4), TextRange(2, 4))
        controller.updateManualCode(composing)
        assertEquals(composing, controller.uiState.value.manualCode)
        assertFalse(controller.uiState.value.canSubmitManualPairing)
        controller.updateManualCode(TextFieldValue("008-９3456", TextRange(5)))
        assertEquals(TextFieldValue("0083456", TextRange(3)), controller.uiState.value.manualCode)
        controller.updateManualCode(TextFieldValue("00834", TextRange(5)))
        controller.updateManualCode(TextFieldValue("00834921", TextRange(8)))
        controller.selectPairingBluetoothDevice()

        assertTrue(controller.uiState.value.canSubmitManualPairing)
        assertTrue(controller.submitManualPairing().accepted)
        assertEquals(Triple("00834921", "local-ref", null), live.lastManualTarget)
    }

    @Test
    fun switchingPairingToLanDiscardsTheBluetoothTarget() = runTest {
        val live = FakeConnectedLiveAndroidGateway()
        val controller = PhoneBridgeUiController(SimulatedAndroidGateway(), live, backgroundScope, true)
        controller.requestStartManualPairing()
        controller.selectPairingBluetoothDevice()
        controller.updateManualCode("00123456")
        controller.setPairingLanFallback(true)

        assertNull(controller.uiState.value.snapshot.binding.selectedBluetoothDeviceRef)
        assertTrue(controller.uiState.value.canSubmitManualPairing)
        assertTrue(controller.submitManualPairing().accepted)
        assertEquals(Triple("00123456", null, "192.168.137.1:49152"), live.lastManualTarget)
    }

    @Test
    fun batchPresetsApplyAcrossSearchResultsAndReportCommonMatches() = runTest {
        val controller = createController(this)
        controller.updateAppFilterSearch("购物")
        assertEquals(1, controller.uiState.value.filteredAppFilters.size)
        assertTrue(controller.setAppFiltersBatch(AppFilterPreset.ALL_ON).accepted)
        assertTrue(controller.uiState.value.snapshot.android.appFilters.all { it.enabled })
        assertTrue(controller.setAppFiltersBatch(AppFilterPreset.ALL_OFF).accepted)
        assertTrue(controller.uiState.value.snapshot.android.appFilters.none { it.enabled })
        val result = controller.setAppFiltersBatch(AppFilterPreset.COMMON_ONLY)
        val enabled = controller.uiState.value.snapshot.android.appFilters.filter { it.enabled }
        assertEquals(listOf("example.messages"), enabled.map { it.packageName })
        assertTrue(result.userMessage.contains("短信"))
    }

    @Test
    fun cameraDeniedMapsToPermissionRequiredAndFallsBackToManual() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.UNBOUND_PAIRING_QR)
        assertEquals(BindingPhase.PAIRING_QR, controller.uiState.value.snapshot.binding.phase)

        val denied = controller.simulateCameraDenied()
        assertFalse(denied.accepted)
        assertEquals(UiErrorCode.PERMISSION_REQUIRED, denied.errorCode)
        assertEquals(BindingPhase.PAIRING_MANUAL, controller.uiState.value.snapshot.binding.phase)

        controller.updateManualCode("11111111")
        val wrong = controller.submitManualPairing()
        assertFalse(wrong.accepted)
        assertEquals(UiErrorCode.INVALID_PAIRING_CODE, wrong.errorCode)
        assertEquals(4, controller.uiState.value.snapshot.binding.remainingManualAttempts)

        controller.updateManualCode(SimulatedAndroidGateway.EXPECTED_SIMULATED_PAIRING_CODE)
        val ok = controller.submitManualPairing()
        assertTrue(ok.accepted)
        assertEquals(BindingPhase.BOUND, controller.uiState.value.snapshot.binding.phase)
    }

    @Test
    fun dualLinksDistinguishNotificationAndTransferRoutes() {
        val lan = LinkState(
            mode = LinkMode.LAN_FULL, bluetoothStandbyReady = true,
            activeCapabilities = listOf("NOTIFICATION_ACK", "LAN_TRANSFER")
        )
        assertEquals("蓝牙同步通知 · 文件与剪贴板走局域网", lan.statusBanner)
        val ready = WifiDirectState(phase = WifiDirectPhase.READY)
        assertEquals("蓝牙同步通知 · 文件与剪贴板走无线直连", lan.copy(direct = ready).statusBanner)
        assertTrue(ready.statusSummary.contains("5 分钟"))
        val joining = LinkState(
            mode = LinkMode.BLUETOOTH_ONLY, direct = WifiDirectState(phase = WifiDirectPhase.JOINING),
            activeCapabilities = listOf("NOTIFICATION_ACK", "RFCOMM_SMALL_TRANSFER", "WIFI_DIRECT_BOOTSTRAP")
        )
        assertTrue(joining.statusBanner.contains("6.5 秒"))
        assertFalse(joining.copy(activeCapabilities = listOf("NOTIFICATION_ACK")).statusBanner.contains("6.5 秒"))
    }

    @Test
    fun planBBluetoothAllowsUpTo5MiBAndRejects5MiBPlus1() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY)

        val state = controller.uiState.value
        assertEquals(AndroidNavTab.DASHBOARD, state.selectedTab)
        assertTrue(state.showBluetoothOnlyBanner)
        assertEquals("当前为蓝牙连接，支持通知、剪贴板与 ≤5 MiB 文件（大文件可用局域网或无线直连）", state.bluetoothBannerText)
        assertTrue(state.canSendFile)
        assertTrue(state.canSendClipboard)
        assertEquals("蓝牙支持 ≤5 MiB，大文件可用局域网或无线直连", state.fileActionSubtitle)
        assertEquals("文字或截图合计 ≤5 MiB", state.clipboardActionSubtitle)
        assertFalse(state.showOperationFeedback)

        // In-flight paused >5 MiB LAN batch MUST have reason=LAN_REQUIRED
        val paused = state.snapshot.transfers.first { it.phase == TransferPhase.PAUSED_BLUETOOTH_ONLY }
        assertEquals(UiErrorCode.LAN_REQUIRED, paused.reason)

        // Home picker default preset: exact 5,242,880 B multi-file batch succeeds over Bluetooth
        val exactOk = controller.pickSimulatedFiles()
        assertTrue(exactOk.accepted)
        assertEquals(UiErrorCode.NONE, exactOk.errorCode)
        assertTrue(controller.uiState.value.showOperationFeedback)
        assertTrue(controller.uiState.value.operationFeedbackAccepted)

        // Home picker over-limit preset: 5,242,881 B batch fails with inline page feedback
        controller.setSimulatedFileBatchPreset(SimulatedFileBatchPreset.OVER_5_MIB_BY_1B)
        assertFalse(controller.uiState.value.showOperationFeedback)
        val overRes = controller.pickSimulatedFiles()
        assertFalse(overRes.accepted)
        assertEquals(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, overRes.errorCode)
        assertTrue(controller.uiState.value.showOperationFeedback)
        assertFalse(controller.uiState.value.operationFeedbackAccepted)
        assertEquals(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, controller.uiState.value.operationFeedbackErrorCode)
        assertEquals("本次发送超过 5 MiB，需局域网连接", controller.uiState.value.operationFeedbackMessage)

        // Clipboard exact 5 MiB PNG succeeds; 5 MiB+1 fails with inline feedback
        controller.setSimulatedClipboardMode(SimulatedClipboardMode.NORMAL_PNG_SMALL)
        assertTrue(controller.sendCurrentClipboard().accepted)

        controller.setSimulatedClipboardMode(SimulatedClipboardMode.OVER_LIMIT_PNG)
        val clipOver = controller.sendCurrentClipboard()
        assertFalse(clipOver.accepted)
        assertEquals(UiErrorCode.BLUETOOTH_SIZE_LIMIT_EXCEEDED, clipOver.errorCode)
        assertTrue(controller.uiState.value.showOperationFeedback)
        assertEquals("本次发送超过 5 MiB，需局域网连接", controller.uiState.value.operationFeedbackMessage)
    }

    @Test
    fun legacyBluetoothWithoutSmallTransferShowsConsistentHomeCopyAndInlineFeedback() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_LEGACY_NOTIFY_ONLY)

        val initial = controller.uiState.value
        assertEquals(AndroidNavTab.DASHBOARD, initial.selectedTab)
        assertTrue(initial.canSendFile)
        assertTrue(initial.canSendClipboard)
        assertEquals("当前为蓝牙连接，仅同步通知（对端尚不支持蓝牙文件与剪贴板传输）", initial.bluetoothBannerText)
        assertEquals("对端尚不支持蓝牙文件传输", initial.fileActionSubtitle)
        assertEquals("对端尚不支持蓝牙剪贴板", initial.clipboardActionSubtitle)
        assertFalse(initial.fileActionSubtitle.contains("5 MiB"))
        assertFalse(initial.showOperationFeedback)

        val fileRes = controller.sendFiles(listOf("content://example.files/small.txt"), listOf(1024L))
        assertFalse(fileRes.accepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, fileRes.errorCode)
        assertTrue(controller.uiState.value.showOperationFeedback)
        assertFalse(controller.uiState.value.operationFeedbackAccepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, controller.uiState.value.operationFeedbackErrorCode)
        assertEquals("对端尚不支持蓝牙文件与剪贴板传输", controller.uiState.value.operationFeedbackMessage)

        controller.dismissOperationFeedback()
        assertFalse(controller.uiState.value.showOperationFeedback)

        val clipRes = controller.sendCurrentClipboard()
        assertFalse(clipRes.accepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, clipRes.errorCode)
        assertTrue(controller.uiState.value.showOperationFeedback)
        assertEquals("对端尚不支持蓝牙文件与剪贴板传输", controller.uiState.value.operationFeedbackMessage)
    }

    @Test
    fun clipboardAnomaliesAndLinkDropMapToCanonicalErrors() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)

        controller.setSimulatedClipboardMode(SimulatedClipboardMode.EMPTY)
        assertEquals(UiErrorCode.CLIPBOARD_EMPTY, controller.sendCurrentClipboard().errorCode)
        assertTrue(controller.uiState.value.showOperationFeedback)
        assertEquals("剪贴板为空", controller.uiState.value.operationFeedbackMessage)

        controller.setSimulatedClipboardMode(SimulatedClipboardMode.UNSUPPORTED_FORMAT)
        assertEquals(UiErrorCode.CLIPBOARD_UNSUPPORTED_FORMAT, controller.sendCurrentClipboard().errorCode)
        assertEquals("当前剪贴板格式不支持", controller.uiState.value.operationFeedbackMessage)

        controller.setSimulatedClipboardMode(SimulatedClipboardMode.BUSY)
        assertEquals(UiErrorCode.CLIPBOARD_BUSY, controller.sendCurrentClipboard().errorCode)
        assertEquals("剪贴板正被占用，请稍后重试", controller.uiState.value.operationFeedbackMessage)

        controller.setSimulatedClipboardMode(SimulatedClipboardMode.NORMAL_TEXT)
        controller.simulateLinkDrop()
        assertEquals(UiErrorCode.LINK_UNAVAILABLE, controller.sendCurrentClipboard().errorCode)
        assertEquals("设备未连接", controller.uiState.value.operationFeedbackMessage)
    }

    @Test
    fun syntheticNotificationsNeverExposeRawOtpInSnapshotAndResendClearsPendingQueue() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.NO_FOCUS_OTP_SEND_DEMO)

        val first = controller.sendSyntheticNotification(SyntheticSendKind.LEADING_ZERO_OTP)
        assertTrue(first.accepted)
        val firstEvent = controller.uiState.value.snapshot.recentSentSummaries.first()
        assertTrue(firstEvent.hasCopyableOtp)
        assertFalse(firstEvent.redactedNote.contains("002718"))
        assertEquals(OtpVisibilityMode.TIMELY, firstEvent.visibility)

        val resend = controller.sendSyntheticNotification(SyntheticSendKind.RESEND_DROP_FIRST_ACK)
        assertTrue(resend.accepted)
        val link = controller.uiState.value.snapshot.link
        assertEquals(2, link.sentFrameCount)
        assertEquals(1, link.resentCount)
        assertEquals(0, link.pendingAckCount)
        assertEquals(firstEvent.messageId, controller.uiState.value.snapshot.recentSentSummaries.first().messageId)
    }

    @Test
    fun audioVolumeUnavailableDisablesVolumeButKeepsToggle() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.AUDIO_VOLUME_UNAVAILABLE)

        val state = controller.uiState.value
        assertTrue(state.showRemoteAudioVolumeUnavailableNotice)
        assertFalse(state.canControlRemoteVolume)
        assertTrue(state.canToggleRemoteAudio)

        val volRes = controller.setRemoteAudioVolume(30)
        assertFalse(volRes.accepted)
        assertEquals(UiErrorCode.AUDIO_SESSION_UNAVAILABLE, volRes.errorCode)

        val offRes = controller.setRemoteAudioEnabled(false)
        assertTrue(offRes.accepted)
        assertEquals(AudioActualState.OFF, controller.uiState.value.snapshot.audio?.actual)
    }

    @Test
    fun liveModeOmitsUnverifiableAudioAndMapsCanonicalErrors() = runTest {
        val controller = createController(this, startLive = true)
        val state = controller.uiState.value
        assertTrue(state.isLiveMode)
        assertEquals(DataSourceMode.LIVE, state.snapshot.sourceMode)
        assertFalse(state.snapshot.hostConnected)
        assertNull(state.snapshot.audio)
        assertFalse(state.canSendFile)

        val clipRes = controller.sendCurrentClipboard()
        assertFalse(clipRes.accepted)
        assertEquals(UiErrorCode.HOST_NOT_CONNECTED, clipRes.errorCode)

        val audioRes = controller.setRemoteAudioEnabled(true)
        assertFalse(audioRes.accepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, audioRes.errorCode)
    }

    @Test
    fun liveModeStartsCleanAutoFillsLanCandidateAndWiresQrManualFiltersAndPermissions() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway()
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        val initial = controller.uiState.value
        assertTrue(initial.isLiveMode)
        assertTrue(initial.snapshot.hostConnected)
        assertEquals("", initial.manualCodeInput)
        assertEquals("192.168.137.1:49152", initial.manualAddressInput)

        // QR pairing submission
        controller.requestStartQrPairing()
        val qrRes = controller.submitQrPairing("pb://v1?sid=live-1&fp=PC1122&tok=0123456789abcdef")
        assertTrue(qrRes.accepted)
        assertEquals("pb://v1?sid=live-1&fp=PC1122&tok=0123456789abcdef", fakeLive.lastSubmittedQr)
        assertEquals(BindingPhase.BOUND, controller.uiState.value.snapshot.binding.phase)

        // Bright-screen suppression & app filter & permission entry
        val supRes = controller.setSuppressWhenScreenUnlocked(true)
        assertTrue(supRes.accepted)
        assertTrue(controller.uiState.value.snapshot.android.suppressWhenPhoneUnlocked)

        val filterRes = controller.toggleAppFilter("com.example.chat", false)
        assertTrue(filterRes.accepted)
        assertFalse(controller.uiState.value.snapshot.android.appFilters.first { it.packageName == "com.example.chat" }.enabled)

        val permRes = controller.openPermissionEntry(PermissionKey.NOTIFICATION_ACCESS)
        assertTrue(permRes.accepted)
        assertEquals(PermissionKey.NOTIFICATION_ACCESS, fakeLive.lastOpenedPermission)
    }

    @Test
    fun liveCameraDeniedFallsBackToManualPreservingOverwriteExisting() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        // Requesting QR while BOUND opens overwrite confirm
        controller.requestStartQrPairing()
        assertTrue(controller.uiState.value.showOverwriteConfirmDialog)

        // Confirm overwrite -> PAIRING_QR with overwriteExisting=true
        controller.confirmOverwriteQr()
        assertEquals(BindingPhase.PAIRING_QR, controller.uiState.value.snapshot.binding.phase)
        assertTrue(controller.uiState.value.isOverwriteInProgressBannerVisible)
        assertTrue(fakeLive.lastOverwriteFlag)

        // Camera permission denied -> switches to PAIRING_MANUAL preserving overwriteExisting=true
        val denied = controller.handleCameraPermissionDenied()
        assertFalse(denied.accepted)
        assertEquals(UiErrorCode.PERMISSION_REQUIRED, denied.errorCode)
        assertEquals(BindingPhase.PAIRING_MANUAL, controller.uiState.value.snapshot.binding.phase)
        assertTrue(fakeLive.lastOverwriteFlag)
    }

    @Test
    fun overwriteBeforeCommitCancelPreservesExistingBinding() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)
        val originalBindingId = controller.uiState.value.snapshot.binding.bindingId
        assertTrue(originalBindingId.isNotEmpty())

        controller.requestStartManualPairing()
        assertTrue(controller.uiState.value.showOverwriteConfirmDialog)

        controller.confirmOverwriteManual()
        assertEquals(BindingPhase.PAIRING_MANUAL, controller.uiState.value.snapshot.binding.phase)
        assertTrue(controller.uiState.value.isOverwriteInProgressBannerVisible)

        val cancelled = controller.cancelPairing()
        assertTrue(cancelled.accepted)
        assertEquals(BindingPhase.BOUND, controller.uiState.value.snapshot.binding.phase)
        assertEquals(originalBindingId, controller.uiState.value.snapshot.binding.bindingId)
        assertFalse(controller.uiState.value.snapshot.binding.isOverwritePending)
    }

    @Test
    fun fiveWrongManualCodesExhaustWindowAndExpiredQrReturnsSessionMismatch() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.UNBOUND_PAIRING_QR)

        val expiredQr = controller.submitQrPairing("pb://v1?sid=old&expired=1")
        assertFalse(expiredQr.accepted)
        assertEquals(UiErrorCode.SESSION_MISMATCH, expiredQr.errorCode)

        controller.requestStartManualPairing()
        controller.updateManualCode("99999999")
        repeat(4) {
            val res = controller.submitManualPairing()
            assertFalse(res.accepted)
            assertEquals(UiErrorCode.INVALID_PAIRING_CODE, res.errorCode)
        }
        val fifth = controller.submitManualPairing()
        assertFalse(fifth.accepted)
        assertEquals(UiErrorCode.PAIRING_ATTEMPTS_EXCEEDED, fifth.errorCode)
        assertEquals(0, controller.uiState.value.snapshot.binding.remainingManualAttempts)
    }

    @Test
    fun appFilterSearchAndModeFilterSupportManyAppsAndNoLauncherSources() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway()
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        assertEquals(3, controller.uiState.value.filteredAppFilters.size)

        controller.selectAppFilterMode(AppFilterMode.NO_LAUNCHER)
        assertEquals(1, controller.uiState.value.filteredAppFilters.size)
        assertEquals("com.android.system.carrier", controller.uiState.value.filteredAppFilters.first().packageName)

        controller.selectAppFilterMode(AppFilterMode.ALL)
        controller.updateAppFilterSearch("chat")
        assertEquals(1, controller.uiState.value.filteredAppFilters.size)
        assertEquals("com.example.chat", controller.uiState.value.filteredAppFilters.first().packageName)
    }

    @Test
    fun companionAssociationConsentCancelAndRebindUpdateInlineFeedbackAndState() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        // 1. Trigger companion picker -> initial prompt
        val start = controller.completeBluetoothAndCompanionSteps()
        assertTrue(start.accepted)
        assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)

        // 2. User cancels system picker -> async snapshot updates inline banner & stays unassociated
        fakeLive.emitAsyncFeedback("已取消系统设备关联。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.snapshot.binding.companionAssociated)
        assertTrue(controller.uiState.value.showOperationFeedback)
        assertTrue(controller.uiState.value.operationFeedbackAccepted)
        assertEquals("已取消系统设备关联。", controller.uiState.value.operationFeedbackMessage)

        // 3. User consents in system picker -> associated for current PC & success banner
        controller.completeBluetoothAndCompanionSteps()
        fakeLive.emitAsyncFeedback("已为当前绑定记录系统关联。", associated = true, bonded = true)
        testScheduler.runCurrent()
        assertTrue(controller.uiState.value.snapshot.binding.companionAssociated)
        assertTrue(controller.uiState.value.snapshot.binding.bluetoothPaired)
        assertTrue(controller.uiState.value.operationFeedbackAccepted)
        assertEquals("已为当前绑定记录系统关联。", controller.uiState.value.operationFeedbackMessage)

        // 4. Rebind to a new PC -> old association is NOT carried over; stale selection reports SESSION_MISMATCH
        fakeLive.rebindToNewPc("b-live-new-pc", "新电脑")
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.snapshot.binding.companionAssociated)
        assertFalse(controller.uiState.value.snapshot.binding.bluetoothPaired)

        fakeLive.emitAsyncFeedback("电脑绑定已更新，本次选择未用于新绑定。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.operationFeedbackAccepted)
        assertEquals(UiErrorCode.SESSION_MISMATCH, controller.uiState.value.operationFeedbackErrorCode)
        assertEquals("电脑绑定已更新，本次选择未用于新绑定。", controller.uiState.value.operationFeedbackMessage)
    }

    @Test
    fun companionAssociationTimeoutAndMissingPermissionSurfaceCanonicalErrors() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        fakeLive.emitAsyncFeedback("系统未发现设备。请开启电脑的蓝牙可发现状态后重试。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.operationFeedbackAccepted)
        assertEquals(UiErrorCode.LINK_UNAVAILABLE, controller.uiState.value.operationFeedbackErrorCode)

        fakeLive.emitAsyncFeedback("系统设备关联缺少授权。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.operationFeedbackAccepted)
        assertEquals(UiErrorCode.PERMISSION_REQUIRED, controller.uiState.value.operationFeedbackErrorCode)
    }

    @Test
    fun repeatedCompanionCancelAndRepeatedDiscoveryTimeoutBothUpdateInlineFeedbackAndErrorCode() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        // Repeated cancel #1 and #2 (with an unrelated background link tick while #2 picker is open)
        controller.completeBluetoothAndCompanionSteps()
        assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)
        fakeLive.emitAsyncFeedback("已取消系统设备关联。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertTrue(controller.uiState.value.operationFeedbackAccepted)
        assertEquals("已取消系统设备关联。", controller.uiState.value.operationFeedbackMessage)

        controller.completeBluetoothAndCompanionSteps()
        assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)
        // Unrelated link update while picker is open must NOT resurrect stale cancel text
        fakeLive.bumpLinkTelemetry()
        testScheduler.runCurrent()
        assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)
        // Actual 2nd cancel callback arrives -> MUST replace waiting prompt
        fakeLive.emitAsyncFeedback("已取消系统设备关联。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertTrue(controller.uiState.value.operationFeedbackAccepted)
        assertEquals("已取消系统设备关联。", controller.uiState.value.operationFeedbackMessage)

        // Repeated discovery timeout #1 and #2 -> BOTH must clear waiting prompt and preserve LINK_UNAVAILABLE
        repeat(2) {
            controller.completeBluetoothAndCompanionSteps()
            assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)
            assertEquals(UiErrorCode.NONE, controller.uiState.value.operationFeedbackErrorCode)

            fakeLive.emitAsyncFeedback("系统未发现设备。请开启电脑的蓝牙可发现状态后重试。", associated = false, bonded = false)
            testScheduler.runCurrent()
            assertFalse(controller.uiState.value.operationFeedbackAccepted)
            assertEquals(UiErrorCode.LINK_UNAVAILABLE, controller.uiState.value.operationFeedbackErrorCode)
            assertEquals("系统未发现设备。请开启电脑的蓝牙可发现状态后重试。", controller.uiState.value.operationFeedbackMessage)
        }
    }

    @Test
    fun asyncResultsFlowDeliversRepeatedCanonicalErrorCodesDirectly() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )
        testScheduler.runCurrent()

        repeat(2) {
            controller.completeBluetoothAndCompanionSteps()
            fakeLive.emitDirectAsyncResult(
                UiCommandResult.fail(UiErrorCode.LINK_UNAVAILABLE, "系统未发现设备。请开启电脑的蓝牙可发现状态后重试。")
            )
            testScheduler.runCurrent()
            assertFalse(controller.uiState.value.operationFeedbackAccepted)
            assertEquals(UiErrorCode.LINK_UNAVAILABLE, controller.uiState.value.operationFeedbackErrorCode)
        }
    }

    @Test
    fun pickerWaitingPromptSurvivesIdenticalLanCandidatesRefreshBeforeSecondResult() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        // 1st picker open -> user cancels
        controller.completeBluetoothAndCompanionSteps()
        fakeLive.emitAsyncFeedback("已取消系统设备关联。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertEquals("已取消系统设备关联。", controller.uiState.value.operationFeedbackMessage)

        // 2nd picker open -> waiting prompt shown
        controller.completeBluetoothAndCompanionSteps()
        assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)

        // Background DNS-SD refresh republishes identical lanCandidates (only revision + 1, no picker callback)
        fakeLive.republishSameCandidatesRevisionOnly()
        testScheduler.runCurrent()
        assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)
        assertTrue(controller.uiState.value.operationFeedbackAccepted)
        assertEquals(UiErrorCode.NONE, controller.uiState.value.operationFeedbackErrorCode)

        // Real 2nd cancel arrives -> replaces waiting prompt with cancel result
        fakeLive.emitAsyncFeedback("已取消系统设备关联。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertEquals("已取消系统设备关联。", controller.uiState.value.operationFeedbackMessage)
        assertEquals(UiErrorCode.NONE, controller.uiState.value.operationFeedbackErrorCode)

        // 3rd picker open -> identical background refresh -> real discovery timeout arrives with LINK_UNAVAILABLE
        controller.completeBluetoothAndCompanionSteps()
        fakeLive.republishSameCandidatesRevisionOnly()
        testScheduler.runCurrent()
        assertEquals("请在系统选择器中选择已绑定的电脑。", controller.uiState.value.operationFeedbackMessage)

        fakeLive.emitAsyncFeedback("系统未发现设备。请开启电脑的蓝牙可发现状态后重试。", associated = false, bonded = false)
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.operationFeedbackAccepted)
        assertEquals(UiErrorCode.LINK_UNAVAILABLE, controller.uiState.value.operationFeedbackErrorCode)
        assertEquals("系统未发现设备。请开启电脑的蓝牙可发现状态后重试。", controller.uiState.value.operationFeedbackMessage)
    }

    @Test
    fun m2ShareIntentDeduplicatesPreservingOrderAndPickerValidatesBindingGeneration() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )
        controller.selectTab(AndroidNavTab.PAIRING)

        // ACTION_SEND_MULTIPLE deduplicates duplicate URIs while preserving selection order, switches to DASHBOARD, and is idempotent per shareKey
        val shareRes = controller.submitSharedSources(
            shareKey = "intent-share-101",
            sourceRefs = listOf(
                "content://media/external/images/2",
                "content://media/external/images/1",
                "content://media/external/images/2"
            )
        )
        assertTrue(shareRes.accepted)
        assertEquals(AndroidNavTab.DASHBOARD, controller.uiState.value.selectedTab)
        assertEquals(
            listOf("content://media/external/images/2", "content://media/external/images/1"),
            fakeLive.lastSentFiles
        )
        assertEquals(1, fakeLive.sendFilesCallCount)

        // Duplicate delivery of the same shareKey across activity recreation does NOT re-send
        val duplicateShare = controller.submitSharedSources(
            shareKey = "intent-share-101",
            sourceRefs = listOf("content://media/external/images/2")
        )
        assertTrue(duplicateShare.accepted)
        assertEquals(1, fakeLive.sendFilesCallCount)

        // Document picker binding generation check: valid token succeeds, stale token after rebind returns SESSION_MISMATCH
        val token = controller.capturePickerBindingToken()
        assertNotNull(token)
        val pickOk = controller.submitPickedFiles(
            sourceRefs = listOf("content://com.android.providers.downloads/doc/9"),
            capturedMode = token!!.first,
            capturedBindingId = token.second
        )
        assertTrue(pickOk.accepted)
        assertEquals(2, fakeLive.sendFilesCallCount)

        fakeLive.rebindToNewPc("b-live-pc-2", "新电脑-B")
        testScheduler.runCurrent()
        val stalePick = controller.submitPickedFiles(
            sourceRefs = listOf("content://com.android.providers.downloads/doc/10"),
            capturedMode = token.first,
            capturedBindingId = token.second
        )
        assertFalse(stalePick.accepted)
        assertEquals(UiErrorCode.SESSION_MISMATCH, stalePick.errorCode)
        assertEquals(2, fakeLive.sendFilesCallCount)
    }

    @Test
    fun m2Over4GiB64BitProgressPausedDisconnectedAndSourceReselectStates() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )

        // > 4 GiB (4,294,967,313 B) transfer with 17 bytes remaining must display 99% (never rounding prematurely to 100%)
        val totalOver4GiB = 4_294_967_313L
        fakeLive.pushTransfer(
            TransferState(
                id = "large-8",
                operationId = "op-large-8",
                displayName = "example.bin",
                isClipboard = false,
                direction = TransferDirection.OUTBOUND,
                bytesTransferred = 4_294_967_296L,
                totalBytes = totalOver4GiB,
                phase = TransferPhase.IN_PROGRESS,
                canCancel = true,
                reason = UiErrorCode.NONE
            )
        )
        testScheduler.runCurrent()
        val inFlight = controller.uiState.value.snapshot.transfers.first()
        assertEquals(99, inFlight.displayPercent)
        assertTrue(inFlight.progressFraction <= 0.99f)

        // Completed > 4 GiB inbound file displays 100% and Download/PhoneBridge outcome
        fakeLive.pushTransfer(
            inFlight.copy(
                direction = TransferDirection.INBOUND,
                bytesTransferred = totalOver4GiB,
                phase = TransferPhase.COMPLETED,
                canCancel = false
            )
        )
        testScheduler.runCurrent()
        val completed = controller.uiState.value.snapshot.transfers.first()
        assertEquals(100, completed.displayPercent)
        assertTrue(completed.completedOutcomeText.contains("Download/PhoneBridge"))

        // URI permission expired -> SOURCE_RESELECT_REQUIRED exposes needsReselect=true
        fakeLive.pushTransfer(
            inFlight.copy(
                id = "reselect-9",
                phase = TransferPhase.FAILED,
                canCancel = false,
                reason = UiErrorCode.SOURCE_RESELECT_REQUIRED
            )
        )
        testScheduler.runCurrent()
        val failedReselect = controller.uiState.value.snapshot.transfers.first { it.id == "reselect-9" }
        assertTrue(failedReselect.needsReselect)
        assertTrue(failedReselect.statusReason.contains("SOURCE_RESELECT_REQUIRED"))

        // Simulated link drop transitions in-flight file to PAUSED_DISCONNECTED + LINK_UNAVAILABLE
        controller.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)
        controller.simulateLinkDrop()
        val paused = controller.uiState.value.snapshot.transfers.first()
        assertEquals(TransferPhase.PAUSED_DISCONNECTED, paused.phase)
        assertEquals(UiErrorCode.LINK_UNAVAILABLE, paused.reason)
    }

    @Test
    fun onlyCommittedIncomingFilesOpenAtTheRecordedLocation() {
        val file = TransferState("id", "batch", "demo.txt", false, TransferDirection.INBOUND, 12L, 12L,
            TransferPhase.COMPLETED, false, savedLocation = "内部存储/文档")
        assertEquals("已存入 内部存储/文档", file.completedOutcomeText)
        assertTrue(file.canOpenReceived)
        assertFalse(file.copy(isClipboard = true).canOpenReceived)
        assertFalse(file.copy(direction = TransferDirection.OUTBOUND).canOpenReceived)
        assertFalse(file.copy(phase = TransferPhase.PAUSED_DISCONNECTED).canOpenReceived)
    }

    @Test
    fun m2LanWithoutTransferCapabilityAndLegacyOpenCommandsReturnUnsupportedFeature() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        fakeLive.setActiveCapabilities(listOf(AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK))
        val controller = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )
        testScheduler.runCurrent()

        val ui = controller.uiState.value
        assertTrue(ui.canSendFile)
        assertEquals("局域网 (仅通知)", ui.linkBadgeText)
        assertEquals("对端尚不支持局域网文件传输", ui.fileActionSubtitle)
        assertEquals("对端尚不支持局域网剪贴板", ui.clipboardActionSubtitle)

        val fileRes = controller.sendFiles(listOf("content://media/external/file/1"))
        assertFalse(fileRes.accepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, fileRes.errorCode)

        val clipRes = controller.sendCurrentClipboard()
        assertFalse(clipRes.accepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, clipRes.errorCode)

        // OPEN_RECEIVED_FILE / OPEN_RECEIVED_FOLDER belong to Windows only
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, controller.openReceivedFile("local-7").errorCode)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, controller.openReceivedFolder("local-7").errorCode)
    }

    @Test
    fun m3SubscribeDirectV1DualProjectionAndLegacyGatewayFallback() = runTest {
        assertEquals(34, UiErrorCode.entries.size)

        // Legacy gateway (subscribeDirectV1() == null) hides Wi-Fi Direct UI and returns UNSUPPORTED_FEATURE
        val legacyLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val legacyController = PhoneBridgeUiController(
            simulatedGateway = SimulatedAndroidGateway(),
            liveGateway = legacyLive,
            scope = backgroundScope,
            startInLiveMode = true
        )
        testScheduler.runCurrent()
        assertNull(legacyController.uiState.value.snapshot.link.direct)
        assertFalse(legacyController.uiState.value.showWifiDirectCard)
        val unsupported = legacyController.setWifiDirectEnabled(true)
        assertFalse(unsupported.accepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, unsupported.errorCode)

        // Simulated gateway exposes strict v1 on [state] and full M3 direct on [subscribeDirectV1]
        val sim = SimulatedAndroidGateway()
        sim.applyScenario(AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY)
        assertNull(sim.state.value.link.direct)
        assertFalse(sim.state.value.link.supportsWifiDirectBootstrap)
        assertNotNull(sim.subscribeDirectV1().value.link.direct)
        assertTrue(sim.subscribeDirectV1().value.link.supportsWifiDirectBootstrap)
    }

    @Test
    fun operationFeedbackExpiresWithoutClearingANewerMessage() = runTest {
        val live = FakeConnectedLiveAndroidGateway()
        val controller = PhoneBridgeUiController(liveGateway = live, scope = backgroundScope)

        controller.recordExternalFeedback(UiCommandResult.ok("operation", "操作已受理"))
        testScheduler.advanceTimeBy(4000)
        assertEquals("操作已受理", controller.uiState.value.lastActionFeedback?.userMessage)

        live.emitAsyncFeedback("手机缺少授权", associated = false, bonded = false)
        testScheduler.runCurrent()
        testScheduler.advanceTimeBy(1000)
        assertEquals(UiErrorCode.PERMISSION_REQUIRED, controller.uiState.value.lastActionFeedback?.errorCode)

        testScheduler.advanceTimeBy(7100)
        testScheduler.runCurrent()
        live.republishSameCandidatesRevisionOnly()
        testScheduler.runCurrent()
        assertNull(controller.uiState.value.lastActionFeedback)
    }

    @Test
    fun m3WifiDirectLifecycleNoPrematureReadyOmitPeerAddressResumeByIdAndIdempotentStop() = runTest {
        val sim = SimulatedAndroidGateway()
        val controller = PhoneBridgeUiController(
            simulatedGateway = sim,
            liveGateway = LiveAndroidServiceUnavailableGateway(),
            scope = backgroundScope,
            startInLiveMode = false
        )

        // Regular LAN_FULL keeps regular LAN without opening redundant GO even when Bluetooth caps are absent
        controller.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)
        val keepLan = controller.setWifiDirectEnabled(true)
        assertTrue(keepLan.accepted)
        assertEquals(LinkMode.LAN_FULL, controller.uiState.value.snapshot.link.mode)
        assertEquals(WifiDirectPhase.OFF, controller.uiState.value.snapshot.link.direct?.phase)

        // Switch to Bluetooth with paused >5 MiB transfer (id = file-paused-lan)
        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY)
        val initialPaused = controller.uiState.value.snapshot.transfers.first { it.id == "file-paused-lan" }
        assertEquals(TransferPhase.PAUSED_BLUETOOTH_ONLY, initialPaused.phase)

        // Start -> NEGOTIATING / JOINING / AUTHENTICATING must NOT prematurely report READY or LAN_FULL
        val start = controller.setWifiDirectEnabled(true)
        assertTrue(start.accepted)
        assertNull(controller.uiState.value.lastActionFeedback)
        assertEquals(WifiDirectPhase.NEGOTIATING, controller.uiState.value.snapshot.link.direct?.phase)
        assertEquals(LinkMode.BLUETOOTH_ONLY, controller.uiState.value.snapshot.link.mode)
        assertTrue(
            controller.uiState.value.snapshot.transfers
                .first { it.id == "file-paused-lan" }
                .statusReason.contains("正在建立无线直连")
        )

        sim.simulateDirectTransition(WifiDirectPhase.JOINING)
        testScheduler.runCurrent()
        assertEquals(LinkMode.BLUETOOTH_ONLY, controller.uiState.value.snapshot.link.mode)
        assertFalse(controller.uiState.value.snapshot.link.isDirectReady)

        sim.simulateDirectTransition(WifiDirectPhase.AUTHENTICATING)
        testScheduler.runCurrent()
        assertEquals(LinkMode.BLUETOOTH_ONLY, controller.uiState.value.snapshot.link.mode)
        assertFalse(controller.uiState.value.snapshot.link.isDirectReady)

        // Authenticated READY -> LAN_FULL + LAN_TRANSFER, peerAddress omitted, paused batch resumed under original ID!
        sim.simulateDirectTransition(WifiDirectPhase.READY)
        testScheduler.runCurrent()
        val readySnap = controller.uiState.value.snapshot
        assertNull(controller.uiState.value.lastActionFeedback)
        assertTrue(readySnap.link.isDirectReady)
        assertEquals(LinkMode.LAN_FULL, readySnap.link.mode)
        assertTrue(readySnap.link.supportsLanTransfer)
        assertEquals("", readySnap.link.peerAddress)
        assertEquals("", sim.state.value.link.peerAddress)
        assertFalse(readySnap.lastCommandFeedback.contains("DIRECT-PB-"))

        val resumed = readySnap.transfers.first { it.id == "file-paused-lan" }
        assertEquals(TransferPhase.IN_PROGRESS, resumed.phase)
        assertEquals(UiErrorCode.NONE, resumed.reason)

        // The visible primary action closes the ready lease, and a repeated stop is idempotent.
        assertTrue(controller.uiState.value.canTriggerWifiDirectAction)
        assertEquals("关闭直连", controller.uiState.value.wifiDirectActionButtonText)
        val stop1 = controller.triggerWifiDirectPrimaryAction()
        val stop2 = controller.setWifiDirectEnabled(false)
        testScheduler.runCurrent()
        assertTrue(stop1.accepted && stop2.accepted)
        assertEquals(WifiDirectPhase.OFF, controller.uiState.value.snapshot.link.direct?.phase)
        assertEquals(UiErrorCode.NONE, controller.uiState.value.snapshot.link.direct?.errorCode)
    }

    @Test
    fun m3WifiDirectErrorMappingLegacyPeerUnsupportedAndUnavailableRetryCopy() = runTest {
        val sim = SimulatedAndroidGateway()
        val controller = PhoneBridgeUiController(
            simulatedGateway = sim,
            liveGateway = LiveAndroidServiceUnavailableGateway(),
            scope = backgroundScope,
            startInLiveMode = false
        )

        // Legacy peer without WIFI_DIRECT_BOOTSTRAP returns UNSUPPORTED_FEATURE
        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_LEGACY_NOTIFY_ONLY)
        val legacyRes = controller.setWifiDirectEnabled(true)
        assertFalse(legacyRes.accepted)
        assertEquals(UiErrorCode.UNSUPPORTED_FEATURE, legacyRes.errorCode)

        // Unavailable / declined -> retains retry entry, updates paused transfer reason, explains onUnavailable ambiguity
        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY)
        sim.simulateDirectTransition(WifiDirectPhase.FAILED, UiErrorCode.DIRECT_JOIN_UNAVAILABLE)
        testScheduler.runCurrent()
        assertEquals(WifiDirectPhase.FAILED, controller.uiState.value.snapshot.link.direct?.phase)
        assertEquals(UiErrorCode.DIRECT_JOIN_UNAVAILABLE, controller.uiState.value.snapshot.link.direct?.errorCode)
        assertTrue(controller.uiState.value.wifiDirectStatusText.contains("可能已取消或网络不可用"))
        assertTrue(controller.uiState.value.canTriggerWifiDirectAction)
        assertEquals("重试直连", controller.uiState.value.wifiDirectActionButtonText)
        assertTrue(
            controller.uiState.value.snapshot.transfers
                .first { it.id == "file-paused-lan" }
                .statusReason.contains("等待直连或局域网恢复")
        )

        // Missing permission surfaces permission shortcut
        sim.simulateDirectTransition(WifiDirectPhase.FAILED, UiErrorCode.PERMISSION_REQUIRED)
        testScheduler.runCurrent()
        assertTrue(controller.uiState.value.showWifiDirectPermissionAction)

        // Hardware unsupported disables start button and returns DIRECT_NO_ADAPTER
        sim.simulateDirectTransition(WifiDirectPhase.OFF, UiErrorCode.NONE, supported = false)
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.canTriggerWifiDirectAction)
        val noAdapter = controller.setWifiDirectEnabled(true)
        assertFalse(noAdapter.accepted)
        assertEquals(UiErrorCode.DIRECT_NO_ADAPTER, noAdapter.errorCode)
    }

    @Test
    fun m3EmptyLivePermissionsDoNotTriggerFalseDegradedBannerAndLinkDropMarksDirectFailed() = runTest {
        val fakeLive = FakeConnectedLiveAndroidGateway(initialPhase = BindingPhase.BOUND)
        val simulated = SimulatedAndroidGateway()
        val controller = PhoneBridgeUiController(
            simulatedGateway = simulated,
            liveGateway = fakeLive,
            scope = backgroundScope,
            startInLiveMode = true
        )
        testScheduler.runCurrent()
        assertFalse(controller.uiState.value.showPermissionDegradedBanner)

        // Link drop while Wi-Fi Direct READY marks direct FAILED + LINK_UNAVAILABLE and pauses file transfers
        controller.switchDataSource(DataSourceMode.SIMULATED)
        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY)
        simulated.simulateDirectTransition(WifiDirectPhase.READY)
        testScheduler.runCurrent()
        assertTrue(controller.uiState.value.snapshot.link.isDirectReady)

        controller.simulateLinkDrop()
        assertEquals(LinkMode.DISCONNECTED, controller.uiState.value.snapshot.link.mode)
        assertEquals(WifiDirectPhase.FAILED, controller.uiState.value.snapshot.link.direct?.phase)
        assertEquals(UiErrorCode.LINK_UNAVAILABLE, controller.uiState.value.snapshot.link.direct?.errorCode)
    }

    @Test
    fun deletesFinishedTransferRecordsAndKeepsActiveTasks() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)
        val active = controller.uiState.value.snapshot.transfers.single()
        assertFalse(active.canDeleteRecord)
        assertEquals(UiErrorCode.INVALID_ARGUMENT, controller.deleteTransferRecord(active.id).errorCode)

        assertTrue(controller.sendCurrentClipboard().accepted)
        val completed = controller.uiState.value.snapshot.transfers.single { it.phase == TransferPhase.COMPLETED }
        assertTrue(completed.canDeleteRecord)
        assertTrue(controller.deleteTransferRecord(completed.id).accepted)
        assertEquals(listOf(active.id), controller.uiState.value.snapshot.transfers.map { it.id })
        assertEquals("进行中 1", controller.uiState.value.transfersCollapsedSummary)

        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY)
        val paused = controller.uiState.value.snapshot.transfers.single { !it.phase.isTerminal }
        assertFalse(paused.canDeleteRecord)
        assertTrue(controller.cancelTransfer(paused.id).accepted)
        val ended = controller.uiState.value.snapshot.transfers
        assertTrue(ended.all { it.canDeleteRecord })
        ended.forEach { assertTrue(controller.deleteTransferRecord(it.id).accepted) }
        assertTrue(controller.uiState.value.snapshot.transfers.isEmpty())
    }

    @Test
    fun transfersQueueCollapseStatePersistsAcrossTabsAndSummarizesPhases() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)

        assertTrue(controller.uiState.value.transfersExpanded)
        assertEquals("进行中 1", controller.uiState.value.transfersCollapsedSummary)

        controller.sendCurrentClipboard()
        assertEquals("进行中 1 · 已完成 1", controller.uiState.value.transfersCollapsedSummary)

        controller.toggleTransfersExpanded()
        assertFalse(controller.uiState.value.transfersExpanded)

        // Switching tabs preserves collapsed preference
        controller.selectTab(AndroidNavTab.NOTIFICATIONS)
        controller.selectTab(AndroidNavTab.DASHBOARD)
        assertFalse(controller.uiState.value.transfersExpanded)

        // Switching to a Bluetooth scenario with paused + failed items updates summary cleanly
        controller.applyScenario(AndroidPrototypeScenario.BLUETOOTH_SMALL_TRANSFER_READY)
        assertFalse(controller.uiState.value.transfersExpanded)
        assertEquals("已暂停 1 · 失败 1", controller.uiState.value.transfersCollapsedSummary)

        controller.setTransfersExpanded(true)
        assertTrue(controller.uiState.value.transfersExpanded)
    }

    @Test
    fun manualDisconnectPreservesBindingPausesTransfersAndAudioAndReconnectRestores() = runTest {
        val controller = createController(this)
        controller.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)
        val originalBindingId = controller.uiState.value.snapshot.binding.bindingId

        assertTrue(controller.uiState.value.canToggleManualConnection)
        assertEquals("断开连接", controller.uiState.value.manualConnectionActionLabel)
        assertFalse(controller.uiState.value.snapshot.link.manuallyDisconnected)

        // Disconnect manually
        val offRes = controller.toggleManualConnection()
        assertTrue(offRes.accepted)
        val offState = controller.uiState.value
        assertEquals(BindingPhase.BOUND, offState.snapshot.binding.phase)
        assertEquals(originalBindingId, offState.snapshot.binding.bindingId)
        assertEquals(LinkMode.DISCONNECTED, offState.snapshot.link.mode)
        assertTrue(offState.snapshot.link.manuallyDisconnected)
        assertEquals("连接", offState.manualConnectionActionLabel)
        assertEquals("已手动断开", offState.manualConnectionStatusLabel)
        assertFalse(offState.canSendFile)
        assertEquals(AudioActualState.OFF, offState.snapshot.audio?.actual)
        assertEquals(true, offState.snapshot.audio?.desiredEnabled)
        assertEquals(TransferPhase.PAUSED_DISCONNECTED, offState.snapshot.transfers.first().phase)

        // Reconnect manually
        val onRes = controller.toggleManualConnection()
        assertTrue(onRes.accepted)
        val onState = controller.uiState.value
        assertEquals(LinkMode.LAN_FULL, onState.snapshot.link.mode)
        assertFalse(onState.snapshot.link.manuallyDisconnected)
        assertEquals("断开连接", onState.manualConnectionActionLabel)
        assertTrue(onState.canSendFile)
        assertEquals(AudioActualState.PLAYING_READY, onState.snapshot.audio?.actual)
        assertEquals(TransferPhase.IN_PROGRESS, onState.snapshot.transfers.first().phase)

        // Passive link drop while connection enabled shows '取消连接'
        controller.simulateLinkDrop()
        assertFalse(controller.uiState.value.snapshot.link.manuallyDisconnected)
        assertEquals("取消连接", controller.uiState.value.manualConnectionActionLabel)
    }

    @Test
    fun dashboardNotificationAccessQuickActionsAppearOnlyWhenNotificationAccessIsDeniedOnConnectedHost() = runTest {
        val disconnectedLive = createController(this, startLive = true)
        assertFalse(disconnectedLive.uiState.value.showNotificationAccessQuickActions)

        val sim = createController(this)
        sim.applyScenario(AndroidPrototypeScenario.LAN_FULL_NORMAL)
        assertFalse(sim.uiState.value.showNotificationAccessQuickActions)

        sim.applyScenario(AndroidPrototypeScenario.PERMISSION_DENIED_DEGRADED)
        assertTrue(sim.uiState.value.showPermissionDegradedBanner)
        assertTrue(sim.uiState.value.showNotificationAccessQuickActions)

        val deniedSnapshot = AndroidUiStateSnapshot(
            sourceMode = DataSourceMode.LIVE,
            hostConnected = true,
            permissions = PermissionState(
                items = listOf(
                    PermissionChecklistItem(
                        key = PermissionKey.NOTIFICATION_ACCESS,
                        granted = false,
                        severity = PermissionSeverity.DEGRADED,
                        canOpenSystemEntry = true,
                        title = "通知使用权",
                        statusLabel = "未授权",
                        detail = "",
                        actionLabel = "打开系统设置",
                    )
                ),
                otpVisibility = OtpVisibilityMode.RESTRICTED,
                otpVisibilitySummary = "需要开启通知使用权。",
            )
        )
        assertTrue(com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState(snapshot = deniedSnapshot).showNotificationAccessQuickActions)
        assertFalse(com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState(snapshot = deniedSnapshot.copy(hostConnected = false)).showNotificationAccessQuickActions)
    }

    @Test
    fun pulseDialTicksAlignWithMarkerAndStayUnlitAtZero() {
        assertFalse(com.phonebridge.feature.ui.ui.isDialTickLit(0, 0f))
        assertFalse(com.phonebridge.feature.ui.ui.isDialTickLit(1, 0f))
        assertTrue(com.phonebridge.feature.ui.ui.isDialTickLit(0, 0.37f))
        assertTrue(com.phonebridge.feature.ui.ui.isDialTickLit(37, 0.37f))
        assertFalse(com.phonebridge.feature.ui.ui.isDialTickLit(38, 0.37f))
        assertTrue(com.phonebridge.feature.ui.ui.isDialTickLit(100, 1.0f))
    }

    private class FakeConnectedLiveAndroidGateway(
        initialPhase: BindingPhase = BindingPhase.UNBOUND
    ) : AndroidPhoneBridgeGateway {
        var lastOverwriteFlag: Boolean = false
        var lastSubmittedQr: String = ""
        var lastManualTarget: Triple<String, String?, String?>? = null
        var lastOpenedPermission: PermissionKey? = null
        var lastSentFiles: List<String> = emptyList()
        var sendFilesCallCount: Int = 0

        private val _state = MutableStateFlow(
            AndroidUiStateSnapshot(
                sourceMode = DataSourceMode.LIVE,
                hostConnected = true,
                binding = BindingState(
                    phase = initialPhase,
                    bindingId = if (initialPhase == BindingPhase.BOUND) "b-live-old" else "",
                    peerDeviceName = if (initialPhase == BindingPhase.BOUND) "旧电脑" else "未绑定电脑",
                    lanCandidates = listOf("192.168.137.1:49152")
                ),
                link = LinkState(
                    mode = if (initialPhase == BindingPhase.BOUND) LinkMode.LAN_FULL else LinkMode.DISCONNECTED,
                    activeCapabilities = listOf(
                        AndroidUiProtocolConstants.CAPABILITY_NOTIFICATION_ACK,
                        AndroidUiProtocolConstants.CAPABILITY_LAN_TRANSFER
                    )
                ),
                android = AndroidStateSection(
                    suppressWhenPhoneUnlocked = false,
                    appFilters = listOf(
                        AppFilterEntry("com.example.chat", "示例聊天", true, true),
                        AppFilterEntry("com.example.sms", "系统短信", true, true),
                        AppFilterEntry("com.android.system.carrier", "运营商服务", false, false)
                    )
                )
            )
        )
        override val state: StateFlow<AndroidUiStateSnapshot> = _state.asStateFlow()
        private val _asyncResults = MutableSharedFlow<UiCommandResult>(extraBufferCapacity = 4)
        override val asyncResults = _asyncResults.asSharedFlow()

        override fun applyScenario(scenario: AndroidPrototypeScenario) = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE")
        override fun setSimulatedClipboardMode(mode: SimulatedClipboardMode) = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE")
        override fun simulateLinkDrop() = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE")

        override fun startQrPairing(overwriteExisting: Boolean): UiCommandResult {
            lastOverwriteFlag = overwriteExisting
            _state.value = _state.value.copy(
                binding = _state.value.binding.copy(phase = BindingPhase.PAIRING_QR, isOverwritePending = overwriteExisting)
            )
            return UiCommandResult.ok("qr", "已开启扫码")
        }

        override fun startManualPairing(overwriteExisting: Boolean): UiCommandResult {
            lastOverwriteFlag = overwriteExisting
            _state.value = _state.value.copy(
                binding = _state.value.binding.copy(
                    phase = BindingPhase.PAIRING_MANUAL, isOverwritePending = overwriteExisting,
                    selectedBluetoothDeviceRef = null, selectedBluetoothDeviceName = null
                )
            )
            return UiCommandResult.ok("manual", "已进入手输")
        }

        override fun simulateCameraDeniedFallback() = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE")
        override fun completeSimulatedQrScan() = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "LIVE")

        override fun submitQrPairing(qrPayload: String): UiCommandResult {
            lastSubmittedQr = qrPayload
            _state.value = _state.value.copy(
                binding = _state.value.binding.copy(
                    phase = BindingPhase.BOUND,
                    bindingId = "b-live-new",
                    peerDeviceName = "测试电脑",
                    isOverwritePending = false
                ),
                link = _state.value.link.copy(mode = LinkMode.LAN_FULL)
            )
            return UiCommandResult.ok("qr-commit", "扫码绑定完成")
        }

        override fun selectPairingBluetoothDevice(): UiCommandResult {
            _state.value = _state.value.copy(binding = _state.value.binding.copy(
                selectedBluetoothDeviceRef = "local-ref", selectedBluetoothDeviceName = "测试电脑"
            ))
            return UiCommandResult.ok("select-pc", "已选择蓝牙电脑")
        }

        override fun submitManualPairing(address: String, eightDigitCode: String) =
            submitManualPairing(eightDigitCode, null, address)

        override fun submitManualPairing(eightDigitCode: String, bluetoothDeviceRef: String?, address: String?): UiCommandResult {
            lastManualTarget = Triple(eightDigitCode, bluetoothDeviceRef, address)
            return UiCommandResult.ok("manual-commit", "手输绑定完成")
        }
        override fun cancelPairing(): UiCommandResult {
            val restored = if (_state.value.binding.bindingId.isNotEmpty()) BindingPhase.BOUND else BindingPhase.UNBOUND
            _state.value = _state.value.copy(
                binding = _state.value.binding.copy(phase = restored, isOverwritePending = false)
            )
            return UiCommandResult.ok("cancel", "已取消")
        }
        override fun completeBluetoothAndCompanionSteps() = UiCommandResult.ok("bt", "请在系统选择器中选择已绑定的电脑。")

        fun emitAsyncFeedback(message: String, associated: Boolean, bonded: Boolean) {
            val errorCode = when {
                message.contains("缺少授权") -> UiErrorCode.PERMISSION_REQUIRED
                message.contains("未发现设备") || message.contains("无法连接") -> UiErrorCode.LINK_UNAVAILABLE
                message.contains("次数已用完") -> UiErrorCode.PAIRING_ATTEMPTS_EXCEEDED
                message.contains("配对码错误") -> UiErrorCode.INVALID_PAIRING_CODE
                message.contains("绑定已更新") || message.contains("已过期") || message.contains("不匹配") || message.contains("未用于新绑定") ->
                    UiErrorCode.SESSION_MISMATCH
                message.contains("格式无效") -> UiErrorCode.INVALID_FRAME
                message.contains("失败") || message.contains("无法") || message.contains("未能") || message.contains("尚未确认") ->
                    UiErrorCode.PLATFORM_ERROR
                else -> UiErrorCode.NONE
            }
            val result = if (errorCode == UiErrorCode.NONE) {
                UiCommandResult.ok("async-companion", message)
            } else {
                UiCommandResult.fail(errorCode, message)
            }
            _state.value = _state.value.copy(
                revision = _state.value.revision + 1,
                binding = _state.value.binding.copy(
                    companionAssociated = associated,
                    bluetoothPaired = bonded
                ),
                lastCommandFeedback = message
            )
            _asyncResults.tryEmit(result)
        }

        fun republishSameCandidatesRevisionOnly() {
            _state.value = _state.value.copy(
                revision = _state.value.revision + 1,
                binding = _state.value.binding.copy(
                    lanCandidates = _state.value.binding.lanCandidates.toList()
                )
            )
        }

        fun bumpLinkTelemetry() {
            _state.value = _state.value.copy(
                revision = _state.value.revision + 1,
                link = _state.value.link.copy(sentFrameCount = (_state.value.link.sentFrameCount ?: 0) + 1)
            )
        }

        fun emitDirectAsyncResult(result: UiCommandResult) {
            _asyncResults.tryEmit(result)
        }

        fun rebindToNewPc(newBindingId: String, peerName: String) {
            _state.value = _state.value.copy(
                revision = _state.value.revision + 1,
                binding = _state.value.binding.copy(
                    phase = BindingPhase.BOUND,
                    bindingId = newBindingId,
                    peerDeviceName = peerName,
                    companionAssociated = false,
                    bluetoothPaired = false
                )
            )
        }
        fun setActiveCapabilities(caps: List<String>) {
            _state.value = _state.value.copy(
                revision = _state.value.revision + 1,
                link = _state.value.link.copy(activeCapabilities = caps)
            )
        }

        fun pushTransfer(tx: TransferState) {
            val rest = _state.value.transfers.filterNot { it.id == tx.id }
            _state.value = _state.value.copy(
                revision = _state.value.revision + 1,
                transfers = listOf(tx) + rest
            )
        }

        override fun unbindDevice() = UiCommandResult.ok("unbind", "ok")
        override fun openPermissionEntry(key: PermissionKey): UiCommandResult {
            lastOpenedPermission = key
            return UiCommandResult.ok("perm", "已打开 $key")
        }
        override fun sendFiles(sourceRefs: List<String>, knownSizesBytes: List<Long?>): UiCommandResult {
            if (_state.value.link.mode == LinkMode.LAN_FULL && !_state.value.link.supportsLanTransfer) {
                return UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "对端尚不支持局域网文件与剪贴板传输")
            }
            sendFilesCallCount += 1
            lastSentFiles = sourceRefs
            return UiCommandResult.ok("op-live-send-$sendFilesCallCount", "已提交发送")
        }
        override fun sendCurrentClipboard(): UiCommandResult {
            if (_state.value.link.mode == LinkMode.LAN_FULL && !_state.value.link.supportsLanTransfer) {
                return UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "对端尚不支持局域网文件与剪贴板传输")
            }
            return UiCommandResult.ok("op-live-clip", "已发送到电脑")
        }
        override fun cancelTransfer(transferId: String) = UiCommandResult.ok("cancel-tx", "已取消")
        override fun deleteTransferRecord(transferId: String) = UiCommandResult.fail(UiErrorCode.CARD_EXPIRED, "该传输记录已不存在。")

        override fun setSuppressWhenScreenUnlocked(enabled: Boolean): UiCommandResult {
            _state.value = _state.value.copy(android = _state.value.android.copy(suppressWhenPhoneUnlocked = enabled))
            return UiCommandResult.ok("suppress", "ok")
        }

        override fun toggleAppFilter(packageName: String, enabled: Boolean): UiCommandResult {
            val updated = _state.value.android.appFilters.map {
                if (it.packageName == packageName) it.copy(enabled = enabled) else it
            }
            _state.value = _state.value.copy(android = _state.value.android.copy(appFilters = updated))
            return UiCommandResult.ok("filter", "ok")
        }

        override fun sendSyntheticNotification(kind: SyntheticSendKind) = UiCommandResult.ok("synth", "ok")
        override fun setRemoteAudioEnabled(enabled: Boolean) = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "Windows-only")
        override fun setRemoteAudioVolume(volumePercent: Int) = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "Windows-only")
        override fun setRemoteAudioMuted(muted: Boolean) = UiCommandResult.fail(UiErrorCode.UNSUPPORTED_FEATURE, "Windows-only")
    }
}
