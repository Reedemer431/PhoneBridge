package com.phonebridge.feature.ui.ui.components

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp

/**
 * Pure 1.75dp fine-line vector icons with zero enclosing sticker boxes.
 */
@Composable
fun IconSendFile(
    tint: Color,
    size: Dp = 24.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.75.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)

        // Folded-corner document outline
        val doc = Path().apply {
            moveTo(w * 0.22f, h * 0.12f)
            lineTo(w * 0.58f, h * 0.12f)
            lineTo(w * 0.80f, h * 0.34f)
            lineTo(w * 0.80f, h * 0.88f)
            lineTo(w * 0.22f, h * 0.88f)
            close()
        }
        drawPath(doc, color = tint, style = stroke)

        // Corner fold crease
        val fold = Path().apply {
            moveTo(w * 0.58f, h * 0.12f)
            lineTo(w * 0.58f, h * 0.34f)
            lineTo(w * 0.80f, h * 0.34f)
        }
        drawPath(fold, color = tint, style = stroke)

        // Embedded upward arrow
        val arrow = Path().apply {
            moveTo(w * 0.51f, h * 0.72f)
            lineTo(w * 0.51f, h * 0.45f)
            moveTo(w * 0.39f, h * 0.56f)
            lineTo(w * 0.51f, h * 0.44f)
            lineTo(w * 0.63f, h * 0.56f)
        }
        drawPath(arrow, color = tint, style = stroke)
    }
}

@Composable
fun IconClipboard(
    tint: Color,
    size: Dp = 24.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.75.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)

        drawRoundRect(
            color = tint,
            topLeft = Offset(w * 0.20f, h * 0.20f),
            size = Size(w * 0.60f, h * 0.70f),
            cornerRadius = CornerRadius(w * 0.09f, w * 0.09f),
            style = stroke
        )
        drawRoundRect(
            color = tint,
            topLeft = Offset(w * 0.36f, h * 0.11f),
            size = Size(w * 0.28f, h * 0.14f),
            cornerRadius = CornerRadius(w * 0.05f, w * 0.05f),
            style = stroke
        )
        drawLine(tint, Offset(w * 0.33f, h * 0.46f), Offset(w * 0.67f, h * 0.46f), strokeWidth = stroke.width, cap = StrokeCap.Round)
        drawLine(tint, Offset(w * 0.33f, h * 0.62f), Offset(w * 0.58f, h * 0.62f), strokeWidth = stroke.width, cap = StrokeCap.Round)
    }
}

@Composable
fun IconChannelLan(
    tint: Color,
    size: Dp = 20.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        // Monitor / Desktop screen + base
        drawRoundRect(
            color = tint,
            topLeft = Offset(w * 0.12f, h * 0.18f),
            size = Size(w * 0.58f, h * 0.44f),
            cornerRadius = CornerRadius(w * 0.07f, w * 0.07f),
            style = stroke
        )
        drawLine(tint, Offset(w * 0.28f, h * 0.74f), Offset(w * 0.54f, h * 0.74f), strokeWidth = stroke.width, cap = StrokeCap.Round)
        // Overlapping Phone frame
        drawRoundRect(
            color = tint,
            topLeft = Offset(w * 0.58f, h * 0.34f),
            size = Size(w * 0.30f, h * 0.52f),
            cornerRadius = CornerRadius(w * 0.07f, w * 0.07f),
            style = stroke
        )
    }
}

@Composable
fun IconDocument(
    tint: Color,
    size: Dp = 20.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val p = Path().apply {
            moveTo(w * 0.22f, h * 0.14f)
            lineTo(w * 0.60f, h * 0.14f)
            lineTo(w * 0.80f, h * 0.34f)
            lineTo(w * 0.80f, h * 0.86f)
            lineTo(w * 0.22f, h * 0.86f)
            close()
            moveTo(w * 0.60f, h * 0.14f)
            lineTo(w * 0.60f, h * 0.34f)
            lineTo(w * 0.80f, h * 0.34f)
        }
        drawPath(p, color = tint, style = stroke)
    }
}

@Composable
fun IconCheckCircle(
    tint: Color,
    size: Dp = 20.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.7.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        drawCircle(color = tint, radius = w * 0.40f, style = stroke)
        val check = Path().apply {
            moveTo(w * 0.33f, h * 0.51f)
            lineTo(w * 0.46f, h * 0.63f)
            lineTo(w * 0.68f, h * 0.38f)
        }
        drawPath(check, color = tint, style = stroke)
    }
}

