package org.phonebridge.platform

import com.phonebridge.feature.ui.contracts.AppFilterPreset
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

class NotificationFiltersTest {
    @Test
    fun batchesCommitOnceAndPublishOnlyAfterPersistence() {
        val sms = "test.sms"
        val common = setOf(sms, "com.tencent.mm", "com.tencent.mobileqq", "com.tencent.wework", "com.alibaba.android.rimet")
        val packages = (1..310).mapTo(common.toMutableSet()) { "test.source$it" }
        val disk = mutableMapOf("test.source1" to false)
        var fail = false
        var attempts = 0
        var commits = 0
        fun open() = NotificationFilters(disk) { changes ->
            attempts++
            if (fail) throw IOException("fixture storage failure")
            disk.putAll(changes)
            commits++
        }

        val filters = open()
        filters.update(filters.batch(packages, AppFilterPreset.ALL_OFF, sms))
        assertEquals(1, commits)
        assertEquals(packages, disk.keys)
        assertTrue(filters.settings.values.none { it })
        filters.update(filters.batch(packages, AppFilterPreset.COMMON_ONLY, sms))
        assertEquals(common, filters.settings.filterValues { it }.keys)
        assertEquals(common - sms, filters.batch(packages, AppFilterPreset.COMMON_ONLY, null).filterValues { it }.keys)
        assertEquals(2, commits)
        filters.update(filters.batch(packages, AppFilterPreset.COMMON_ONLY, sms))
        assertEquals(2, attempts)

        filters.update(mapOf(sms to false))
        assertFalse(filters.settings.getValue(sms))
        fail = true
        val before = filters.settings.toMap()
        assertTrue(runCatching { filters.update(filters.batch(packages, AppFilterPreset.ALL_ON, sms)) }
            .exceptionOrNull() is IOException)
        assertEquals(before, filters.settings)
        assertEquals(before, open().settings)
        assertEquals(3, commits)

        fail = false
        filters.update(filters.batch(packages, AppFilterPreset.ALL_ON, sms))
        assertTrue(open().settings.values.all { it })
        assertEquals(4, commits)
    }
}
