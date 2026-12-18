package org.phonebridge.m0

import android.content.Context
import android.content.Intent
import androidx.compose.runtime.*
import com.phonebridge.feature.ui.ui.ShareOpenMode
import com.phonebridge.feature.ui.ui.SharePreference

internal fun shareMode(action: String?, mode: ShareOpenMode) = when (action) {
    Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE -> mode
    else -> ShareOpenMode.BACKGROUND_ONLY
}

internal class ShareSettings(private val read: (String) -> String?, private val write: (String, String) -> Unit) {
    constructor(context: Context) : this(context.getSharedPreferences("connection_preferences", Context.MODE_PRIVATE))
    private constructor(store: android.content.SharedPreferences) :
        this({ store.getString(it, null) }, { key, value -> store.edit().putString(key, value).apply() })

    var mode by mutableStateOf(ShareOpenMode.MINI_WINDOW)
        private set

    init { reload() }
    fun reload() { mode = ShareOpenMode.parse(read("share_open_mode")) }
    fun actions() = SharePreference(mode) {
        write("share_open_mode", it.name)
        mode = it
    }
}

internal const val EXTRA_OPEN_TAB = "org.phonebridge.m0.extra.OPEN_TAB"

internal fun Context.transferIntent() = Intent(this, MainActivity::class.java)
    .putExtra(EXTRA_OPEN_TAB, "TRANSFERS")
    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
