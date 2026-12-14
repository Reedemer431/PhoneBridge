package com.phonebridge.feature.ui.ui.components

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectHorizontalDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.wrapContentHeight
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.rememberTextMeasurer
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextDirection
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.TextUnit
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.phonebridge.feature.ui.ui.LocalPhoneBridgePalette
import kotlinx.coroutines.launch
import kotlin.math.abs
import kotlin.math.exp
import kotlin.math.roundToInt

/**
 * The native text field draws the digits, caret and selection over the eight slot backgrounds.
 * Its character advance matches the slot pitch so taps and selection handles follow the slots.
 */
@Composable
fun CodeSlots(
    value: TextFieldValue,
    onValueChange: (TextFieldValue) -> Unit,
    modifier: Modifier = Modifier
) {
    val palette = LocalPhoneBridgePalette.current
    val density = LocalDensity.current
    val textMeasurer = rememberTextMeasurer()
    var isFocused by remember { mutableStateOf(false) }
    val borderShape = RoundedCornerShape(8.dp)
    val slotCount = 8

    BoxWithConstraints(modifier.fillMaxWidth().height(46.dp)) {
        val gap = minOf(4.dp, maxWidth / 32)
        val slotWidth = (maxWidth - gap * (slotCount - 1)) / slotCount
        val digitStyle = TextStyle(
            color = palette.textPrimary,
            fontSize = with(density) { (slotWidth * 0.78f).toSp().value.coerceAtMost(17f).sp },
            fontWeight = FontWeight.Bold,
            fontFamily = FontFamily.Monospace,
            textDirection = TextDirection.Ltr
        )
        val digitWidth = with(density) {
            val layout = textMeasurer.measure("00", digitStyle)
            layout.getHorizontalPosition(1, usePrimaryDirection = true).toDp()
        }
        val textInset = (slotWidth - digitWidth) / 2
        val textStyle = digitStyle.copy(letterSpacing = with(density) { (slotWidth + gap - digitWidth).toSp() })
        val slot = value.selection.end.coerceAtMost(slotCount - 1)

        BasicTextField(
            value = value,
            onValueChange = onValueChange,
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
            textStyle = textStyle,
            singleLine = true,
            cursorBrush = SolidColor(palette.accentMicro),
            modifier = Modifier.fillMaxWidth().onFocusChanged { isFocused = it.isFocused }
                .semantics { contentDescription = "八位配对码" },
            decorationBox = { innerTextField ->
                Box(Modifier.fillMaxWidth().height(46.dp), contentAlignment = Alignment.CenterStart) {
                    Row(
                        modifier = Modifier.matchParentSize(),
                        horizontalArrangement = Arrangement.spacedBy(gap)
                    ) {
                        repeat(slotCount) { i ->
                            val active = isFocused && i == slot
                            Box(
                                Modifier.weight(1f).height(46.dp)
                                    .background(palette.bgWell, borderShape)
                                    .border(
                                        if (active) 2.dp else 1.dp,
                                        when {
                                            active -> palette.accentMicro
                                            i < value.text.length -> palette.borderStrong
                                            else -> palette.borderHairline
                                        },
                                        borderShape
                                    )
                            )
                        }
                    }
                    Box(Modifier.fillMaxWidth().padding(start = textInset), propagateMinConstraints = true) {
                        innerTextField()
                    }
                }
            }
        )
    }
}

/**
 * React Bits Counter: odometer-style per-digit (0..9) vertical rolling wheel with edge fade.
 */
@Composable
fun RollingCounter(
    value: Int,
    suffix: String = "",
    color: Color,
    fontSize: TextUnit = 13.sp,
    fontWeight: FontWeight = FontWeight.SemiBold,
    modifier: Modifier = Modifier
) {
    val safeVal = value.coerceAtLeast(0)
    val digitsStr = safeVal.toString()
    val digitHeight = with(LocalDensity.current) { (fontSize.toDp() * 1.42f) }
    val cellPx = with(LocalDensity.current) { digitHeight.toPx() }

    Row(
        modifier = modifier,
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.End
    ) {
        digitsStr.forEachIndexed { idx, ch ->
            val targetDigit = (ch - '0').coerceIn(0, 9)
            val animatedDigit by animateFloatAsState(
                targetValue = targetDigit.toFloat(),
                animationSpec = spring(dampingRatio = 0.80f, stiffness = Spring.StiffnessMediumLow),
                label = "digitReel_$idx"
            )

            Box(
                modifier = Modifier
                    .height(digitHeight)
                    .clip(RoundedCornerShape(2.dp)),
                contentAlignment = Alignment.TopCenter
            ) {
                // Unbounded vertical measure keeps all 0..9 reel cells intact inside the single-digit viewport
                Column(
                    modifier = Modifier
                        .wrapContentHeight(align = Alignment.Top, unbounded = true)
                        .offset {
                            IntOffset(0, (-animatedDigit * cellPx).roundToInt())
                        },
                    horizontalAlignment = Alignment.CenterHorizontally
                ) {
                    for (d in 0..9) {
                        Box(
                            modifier = Modifier.height(digitHeight),
                            contentAlignment = Alignment.Center
                        ) {
                            Text(
                                text = d.toString(),
                                color = color,
                                fontSize = fontSize,
                                fontWeight = fontWeight,
                                fontFamily = FontFamily.Monospace,
                                maxLines = 1
                            )
                        }
                    }
                }
            }
        }
        if (suffix.isNotEmpty()) {
            Text(
                text = suffix,
                color = color,
                fontSize = fontSize,
                fontWeight = fontWeight,
                maxLines = 1
            )
        }
    }
}

