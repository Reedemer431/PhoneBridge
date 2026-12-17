package org.phonebridge.m0

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.SystemClock
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import org.phonebridge.platform.PhoneTransfers
import android.widget.Toast

/**
 * Transparent, zero-UI entry for system ShareSheet / Direct Share / Atom Island "More" /
 * ACTION_PROCESS_TEXT ("发送到电脑") and overlay drop URI permission handoff.
 * Retain the transparent owner only through preflight and a necessary Wi-Fi panel.
 */
class SendToComputerActivity : Activity() {
    private val main = Handler(Looper.getMainLooper())
    private val prompt by lazy { AndroidLiveGateway.get(this).directWifiPrompt }
    private var panel: String? = null
    private var waitUntil = 0L
    private val timeout = object : Runnable {
        override fun run() {
            if (panel != null || isDestroyed || isFinishing) return
            if (!prompt.wifiOff || SystemClock.elapsedRealtime() >= waitUntil) finishQuietly()
            else main.postDelayed(this, 150)
        }
    }

    override fun onResume() {
        super.onResume()
        if (!isFinishing) prompt.resumed(this, ::openPanel)
    }

    override fun onPause() {
        prompt.paused(this)
        super.onPause()
    }

    override fun onDestroy() {
        main.removeCallbacks(timeout)
        super.onDestroy()
    }

    private fun captured(expectsDirect: Boolean) = runOnUiThread {
        if (isDestroyed || isFinishing || panel != null) return@runOnUiThread
        if (expectsDirect && prompt.wifiOff) {
            waitUntil = SystemClock.elapsedRealtime() + PhoneTransfers.TURBO_WAIT_MS
            main.post(timeout)
        } else finishQuietly()
    }

    @Suppress("DEPRECATION")
    private fun openPanel(id: String) {
        if (panel != null || !prompt.claimPanel(this, id)) return
        panel = id
        for (action in listOf(Settings.Panel.ACTION_WIFI, Settings.ACTION_WIFI_SETTINGS)) {
            if (runCatching { startActivityForResult(Intent(action), WIFI_REQUEST) }.isSuccess) return
        }
        prompt.panelClosed(id)
        finishQuietly()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putString("wifiPanel", panel)
    }

