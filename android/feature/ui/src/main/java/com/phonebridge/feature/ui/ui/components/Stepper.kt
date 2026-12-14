package com.phonebridge.feature.ui.ui.components

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathMeasure
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.phonebridge.feature.ui.ui.LocalPhoneBridgePalette

data class StepperNode(
    val label: String,
    val completed: Boolean,
    val active: Boolean
)

/**
 * React Bits Stepper: spring-animated horizontal step nodes, animated StepConnector fill bars,
 * and pathLength-drawn CheckIcon stroke for completed milestones.
 */
@Composable
fun PairingStepper(
    title: String,
    statusLabel: String,
    steps: List<StepperNode>,
    modifier: Modifier = Modifier
) {
    val palette = LocalPhoneBridgePalette.current

    MagicBentoTile(
        modifier = modifier.fillMaxWidth(),
        cornerRadius = 18.dp,
        contentPadding = 16.dp
    ) {
        Column(modifier = Modifier.fillMaxWidth()) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = title,
                    color = palette.textPrimary,
                    fontSize = 15.sp,
                    fontWeight = FontWeight.SemiBold
                )
                Text(
                    text = statusLabel,
                    color = palette.accentText,
                    fontSize = 12.sp,
                    fontWeight = FontWeight.Medium
                )
            }

            Spacer(Modifier.height(16.dp))

            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.Top
            ) {
                steps.forEachIndexed { idx, node ->
                    // Step node column
                    Column(
                        horizontalAlignment = Alignment.CenterHorizontally,
                        modifier = Modifier.weight(1f)
                    ) {
                        Box(
                            modifier = Modifier.fillMaxWidth(),
                            contentAlignment = Alignment.Center
                        ) {
                            // Left connector half
                            if (idx > 0) {
                                val leftFilled = steps[idx - 1].completed
                                StepConnectorSegment(
                                    filled = leftFilled,
                                    modifier = Modifier
                                        .align(Alignment.CenterStart)
                                        .fillMaxWidth(0.5f)
                                        .padding(end = 18.dp)
                                )
                            }
                            // Right connector half
                            if (idx < steps.lastIndex) {
                                val rightFilled = node.completed
                                StepConnectorSegment(
                                    filled = rightFilled,
                                    modifier = Modifier
                                        .align(Alignment.CenterEnd)
                                        .fillMaxWidth(0.5f)
                                        .padding(start = 18.dp)
                                )
                            }

                            StepIndicatorCircle(
                                completed = node.completed,
                                active = node.active
                            )
                        }

                        Spacer(Modifier.height(8.dp))

                        Text(
                            text = node.label,
                            color = when {
                                node.active -> palette.accentText
                                node.completed -> palette.textSecondary
                                else -> palette.textMuted
                            },
                            fontSize = 11.5.sp,
                            fontWeight = if (node.active) FontWeight.SemiBold else FontWeight.Normal,
                            textAlign = TextAlign.Center,
                            maxLines = 1
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun StepConnectorSegment(
    filled: Boolean,
    modifier: Modifier = Modifier
) {
    val palette = LocalPhoneBridgePalette.current
    val fillFraction by animateFloatAsState(
        targetValue = if (filled) 1f else 0f,
        animationSpec = tween(durationMillis = 360, easing = FastOutSlowInEasing),
        label = "stepConnectorFill"
    )

    Box(
        modifier = modifier
            .height(2.dp)
            .clip(RoundedCornerShape(1.dp))
            .background(palette.borderHairline)
    ) {
        if (fillFraction > 0.01f) {
            Box(
                modifier = Modifier
                    .fillMaxWidth(fillFraction)
                    .height(2.dp)
                    .background(palette.accentMicro)
            )
        }
    }
}

@Composable
private fun StepIndicatorCircle(
    completed: Boolean,
    active: Boolean
) {
    val palette = LocalPhoneBridgePalette.current
    val scale by animateFloatAsState(
        targetValue = if (active) 1.08f else 1f,
        animationSpec = spring(dampingRatio = 0.65f, stiffness = Spring.StiffnessMedium),
        label = "stepNodeScale"
    )
    val checkProgress by animateFloatAsState(
        targetValue = if (completed) 1f else 0f,
        animationSpec = tween(durationMillis = 320, delayMillis = 60, easing = FastOutSlowInEasing),
        label = "stepCheckPath"
    )
    val borderColor by animateColorAsState(
        targetValue = if (completed || active) palette.accentMicro else palette.borderHairline,
        animationSpec = tween(260),
        label = "stepBorder"
    )
    val bgColor by animateColorAsState(
        targetValue = when {
            completed -> palette.accentSoftBg
            active -> palette.bgWell
            else -> palette.bgWell
        },
        animationSpec = tween(260),
        label = "stepBg"
    )

    Box(
        modifier = Modifier
            .size(32.dp)
            .graphicsLayer {
                scaleX = scale
                scaleY = scale
            }
            .clip(CircleShape)
            .background(bgColor)
            .border(1.5.dp, borderColor, CircleShape),
        contentAlignment = Alignment.Center
    ) {
        if (completed) {
            // Animated CheckIcon pathLength draw matching React Bits Stepper CheckIcon
            val fullPath = remember { Path() }
            val segmentPath = remember { Path() }
            val pathMeasure = remember { PathMeasure() }

            Canvas(modifier = Modifier.size(14.dp)) {
                fullPath.reset()
                fullPath.moveTo(size.width * 0.18f, size.height * 0.52f)
                fullPath.lineTo(size.width * 0.42f, size.height * 0.76f)
                fullPath.lineTo(size.width * 0.84f, size.height * 0.26f)

                pathMeasure.setPath(fullPath, false)
                segmentPath.reset()
                pathMeasure.getSegment(0f, pathMeasure.length * checkProgress, segmentPath, true)

                drawPath(
                    path = segmentPath,
                    color = palette.accentMicro,
                    style = Stroke(width = 1.8.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
                )
            }
        } else if (active) {
            Canvas(modifier = Modifier.size(10.dp)) {
                drawCircle(color = palette.accentMicro, radius = size.minDimension / 2f)
            }
        } else {
            Canvas(modifier = Modifier.size(6.dp)) {
                drawCircle(color = palette.textMuted.copy(alpha = 0.5f), radius = size.minDimension / 2f)
            }
        }
    }
}

@Composable
fun CompactReadinessStepper(
    grantedCount: Int,
    totalCount: Int,
    modifier: Modifier = Modifier
) {
    val palette = LocalPhoneBridgePalette.current
    val safeTotal = totalCount.coerceAtLeast(1)
    val fraction by animateFloatAsState(
        targetValue = (grantedCount.toFloat() / safeTotal.toFloat()).coerceIn(0f, 1f),
        animationSpec = spring(dampingRatio = 0.80f, stiffness = Spring.StiffnessMediumLow),
        label = "readinessFill"
    )

    Column(modifier = modifier.fillMaxWidth()) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = "权限就绪进度",
                color = palette.textSecondary,
                fontSize = 12.sp,
                fontWeight = FontWeight.Medium
            )
            Text(
                text = "$grantedCount / $safeTotal 项已授权",
                color = if (grantedCount == safeTotal) palette.successFg else palette.accentText,
                fontSize = 12.sp,
                fontWeight = FontWeight.SemiBold
            )
        }
        Spacer(Modifier.height(6.dp))
        Box(
            modifier = Modifier
                .fillMaxWidth()
                .height(4.dp)
                .clip(RoundedCornerShape(2.dp))
                .background(palette.bgWell)
        ) {
            Box(
                modifier = Modifier
                    .fillMaxWidth(fraction)
                    .height(4.dp)
                    .clip(RoundedCornerShape(2.dp))
                    .background(if (grantedCount == safeTotal) palette.successFg else palette.accentMicro)
            )
        }
    }
}
