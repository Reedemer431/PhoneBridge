package com.phonebridge.feature.ui.ui

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp

@Composable
fun UserGuide(onClose: () -> Unit) {
    val assets = LocalContext.current.assets
    val sections = remember(assets) {
        assets.open("PhoneBridge-使用说明.txt").bufferedReader(Charsets.UTF_8).use { it.readText() }
            .replace("\r\n", "\n").trim().split("\n\n")
    }
    PhoneBridgeTheme {
        Surface(modifier = Modifier.fillMaxSize()) {
            Column(Modifier.safeDrawingPadding().padding(horizontal = 20.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(sections.first(), Modifier.weight(1f), style = MaterialTheme.typography.titleLarge)
                    TextButton(onClick = onClose) { Text("返回") }
                }
                LazyColumn(contentPadding = PaddingValues(vertical = 12.dp),
                    verticalArrangement = Arrangement.spacedBy(20.dp)) {
                    items(sections.drop(1)) { section ->
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(section.substringBefore('\n'), style = MaterialTheme.typography.titleMedium)
                            SelectionContainer {
                                Text(section.substringAfter('\n'), style = MaterialTheme.typography.bodyMedium)
                            }
                        }
                    }
                }
            }
        }
    }
}