    @Deprecated("Legacy activity result for the transparent share entry")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == WIFI_REQUEST) {
            panel?.let(prompt::panelClosed)
            finishQuietly()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        overrideNoTransition()
        if (savedInstanceState != null) {
            panel = savedInstanceState.getString("wifiPanel")
            if (panel == null) finishQuietly()
            return // Never submit the same share twice on recreation.
        }
        val incoming = intent
        if (incoming == null || incoming.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY != 0) {
            finishQuietly()
            return
        }
        val gateway = AndroidLiveGateway.get(this)
        if (gateway.hasBinding()) {
            runCatching { startForegroundService(Intent(this, PhoneBridgeLinkService::class.java)) }
        }
        when (incoming.action) {
            ACTION_OVERLAY_DROP -> handleOverlayDrop(gateway, incoming)
            Intent.ACTION_PROCESS_TEXT -> handleProcessText(gateway, incoming)
            Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE -> handleShare(gateway, incoming)
            else -> finishQuietly()
        }
    }

    private fun handleOverlayDrop(gateway: AndroidLiveGateway, intent: Intent) {
        val token = intent.getStringExtra(EXTRA_DROP_TOKEN)
        val entry = token?.let { DropCapsuleOverlay.pendingDrops.take(it, SystemClock.elapsedRealtime()) }
        if (entry == null) {
            finishQuietly()
            return
        }
        val (origin, drop) = entry
        if (!shareMatches(origin, gateway.boundTargetBindingId(), null)) {
            hint(if (gateway.boundTargetBindingId().isEmpty()) "请先绑定电脑" else "电脑已更换，请重新拖放")
            finishQuietly()
            return
        }
        val permission = runCatching { requestDragAndDropPermissions(drop.event) }.getOrNull()
        val grant = ShareGrant { permission?.release() }
        gateway.captureAndSubmitShareAsync(
            origin = origin,
            uris = drop.uris,
            text = drop.text,
            shortcut = null,
            grant = grant,
            fromDrop = true,
            onCaptureFinished = ::captured,
        )
    }

    private fun handleProcessText(gateway: AndroidLiveGateway, intent: Intent) {
        setResult(RESULT_CANCELED)
        val inputs = runCatching { processTextInput(intent.getCharSequenceExtra(Intent.EXTRA_PROCESS_TEXT)) }
            .getOrElse {
                hint("请先选中要发送到电脑的文字")
                finishQuietly()
                return
            }
        val origin = gateway.boundTargetBindingId()
        if (!shareMatches(origin, origin, null)) {
            hint("请先绑定电脑")
            finishQuietly()
            return
        }
        gateway.captureAndSubmitShareAsync(
            origin = origin,
            uris = emptyList(),
            text = inputs.second,
            shortcut = null,
            grant = ShareGrant {},
            fromDrop = false,
            onCaptureFinished = ::captured,
        )
    }

    @Suppress("DEPRECATION")
    private fun handleShare(gateway: AndroidLiveGateway, intent: Intent) {
        val preparation = gateway.preparePicker()
        try { readShare(gateway, intent) } finally { preparation?.close() }
    }

    @Suppress("DEPRECATION")
    private fun readShare(gateway: AndroidLiveGateway, intent: Intent) {
        val inputs = runCatching {
            val clip = intent.clipData
            val items = if (clip == null) emptyList() else List(clip.itemCount) { clip.getItemAt(it) }
            val uris = items.mapNotNull { it.uri }.toMutableList()
            if (intent.action == Intent.ACTION_SEND) {
                intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)?.let(uris::add)
            } else {
                intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)?.let(uris::addAll)
            }
            val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
                ?: intent.getCharSequenceArrayListExtra(Intent.EXTRA_TEXT)?.joinToString("\n")
            shareInputs(uris, text, items.mapNotNull { it.text?.toString() })
        }.getOrElse {
            hint("无法读取分享内容，请选择文字或最多 64 项文件")
            finishQuietly()
            return
        }
        val shortcut = intent.getStringExtra(Intent.EXTRA_SHORTCUT_ID)
        val origin = gateway.boundTargetBindingId()
        if (!shareMatches(origin, origin, shortcut)) {
            hint(if (origin.isEmpty()) "请先绑定电脑" else "电脑已更换，请重新分享")
            finishQuietly()
            return
        }
        if (inputs.first.isEmpty()) {
            gateway.captureAndSubmitShareAsync(
                origin = origin,
                uris = emptyList(),
                text = inputs.second,
                shortcut = shortcut,
                grant = ShareGrant {},
                fromDrop = false,
                onCaptureFinished = ::captured,
            )
            return
        }
        gateway.captureAndSubmitShareAsync(
            origin = origin,
            uris = inputs.first,
            text = inputs.second,
            shortcut = shortcut,
            grant = ShareGrant {},
            fromDrop = false,
            onCaptureFinished = ::captured,
        )
    }

    private fun hint(message: String) {
        Toast.makeText(applicationContext, message, Toast.LENGTH_SHORT).show()
    }

    private fun finishQuietly() {
        if (!isFinishing && !isDestroyed) {
            finish()
            overrideNoTransition()
        }
    }

    @Suppress("DEPRECATION")
    private fun overrideNoTransition() {
        if (Build.VERSION.SDK_INT >= 34) {
            overrideActivityTransition(OVERRIDE_TRANSITION_OPEN, 0, 0)
            overrideActivityTransition(OVERRIDE_TRANSITION_CLOSE, 0, 0)
        } else {
            overridePendingTransition(0, 0)
        }
    }

    companion object {
        private const val WIFI_REQUEST = 5
        internal const val ACTION_OVERLAY_DROP = "org.phonebridge.m0.action.OVERLAY_DROP"
        internal const val EXTRA_DROP_TOKEN = "org.phonebridge.m0.extra.DROP_TOKEN"
    }
}
