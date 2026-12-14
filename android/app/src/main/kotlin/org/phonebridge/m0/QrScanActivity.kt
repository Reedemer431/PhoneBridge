package org.phonebridge.m0

import android.app.Activity
import android.content.Intent
import android.graphics.Color
import android.graphics.ImageFormat
import android.hardware.Camera
import android.os.Bundle
import android.view.Gravity
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.widget.FrameLayout
import android.widget.TextView
import com.google.zxing.BinaryBitmap
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.ReaderException
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

@Suppress("DEPRECATION")
class QrScanActivity : Activity(), SurfaceHolder.Callback {
    private val worker = Executors.newSingleThreadExecutor()
    private val busy = AtomicBoolean(false)
    private var camera: Camera? = null
    private var surface: SurfaceHolder? = null
    private var resumed = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val preview = SurfaceView(this)
        preview.holder.addCallback(this)
        val label = TextView(this).apply {
            text = "将电脑上的 PhoneBridge 二维码放入取景画面"
            textSize = 16f
            setTextColor(Color.WHITE)
            setBackgroundColor(0xa8000000.toInt())
            gravity = Gravity.CENTER
            setPadding(12, 36, 12, 36)
        }
        setContentView(FrameLayout(this).apply {
            addView(preview, FrameLayout.LayoutParams(-1, -1))
            addView(label, FrameLayout.LayoutParams(-1, -2, Gravity.BOTTOM))
        })
    }

    override fun onResume() {
        super.onResume()
        resumed = true
        preview()
    }

    override fun onPause() {
        resumed = false
        release()
        super.onPause()
    }

    override fun onDestroy() {
        worker.shutdownNow()
        super.onDestroy()
    }

    override fun surfaceCreated(holder: SurfaceHolder) {
        surface = holder
        preview()
    }

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) = Unit

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        surface = null
        release()
    }

    private fun preview() {
        val holder = surface ?: return
        if (!resumed || camera != null || isFinishing) return
        try {
            val device = Camera.open()
            camera = device
            val config = device.parameters
            config.previewFormat = ImageFormat.NV21
            if (Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE in config.supportedFocusModes.orEmpty())
                config.focusMode = Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE
            device.parameters = config
            val size = device.parameters.previewSize
            device.setDisplayOrientation(90)
            device.setPreviewDisplay(holder)
            device.setPreviewCallback { image, _ -> scan(image, size.width, size.height) }
            device.startPreview()
        } catch (_: Exception) {
            release()
            setResult(RESULT_CANCELED, Intent().putExtra(UNAVAILABLE, true))
            finish()
        }
    }

    private fun scan(image: ByteArray, width: Int, height: Int) {
        if (!busy.compareAndSet(false, true)) return
        val pixels = image.copyOf(width * height)
        worker.execute {
            try {
                val source = PlanarYUVLuminanceSource(pixels, width, height, 0, 0, width, height, false)
                val result = QRCodeReader().decode(BinaryBitmap(HybridBinarizer(source))).text
                if (result.startsWith("phonebridge:pair:v1:") && result.length <= 2750) runOnUiThread {
                    if (!isFinishing && resumed) {
                        setResult(RESULT_OK, Intent().putExtra(PAYLOAD, result))
                        finish()
                    }
                }
            } catch (_: ReaderException) { /* A camera frame frequently contains no QR code. */ }
            finally { busy.set(false) }
        }
    }

    private fun release() {
        val device = camera ?: return
        camera = null
        device.setPreviewCallback(null)
        device.release()
    }

    companion object {
        const val PAYLOAD = "qr_payload"
        const val UNAVAILABLE = "camera_unavailable"
    }
}
