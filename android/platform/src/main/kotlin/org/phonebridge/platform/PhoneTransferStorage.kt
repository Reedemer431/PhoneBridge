package org.phonebridge.platform

import android.content.ContentResolver
import android.content.ContentValues
import android.content.Context
import android.content.res.AssetFileDescriptor
import android.net.Uri
import android.os.Environment
import android.os.ParcelFileDescriptor
import android.os.StatFs
import android.provider.MediaStore
import android.provider.DocumentsContract
import android.provider.OpenableColumns
import android.system.Os
import android.system.OsConstants
import org.json.JSONObject
import java.io.InputStream
import java.util.Locale
import java.util.concurrent.TimeUnit

// Duplicated descriptors share the kernel cursor. Use pread so concurrent
// retries have independent positions after the temporary URI grant expires.
private class PositionalReader(
    private val descriptor: ParcelFileDescriptor,
    private val start: Long,
    private val length: Long?,
) : InputStream() {
    private var position = 0L

    override fun read(): Int {
        val one = ByteArray(1)
        return if (read(one, 0, 1) < 0) -1 else one[0].toInt() and 255
    }

    override fun read(buffer: ByteArray, offset: Int, count: Int): Int {
        if (count == 0) return 0
        val size = minOf(count.toLong(), (length ?: Long.MAX_VALUE) - position).toInt()
        if (size <= 0) return -1
        val n = try {
            Os.pread(descriptor.fileDescriptor, buffer, offset, size, start + position)
        } catch (error: android.system.ErrnoException) { throw java.io.IOException(error) }
        if (n <= 0) return -1
        position += n
        return n
    }

    override fun close() = descriptor.close()
}

internal class PhoneTransferSource(
    val name: String,
    val mime: String,
    val length: Long?,
    val seekable: Boolean,
    val clipboard: Boolean,
    private val openReader: () -> InputStream,
    private val release: () -> Unit,
) : AutoCloseable {
    fun open(): InputStream = openReader()
    fun probeLength(remaining: Long): Long = open().use { input ->
        val buffer = ByteArray(8192)
        var seen = 0L
        try {
            while (seen <= remaining) {
                val count = input.read(buffer, 0, minOf(buffer.size.toLong(), remaining + 1 - seen).toInt())
                if (count < 0) break
                seen += count
            }
            seen
        } finally { buffer.fill(0) }
    }
    private val closed = java.util.concurrent.atomic.AtomicBoolean()
    override fun close() { if (closed.compareAndSet(false, true)) release() }

    fun withRelease(done: () -> Unit) = PhoneTransferSource(name, mime, length, seekable, clipboard, ::open) {
        try { close() } finally { done() }
    }

    companion object {
        fun clipboard(mime: String, payload: ByteArray): PhoneTransferSource =
            PhoneTransferSource(if (mime == "image/png") "图片" else "文本", mime, payload.size.toLong(),
                false, true, { payload.inputStream() }, { payload.fill(0) })

        fun sharedText(payload: ByteArray): PhoneTransferSource =
            PhoneTransferSource("分享文本.txt", "text/plain", payload.size.toLong(),
                true, false, { payload.inputStream() }, { payload.fill(0) })

        fun document(resolver: ContentResolver, uri: Uri): PhoneTransferSource {
            if (uri.scheme != ContentResolver.SCHEME_CONTENT) throw TransferFailure("SOURCE_RESELECT_REQUIRED")
            try {
                val marker = documentMarker(resolver, uri)
                val mime = resolver.getType(uri)?.lowercase(Locale.ROOT)
                    ?.takeIf { it.length <= 127 && it.matches(Regex("[a-z0-9!#\$%&'+.^_`|~-]+/[a-z0-9!#\$%&'+.^_`|~-]+")) }
                    ?: "application/octet-stream"
                var initial: AssetFileDescriptor? = resolver.openAssetFileDescriptor(uri, "r")
                    ?: throw TransferFailure("SOURCE_RESELECT_REQUIRED")
                val handle = initial!!
                val length = handle.length.takeIf { it >= 0 } ?: marker.length
                val seekable = runCatching {
                    Os.lseek(handle.fileDescriptor, 0, OsConstants.SEEK_CUR)
                }.isSuccess
                val original = if (seekable) Os.fstat(handle.fileDescriptor) else null
                return PhoneTransferSource(TransferWire.safeName(marker.name), mime, length, seekable, false, {
                    try {
                        if (original != null) {
                            synchronized(handle) {
                                val now = Os.fstat(handle.fileDescriptor)
                                if (now.st_size != original.st_size || now.st_mtime != original.st_mtime)
                                    throw TransferFailure("SOURCE_CHANGED")
                                PositionalReader(ParcelFileDescriptor.dup(handle.fileDescriptor), handle.startOffset, length)
                            }
                        } else {
                            val descriptor = synchronized(handle) {
                                val first = initial
                                initial = null
                                first
                            } ?: run {
                                if (marker != documentMarker(resolver, uri)) throw TransferFailure("SOURCE_CHANGED")
                                resolver.openAssetFileDescriptor(uri, "r") ?: throw TransferFailure("SOURCE_RESELECT_REQUIRED")
                            }
                            try {
                                if (length != null && descriptor.length >= 0 && descriptor.length != length)
                                    throw TransferFailure("SOURCE_CHANGED")
                                descriptor.createInputStream()
                            } catch (error: Exception) {
                                descriptor.close()
                                throw error
                            }
                        }
                    } catch (_: SecurityException) { throw TransferFailure("SOURCE_RESELECT_REQUIRED") }
                    catch (_: java.io.FileNotFoundException) { throw TransferFailure("SOURCE_RESELECT_REQUIRED") }
                }, { synchronized(handle) { initial?.close(); initial = null } })
            } catch (_: SecurityException) { throw TransferFailure("SOURCE_RESELECT_REQUIRED") }
            catch (_: java.io.FileNotFoundException) { throw TransferFailure("SOURCE_RESELECT_REQUIRED") }
        }

        private data class SourceMarker(val name: String, val length: Long?, val modified: Long?)

        private fun documentMarker(resolver: ContentResolver, uri: Uri): SourceMarker {
            val fallback = SourceMarker(uri.lastPathSegment?.substringAfterLast('/') ?: "received-file", null, null)
            return resolver.query(uri, null, null, null, null)?.use { cursor ->
                if (!cursor.moveToFirst()) return@use fallback
                val name = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val size = cursor.getColumnIndex(OpenableColumns.SIZE)
                val date = cursor.getColumnIndex("last_modified")
                SourceMarker(
                    if (name < 0 || cursor.isNull(name)) fallback.name else cursor.getString(name),
                    if (size < 0 || cursor.isNull(size)) null else cursor.getLong(size).takeIf { it >= 0 },
                    if (date < 0 || cursor.isNull(date)) null else cursor.getLong(date),
                )
            } ?: fallback
        }
    }
}

