package com.phonebridge.feature.ui.ui

import android.content.Context
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import com.phonebridge.feature.ui.viewmodel.AndroidDerivedUiState

internal class ComputerNames(context: Context, private val bindingId: String) {
    private val prefs = context.getSharedPreferences("computer_names", Context.MODE_PRIVATE)
    var alias by mutableStateOf(prefs.getString(bindingId, null))
        private set

    fun save(value: String?) {
        if (bindingId.isBlank()) return
        alias = value?.trim()?.ifEmpty { null }
        prefs.edit().putString(bindingId, alias).apply()
    }
}

@Composable
internal fun rememberComputerNames(bindingId: String): ComputerNames {
    val context = LocalContext.current.applicationContext
    return remember(context, bindingId) { ComputerNames(context, bindingId) }
}

// Keep the system name in the gateway so resetting the local alias always uses the latest name.
internal fun AndroidDerivedUiState.withComputerAlias(alias: String?): AndroidDerivedUiState {
    if (alias.isNullOrBlank() || snapshot.binding.bindingId.isBlank()) return this
    return copy(snapshot = snapshot.copy(binding = snapshot.binding.copy(peerDeviceName = alias)))
}

@Composable
internal fun ComputerNameDialog(systemName: String, alias: String?, dismiss: () -> Unit, save: (String?) -> Unit) {
    var draft by rememberSaveable { mutableStateOf(alias.orEmpty()) }
    val name = draft.trim()
    val tooLong = name.codePointCount(0, name.length) > 32
    val valid = !tooLong && name.isNotEmpty()
    AlertDialog(
        onDismissRequest = dismiss,
        title = { Text("修改电脑名称") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Text("仅在这部手机上显示，不会更改电脑的系统名称。")
                OutlinedTextField(
                    value = draft,
                    onValueChange = { draft = it.filterNot(Char::isISOControl) },
                    label = { Text("自定义名称") },
                    placeholder = { Text(systemName, maxLines = 1) },
                    supportingText = { Text(if (tooLong) "名称最多 32 个字符" else "默认名称为 $systemName") },
                    isError = tooLong,
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth(),
                    keyboardOptions = KeyboardOptions(imeAction = ImeAction.Done),
                    keyboardActions = KeyboardActions(onDone = { if (valid) save(name) })
                )
                if (alias != null) TextButton(onClick = { save(null) }) { Text("恢复默认名称") }
            }
        },
        confirmButton = { Button(onClick = { save(name) }, enabled = valid) { Text("保存") } },
        dismissButton = { TextButton(onClick = dismiss) { Text("取消") } }
    )
}
