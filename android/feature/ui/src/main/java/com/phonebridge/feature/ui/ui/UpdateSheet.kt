package com.phonebridge.feature.ui.ui

import android.content.Intent
import android.net.Uri
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.*

@Composable
internal fun UpdateSheet(current: String, dismiss: () -> Unit) {
    val p = LocalPhoneBridgePalette.current
    val context = LocalContext.current
    var attempt by remember { mutableIntStateOf(0) }
    var result by remember { mutableStateOf<UpdateChecker.Release?>(null) }
    var failed by remember { mutableStateOf(false) }
    var openFailed by remember { mutableStateOf(false) }
    LaunchedEffect(attempt) {
        try {
            result = withTimeout(8000) { withContext(Dispatchers.IO) { UpdateChecker.query() } }
        } catch (_: Exception) {
            ensureActive()
            failed = true
        }
    }
    fun open(url: String, download: Boolean) {
        openFailed = !UpdateChecker.allowed(url, download) || runCatching {
            context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
        }.isFailure
    }
    ActionSheet(dismiss) {
        Column(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(20.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text("检查更新", color = p.textPrimary, fontWeight = FontWeight.Bold, fontSize = 21.sp)
            Text("当前版本 $current", color = p.textSecondary)
            val release = result
            if (release != null) {
                val newer = UpdateChecker.compare(release.version, current) > 0
                val size = release.bytes?.let { " · %.2f MiB".format(it / 1048576.0) }.orEmpty()
                Text(if (newer) "发现新版本 v${release.version}$size" else "当前已是最新版本",
                    color = p.accentText, fontWeight = FontWeight.Bold)
                if (release.date.isNotBlank()) Text("发布于 ${release.date}", color = p.textSecondary)
                if (newer && release.download != null) {
                    Button({ open(release.download, true) }, Modifier.fillMaxWidth()) {
                        Text("下载新版安装包 (.apk)")
                    }
                }
                OutlinedButton({ open(release.page, false) }, Modifier.fillMaxWidth()) {
                    Text("查看 GitHub 发布页", color = p.accentText)
                }
                if (openFailed) Text("无法打开链接，请检查浏览器设置。", color = p.textPrimary)
                Text("更新说明", color = p.textPrimary, fontWeight = FontWeight.Bold)
                Text(release.notes.ifBlank { "请前往发布页查看更新说明。" }, color = p.textSecondary)
            } else if (failed) {
                Text("无法获取正式版信息，请检查网络连接后重试。", color = p.textPrimary)
                Button({ failed = false; attempt++ }) { Text("重试") }
            } else {
                LinearProgressIndicator(Modifier.fillMaxWidth(), color = p.accentText)
                Text("正在连接 GitHub 检查…", color = p.textSecondary)
            }
        }
    }
}