internal class PhoneDownloads(context: Context) {
    private val location = ReceiveLocation(context)
    private val resolver = context.contentResolver
    private val journal = context.getSharedPreferences("transfer-downloads-v1", Context.MODE_PRIVATE)
    private val volume = MediaStore.Downloads.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)

    data class Receipt(val size: Long, val hash: String)

    data class Saved(val batch: String, val id: String, val uri: Uri, val tree: String?,
                     val name: String, val mime: String, val size: Long, val hash: String, val updated: Long)

    private fun saved(key: String, record: JSONObject): Saved? {
        if (record.optString("phase") != "COMMITTED" || record.optBoolean("deleted")) return null
        val parts = key.split('/')
        return Saved(parts[1], parts[2], Uri.parse(record.getString("uri")), record.optString("tree").ifEmpty { null },
            record.optString("name", "已接收文件"), record.optString("mime", "application/octet-stream"),
            record.getLong("size"), record.getString("hash"), record.getLong("updated"))
    }

    fun history(binding: String) = journal.all.entries.asSequence().filter { it.key.startsWith("$binding/") }
        .mapNotNull { runCatching { saved(it.key, JSONObject(it.value as String)) }.getOrNull() }
        .sortedByDescending { it.updated }.take(128).toList().asReversed()

    fun receipt(binding: String, batch: String, item: String): Saved? {
        val key = key(binding, batch, item)
        return journal.getString(key, null)?.let { saved(key, JSONObject(it)) }
    }

    fun hide(binding: String, batch: String, item: String) {
        val key = key(binding, batch, item)
        val record = journal.getString(key, null)?.let(::JSONObject) ?: return
        if (!journal.edit().putString(key, record.put("deleted", true).toString()).commit()) throw TransferFailure("NO_SPACE")
    }

    fun status(binding: String, batch: String, item: String): Pair<String, Receipt?> {
        val key = key(binding, batch, item)
        val record = read(key) ?: return "UNKNOWN" to null
        val uri = Uri.parse(record.getString("uri"))
        val custom = record.has("tree")
        if (custom && record.getString("phase") != "COMMITTED") location.requireDirectory(Uri.parse(record.getString("tree")))
        return when (record.getString("phase")) {
            "COMMITTED" -> if (custom || mediaState(uri) == false) "COMMITTED" to Receipt(record.getLong("size"), record.getString("hash"))
                else "FAILED" to null
            "INTENT" -> {
                val size = record.getLong("size")
                val hash = record.getString("hash")
                checkObject(uri, size, hash)
                if (custom) finishTree(key, record)
                else releasePending(uri)
                save(key, record.put("phase", "COMMITTED"))
                "COMMITTED" to Receipt(size, hash)
            }
            else -> "PENDING" to null
        }
    }

    fun open(binding: String, batch: String, item: String, name: String, mime: String, size: Long?): Stage {
        val key = key(binding, batch, item)
        val saved = read(key)
        val uri = saved?.getString("uri")?.let(Uri::parse)
        if (uri != null && saved.optString("phase") != "WRITING") throw TransferFailure("SESSION_MISMATCH")
        val tree = pinnedTree(saved != null, saved?.optString("tree")?.ifEmpty { null }, location.selected)
        val parent = tree?.let { location.requireDirectory(Uri.parse(it)) }
        val existing = uri != null && (tree != null || mediaState(uri) == true)
        if (!existing && tree == null && size != null) {
            val available = runCatching { StatFs(Environment.getExternalStorageDirectory().path).availableBytes }.getOrNull()
            if (available != null && size > available) throw TransferFailure("NO_SPACE")
        }
        val record = if (existing) requireNotNull(saved) else JSONObject().put("tree", tree).put("phase", "WRITING")
        record.put("name", TransferWire.safeName(name)).put("mime", mime)
        val target = if (existing) uri else if (parent != null) {
            val pending = DocumentsContract.createDocument(resolver, parent, "application/octet-stream",
                "PhoneBridge-" + java.util.UUID.randomUUID() + ".part") ?: throw TransferFailure("PERMISSION_REQUIRED")
            try {
                val flags = DocumentsContract.Document.COLUMN_FLAGS
                val canRename = resolver.query(pending, arrayOf(flags), null, null, null)?.use {
                    it.moveToFirst() && it.getInt(0) and DocumentsContract.Document.FLAG_SUPPORTS_RENAME != 0
                }
                if (canRename != true) throw TransferFailure("PERMISSION_REQUIRED")
                save(key, record.put("uri", pending.toString()))
            } catch (error: Exception) {
                runCatching { DocumentsContract.deleteDocument(resolver, pending) }
                throw error
            }
            pending
        } else {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, TransferWire.safeName(name))
                put(MediaStore.Downloads.MIME_TYPE, mime)
                put(MediaStore.Downloads.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/PhoneBridge/")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val pending = resolver.insert(volume, values) ?: throw TransferFailure("PLATFORM_ERROR")
            try { save(key, record.put("uri", pending.toString())) }
            catch (error: Exception) { resolver.delete(pending, null, null); throw error }
            pending
        }
        var stage: Stage? = null
        try {
            val descriptor = resolver.openFileDescriptor(target, "rw") ?: throw TransferFailure("PLATFORM_ERROR")
            stage = Stage(key, target, record, ParcelFileDescriptor.AutoCloseOutputStream(descriptor))
            val offset = if (existing) saved.optLong("offset", 0) else 0
            val digest = saved?.optString("prefix")
            stage.truncate(checkpointOffset(offset, stage.size, digest) { hash(target, offset) })
            return stage
        } catch (error: Exception) {
            runCatching { stage?.close() }
            if (tree != null) {
                if (!existing) runCatching {
                    if (DocumentsContract.deleteDocument(resolver, target)) journal.edit().remove(key).commit()
                }
                if (error is SecurityException || error is java.io.FileNotFoundException)
                    throw TransferFailure("PERMISSION_REQUIRED")
            }
            throw error
        }
    }

    internal inner class Stage(
        private val key: String,
        private val uri: Uri,
        private val record: JSONObject,
        private val writer: ParcelFileDescriptor.AutoCloseOutputStream,
    ) : AutoCloseable {
        val label = ReceiveLocation.label(record.optString("tree").ifEmpty { null })
        private var closed = false
        private var committed = false
        private var position = 0L
        val size: Long get() = writer.channel.size()
        fun write(offset: Long, bytes: ByteArray, count: Int) {
            if (position != offset) throw TransferFailure("INVALID_FRAME")
            writer.write(bytes, 0, count)
            position += count
        }

        fun truncate(offset: Long) {
            writer.channel.truncate(offset)
            writer.channel.position(offset)
            position = offset
        }

        fun checkpoint(): String {
            writer.fd.sync()
            val offset = size
            val digest = hash(uri, offset)
            save(key, record.put("phase", "WRITING")
                .put("offset", offset).put("prefix", digest))
            return digest
        }

        fun publish(length: Long, digest: String) {
            if (size != length) throw TransferFailure("HASH_MISMATCH")
            writer.fd.sync()
            close()
            if (record.has("tree")) location.requireDirectory(Uri.parse(record.getString("tree")))
            checkObject(uri, length, digest) {
                record.put("phase", "INTENT").put("size", length).put("hash", digest)
                save(key, record)
                if (record.has("tree")) finishTree(key, record) else releasePending(uri)
                committed = true
                save(key, record.put("phase", "COMMITTED"))
            }
        }

        fun discard() {
            close()
            if (committed || record.optString("phase") != "WRITING") return
            if (record.has("tree")) {
                if (DocumentsContract.deleteDocument(resolver, uri)) journal.edit().remove(key).commit()
            } else if (mediaState(uri) == true) {
                resolver.delete(uri, null, null)
                journal.edit().remove(key).commit()
            }
        }

        override fun close() {
            if (!closed) { closed = true; writer.close() }
        }
    }

    private fun finishTree(key: String, record: JSONObject) {
        val tree = Uri.parse(record.getString("tree"))
        location.requireDirectory(tree)
        if (record.optBoolean("renamed")) return
        val published = DocumentsContract.renameDocument(resolver, Uri.parse(record.getString("uri")), record.getString("name"))
            ?: throw TransferFailure("PERMISSION_REQUIRED")
        record.put("uri", published.toString()).put("renamed", true)
        save(key, record)
        checkObject(published, record.getLong("size"), record.getString("hash"))
    }

    private fun releasePending(uri: Uri) {
        if (mediaState(uri) == false) return
        val values = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
        if (resolver.update(uri, values, null, null) != 1) throw TransferFailure("PLATFORM_ERROR")
    }

    private fun mediaState(uri: Uri): Boolean? =
        resolver.query(uri, arrayOf(MediaStore.Downloads.IS_PENDING), null, null, null)?.use {
            if (it.moveToFirst()) it.getInt(0) != 0 else null
        }

    private fun checkObject(uri: Uri, length: Long, digest: String, publish: () -> Unit = {}) {
        val size = resolver.openFileDescriptor(uri, "r")?.use { it.statSize }
            ?: throw TransferFailure("PLATFORM_ERROR")
        publishVerified(size, length, digest, { hash(uri, length) }, publish)
    }

    private fun hash(uri: Uri, count: Long): String =
        resolver.openInputStream(uri)?.use { TransferWire.hashPrefix(it, count) } ?: throw TransferFailure("PLATFORM_ERROR")

    private fun key(binding: String, batch: String, item: String): String = "$binding/$batch/$item"

    private fun read(key: String): JSONObject? {
        val record = journal.getString(key, null)?.let(::JSONObject) ?: return null
        if (record.optLong("updated") >= System.currentTimeMillis() - TimeUnit.DAYS.toMillis(1)) return record
        val uri = Uri.parse(record.getString("uri"))
        if (record.optString("phase") != "WRITING") return record
        if (record.has("tree")) DocumentsContract.deleteDocument(resolver, uri)
        else if (mediaState(uri) == true) resolver.delete(uri, null, null)
        journal.edit().remove(key).commit()
        return null
    }

    private fun save(key: String, record: JSONObject) {
        record.put("updated", System.currentTimeMillis())
        if (!journal.edit().putString(key, record.toString()).commit()) throw TransferFailure("NO_SPACE")
    }
}
