package com.phonebridge.feature.ui.ui.components

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.LocalContentColor
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.phonebridge.feature.ui.ui.LocalPhoneBridgePalette

/**
 * React Bits SpecularButton: glass/metallic rim-light catching pointer position + press specular sweep.
 * Strictly honors Night matte deep cyan-slate (#1D353C) with cyan top rim gleam (#06B6D4).
 */
@Composable
fun SpecularButton(
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    height: Dp = 48.dp,
    cornerRadius: Dp = 14.dp,
    content: @Composable RowScope.() -> Unit
) {
    val palette = LocalPhoneBridgePalette.current
    val interactionSource = remember { MutableInteractionSource() }
    val pressed by interactionSource.collectIsPressedAsState()
    var pointerX by remember { mutableStateOf(0.5f) }
    val sweepAnim = remember { Animatable(0f) }

    val scale by animateFloatAsState(
        targetValue = if (pressed && enabled) 0.975f else 1f,
        animationSpec = spring(dampingRatio = 0.72f, stiffness = Spring.StiffnessMedium),
        label = "specularScale"
    )

    LaunchedEffect(pressed) {
        if (pressed && enabled) {
            sweepAnim.snapTo(0f)
            sweepAnim.animateTo(1f, animationSpec = tween(380, easing = FastOutSlowInEasing))
        }
    }

    val shape = RoundedCornerShape(cornerRadius)

    Box(
        modifier = modifier
            .height(height)
            .graphicsLayer {
                scaleX = scale
                scaleY = scale
            }
            .alpha(if (enabled) 1f else 0.42f)
            .clip(shape)
            .background(if (pressed && enabled) palette.accentSurfaceHover else palette.accentSurfaceFill)
            .border(
                width = 1.dp,
                brush = Brush.horizontalGradient(
                    colors = listOf(
                        palette.accentSurfaceBorder,
                        palette.specularGlint,
                        palette.accentSurfaceBorder
                    )
                ),
                shape = shape
            )
            .pointerInput(enabled) {
                if (!enabled) return@pointerInput
                awaitPointerEventScope {
                    while (true) {
                        val event = awaitPointerEvent(PointerEventPass.Initial)
                        val change = event.changes.firstOrNull()
                        if (change != null && size.width > 0) {
                            pointerX = (change.position.x / size.width.toFloat()).coerceIn(0f, 1f)
                        }
                    }
                }
            }
            .drawWithContent {
                drawContent()
                if (enabled) {
                    // Top specular rim gleam centered near pointerX
                    val centerPx = size.width * pointerX
                    drawRect(
                        brush = Brush.radialGradient(
                            colors = listOf(palette.specularGlint, Color.Transparent),
                            center = Offset(centerPx, 0f),
                            radius = size.width * 0.55f
                        ),
                        size = size.copy(height = 2.dp.toPx())
                    )
                    // Press sheen sweep
                    if (sweepAnim.value in 0.01f..0.99f) {
                        val sx = size.width * (sweepAnim.value * 1.4f - 0.2f)
                        drawRect(
                            brush = Brush.linearGradient(
                                colors = listOf(Color.Transparent, palette.specularGlint.copy(alpha = 0.18f), Color.Transparent),
                                start = Offset(sx - 80f, 0f),
                                end = Offset(sx + 80f, size.height)
                            )
                        )
                    }
                }
            }
            .clickable(
                enabled = enabled,
                interactionSource = interactionSource,
                indication = null,
                onClick = onClick
            )
            .padding(horizontal = 18.dp),
        contentAlignment = Alignment.Center
    ) {
        CompositionLocalProvider(LocalContentColor provides palette.accentOnPrimary) {
            Row(
                horizontalArrangement = Arrangement.Center,
                verticalAlignment = Alignment.CenterVertically,
                content = content
            )
        }
    }
}
