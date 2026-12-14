package org.phonebridge.platform

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document

internal const val DEFAULT_LOCATION = "下载/PhoneBridge"
internal const val LOCATION_ERROR = "保存目录不可用或已失去授权，请重新选择目录或恢复默认位置。"

internal fun locationLabel(treeId: String?): String =
    treeId?.let { if (it.startsWith("primary:")) "内部存储/" + it.substringAfter(':') else it } ?: DEFAULT_LOCATION

internal fun pinnedTree(resuming: Boolean, original: String?, selected: String?): String? =
    if (resuming) original else selected

internal fun checkpointOffset(offset: Long, available: Long, expected: String?, actual: () -> String): Long =
    if (offset in 1..available && expected != null && actual() == expected) offset else 0L

internal inline fun publishVerified(length: Long, expected: Long, digest: String, hash: () -> String, publish: () -> Unit) {
    if (length != expected || hash() != digest) throw TransferFailure("HASH_MISMATCH")
    publish()
}

internal class ReceiveLocation(context: Context) {
    private val resolver = context.contentResolver
    private val prefs = context.getSharedPreferences("receive-location-v1", Context.MODE_PRIVATE)
    val selected: String? get() = prefs.getString("tree", null)
    val label: String get() = label(selected)

    fun choose(tree: Uri?) {
        if (tree != null) {
            require(tree.scheme == "content" && DocumentsContract.isTreeUri(tree))
            val flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION
            val alreadyHeld = hasAccess(tree)
            resolver.takePersistableUriPermission(tree, flags)
            try {
                requireDirectory(tree)
            } catch (error: Exception) {
                if (!alreadyHeld) runCatching { resolver.releasePersistableUriPermission(tree, flags) }
                throw error
            }
        }
        // Old grants belong to previous receipts and resumable transfers too.
        check(prefs.edit().putString("tree", tree?.toString()).commit())
    }

    private fun hasAccess(tree: Uri) = resolver.persistedUriPermissions.any {
        it.uri == tree && it.isReadPermission && it.isWritePermission
    }

    fun requireDirectory(tree: Uri): Uri = try {
        validateDirectory(tree)
    } catch (_: Exception) { throw TransferFailure("PERMISSION_REQUIRED") }

    private fun validateDirectory(tree: Uri): Uri {
        if (!hasAccess(tree)) throw TransferFailure("PERMISSION_REQUIRED")
        val doc = directory(tree.toString())
        val valid = resolver.query(doc, arrayOf(Document.COLUMN_MIME_TYPE, Document.COLUMN_FLAGS), null, null, null)?.use {
            it.moveToFirst() && it.getString(0) == Document.MIME_TYPE_DIR &&
                it.getInt(1) and Document.FLAG_DIR_SUPPORTS_CREATE != 0
        }
        if (valid != true) throw TransferFailure("PERMISSION_REQUIRED")
        return doc
    }

    companion object {
        fun label(tree: String?) = locationLabel(tree?.let { DocumentsContract.getTreeDocumentId(Uri.parse(it)) })
        fun directory(tree: String?): Uri = if (tree == null)
            DocumentsContract.buildDocumentUri("com.android.externalstorage.documents", "primary:Download/PhoneBridge")
        else Uri.parse(tree).let { DocumentsContract.buildDocumentUriUsingTree(it, DocumentsContract.getTreeDocumentId(it)) }
    }
}
