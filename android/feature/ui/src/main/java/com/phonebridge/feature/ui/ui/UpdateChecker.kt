package com.phonebridge.feature.ui.ui

import com.google.gson.JsonParser
import kotlinx.coroutines.*
import java.net.URI
import javax.net.ssl.HttpsURLConnection
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

internal object UpdateChecker {
    const val releases = "https://github.com/Reedemer431/PhoneBridge/releases"
    const val api = "https://api.github.com/repos/Reedemer431/PhoneBridge/releases/latest"
    private const val number = """[0-9]+(?:\.[0-9]+){1,3}"""
    private val asset = Regex("""PhoneBridge-($number)-android\.apk""")
    private val tag = Regex("[vV]?($number)")
    data class Response(val code: Int, val value: String)
    data class Release(val version: String, val page: String, val download: String? = null,
                       val bytes: Long? = null, val date: String = "", val notes: String = "")

    private fun parts(value: String): List<Int> {
        require(Regex(number).matches(value))
        val fields = value.split('.').map { it.toInt() }
        return List(4) { fields.getOrElse(it) { 0 } }
    }

    fun compare(a: String, b: String): Int {
        val left = parts(a)
        val right = parts(b)
        for (i in left.indices) if (left[i] != right[i]) return left[i].compareTo(right[i])
        return 0
    }

    fun allowed(url: String, download: Boolean): Boolean {
        val uri = runCatching { URI(url) }.getOrNull() ?: return false
        if (uri.scheme != "https" || uri.host == null || uri.rawAuthority != uri.host || uri.fragment != null ||
            uri.normalize() != uri || !uri.rawPath.matches(Regex("[A-Za-z0-9._/-]+"))) return false
        if (!download) return url == releases ||
            (url.startsWith("$releases/tag/") && uri.query == null && url.length > releases.length + 5)
        return (uri.host == "objects.githubusercontent.com" && uri.path.length > 1) ||
            (url.startsWith("$releases/download/") && uri.path.length > "/Reedemer431/PhoneBridge/releases/download/".length)
    }

    suspend fun query(get: suspend (String) -> Response = ::request): Release {
        val response = get(api)
        if (response.code == 403 || response.code == 429) {
            val (code, page) = get("$releases/latest")
            require(code in listOf(301, 302, 303, 307, 308) && allowed(page, false))
            val version = requireNotNull(tag.matchEntire(page.removePrefix("$releases/tag/"))).groupValues[1]
            parts(version)
            return Release(version, page)
        }
        require(response.code == 200)
        val json = JsonParser.parseString(response.value).asJsonObject
        require(json.get("draft")?.asBoolean != true && json.get("prerelease")?.asBoolean != true)
        fun field(key: String) = json.get(key)?.takeUnless { it.isJsonNull }?.asString.orEmpty()
        val page = field("html_url").takeIf { allowed(it, false) } ?: releases
        val item = json.getAsJsonArray("assets")?.map { it.asJsonObject }
            ?.firstOrNull { asset.matches(it.get("name")?.asString.orEmpty()) }
        val version = if (item != null) asset.matchEntire(item.get("name").asString)!!.groupValues[1]
            else requireNotNull(tag.matchEntire(field("tag_name"))).groupValues[1]
        parts(version)
        return Release(version, page,
            item?.get("browser_download_url")?.takeUnless { it.isJsonNull }?.asString?.takeIf { allowed(it, true) },
            item?.get("size")?.takeUnless { it.isJsonNull }?.asLong?.takeIf { it >= 0 },
            field("published_at").take(10), field("body"))
    }

    private suspend fun request(url: String): Response = suspendCancellableCoroutine { pending ->
        Dispatchers.IO.dispatch(pending.context) {
            try {
                val connection = URI(url).toURL().openConnection() as HttpsURLConnection
                pending.invokeOnCancellation {
                    Dispatchers.IO.dispatch(pending.context) { connection.disconnect() }
                }
                try {
                    if (!pending.isActive) return@dispatch
                    connection.apply {
                        instanceFollowRedirects = false
                        useCaches = false
                        connectTimeout = 8000
                        readTimeout = 8000
                        setRequestProperty("Accept", "application/vnd.github+json")
                        setRequestProperty("User-Agent", "PhoneBridge-UpdateChecker/1.0")
                    }
                    val code = connection.responseCode
                    val value = if (code == 200 && url == api) connection.inputStream.bufferedReader().use {
                        val buffer = CharArray(8192)
                        buildString {
                            while (true) {
                                val count = it.read(buffer)
                                if (count < 0) break
                                require(length + count <= 1048576)
                                append(buffer, 0, count)
                            }
                        }
                    } else connection.getHeaderField("Location").orEmpty()
                    pending.resume(Response(code, value))
                } finally {
                    connection.disconnect()
                }
            } catch (error: Exception) {
                if (pending.isActive) pending.resumeWithException(error)
            }
        }
    }
}