@Composable
fun IconWarningTriangle(
    tint: Color,
    size: Dp = 20.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.7.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val tri = Path().apply {
            moveTo(w * 0.50f, h * 0.16f)
            lineTo(w * 0.88f, h * 0.82f)
            lineTo(w * 0.12f, h * 0.82f)
            close()
        }
        drawPath(tri, color = tint, style = stroke)
        drawLine(tint, Offset(w * 0.50f, h * 0.41f), Offset(w * 0.50f, h * 0.59f), strokeWidth = stroke.width, cap = StrokeCap.Round)
        drawCircle(tint, radius = 1.dp.toPx(), center = Offset(w * 0.50f, h * 0.70f))
    }
}

@Composable
fun IconSun(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round)
        drawCircle(color = tint, radius = w * 0.21f, style = stroke)
        val rays = listOf(
            Offset(0.50f, 0.10f) to Offset(0.50f, 0.20f),
            Offset(0.50f, 0.80f) to Offset(0.50f, 0.90f),
            Offset(0.10f, 0.50f) to Offset(0.20f, 0.50f),
            Offset(0.80f, 0.50f) to Offset(0.90f, 0.50f),
            Offset(0.22f, 0.22f) to Offset(0.29f, 0.29f),
            Offset(0.71f, 0.71f) to Offset(0.78f, 0.78f),
            Offset(0.78f, 0.22f) to Offset(0.71f, 0.29f),
            Offset(0.29f, 0.71f) to Offset(0.22f, 0.78f)
        )
        rays.forEach { (s, e) ->
            drawLine(tint, Offset(w * s.x, h * s.y), Offset(w * e.x, h * e.y), strokeWidth = stroke.width, cap = StrokeCap.Round)
        }
    }
}

@Composable
fun IconMoon(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val moon = Path().apply {
            moveTo(w * 0.80f, h * 0.62f)
            cubicTo(w * 0.54f, h * 0.66f, w * 0.34f, h * 0.46f, w * 0.38f, h * 0.20f)
            cubicTo(w * 0.22f, h * 0.26f, w * 0.14f, h * 0.44f, w * 0.19f, h * 0.62f)
            cubicTo(w * 0.25f, h * 0.80f, w * 0.46f, h * 0.88f, w * 0.64f, h * 0.81f)
            cubicTo(w * 0.72f, h * 0.77f, w * 0.77f, h * 0.70f, w * 0.80f, h * 0.62f)
            close()
        }
        drawPath(moon, color = tint, style = stroke)
    }
}

@Composable
fun IconHome(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val house = Path().apply {
            moveTo(w * 0.14f, h * 0.46f)
            lineTo(w * 0.50f, h * 0.16f)
            lineTo(w * 0.86f, h * 0.46f)
            moveTo(w * 0.24f, h * 0.40f)
            lineTo(w * 0.24f, h * 0.84f)
            lineTo(w * 0.76f, h * 0.84f)
            lineTo(w * 0.76f, h * 0.40f)
        }
        drawPath(house, color = tint, style = stroke)
    }
}

@Composable
fun IconSwapArrows(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val arrows = Path().apply {
            moveTo(w * 0.18f, h * 0.36f)
            lineTo(w * 0.82f, h * 0.36f)
            moveTo(w * 0.66f, h * 0.22f)
            lineTo(w * 0.82f, h * 0.36f)
            lineTo(w * 0.66f, h * 0.50f)

            moveTo(w * 0.82f, h * 0.66f)
            lineTo(w * 0.18f, h * 0.66f)
            moveTo(w * 0.34f, h * 0.52f)
            lineTo(w * 0.18f, h * 0.66f)
            lineTo(w * 0.34f, h * 0.80f)
        }
        drawPath(arrows, color = tint, style = stroke)
    }
}

@Composable
fun IconShieldCheck(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val shield = Path().apply {
            moveTo(w * 0.50f, h * 0.14f)
            lineTo(w * 0.82f, h * 0.27f)
            lineTo(w * 0.82f, h * 0.54f)
            cubicTo(w * 0.82f, h * 0.72f, w * 0.66f, h * 0.83f, w * 0.50f, h * 0.88f)
            cubicTo(w * 0.34f, h * 0.83f, w * 0.18f, h * 0.72f, w * 0.18f, h * 0.54f)
            lineTo(w * 0.18f, h * 0.27f)
            close()
        }
        drawPath(shield, color = tint, style = stroke)
        val check = Path().apply {
            moveTo(w * 0.36f, h * 0.52f)
            lineTo(w * 0.46f, h * 0.62f)
            lineTo(w * 0.65f, h * 0.41f)
        }
        drawPath(check, color = tint, style = stroke)
    }
}

