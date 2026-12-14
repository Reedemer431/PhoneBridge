package com.phonebridge.feature.ui.ui

import android.app.Activity
import android.content.Context
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.core.view.WindowCompat
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color

@Immutable
data class PhoneBridgePalette(
    val isDark: Boolean,
    val bgCanvas: Color,
    val bgSurface: Color,
    val bgWell: Color,
    val bgHover: Color,
    val borderHairline: Color,
    val borderStrong: Color,
    val textPrimary: Color,
    val textSecondary: Color,
    val textMuted: Color,
    val accentMicro: Color,
    val accentSurfaceFill: Color,
    val accentSurfaceHover: Color,
    val accentSurfaceBorder: Color,
    val accentOnPrimary: Color,
    val accentIconOnPrimary: Color,
    val accentText: Color,
    val accentSoftBg: Color,
    val accentBorder: Color,
    val specularGlint: Color,
    val successFg: Color,
    val successBg: Color,
    val successBorder: Color,
    val warningFg: Color,
    val warningBg: Color,
    val warningBorder: Color,
    val errorFg: Color,
    val errorBg: Color,
    val errorBorder: Color,
    val infoFg: Color,
    val infoBg: Color,
    val infoBorder: Color,
    val pillActiveBg: Color,
    val pillActiveBorder: Color,
    val pillActiveFg: Color
)

val DaylightPalette = PhoneBridgePalette(
    isDark = false,
    bgCanvas = Color(0xFFF5F6F8),
    bgSurface = Color(0xFFFFFFFF),
    bgWell = Color(0xFFF0F2F5),
    bgHover = Color(0xFFF8FAFC),
    borderHairline = Color(0xFFE4E7EC),
    borderStrong = Color(0xFFCBD5E1),
    textPrimary = Color(0xFF16191F),
    textSecondary = Color(0xFF646E7A),
    textMuted = Color(0xFF8C96A4),
    accentMicro = Color(0xFF0F766E),
    accentSurfaceFill = Color(0xFF0F766E),
    accentSurfaceHover = Color(0xFF0D5E58),
    accentSurfaceBorder = Color(0xFF0F766E),
    accentOnPrimary = Color(0xFFFFFFFF),
    accentIconOnPrimary = Color(0xFFFFFFFF),
    accentText = Color(0xFF0F766E),
    accentSoftBg = Color(0xFFE6F4F1),
    accentBorder = Color(0xFF99D6CE),
    specularGlint = Color(0x66FFFFFF),
    successFg = Color(0xFF059669),
    successBg = Color(0xFFECFDF5),
    successBorder = Color(0xFFA7F3D0),
    warningFg = Color(0xFFB45309),
    warningBg = Color(0xFFFEF7E6),
    warningBorder = Color(0xFFF5D08A),
    errorFg = Color(0xFFB91C1C),
    errorBg = Color(0xFFFEF2F2),
    errorBorder = Color(0xFFFECACA),
    infoFg = Color(0xFF1D4ED8),
    infoBg = Color(0xFFEFF6FF),
    infoBorder = Color(0xFFBFDBFE),
    pillActiveBg = Color(0xFFE6F4F1),
    pillActiveBorder = Color(0xFF99D6CE),
    pillActiveFg = Color(0xFF0F766E)
)

val NightPalette = PhoneBridgePalette(
    isDark = true,
    bgCanvas = Color(0xFF18181B),
    bgSurface = Color(0xFF27272A),
    bgWell = Color(0xFF1F1F23),
    bgHover = Color(0xFF303036),
    borderHairline = Color(0xFF3F3F46),
    borderStrong = Color(0xFF52525B),
    textPrimary = Color(0xFFFAFAFA),
    textSecondary = Color(0xFFA1A1AA),
    textMuted = Color(0xFF71717A),
    accentMicro = Color(0xFF06B6D4),
    accentSurfaceFill = Color(0xFF1D353C),
    accentSurfaceHover = Color(0xFF24424B),
    accentSurfaceBorder = Color(0xFF2D5C68),
    accentOnPrimary = Color(0xFFECFEFF),
    accentIconOnPrimary = Color(0xFF67E8F9),
    accentText = Color(0xFF67E8F9),
    accentSoftBg = Color(0xFF152E35),
    accentBorder = Color(0xFF2A5865),
    specularGlint = Color(0xAA06B6D4),
    successFg = Color(0xFF34D399),
    successBg = Color(0xFF132A22),
    successBorder = Color(0xFF1D4D3B),
    warningFg = Color(0xFFFBBF24),
    warningBg = Color(0xFF2B2315),
    warningBorder = Color(0xFF4D3B1D),
    errorFg = Color(0xFFF87171),
    errorBg = Color(0xFF2E171A),
    errorBorder = Color(0xFF5C282E),
    infoFg = Color(0xFF60A5FA),
    infoBg = Color(0xFF172538),
    infoBorder = Color(0xFF274266),
    pillActiveBg = Color(0xFF1D353C),
    pillActiveBorder = Color(0xFF2D5C68),
    pillActiveFg = Color(0xFFECFEFF)
)

