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
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.phonebridge.feature.ui.ui.LocalPhoneBridgePalette
import kotlinx.coroutines.launch
import kotlin.math.max

/**
 * React Bits MagicBento Surface & Primary Bento Tile:
 * - Cursor/touch-tracking radial border & surface spotlight glow (glow-x / glow-y)
 * - Expanding radial click-ripple wave (clickEffect) from exact tap origin
 * - Strictly honors Night matte deep cyan-slate (#1D353C) with specular top rim
 */
@Composable
fun MagicBentoTile(
    onClick: (() -> Unit)? = null,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    isPrimaryTile: Boolean = false,
    cornerRadius: Dp = 18.dp,
    contentPadding: Dp = 18.dp,
    content: @Composable BoxScope.() -> Unit
) {
    val palette = LocalPhoneBridgePalette.current
    val scope = rememberCoroutineScope()
    val interactionSource = remember { MutableInteractionSource() }
    val pressed by interactionSource.collectIsPressedAsState()

    var glowCenter by remember { mutableStateOf(Offset.Zero) }
    var hasPointer by remember { mutableStateOf(false) }
    val rippleProgress = remember { Animatable(0f) }
    var rippleOrigin by remember { mutableStateOf(Offset.Zero) }

    val scale by animateFloatAsState(
        targetValue = if (onClick != null && pressed && enabled) 0.975f else 1f,
        animationSpec = spring(dampingRatio = 0.72f, stiffness = Spring.StiffnessMedium),
        label = "bentoScale"
    )

    val bgColor = when {
        isPrimaryTile && pressed && enabled -> palette.accentSurfaceHover
        isPrimaryTile -> palette.accentSurfaceFill
        pressed && enabled && onClick != null -> palette.bgHover
        else -> palette.bgSurface
    }
    val borderColor = if (isPrimaryTile) palette.accentSurfaceBorder else palette.borderHairline
    val glowColor = if (isPrimaryTile) palette.specularGlint else palette.accentMicro.copy(alpha = 0.16f)
    val shape = RoundedCornerShape(cornerRadius)

    Box(
        modifier = modifier
            .graphicsLayer {
                scaleX = scale
                scaleY = scale
            }
            .alpha(if (enabled) 1f else 0.44f)
            .clip(shape)
            .background(bgColor)
            .border(1.dp, borderColor, shape)
            .pointerInput(enabled, onClick) {
                awaitPointerEventScope {
                    while (true) {
                        val event = awaitPointerEvent(PointerEventPass.Initial)
                        val change = event.changes.firstOrNull()
                        if (change != null) {
                            glowCenter = change.position
                            hasPointer = change.pressed
                            if (change.pressed && !change.previousPressed && enabled && onClick != null) {
                                rippleOrigin = change.position
                                scope.launch {
                                    rippleProgress.snapTo(0.01f)
                                    rippleProgress.animateTo(1f, tween(460, easing = FastOutSlowInEasing))
                                    rippleProgress.snapTo(0f)
                                }
                            }
                        }
                    }
                }
            }
            .drawWithContent {
                drawContent()

                if (isPrimaryTile) {
                    // Specular top edge highlight
                    drawRect(
                        brush = Brush.horizontalGradient(
                            colors = listOf(Color.Transparent, palette.specularGlint, Color.Transparent)
                        ),
                        size = size.copy(height = 1.5.dp.toPx())
                    )
                }

                if (hasPointer && enabled) {
                    drawRect(
                        brush = Brush.radialGradient(
                            colors = listOf(glowColor.copy(alpha = 0.18f), Color.Transparent),
                            center = glowCenter,
                            radius = max(size.width, size.height) * 0.75f
                        )
                    )
                }

                // React Bits MagicBento click ripple wave
                val p = rippleProgress.value
                if (p > 0.01f && p < 0.99f) {
                    val maxR = max(size.width, size.height) * 0.95f
                    drawCircle(
                        color = palette.accentMicro.copy(alpha = (1f - p) * 0.30f),
                        radius = maxR * p,
                        center = rippleOrigin,
                        style = Stroke(width = 2.dp.toPx())
                    )
                }
            }
            .let { base ->
                if (onClick != null) {
                    base.clickable(
                        enabled = enabled,
                        interactionSource = interactionSource,
                        indication = null,
                        onClick = onClick
                    )
                } else {
                    base
                }
            }
            .padding(contentPadding),
        content = content
    )
}
