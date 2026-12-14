package org.phonebridge.m0

import android.Manifest.permission
import android.content.Intent
import android.provider.Settings
import com.phonebridge.feature.ui.ui.SetupStep
import org.junit.Assert.*
import org.junit.Test

class InitialSetupTest {
    @Test fun firstInstallUpgradeSkipAndResume() {
        assertEquals(SetupStep.PERMISSIONS, initialSetupStep(null, false))
        assertNull(initialSetupStep(null, true))
        assertNull(initialSetupStep("finished", false))
        assertEquals(SetupStep.PAIRING, initialSetupStep("PAIRING", false))
        assertEquals(SetupStep.PERMISSIONS, initialSetupStep("PERMISSIONS", true))
    }

    @Test fun runtimeRequestsMatchTheDeviceAndExistingGrants() {
        val legacy = setOf(permission.ACCESS_COARSE_LOCATION, permission.ACCESS_FINE_LOCATION, permission.CAMERA)
        val bluetooth = setOf(permission.BLUETOOTH_CONNECT, permission.BLUETOOTH_SCAN)
        val modern = bluetooth + setOf(permission.NEARBY_WIFI_DEVICES, permission.POST_NOTIFICATIONS, permission.CAMERA)
        assertEquals(legacy, missingSetupPermissions(29) { false }.toSet())
        assertEquals(legacy + bluetooth, missingSetupPermissions(32) { false }.toSet())
        assertEquals(modern, missingSetupPermissions(33) { false }.toSet())
        assertEquals(modern + permission.ACCESS_LOCAL_NETWORK, missingSetupPermissions(37) { false }.toSet())
        assertEquals(listOf(permission.CAMERA), missingSetupPermissions(37) { it != permission.CAMERA })
        assertTrue(missingSetupPermissions(37) { true }.isEmpty())
        assertEquals(setOf(permission.ACCESS_FINE_LOCATION, permission.ACCESS_COARSE_LOCATION),
            missingSetupPermissions(32) { it != permission.ACCESS_FINE_LOCATION }.toSet())
    }

    @Test fun restrictedSettingsNavigationUsesIndependentTaskFlagsAndOrderedFallbacks() {
        assertEquals(
            listOf(
                Settings.ACTION_MANAGE_ALL_APPLICATIONS_SETTINGS,
                Settings.ACTION_MANAGE_APPLICATIONS_SETTINGS,
                Settings.ACTION_APPLICATION_SETTINGS,
            ),
            APP_LIST_SETTINGS_ACTIONS,
        )
        assertTrue(NOTIFICATION_ACCESS_SETTINGS_FLAGS and Intent.FLAG_ACTIVITY_NEW_TASK != 0)
        assertTrue(APP_DETAILS_SETTINGS_FLAGS and Intent.FLAG_ACTIVITY_NEW_TASK != 0)
        assertTrue(APP_DETAILS_SETTINGS_FLAGS and Intent.FLAG_ACTIVITY_CLEAR_TOP != 0)
        assertTrue(APP_LIST_SETTINGS_FLAGS and Intent.FLAG_ACTIVITY_NEW_TASK != 0)
        assertTrue(TOAST_APP_DETAILS_RESTRICTED.contains("解除应用限制"))
        assertTrue(TOAST_APP_LIST_RESTRICTED.contains("PhoneBridge"))
        assertTrue(TOAST_APP_LIST_RESTRICTED.contains("解除应用限制"))
    }
}
