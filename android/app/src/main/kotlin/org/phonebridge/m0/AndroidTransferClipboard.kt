package org.phonebridge.m0

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Handler
import android.os.ParcelFileDescriptor
import android.os.PersistableBundle
import android.os.SystemClock
import androidx.core.content.FileProvider
import org.phonebridge.platform.PhoneTransferSource
import org.phonebridge.platform.PhoneTransfers
import org.phonebridge.platform.TransferFailure
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileNotFoundException
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap

internal class AndroidTransferClipboard(private val context: Context) {
    private val path = File(context.cacheDir, "phonebridge-clipboard")
    private val clipboard = context.getSystemService(ClipboardManager::class.java)
    private val handler = Handler(context.mainLooper)
    private val leased = ConcurrentHashMap<Uri, File>()

    init {
        path.listFiles()?.forEach { if (it.isFile) it.delete() }
    }

    fun source(): PhoneTransferSource {
        val snapshot = clipboard.primaryClip ?: throw TransferFailure("CLIPBOARD_EMPTY")
        if (snapshot.itemCount == 0) throw TransferFailure("CLIPBOARD_EMPTY")
        if (snapshot.itemCount != 1) throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
        val content = snapshot.getItemAt(0)
        val uri = content.uri
        if (uri != null) {
            if (!snapshot.description.hasMimeType("image/*") || uri.scheme != "content")
                throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
            return PhoneTransferSource.clipboard("image/png", encodeImage(uri))
        }
        val text = content.text?.toString() ?: throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
        if (text.isEmpty()) throw TransferFailure("CLIPBOARD_EMPTY")
        return PhoneTransferSource.clipboard("text/plain;charset=utf-8", text.toByteArray(Charsets.UTF_8))
    }

    fun write(mime: String, bytes: ByteArray) {
        val item = when (mime) {
            "text/plain;charset=utf-8" -> ClipData.newPlainText("PhoneBridge",
                bytes.decodeToString(throwOnInvalidSequence = true))
            "image/png" -> {
                val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
                if (!fits(bounds) || bounds.outMimeType != "image/png") throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
                path.mkdirs()
                val file = File(path, UUID.randomUUID().toString() + ".png")
                val uri = FileProvider.getUriForFile(context, context.packageName + ".clipboard", file)
                try {
                    file.writeBytes(bytes)
                    ClipboardUriProvider.allow(uri)
                    leased[uri] = file
                    handler.postDelayed({ clear(uri) }, ClipboardUriProvider.TTL)
                    ClipData.newUri(context.contentResolver, "PhoneBridge", uri)
                } catch (error: Exception) {
                    ClipboardUriProvider.expire(uri)
                    leased.remove(uri)
                    file.delete()
                    throw error
                }
            }
            else -> throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
        }
        item.description.extras = PersistableBundle().apply {
            putString("org.phonebridge.clipboard.origin", context.packageName)
        }
        try { clipboard.setPrimaryClip(item) }
        catch (_: SecurityException) { throw TransferFailure("CLIPBOARD_BUSY") }
    }

    fun clear() = leased.keys.toList().forEach(::clear)

    private fun clear(uri: Uri) {
        val file = leased.remove(uri) ?: return
        ClipboardUriProvider.expire(uri)
        context.revokeUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
        file.delete()
    }

    private fun encodeImage(uri: Uri): ByteArray {
        try {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            context.contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it, null, bounds) }
            if (!fits(bounds)) throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
            val image = context.contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it) }
                ?: throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
            try {
                if (image.width.toLong() * image.height > PIXELS) throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
                val png = ByteArrayOutputStream()
                if (!image.compress(Bitmap.CompressFormat.PNG, 100, png) || png.size() > PhoneTransfers.CLIP_LIMIT)
                    throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT")
                return png.toByteArray()
            } finally { image.recycle() }
        } catch (_: SecurityException) { throw TransferFailure("CLIPBOARD_UNSUPPORTED_FORMAT") }
    }

    private fun fits(bounds: BitmapFactory.Options) =
        bounds.outWidth > 0 && bounds.outHeight > 0 && bounds.outWidth.toLong() * bounds.outHeight <= PIXELS

    private companion object { const val PIXELS = 16L * 1024 * 1024 }
}

class ClipboardUriProvider : FileProvider() {
    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        if (mode != "r" || (validUntil[uri] ?: 0) <= SystemClock.elapsedRealtime())
            throw FileNotFoundException("Clipboard image expired")
        return super.openFile(uri, mode) ?: throw FileNotFoundException("Clipboard image unavailable")
    }

    companion object {
        internal const val TTL = 300_000L
        private val validUntil = ConcurrentHashMap<Uri, Long>()
        internal fun allow(uri: Uri) { validUntil[uri] = SystemClock.elapsedRealtime() + TTL }
        internal fun expire(uri: Uri) { validUntil.remove(uri) }
    }
}
