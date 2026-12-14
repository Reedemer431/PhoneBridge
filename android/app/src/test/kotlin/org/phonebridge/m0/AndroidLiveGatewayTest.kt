package org.phonebridge.m0

import com.phonebridge.feature.ui.contracts.UiCommandResult
import com.phonebridge.feature.ui.contracts.UiErrorCode
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Test

class AndroidLiveGatewayTest {
    @Test
    fun repeatedPickerResultsReachTheControllerOnlyWhenTheHostEmitsThem() {
        val waiting = "请在系统选择器中选择已绑定的电脑。"
        val candidates = listOf("192.0.2.10:42736")
        val gateway = AndroidLiveGateway({ error("No Android framework in this JVM test") }) {
            UiCommandResult.ok("picker", waiting)
        }
        assertSame(gateway.pairingResults, gateway.asyncResults)
        gateway.onLanCandidates(candidates)
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        try {
            val controller = PhoneBridgeUiController(liveGateway = gateway, scope = scope)
            val results = mutableListOf<UiCommandResult>()
            scope.launch(start = CoroutineStart.UNDISPATCHED) { gateway.asyncResults.collect { results.add(it) } }

            val cancelled = UiErrorCode.NONE to "已取消系统设备关联。"
            val timedOut = UiErrorCode.LINK_UNAVAILABLE to "系统未发现设备。请开启电脑的蓝牙可发现状态后重试。"
            listOf(cancelled, cancelled, timedOut, timedOut).forEachIndexed { index, (code, message) ->
                controller.completeBluetoothAndCompanionSteps()
                assertEquals(waiting, controller.uiState.value.operationFeedbackMessage)

                val beforeDiscovery = gateway.state.value
                gateway.onLanCandidates(candidates)
                assertEquals(beforeDiscovery, gateway.state.value)
                assertEquals(waiting, controller.uiState.value.operationFeedbackMessage)
                assertEquals(index, results.size)

                gateway.onCompanionResult(code, message)
                assertEquals(index + 1, results.size)
                assertEquals(code, results.last().errorCode)
                assertEquals(message, controller.uiState.value.operationFeedbackMessage)
                assertEquals(code, controller.uiState.value.operationFeedbackErrorCode)
                assertEquals(code == UiErrorCode.NONE, controller.uiState.value.operationFeedbackAccepted)
            }
        } finally {
            scope.cancel()
        }
    }

    @Test
    fun directCommandsRequireBindingAndBothProjectionsShareEachRevision() {
        val gateway = AndroidLiveGateway({ error("No installed binding in this fixture") })
        val extended = gateway.subscribeDirectV1()
        assertEquals(UiErrorCode.DEVICE_UNBOUND, gateway.setWifiDirectEnabled(true).errorCode)
        assertEquals(UiErrorCode.DEVICE_UNBOUND, gateway.setWifiDirectEnabled(false).errorCode)
        val revisions = mutableListOf<Long>()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        try {
            scope.launch(start = CoroutineStart.UNDISPATCHED) {
                extended.collect {
                    assertEquals(it.revision, gateway.state.value.revision)
                    revisions += it.revision
                }
            }
            gateway.onLanCandidates(listOf("192.0.2.12:42736"))
            gateway.onLanCandidates(listOf("192.0.2.12:42736"))
            gateway.onLanCandidates(emptyList())
            assertEquals(listOf(0L, 1L, 2L), revisions)
            assertEquals(extended.value.revision, gateway.state.value.revision)
        } finally { scope.cancel() }
    }
}
