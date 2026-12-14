package com.phonebridge.feature.ui.ui

import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.phonebridge.feature.ui.R
import com.phonebridge.feature.ui.ui.components.*
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab
import com.phonebridge.feature.ui.viewmodel.PhoneBridgeUiController
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.ui.platform.LocalDensity

@Composable
internal fun PageHeader(tab: AndroidNavTab, controller: PhoneBridgeUiController) {
    val p = LocalPhoneBridgePalette.current
    val paper = LocalPhoneStyle.current == PhoneStyle.PAPER
    Row(
        Modifier.fillMaxWidth().statusBarsPadding().windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Horizontal)).padding(start = 20.dp, end = 8.dp, top = 6.dp, bottom = 6.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(
            if (tab == AndroidNavTab.PERMISSIONS) "设置" else "PhoneBridge",
            Modifier.weight(1f), fontSize = if (paper) 25.sp else 22.sp,
            fontWeight = FontWeight.Bold, letterSpacing = (-0.6).sp,
            fontFamily = if (paper) FontFamily.Serif else FontFamily.SansSerif,
            color = if (paper) p.accentText else p.textPrimary,
            maxLines = 1, overflow = TextOverflow.Ellipsis
        )
        if (tab == AndroidNavTab.PERMISSIONS) {
            TextButton(onClick = { controller.selectTab(AndroidNavTab.DASHBOARD) }) { Text("完成") }
        } else {
            IconButton(onClick = { controller.requestStartQrPairing() },
                modifier = Modifier.semantics { contentDescription = "扫码配对" }) {
                IconQrFrame(p.textPrimary, 22.dp)
            }
            IconButton(onClick = { controller.selectTab(AndroidNavTab.PERMISSIONS) },
                modifier = Modifier.semantics { contentDescription = "设置" }) {
                Canvas(Modifier.size(22.dp)) {
                    val u = size.width / 24
                    for ((x, y) in listOf(8 to 7, 16 to 17)) {
                        drawLine(p.textPrimary, Offset(3*u, y*u), Offset((x-3)*u, y*u), 1.8f*u, StrokeCap.Round)
                        drawLine(p.textPrimary, Offset((x+3)*u, y*u), Offset(21*u, y*u), 1.8f*u, StrokeCap.Round)
                        drawCircle(p.textPrimary, 2.9f*u, Offset(x*u, y*u), style = Stroke(1.8f*u))
                    }
                }
            }
        }
    }
}

@Composable
internal fun StyleSelector(onSelect: (PhoneStyle) -> Unit) {
    val p = LocalPhoneBridgePalette.current
    val current = LocalPhoneStyle.current
    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Text("界面风格", color = p.textPrimary, fontSize = 18.sp, fontWeight = FontWeight.Bold)
        BoxWithConstraints(Modifier.fillMaxWidth().selectableGroup()) {
            val large = maxWidth < 280.dp || LocalDensity.current.fontScale > 1.35f
            if (large) {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    PhoneStyle.entries.forEach { StyleCard(it, current == it, onSelect, Modifier.fillMaxWidth(), true) }
                }
            } else {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    PhoneStyle.entries.forEach { StyleCard(it, current == it, onSelect, Modifier.weight(1f), false) }
                }
            }
        }
        Text("点选后立即生效，下次打开会保留选择。", color = p.textSecondary, fontSize = 13.sp)
    }
}

@Composable
private fun StyleCard(style: PhoneStyle, selected: Boolean, onSelect: (PhoneStyle) -> Unit, modifier: Modifier, wide: Boolean) {
    val colors = style.palette
    val outer = LocalPhoneBridgePalette.current
    val shape = RoundedCornerShape(18.dp)
    Column(
        modifier.clip(shape).background(colors.bgSurface)
            .border(if (selected) 2.dp else 1.dp, if (selected) outer.accentText else outer.borderStrong, shape)
            .selectable(selected, role = Role.RadioButton, onClick = { onSelect(style) }).padding(6.dp)
    ) {
        Box(Modifier.fillMaxWidth().height(if (wide) 66.dp else 92.dp).clip(RoundedCornerShape(13.dp))
            .background(colors.bgCanvas), contentAlignment = Alignment.Center) {
            when (style) {
                PhoneStyle.BAY -> Image(painterResource(R.drawable.pb_coast), null, Modifier.fillMaxSize(),
                    alignment = Alignment.CenterEnd, contentScale = ContentScale.Crop)
                PhoneStyle.PULSE -> PulseDial(0.68f, Modifier.size(if (wide) 64.dp else 82.dp))
                PhoneStyle.PAPER -> Column(Modifier.fillMaxWidth().padding(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Box(Modifier.fillMaxWidth(.55f).height(13.dp).background(colors.accentSoftBg, CircleShape))
                    Image(painterResource(R.drawable.pb_sunset), null, Modifier.align(Alignment.End)
                        .fillMaxWidth(.84f).height(32.dp).clip(RoundedCornerShape(6.dp)), contentScale = ContentScale.Crop)
                }
            }
            if (selected) Box(Modifier.align(Alignment.TopEnd).padding(4.dp).background(colors.bgSurface, CircleShape).padding(2.dp)) {
                IconCheckCircle(colors.accentText, 20.dp)
            }
        }
        Text(style.title, Modifier.padding(start = 6.dp, top = 6.dp), color = colors.textPrimary, fontWeight = FontWeight.Bold)
        Text(style.subtitle, Modifier.padding(start = 6.dp, bottom = 4.dp), color = colors.textSecondary, fontSize = 12.sp)
    }
}
