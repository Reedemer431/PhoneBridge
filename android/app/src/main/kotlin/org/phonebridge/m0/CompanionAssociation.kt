package org.phonebridge.m0

import android.app.Activity
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothManager
import android.companion.AssociationInfo
import android.companion.AssociationRequest
import android.companion.BluetoothDeviceFilter
import android.companion.CompanionDeviceManager
import android.content.Context
import android.content.Intent
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import com.phonebridge.feature.ui.contracts.UiErrorCode
import java.util.Locale
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

internal data class CompanionStatus(val associated: Boolean = false, val bonded: Boolean = false)
internal data class PairingSelection(val ref: String, val locator: String, val name: String)

internal data class BindingAssociation(val bindingId: String, val id: Int, val address: String?) {
    fun matches(activeBinding: String, systemId: Int, systemAddress: String?): Boolean =
        activeBinding == bindingId && if (id >= 0) systemId == id
        else address != null && address.equals(systemAddress, ignoreCase = true)
}

@Suppress("DEPRECATION")
internal class CompanionAssociation(
    private val context: Context,
    private val currentBinding: () -> String?,
    private val changed: () -> Unit,
    private val result: (UiErrorCode, String) -> Unit,
    private val pairingOperation: () -> String? = { null },
    private val selected: (String, PairingSelection) -> Boolean = { _, _ -> false },
) {
    private val manager = context.getSystemService(CompanionDeviceManager::class.java)
    private val preferences = context.getSharedPreferences("companion-for-binding", Context.MODE_PRIVATE)
    private val launcher = MutableStateFlow<IntentSender?>(null)
    val picker = launcher.asStateFlow()
    private class Attempt(val target: String, val pairing: Boolean, var pickerLaunched: Boolean = false)
    private var pending: Attempt? = null
    private val main = Handler(Looper.getMainLooper())

    fun begin(bindingId: String): UiErrorCode = begin(bindingId, false)
    fun beginPairing(operation: String): UiErrorCode = begin(operation, true)

    private fun begin(target: String, pairing: Boolean): UiErrorCode {
        val cdm = manager ?: return UiErrorCode.UNSUPPORTED_FEATURE
        if (!context.packageManager.hasSystemFeature(PackageManager.FEATURE_COMPANION_DEVICE_SETUP))
            return UiErrorCode.UNSUPPORTED_FEATURE
        if (pending != null) return UiErrorCode.SESSION_MISMATCH
        val request = AssociationRequest.Builder()
            .addDeviceFilter(BluetoothDeviceFilter.Builder().build())
            .setSingleDevice(false)
            .build()
        val attempt = Attempt(target, pairing)
        val callback = object : CompanionDeviceManager.Callback() {
            override fun onAssociationPending(intentSender: IntentSender) = offer(attempt, intentSender)
            @Suppress("OVERRIDE_DEPRECATION")
            override fun onDeviceFound(chooserLauncher: IntentSender) = offer(attempt, chooserLauncher)
            @Suppress("OVERRIDE_DEPRECATION")
            override fun onFailure(error: CharSequence?) {
                if (pending !== attempt || attempt.pickerLaunched) return
                reset()
                result(UiErrorCode.PLATFORM_ERROR, "系统未能开始设备关联。")
            }
            override fun onFailure(errorCode: Int, error: CharSequence?) {
                if (pending !== attempt || attempt.pickerLaunched) return
                reset()
                failureResult(errorCode)
            }
        }
        pending = attempt
        try {
            if (Build.VERSION.SDK_INT >= 33) cdm.associate(request, context.mainExecutor, callback)
            else cdm.associate(request, callback, main)
        } catch (_: SecurityException) {
            reset()
            return UiErrorCode.PERMISSION_REQUIRED
        } catch (_: IllegalStateException) {
            reset()
            return UiErrorCode.PLATFORM_ERROR
        } catch (_: IllegalArgumentException) {
            reset()
            return UiErrorCode.PLATFORM_ERROR
        }
        return UiErrorCode.NONE
    }

    fun consumePicker(sender: IntentSender): Boolean {
        if (!launcher.compareAndSet(sender, null)) return false
        val attempt = pending ?: return false
        if (!isCurrent(attempt)) {
            reset()
            result(UiErrorCode.SESSION_MISMATCH, "电脑绑定已更新，请重新选择设备。")
            return false
        }
        attempt.pickerLaunched = true
        return true
    }

    fun finish(resultCode: Int, data: Intent?) {
        val attempt = pending?.takeIf { it.pickerLaunched } ?: return
        reset()
        if (!isCurrent(attempt)) {
            result(UiErrorCode.SESSION_MISMATCH, "电脑绑定已更新，本次选择未用于新绑定。")
            return
        }
        if (resultCode != Activity.RESULT_OK) {
            failureResult(resultCode)
            return
        }
        val record = runCatching { selectedAssociation(data) }.getOrNull()
        if (record == null) {
            result(UiErrorCode.PLATFORM_ERROR, "系统尚未确认关联，请重新选择电脑。")
            return
        }
        if (attempt.pairing) {
            val address = record.address ?: return result(UiErrorCode.PLATFORM_ERROR, "系统没有返回可用的蓝牙设备。")
            val locator = if (record.id >= 0) "id:${record.id}" else "address:$address"
            val name = runCatching { device(locator)?.name.orEmpty() }.getOrDefault("")
            if (selected(attempt.target, PairingSelection(java.util.UUID.randomUUID().toString(), locator, name)))
                result(UiErrorCode.NONE, "已选择电脑，请继续完成应用配对。")
            return
        }
        val recorded = preferences.edit().putString("binding", attempt.target)
            .putInt("id", record.id).putString("mac", record.address).commit()
        changed()
        if (recorded) result(UiErrorCode.NONE, "已为当前绑定记录系统关联。")
        else result(UiErrorCode.PLATFORM_ERROR, "无法保存当前电脑的关联状态。")
    }

    private fun associatedDevice(bindingId: String?): Selected? {
        val stored = preferences.getString("binding", null) ?: return null
        if (bindingId == null || bindingId != stored) return null
        val record = BindingAssociation(stored, preferences.getInt("id", -1), preferences.getString("mac", null))
        return runCatching {
            if (Build.VERSION.SDK_INT >= 33) {
                manager?.myAssociations?.firstOrNull { item ->
                    record.matches(bindingId, item.id, item.deviceMacAddress?.toString())
                }?.let { Selected(it.id, it.deviceMacAddress?.toString()) }
            } else {
                manager?.associations?.firstOrNull { record.matches(bindingId, -1, it) }?.let { Selected(-1, it) }
            }
        }.getOrNull()
    }

    fun deviceAddress(bindingId: String): String? = associatedDevice(bindingId)?.address?.uppercase(Locale.ROOT)

    fun device(locator: String): BluetoothDevice? = runCatching {
        val address = if (Build.VERSION.SDK_INT >= 33) {
            manager?.myAssociations?.firstOrNull {
                matchesLocator(locator, it.id, it.deviceMacAddress?.toString())
            }?.deviceMacAddress?.toString()
        } else {
            val expected = locator.removePrefix("address:")
            manager?.associations?.firstOrNull { it.equals(expected, ignoreCase = true) }
        } ?: return null
        context.getSystemService(BluetoothManager::class.java)?.adapter?.getRemoteDevice(address.uppercase(Locale.ROOT))
    }.getOrNull()

    fun cancelPairingPicker() {
        if (pending?.pairing == true && pending?.pickerLaunched == false) reset()
    }

    private fun isCurrent(attempt: Attempt) = attempt.target == if (attempt.pairing) pairingOperation() else currentBinding()

    fun status(bindingId: String?): CompanionStatus {
        val found = associatedDevice(bindingId) ?: return CompanionStatus()
        val address = found.address
        val bonded = address != null && runCatching {
            context.getSystemService(BluetoothManager::class.java)?.adapter
                ?.getRemoteDevice(address.uppercase(Locale.ROOT))?.bondState == BluetoothDevice.BOND_BONDED
        }.getOrDefault(false)
        return CompanionStatus(true, bonded)
    }

    fun pairingStatus(locator: String): CompanionStatus {
        val device = device(locator) ?: return CompanionStatus()
        return CompanionStatus(true, runCatching { device.bondState == BluetoothDevice.BOND_BONDED }.getOrDefault(false))
    }

    private fun offer(attempt: Attempt, sender: IntentSender) {
        if (pending !== attempt || attempt.pickerLaunched) return
        if (isCurrent(attempt)) launcher.value = sender
        else {
            reset()
            result(UiErrorCode.SESSION_MISMATCH, "电脑绑定已更新，请重新选择设备。")
        }
    }

    private fun failureResult(code: Int) {
        when (code) {
            Activity.RESULT_CANCELED, CompanionDeviceManager.RESULT_USER_REJECTED ->
                result(UiErrorCode.NONE, "已取消系统设备关联。")
            CompanionDeviceManager.RESULT_DISCOVERY_TIMEOUT ->
                result(UiErrorCode.LINK_UNAVAILABLE, "系统未发现设备。请开启电脑的蓝牙可发现状态后重试。")
            CompanionDeviceManager.RESULT_SECURITY_ERROR ->
                result(UiErrorCode.PERMISSION_REQUIRED, "系统设备关联缺少授权。")
            else -> result(UiErrorCode.PLATFORM_ERROR, "系统未能完成设备关联。")
        }
    }

    private fun reset() {
        pending = null
        launcher.value = null
    }

    private fun selectedAssociation(data: Intent?): Selected? {
        if (data == null) return null
        if (Build.VERSION.SDK_INT >= 33) {
            val info = data.getParcelableExtra(CompanionDeviceManager.EXTRA_ASSOCIATION, AssociationInfo::class.java)
                ?: return null
            return manager?.myAssociations?.firstOrNull { it.id == info.id }
                ?.let { Selected(it.id, it.deviceMacAddress?.toString()) }
        }
        val device = data.getParcelableExtra<BluetoothDevice>(CompanionDeviceManager.EXTRA_DEVICE) ?: return null
        val address = manager?.associations?.firstOrNull { it.equals(device.address, ignoreCase = true) } ?: return null
        return Selected(-1, address)
    }

    private data class Selected(val id: Int, val address: String?)
}

// Address-based locators survive an OS upgrade from Android 12 to Android 13+.
internal fun matchesLocator(locator: String, id: Int, address: String?): Boolean =
    locator == "id:$id" || (address != null && locator.equals("address:$address", ignoreCase = true))
