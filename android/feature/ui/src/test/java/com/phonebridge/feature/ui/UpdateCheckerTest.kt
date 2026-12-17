package com.phonebridge.feature.ui

import com.phonebridge.feature.ui.ui.UpdateChecker
import com.phonebridge.feature.ui.ui.UpdateChecker.Response
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class UpdateCheckerTest {
    private val root = UpdateChecker.releases
    private val page = "$root/tag/v2.2.2"

    @Test fun versions() {
        assertEquals(0, UpdateChecker.compare("2.2.1", "2.2.1.0"))
        assertTrue(UpdateChecker.compare("2.2.2", "2.2.1.0") > 0)
        assertTrue(UpdateChecker.compare("2.10", "2.9.99") > 0)
        assertTrue(UpdateChecker.compare("2.2.1.1", "2.2.1") > 0)
    }

    @Test fun androidOnly() = runBlocking {
        val file = "PhoneBridge-2.2.2-android.apk"
        val url = "$root/download/v2.2.2/$file"
        val result = UpdateChecker.query {
            assertEquals(UpdateChecker.api, it)
            Response(200, """{"tag_name":"v2.3","html_url":"$page","body":"日志","assets":[
                {"name":"PhoneBridge-2.3-win-x64.zip"},
                {"name":"$file","size":123,"browser_download_url":"$url"}]}""")
        }
        assertEquals(UpdateChecker.Release("2.2.2", page, url, 123L, "", "日志"), result)
        assertEquals("2.3", UpdateChecker.query { Response(200, """{"tag_name":"V2.3"}""") }.version)
    }

    @Test fun rejectUnstableAndErrors() = runBlocking {
        for (flag in listOf("draft", "prerelease")) {
            assertTrue(runCatching { UpdateChecker.query {
                Response(200, """{"$flag":true,"tag_name":"v2.3"}""")
            } }.isFailure)
        }
        assertTrue(runCatching { UpdateChecker.query { Response(500, "") } }.isFailure)
    }

    @Test fun rateLimit() = runBlocking {
        for (code in listOf(403, 429)) {
            val calls = mutableListOf<String>()
            val result = UpdateChecker.query {
                calls.add(it)
                if (calls.size == 1) Response(code, "") else Response(302, page)
            }
            assertEquals(listOf(UpdateChecker.api, "$root/latest"), calls)
            assertEquals(UpdateChecker.Release("2.2.2", page), result)
        }
    }

    @Test fun links() {
        for (bad in listOf("http://github.com", "file:///x", "https:opaque", "$root/download/?sig=1", "https://github.com@evil.org/x",
            "${root}evil", "$root/download/../x", "$root/download/%2e%2e/x",
            "$root/download/x\" calc", "https://objects.githubusercontent.com.evil.org/x")) {
            assertFalse(UpdateChecker.allowed(bad, true))
            assertFalse(UpdateChecker.allowed(bad, false))
        }
        assertTrue(UpdateChecker.allowed("https://objects.githubusercontent.com/object?sig=abc", true))
    }
}