val LocalPhoneBridgePalette = staticCompositionLocalOf { DaylightPalette }

/**
 * Legacy palette constants retained for binary compatibility; UI composables consume LocalPhoneBridgePalette.
 */
object PhoneBridgeColors {
    val Background = NightPalette.bgCanvas
    val SurfaceCard = NightPalette.bgSurface
    val SurfaceSubtle = NightPalette.bgWell
    val Border = NightPalette.borderHairline
    val AccentCyan = NightPalette.accentMicro
    val AccentSky = NightPalette.accentText
    val TextPrimary = NightPalette.textPrimary
    val TextSecondary = NightPalette.textSecondary
    val WarningBg = NightPalette.warningBg
    val WarningText = NightPalette.warningFg
    val ErrorBg = NightPalette.errorBg
    val ErrorText = NightPalette.errorFg
    val InfoBg = NightPalette.infoBg
    val InfoText = NightPalette.infoFg
    val SuccessText = NightPalette.successFg
}

private val DaylightMaterialScheme = lightColorScheme(
    primary = DaylightPalette.accentSurfaceFill,
    onPrimary = DaylightPalette.accentOnPrimary,
    secondary = DaylightPalette.accentText,
    background = DaylightPalette.bgCanvas,
    onBackground = DaylightPalette.textPrimary,
    surface = DaylightPalette.bgSurface,
    onSurface = DaylightPalette.textPrimary,
    surfaceVariant = DaylightPalette.bgWell,
    onSurfaceVariant = DaylightPalette.textSecondary,
    outline = DaylightPalette.borderHairline,
    error = DaylightPalette.errorFg
)

internal val NightMaterialScheme = darkColorScheme(
    primary = NightPalette.accentText,
    onPrimary = NightPalette.bgCanvas,
    secondary = NightPalette.accentMicro,
    secondaryContainer = NightPalette.pillActiveBg,
    onSecondaryContainer = NightPalette.pillActiveFg,
    background = NightPalette.bgCanvas,
    onBackground = NightPalette.textPrimary,
    surface = NightPalette.bgSurface,
    onSurface = NightPalette.textPrimary,
    surfaceVariant = NightPalette.bgWell,
    onSurfaceVariant = NightPalette.textSecondary,
    outline = NightPalette.textMuted,
    error = NightPalette.errorFg
)

enum class PhoneStyle(val id: String, val title: String, val subtitle: String) {
    BAY("bay", "晴屿", "轻透"),
    PULSE("pulse", "黑曜", "脉冲"),
    PAPER("paper", "纸笺", "往来");

    companion object {
        fun resolve(id: String?, systemDark: Boolean): PhoneStyle =
            entries.firstOrNull { it.id == id } ?: if (systemDark) PULSE else BAY
    }
}

internal val LocalPhoneStyle = staticCompositionLocalOf { PhoneStyle.BAY }

private fun PhoneBridgePalette.withAccent(accent: Color, soft: Color, border: Color, onAccent: Color) = copy(
    accentMicro = accent, accentSurfaceFill = accent, accentSurfaceHover = accent,
    accentSurfaceBorder = accent, accentOnPrimary = onAccent, accentIconOnPrimary = onAccent,
    accentText = accent, accentSoftBg = soft, accentBorder = border,
    pillActiveBg = soft, pillActiveBorder = border, pillActiveFg = accent,
    infoFg = accent, infoBg = soft, infoBorder = border
)

