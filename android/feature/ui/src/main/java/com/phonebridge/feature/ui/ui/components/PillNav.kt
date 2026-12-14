package com.phonebridge.feature.ui.ui.components

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.LinearOutSlowInEasing
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.phonebridge.feature.ui.ui.LocalPhoneBridgePalette
import com.phonebridge.feature.ui.ui.LocalPhoneStyle
import com.phonebridge.feature.ui.ui.PhoneStyle
import com.phonebridge.feature.ui.viewmodel.AndroidNavTab

private val destinations = listOf(
    AndroidNavTab.DASHBOARD, AndroidNavTab.TRANSFERS, AndroidNavTab.NOTIFICATIONS, AndroidNavTab.PAIRING
)

private fun <T> tabMotion() = tween<T>(180, easing = LinearOutSlowInEasing)

internal class PillSlide(initialIndex: Int) {
    private val position = Animatable(initialIndex.toFloat())
    val value get() = position.value

    suspend fun moveTo(index: Int) {
        if (value != index.toFloat() || position.isRunning) {
            position.animateTo(index.toFloat(), tabMotion(), initialVelocity = 0f)
        }
    }
}

internal fun pillBounds(size: Size, position: Float, activeWeight: Float, direction: LayoutDirection): Rect {
    // Each tab before the selected one occupies one unit, even in the wider Pulse layout.
    val unit = size.width / (destinations.size - 1 + activeWeight)
    val index = if (direction == LayoutDirection.Rtl) destinations.lastIndex - position else position
    return Rect(Offset(index * unit, 0f), Size(activeWeight * unit, size.height))
}

@Composable
private fun Modifier.slidingPill(tab: AndroidNavTab, activeWeight: Float, color: Color, radius: Dp): Modifier {
    val index = destinations.indexOf(tab)
    if (index < 0) return this
    // Cancel the old target on selection changes, keeping the last drawn position.
    val slide = remember { PillSlide(index) }
    LaunchedEffect(index) { slide.moveTo(index) }
    return drawBehind {
        val bounds = pillBounds(size, slide.value, activeWeight, layoutDirection)
        drawRoundRect(color, bounds.topLeft, bounds.size, CornerRadius(radius.toPx()))
    }
}

@Composable
fun PillNav(
    selectedTab: AndroidNavTab,
    onSelectTab: (AndroidNavTab) -> Unit,
    modifier: Modifier = Modifier
) {
    val p = LocalPhoneBridgePalette.current
    val style = LocalPhoneStyle.current
    val paper = style == PhoneStyle.PAPER
    val pulse = style == PhoneStyle.PULSE
    val radius = if (paper) 14.dp else 30.dp
    val shape = RoundedCornerShape(radius)
    val activeWeight = if (pulse) 1.52f else 1f
    Column(modifier.navigationBarsPadding().padding(horizontal = 14.dp, vertical = 6.dp)) {
        if (paper) HorizontalDivider(color = p.borderHairline)
        Surface(
            shape = shape,
            shadowElevation = if (style == PhoneStyle.BAY) 4.dp else 0.dp,
            color = when (style) {
                PhoneStyle.BAY -> p.bgSurface
                PhoneStyle.PAPER -> p.bgCanvas
                PhoneStyle.PULSE -> Color(0xFF060608)
            }
        ) {
            Row(
                Modifier.fillMaxWidth().selectableGroup().padding(5.dp)
                    .slidingPill(selectedTab, activeWeight, p.pillActiveBg, radius),
                verticalAlignment = Alignment.CenterVertically
            ) {
                destinations.forEach { tab ->
                    val active = selectedTab == tab
                    val label = if (paper && tab == AndroidNavTab.DASHBOARD) "往来" else tab.label
                    val tint by animateColorAsState(if (active) p.pillActiveFg else p.textSecondary,
                        tabMotion(), label = "tab-tint")
                    val showLabel = !pulse || active
                    val width by animateFloatAsState(if (active) activeWeight else 1f, tabMotion(), label = "tab-size")
                    val cell = Modifier.weight(width).clip(shape)
                            .selectable(active, role = Role.Tab, onClick = { onSelectTab(tab) })
                            .semantics { if (!showLabel) contentDescription = label }
                            .heightIn(min = 50.dp).padding(vertical = 4.dp)
                    val content: @Composable () -> Unit = {
                        when (tab) {
                            AndroidNavTab.DASHBOARD -> IconHome(tint, 22.dp)
                            AndroidNavTab.TRANSFERS -> IconSwapArrows(tint, 22.dp)
                            AndroidNavTab.NOTIFICATIONS -> IconBell(tint, 22.dp)
                            AndroidNavTab.PAIRING -> Canvas(Modifier.size(22.dp)) {
                                val u = size.width / 24
                                drawRoundRect(tint, Offset(2*u,3*u), Size(20*u,14*u), CornerRadius(2*u), style = Stroke(1.9f*u))
                                drawLine(tint, Offset(12*u,17*u), Offset(12*u,21*u), 2*u)
                                drawLine(tint, Offset(8*u,21*u), Offset(16*u,21*u), 2*u, StrokeCap.Round)
                            }
                            AndroidNavTab.PERMISSIONS -> Unit
                        }
                        if (showLabel) Text(label, color = tint, fontWeight = if (active) FontWeight.Bold else FontWeight.Normal,
                            fontSize = 12.sp, lineHeight = 17.sp, maxLines = 1)
                    }
                    if (pulse) Row(cell, horizontalArrangement = Arrangement.spacedBy(5.dp, Alignment.CenterHorizontally),
                        verticalAlignment = Alignment.CenterVertically) { content() }
                    else Column(cell, horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.Center) { content() }
                }
            }
        }
    }
}