/**
 * React Bits ElasticSlider: hover/drag track thickening + sigmoid overflow resistance
 * & rubber-band horizontal stretch / inverse vertical thinning at 0%/100% limits.
 */
@Composable
fun ElasticSlider(
    value: Int,
    onValueChange: (Int) -> Unit,
    enabled: Boolean = true,
    minValue: Int = 0,
    maxValue: Int = 100,
    modifier: Modifier = Modifier
) {
    val palette = LocalPhoneBridgePalette.current
    val scope = rememberCoroutineScope()
    val maxOverflowPx = with(LocalDensity.current) { 44.dp.toPx() }

    var isDragging by remember { mutableStateOf(false) }
    val overflowAnim = remember { Animatable(0f) }

    val trackHeight by animateDpAsState(
        targetValue = if (isDragging && enabled) 8.dp else 5.dp,
        animationSpec = tween(150),
        label = "elasticTrackHeight"
    )

    val normOverflow = (overflowAnim.value / maxOverflowPx).coerceIn(-1f, 1f)
    val stretchX = 1f + abs(normOverflow) * 0.06f
    val squishY = 1f - abs(normOverflow) * 0.16f
    val shiftPx = normOverflow * 10f

    val safeRange = (maxValue - minValue).coerceAtLeast(1)
    val fraction = ((value - minValue).toFloat() / safeRange.toFloat()).coerceIn(0f, 1f)

    BoxWithConstraints(
        modifier = modifier
            .height(32.dp)
            .alpha(if (enabled) 1f else 0.42f)
            .graphicsLayer {
                scaleX = stretchX
                scaleY = squishY
                translationX = shiftPx
            }
            .pointerInput(enabled, minValue, maxValue) {
                if (!enabled) return@pointerInput
                detectTapGestures { offset ->
                    val w = size.width.toFloat().coerceAtLeast(1f)
                    val ratio = (offset.x / w).coerceIn(0f, 1f)
                    onValueChange((minValue + ratio * safeRange).roundToInt())
                }
            }
            .pointerInput(enabled, minValue, maxValue) {
                if (!enabled) return@pointerInput
                detectHorizontalDragGestures(
                    onDragStart = { startOffset ->
                        isDragging = true
                        val w = size.width.toFloat().coerceAtLeast(1f)
                        val ratio = (startOffset.x / w).coerceIn(0f, 1f)
                        onValueChange((minValue + ratio * safeRange).roundToInt())
                    },
                    onHorizontalDrag = { change, _ ->
                        change.consume()
                        val w = size.width.toFloat().coerceAtLeast(1f)
                        val x = change.position.x
                        val rawOverflow = when {
                            x < 0f -> x
                            x > w -> x - w
                            else -> 0f
                        }
                        val damped = sigmoidDecay(abs(rawOverflow), maxOverflowPx) * if (rawOverflow < 0f) -1f else 1f
                        scope.launch { overflowAnim.snapTo(damped) }

                        val ratio = (x / w).coerceIn(0f, 1f)
                        onValueChange((minValue + ratio * safeRange).roundToInt())
                    },
                    onDragEnd = {
                        isDragging = false
                        scope.launch {
                            overflowAnim.animateTo(
                                0f,
                                animationSpec = spring(dampingRatio = 0.55f, stiffness = 400f)
                            )
                        }
                    },
                    onDragCancel = {
                        isDragging = false
                        scope.launch {
                            overflowAnim.animateTo(
                                0f,
                                animationSpec = spring(dampingRatio = 0.55f, stiffness = 400f)
                            )
                        }
                    }
                )
            },
        contentAlignment = Alignment.CenterStart
    ) {
        val thumbSize = 15.dp
        val usableWidth = (maxWidth - thumbSize).coerceAtLeast(0.dp)
        val thumbOffset = usableWidth * fraction
        val fillWidth = (thumbOffset + thumbSize / 2f).coerceIn(0.dp, maxWidth)

        Box(
            modifier = Modifier
                .fillMaxWidth()
                .height(trackHeight)
                .clip(RoundedCornerShape(4.dp))
                .background(palette.bgWell)
                .border(0.5.dp, palette.borderHairline, RoundedCornerShape(4.dp))
        ) {
            Box(
                modifier = Modifier
                    .width(fillWidth)
                    .height(trackHeight)
                    .clip(RoundedCornerShape(4.dp))
                    .background(palette.accentMicro)
            )
        }

        Box(
            modifier = Modifier
                .offset(x = thumbOffset)
                .size(thumbSize)
                .clip(CircleShape)
                .background(Color.White)
                .border(2.dp, palette.accentMicro, CircleShape)
        )
    }
}

private fun sigmoidDecay(value: Float, max: Float): Float {
    if (max <= 0f) return 0f
    val entry = value / max
    return max * (2f / (1f + exp(-entry)) - 1f)
}

/**
 * React Bits Animated List item wrapper: staggered scale(0.93 -> 1f), slide(12dp -> 0), fade(0 -> 1).
 */
@Composable
fun AnimatedListRow(
    index: Int,
    modifier: Modifier = Modifier,
    content: @Composable () -> Unit
) {
    val progress = remember { Animatable(0f) }

    LaunchedEffect(Unit) {
        val delayMs = (index.coerceAtMost(6)) * 35
        progress.animateTo(
            targetValue = 1f,
            animationSpec = tween(
                durationMillis = 260,
                delayMillis = delayMs,
                easing = FastOutSlowInEasing
            )
        )
    }

    val p = progress.value
    Box(
        modifier = modifier.graphicsLayer {
            alpha = p
            val s = 0.93f + 0.07f * p
            scaleX = s
            scaleY = s
            translationY = (1f - p) * 12.dp.toPx()
        }
    ) {
        content()
    }
}
