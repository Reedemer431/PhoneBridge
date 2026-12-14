package org.phonebridge.m0

import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.graphics.PixelFormat
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.Parcel
import android.os.SystemClock
import android.provider.Settings
import android.text.TextUtils
import android.util.TypedValue
import android.view.DragEvent
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.View
import android.view.WindowInsets
import android.view.WindowManager
import android.view.animation.DecelerateInterpolator
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast

internal fun shouldMountDropCapsule(
    enabled: Boolean,
    overlayGranted: Boolean,
    serviceRunning: Boolean,
    bindingId: String,
): Boolean = enabled && overlayGranted && serviceRunning && bindingId.isNotBlank()

internal fun shouldAcceptGlobalDrag(
    hasLocalState: Boolean,
    mimeTypeCount: Int,
    bindingId: String,
): Boolean = !hasLocalState && mimeTypeCount > 0 && bindingId.isNotBlank()

internal fun dropCapsulePrompt(computerName: String, hovered: Boolean): String {
    val name = computerName.filterNot(Char::isISOControl).trim().ifEmpty { "我的电脑" }
    return if (hovered) "松开立即发送到 $name" else "松手发送到 $name"
}

internal data class PendingOverlayDrop(
    val uris: List<Uri>,
    val text: String?,
    val event: DragEvent,
)

/**
 * Self-hosted floating drop capsule overlay (opt-in via Settings + SYSTEM_ALERT_WINDOW).
 * Keeps a 1x1 px transparent FLAG_NOT_FOCUSABLE drag probe when idle, expands below the status bar
 * on cross-app ACTION_DRAG_STARTED, hands off URI drag permissions to transparent SendToComputerActivity
 * on ACTION_DROP, and collapses back to 1x1 px on ACTION_DRAG_ENDED.
 */
