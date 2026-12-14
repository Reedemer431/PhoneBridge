package org.phonebridge.m0

import android.Manifest.permission
import android.content.Intent
import android.provider.Settings
import com.phonebridge.feature.ui.ui.SetupStep

internal val APP_LIST_SETTINGS_ACTIONS: List<String> = listOf(
    Settings.ACTION_MANAGE_ALL_APPLICATIONS_SETTINGS,
    Settings.ACTION_MANAGE_APPLICATIONS_SETTINGS,
    Settings.ACTION_APPLICATION_SETTINGS,
)

internal const val NOTIFICATION_ACCESS_SETTINGS_FLAGS: Int = Intent.FLAG_ACTIVITY_NEW_TASK
internal const val APP_DETAILS_SETTINGS_FLAGS: Int = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP
internal const val APP_LIST_SETTINGS_FLAGS: Int = Intent.FLAG_ACTIVITY_NEW_TASK
internal const val TOAST_APP_DETAILS_RESTRICTED: String = "点击右上角“更多” → “解除应用限制”"
internal const val TOAST_APP_LIST_RESTRICTED: String = "在列表中点“PhoneBridge” → 右上角“更多” → “解除应用限制”"

internal fun initialSetupStep(saved: String?, hasBinding: Boolean): SetupStep? = when (saved) {
    SetupStep.PERMISSIONS.name -> SetupStep.PERMISSIONS
    SetupStep.PAIRING.name -> SetupStep.PAIRING
    null -> if (hasBinding) null else SetupStep.PERMISSIONS
    else -> null
}

internal fun nearbyPermissions(sdk: Int): List<String> = buildList {
    if (sdk >= 31) {
        add(permission.BLUETOOTH_CONNECT)
        add(permission.BLUETOOTH_SCAN)
    }
    if (sdk >= 33) add(permission.NEARBY_WIFI_DEVICES)
    else {
        add(permission.ACCESS_FINE_LOCATION)
        add(permission.ACCESS_COARSE_LOCATION)
    }
}

internal fun missingSetupPermissions(sdk: Int, granted: (String) -> Boolean): List<String> =
    buildList {
        addAll(nearbyPermissions(sdk))
        if (sdk >= 33) add(permission.POST_NOTIFICATIONS)
        if (sdk >= 37) add(permission.ACCESS_LOCAL_NETWORK)
        add(permission.CAMERA)
    }.filter { name ->
        !granted(name) || (name == permission.ACCESS_COARSE_LOCATION && !granted(permission.ACCESS_FINE_LOCATION))
    }
