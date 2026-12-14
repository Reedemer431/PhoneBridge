package org.phonebridge.platform

import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import com.phonebridge.feature.ui.contracts.AppFilterPreset

internal class NotificationFilters(
    initial: Map<String, Boolean>,
    private val write: (Map<String, Boolean>) -> Unit,
) {
    var settings = initial.toMap()
        private set

    fun update(changes: Map<String, Boolean>) {
        val changed = changes.filter { (name, enabled) -> (settings[name] ?: true) != enabled }
        if (changed.isEmpty()) return
        write(changed)
        settings = settings + changed
    }

    fun batch(packages: Set<String>, preset: AppFilterPreset, sms: String?): Map<String, Boolean> {
        val common = setOf("com.tencent.mm", "com.tencent.mobileqq", "com.tencent.wework", "com.alibaba.android.rimet")
        return packages.associateWith { name ->
            when (preset) {
                AppFilterPreset.ALL_ON -> true
                AppFilterPreset.ALL_OFF -> false
                AppFilterPreset.COMMON_ONLY -> name in common || name == sms
            }
        }
    }
}

internal class NotificationFilterDatabase(context: Context) : SQLiteOpenHelper(context, "notification-filters.db", null, 1) {
    override fun onCreate(db: SQLiteDatabase) = db.execSQL(
        "CREATE TABLE source_filter (package_name TEXT PRIMARY KEY, enabled INTEGER NOT NULL)")
    override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) =
        error("Unsupported notification filter database version")

    fun read(): Map<String, Boolean> = readableDatabase.query("source_filter", arrayOf("package_name", "enabled"),
        null, null, null, null, null).use { rows ->
        buildMap { while (rows.moveToNext()) put(rows.getString(0), rows.getInt(1) != 0) }
    }

    fun write(changes: Map<String, Boolean>) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            db.compileStatement("INSERT OR REPLACE INTO source_filter (package_name, enabled) VALUES (?, ?)").use { row ->
                for ((name, enabled) in changes) {
                    row.bindString(1, name)
                    row.bindLong(2, if (enabled) 1L else 0L)
                    row.executeInsert()
                }
            }
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }
}