internal class DropCapsuleOverlay(
    private val context: Context,
    private val gateway: AndroidLiveGateway,
) {
    private val main = Handler(Looper.getMainLooper())
    private val windowManager = context.getSystemService(WindowManager::class.java)
    @Volatile private var running = false
    private var root: FrameLayout? = null
    private var capsule: LinearLayout? = null
    private var label: TextView? = null
    private var pillDrawable: GradientDrawable? = null
    private var expanded = false
    private var hovered = false
    private var computerName = "我的电脑"

    fun start() {
        running = true
        sync()
    }

    fun stop() {
        running = false
        pendingDrops.clear()
        main.post { detachOnMain() }
    }

    fun sync() {
        main.post { syncOnMain() }
    }

    private fun syncOnMain() {
        val enabled = gateway.isDropCapsuleEnabled()
        val granted = runCatching { Settings.canDrawOverlays(context) }.getOrDefault(false)
        val binding = gateway.boundTargetBindingId()
        computerName = gateway.displayComputerName()
        if (expanded) {
            label?.text = dropCapsulePrompt(computerName, hovered)
        }
        if (shouldMountDropCapsule(enabled, granted, running, binding)) {
            if (root == null) attachOnMain()
        } else {
            pendingDrops.clear()
            detachOnMain()
        }
    }

    private fun attachOnMain() {
        val manager = windowManager ?: return
        if (root != null) return
        val container = FrameLayout(context).apply {
            setBackgroundColor(Color.TRANSPARENT)
        }
        val bg = createPillDrawable(false)
        val icon = ImageView(context).apply {
            setImageResource(R.drawable.ic_status_wave)
            setColorFilter(Color.WHITE)
            layoutParams = LinearLayout.LayoutParams(dp(20), dp(20)).apply {
                marginEnd = dp(10)
            }
        }
        val text = TextView(context).apply {
            text = dropCapsulePrompt(computerName, false)
            setTextColor(Color.parseColor("#F5F7FA"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            typeface = Typeface.create("sans-serif-medium", Typeface.BOLD)
            isSingleLine = true
            ellipsize = TextUtils.TruncateAt.END
            maxWidth = dp(260)
        }
        val pill = LinearLayout(context).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            background = bg
            setPadding(dp(20), dp(12), dp(20), dp(12))
            elevation = dp(12).toFloat()
            visibility = View.INVISIBLE
            alpha = 0f
            scaleX = 0.88f
            scaleY = 0.88f
            addView(icon)
            addView(text)
            setOnClickListener { collapseOnMain() }
        }
        container.addView(
            pill,
            FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.WRAP_CONTENT,
                FrameLayout.LayoutParams.WRAP_CONTENT,
                Gravity.CENTER,
            ),
        )
        container.setOnDragListener { view, event -> onDragEvent(view, event) }
        try {
            manager.addView(container, probeLayoutParams())
            root = container
            capsule = pill
            label = text
            pillDrawable = bg
            expanded = false
            hovered = false
        } catch (_: SecurityException) {
            detachOnMain()
        } catch (_: WindowManager.BadTokenException) {
            detachOnMain()
        } catch (_: IllegalArgumentException) {
            detachOnMain()
        }
    }

    private fun detachOnMain() {
        val view = root ?: return
        root = null
        capsule = null
        label = null
        pillDrawable = null
        expanded = false
        hovered = false
        runCatching { windowManager?.removeViewImmediate(view) }
    }

    private fun onDragEvent(view: View, event: DragEvent): Boolean {
        return when (event.action) {
            DragEvent.ACTION_DRAG_STARTED -> {
                val binding = gateway.boundTargetBindingId()
                val mimeCount = event.clipDescription?.mimeTypeCount ?: 0
                if (!running || !gateway.isDropCapsuleEnabled() ||
                    !shouldAcceptGlobalDrag(event.localState != null, mimeCount, binding)
                ) {
                    false
                } else {
                    computerName = gateway.displayComputerName()
                    expandOnMain()
                    true
                }
            }
            DragEvent.ACTION_DRAG_ENTERED -> {
                setHoveredOnMain(true)
                runCatching { view.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK) }
                true
            }
            DragEvent.ACTION_DRAG_LOCATION -> true
            DragEvent.ACTION_DRAG_EXITED -> {
                setHoveredOnMain(false)
                true
            }
            DragEvent.ACTION_DROP -> {
                val handled = handleDrop(event)
                setHoveredOnMain(false)
                handled
            }
            DragEvent.ACTION_DRAG_ENDED -> {
                collapseOnMain()
                true
            }
            else -> false
        }
    }

    private fun handleDrop(event: DragEvent): Boolean {
        val clip = event.clipData ?: return false
        val inputs = runCatching {
            val items = List(clip.itemCount) { clip.getItemAt(it) }
            shareInputs(items.mapNotNull { it.uri }, null, items.mapNotNull { it.text?.toString() })
        }.getOrElse {
            showHint("请拖入文字或最多 64 项文件")
            return false
        }
        val origin = gateway.boundTargetBindingId()
        if (origin.isEmpty()) {
            showHint("请先绑定电脑")
            return false
        }
        if (inputs.first.isEmpty()) {
            gateway.captureAndSubmitShareAsync(
                origin = origin,
                uris = emptyList(),
                text = inputs.second,
                shortcut = null,
                grant = ShareGrant {},
                fromDrop = true,
            )
            return true
        }
        val cloned = cloneDragEvent(event)
        if (cloned != null) {
            val token = pendingDrops.put(
                origin,
                PendingOverlayDrop(inputs.first, inputs.second, cloned),
                SystemClock.elapsedRealtime(),
            )
            val launch = Intent(context, SendToComputerActivity::class.java)
                .setAction(SendToComputerActivity.ACTION_OVERLAY_DROP)
                .putExtra(SendToComputerActivity.EXTRA_DROP_TOKEN, token)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION)
            val started = runCatching { context.startActivity(launch) }.isSuccess
            if (started) return true
            pendingDrops.take(token, SystemClock.elapsedRealtime())
        }
        gateway.captureAndSubmitShareAsync(
            origin = origin,
            uris = inputs.first,
            text = inputs.second,
            shortcut = null,
            grant = ShareGrant {},
            fromDrop = true,
        )
        return true
    }

    private fun expandOnMain() {
        val view = root ?: return
        val pill = capsule ?: return
        val manager = windowManager ?: return
        expanded = true
        hovered = false
        label?.text = dropCapsulePrompt(computerName, false)
        pillDrawable?.let { updatePillAppearance(it, false) }
        val params = expandedLayoutParams()
        runCatching { manager.updateViewLayout(view, params) }
        pill.animate().cancel()
        pill.visibility = View.VISIBLE
        pill.alpha = 0f
        pill.scaleX = 0.88f
        pill.scaleY = 0.88f
        pill.translationY = -dp(14).toFloat()
        pill.animate()
            .alpha(1f)
            .scaleX(1f)
            .scaleY(1f)
            .translationY(0f)
            .setDuration(180L)
            .setInterpolator(DecelerateInterpolator())
            .start()
    }

    private fun setHoveredOnMain(active: Boolean) {
        if (!expanded || hovered == active) return
        hovered = active
        label?.text = dropCapsulePrompt(computerName, active)
        pillDrawable?.let { updatePillAppearance(it, active) }
        capsule?.animate()
            ?.scaleX(if (active) 1.05f else 1f)
            ?.scaleY(if (active) 1.05f else 1f)
            ?.setDuration(120L)
            ?.start()
    }

    private fun collapseOnMain() {
        val view = root ?: return
        val pill = capsule ?: return
        val manager = windowManager ?: return
        expanded = false
        hovered = false
        pill.animate().cancel()
        pill.visibility = View.INVISIBLE
        pill.alpha = 0f
        pill.scaleX = 0.88f
        pill.scaleY = 0.88f
        pill.translationY = 0f
        runCatching { manager.updateViewLayout(view, probeLayoutParams()) }
    }

    private fun probeLayoutParams(): WindowManager.LayoutParams = WindowManager.LayoutParams(
        1,
        1,
        WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
        WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
            WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL or
            WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
        PixelFormat.TRANSLUCENT,
    ).apply {
        gravity = Gravity.TOP or Gravity.CENTER_HORIZONTAL
        x = 0
        y = 0
        layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
    }

    private fun expandedLayoutParams(): WindowManager.LayoutParams = WindowManager.LayoutParams(
        WindowManager.LayoutParams.WRAP_CONTENT,
        WindowManager.LayoutParams.WRAP_CONTENT,
        WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
        WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
            WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL or
            WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,
        PixelFormat.TRANSLUCENT,
    ).apply {
        gravity = Gravity.TOP or Gravity.CENTER_HORIZONTAL
        x = 0
        y = statusBarHeight() + dp(10)
        layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
    }

    private fun statusBarHeight(): Int {
        if (Build.VERSION.SDK_INT >= 30) {
            val inset = runCatching {
                windowManager?.currentWindowMetrics?.windowInsets
                    ?.getInsetsIgnoringVisibility(WindowInsets.Type.statusBars())?.top
            }.getOrNull()
            if (inset != null && inset > 0) return inset
        }
        val resId = context.resources.getIdentifier("status_bar_height", "dimen", "android")
        if (resId > 0) {
            val px = context.resources.getDimensionPixelSize(resId)
            if (px > 0) return px
        }
        return dp(32)
    }

    private fun createPillDrawable(active: Boolean): GradientDrawable = GradientDrawable(
        GradientDrawable.Orientation.TL_BR,
        intArrayOf(Color.parseColor("#2E333D"), Color.parseColor("#17191F")),
    ).apply {
        shape = GradientDrawable.RECTANGLE
        cornerRadius = dp(28).toFloat()
        updatePillAppearance(this, active)
    }

    private fun updatePillAppearance(drawable: GradientDrawable, active: Boolean) {
        drawable.colors = if (active) {
            intArrayOf(Color.parseColor("#3E4552"), Color.parseColor("#1E222B"))
        } else {
            intArrayOf(Color.parseColor("#2E333D"), Color.parseColor("#17191F"))
        }
        drawable.setStroke(
            if (active) dp(2) else maxOf(1, dp(1)),
            if (active) Color.WHITE else Color.parseColor("#C4CCD8"),
        )
    }

    private fun showHint(message: String) {
        main.post { Toast.makeText(context, message, Toast.LENGTH_SHORT).show() }
    }

    private fun dp(value: Int): Int = TypedValue.applyDimension(
        TypedValue.COMPLEX_UNIT_DIP,
        value.toFloat(),
        context.resources.displayMetrics,
    ).toInt()

    companion object {
        internal val pendingDrops = PendingDropStore<PendingOverlayDrop>(ttlMs = 10_000L)

        private fun cloneDragEvent(event: DragEvent): DragEvent? {
            val parcel = Parcel.obtain()
            return try {
                event.writeToParcel(parcel, 0)
                parcel.setDataPosition(0)
                DragEvent.CREATOR.createFromParcel(parcel)
            } catch (_: Exception) {
                null
            } finally {
                parcel.recycle()
            }
        }
    }
}