private val bay = DaylightPalette.copy(
    bgCanvas = Color(0xFFEDF4FC), bgWell = Color(0xFFF3F7FD), borderHairline = Color(0xFFDEE8F5),
    textPrimary = Color(0xFF132744), textSecondary = Color(0xFF52647C), textMuted = Color(0xFF5C6E86),
    successFg = Color(0xFF00775A)
).withAccent(Color(0xFF1164D5), Color(0xFFE4EFFF), Color(0xFFB6D2F8), Color.White)

private val pulse = NightPalette.copy(
    bgCanvas = Color(0xFF0E0E11), bgSurface = Color(0xFF1C1C20), bgWell = Color(0xFF131316),
    bgHover = Color(0xFF282629), borderHairline = Color(0xFF323136), borderStrong = Color(0xFF534F49),
    textPrimary = Color(0xFFFAF9F7), textSecondary = Color(0xFFBBB8C0), textMuted = Color(0xFFA4A1AB),
    specularGlint = Color(0x55FFF3D8)
).withAccent(Color(0xFFFFC770), Color(0xFF30271C), Color(0xFF634E34), Color(0xFF251B0D))

private val paper = DaylightPalette.copy(
    bgCanvas = Color(0xFFF8F4EB), bgSurface = Color(0xFFFFFDF8), bgWell = Color(0xFFF4EFE5),
    bgHover = Color(0xFFF5EBDF), borderHairline = Color(0xFFE6DCD0), borderStrong = Color(0xFFD3C5B2),
    textPrimary = Color(0xFF2D2923), textSecondary = Color(0xFF73685D), textMuted = Color(0xFF75695F),
    successFg = Color(0xFF246C4B)
).withAccent(Color(0xFFB54228), Color(0xFFFBE7DE), Color(0xFFE8B8A6), Color.White)

internal val PhoneStyle.palette: PhoneBridgePalette
    get() = when (this) {
        PhoneStyle.BAY -> bay
        PhoneStyle.PULSE -> pulse
        PhoneStyle.PAPER -> paper
    }

internal fun PhoneBridgePalette.materialScheme() =
    (if (isDark) NightMaterialScheme else DaylightMaterialScheme).copy(
        primary = accentText, onPrimary = accentOnPrimary, surfaceTint = accentText,
        primaryContainer = accentSoftBg, onPrimaryContainer = accentText,
        secondary = accentText, onSecondary = accentOnPrimary,
        secondaryContainer = pillActiveBg, onSecondaryContainer = pillActiveFg,
        background = bgCanvas, onBackground = textPrimary,
        surface = bgSurface, onSurface = textPrimary, surfaceVariant = bgWell, onSurfaceVariant = textSecondary,
        surfaceContainerLowest = bgCanvas, surfaceContainerLow = bgSurface, surfaceContainer = bgSurface,
        surfaceContainerHigh = bgSurface, surfaceContainerHighest = bgWell,
        outline = textMuted, outlineVariant = borderStrong, error = errorFg
    )

internal class StylePreference(context: Context) {
    private val prefs = context.getSharedPreferences("appearance", Context.MODE_PRIVATE)
    private var savedId by mutableStateOf(prefs.getString("style", null))

    @Composable
    fun current() = PhoneStyle.resolve(savedId, isSystemInDarkTheme())

    fun select(style: PhoneStyle) {
        savedId = style.id
        prefs.edit().putString("style", style.id).apply()
    }
}

@Composable
internal fun rememberStylePreference(): StylePreference {
    val context = LocalContext.current.applicationContext
    return remember(context) { StylePreference(context) }
}

@Composable
fun PhoneBridgeTheme(
    style: PhoneStyle = rememberStylePreference().current(),
    content: @Composable () -> Unit
) {
    val palette = style.palette
    val view = LocalView.current
    val window = (LocalContext.current as? Activity)?.window
    if (window != null && !view.isInEditMode) {
        SideEffect {
            WindowCompat.getInsetsController(window, view).apply {
                isAppearanceLightStatusBars = !palette.isDark
                isAppearanceLightNavigationBars = !palette.isDark
            }
        }
    }
    CompositionLocalProvider(LocalPhoneBridgePalette provides palette, LocalPhoneStyle provides style) {
        MaterialTheme(colorScheme = remember(palette) { palette.materialScheme() }, content = content)
    }
}