@Composable
fun IconBell(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val bell = Path().apply {
            moveTo(w * 0.74f, h * 0.44f)
            cubicTo(w * 0.74f, h * 0.25f, w * 0.63f, h * 0.16f, w * 0.50f, h * 0.16f)
            cubicTo(w * 0.37f, h * 0.16f, w * 0.26f, h * 0.25f, w * 0.26f, h * 0.44f)
            cubicTo(w * 0.26f, h * 0.64f, w * 0.17f, h * 0.71f, w * 0.17f, h * 0.71f)
            lineTo(w * 0.83f, h * 0.71f)
            cubicTo(w * 0.83f, h * 0.71f, w * 0.74f, h * 0.64f, w * 0.74f, h * 0.44f)
            moveTo(w * 0.41f, h * 0.80f)
            cubicTo(w * 0.45f, h * 0.86f, w * 0.55f, h * 0.86f, w * 0.59f, h * 0.80f)
        }
        drawPath(bell, color = tint, style = stroke)
    }
}

@Composable
fun IconLock(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        drawRoundRect(
            color = tint,
            topLeft = Offset(w * 0.22f, h * 0.44f),
            size = Size(w * 0.56f, h * 0.40f),
            cornerRadius = CornerRadius(w * 0.08f, w * 0.08f),
            style = stroke
        )
        val shackle = Path().apply {
            moveTo(w * 0.33f, h * 0.44f)
            lineTo(w * 0.33f, h * 0.31f)
            cubicTo(w * 0.33f, h * 0.17f, w * 0.67f, h * 0.17f, w * 0.67f, h * 0.31f)
            lineTo(w * 0.67f, h * 0.44f)
        }
        drawPath(shackle, color = tint, style = stroke)
    }
}

@Composable
fun IconQrFrame(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val corners = Path().apply {
            moveTo(w * 0.16f, h * 0.34f); lineTo(w * 0.16f, h * 0.16f); lineTo(w * 0.34f, h * 0.16f)
            moveTo(w * 0.66f, h * 0.16f); lineTo(w * 0.84f, h * 0.16f); lineTo(w * 0.84f, h * 0.34f)
            moveTo(w * 0.84f, h * 0.66f); lineTo(w * 0.84f, h * 0.84f); lineTo(w * 0.66f, h * 0.84f)
            moveTo(w * 0.34f, h * 0.84f); lineTo(w * 0.16f, h * 0.84f); lineTo(w * 0.16f, h * 0.66f)
        }
        drawPath(corners, color = tint, style = stroke)
        drawRect(tint, Offset(w * 0.34f, h * 0.34f), Size(w * 0.14f, h * 0.14f), style = stroke)
        drawRect(tint, Offset(w * 0.54f, h * 0.54f), Size(w * 0.14f, h * 0.14f), style = stroke)
    }
}

@Composable
fun IconEditPencil(
    tint: Color,
    size: Dp = 16.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.55.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val pen = Path().apply {
            moveTo(w * 0.68f, h * 0.18f)
            lineTo(w * 0.82f, h * 0.32f)
            lineTo(w * 0.34f, h * 0.80f)
            lineTo(w * 0.18f, h * 0.82f)
            lineTo(w * 0.20f, h * 0.66f)
            close()
        }
        drawPath(pen, color = tint, style = stroke)
    }
}

@Composable
fun IconWifi(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round)
        val p = Path().apply {
            moveTo(w * 0.14f, h * 0.38f); cubicTo(w * 0.36f, h * 0.20f, w * 0.64f, h * 0.20f, w * 0.86f, h * 0.38f)
            moveTo(w * 0.27f, h * 0.55f); cubicTo(w * 0.41f, h * 0.43f, w * 0.59f, h * 0.43f, w * 0.73f, h * 0.55f)
            moveTo(w * 0.40f, h * 0.71f); cubicTo(w * 0.46f, h * 0.65f, w * 0.54f, h * 0.65f, w * 0.60f, h * 0.71f)
        }
        drawPath(p, color = tint, style = stroke)
        drawCircle(tint, radius = 1.2.dp.toPx(), center = Offset(w * 0.50f, h * 0.83f))
    }
}

@Composable
fun IconBluetooth(
    tint: Color,
    size: Dp = 18.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val bt = Path().apply {
            moveTo(w * 0.30f, h * 0.32f)
            lineTo(w * 0.70f, h * 0.68f)
            lineTo(w * 0.50f, h * 0.86f)
            lineTo(w * 0.50f, h * 0.14f)
            lineTo(w * 0.70f, h * 0.32f)
            lineTo(w * 0.30f, h * 0.68f)
        }
        drawPath(bt, color = tint, style = stroke)
    }
}

@Composable
fun IconChevronDown(
    tint: Color,
    size: Dp = 14.dp,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier.size(size)) {
        val w = this.size.width
        val h = this.size.height
        val stroke = Stroke(width = 1.65.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        val chevron = Path().apply {
            moveTo(w * 0.22f, h * 0.36f)
            lineTo(w * 0.50f, h * 0.66f)
            lineTo(w * 0.78f, h * 0.36f)
        }
        drawPath(chevron, color = tint, style = stroke)
    }
}
