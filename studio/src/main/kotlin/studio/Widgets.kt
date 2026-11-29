package studio

import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import top.yukonga.miuix.kmp.basic.Text
import top.yukonga.miuix.kmp.squircle.squircleSurface
import top.yukonga.miuix.kmp.theme.MiuixTheme

/** Monospace is only used for machine-generated strings: timecode, paths, byte counts. */
@Composable
internal fun MonoText(
    text: String,
    modifier: Modifier = Modifier,
    color: Color = MiuixTheme.colorScheme.onSurfaceVariantSummary,
    size: Int = 12,
    weight: FontWeight = FontWeight.Normal,
) {
    Text(
        text = text,
        modifier = modifier,
        color = color,
        fontFamily = FontFamily.Monospace,
        fontSize = size.sp,
        fontWeight = weight,
    )
}

/**
 * Three-across metric tile. The label sits above the number because at ~110dp wide there is no
 * room for a 22sp value and its unit on the same line as the caption. This is a status tile, not
 * a setting row, so a squircle container is intentional (component card, not preference group).
 */
@Composable
internal fun CompactStat(
    label: String,
    value: String,
    hint: String,
    modifier: Modifier = Modifier,
) {
    val colors = MiuixTheme.colorScheme
    Column(
        modifier = modifier
            .squircleSurface(color = colors.surfaceContainer, cornerRadius = 18.dp)
            .padding(horizontal = 13.dp, vertical = 12.dp),
    ) {
        Text(label, fontSize = 10.sp, color = colors.onSurfaceVariantSummary, maxLines = 1)
        Spacer(Modifier.height(5.dp))
        Text(value, fontSize = 19.sp, fontWeight = FontWeight.SemiBold, color = colors.onSurface, maxLines = 1)
        Spacer(Modifier.height(1.dp))
        Text(hint, fontSize = 9.sp, color = colors.disabledOnSurface, maxLines = 1)
    }
}

/** `clickable` without the Material ripple: Miuix paints its own press feedback. */
@Composable
internal fun Modifier.clickableNoRipple(onClick: () -> Unit): Modifier {
    val interaction = remember { MutableInteractionSource() }
    return this.then(
        Modifier.clickable(
            interactionSource = interaction,
            indication = null,
            onClick = onClick,
        )
    )
}

internal fun formatDuration(seconds: Double): String {
    if (seconds <= 0.0) return "00:00"
    val total = seconds.toLong()
    return "%02d:%02d".format(total / 60, total % 60)
}

internal fun formatBytes(bytes: Long): String = when {
    bytes <= 0 -> "—"
    bytes > 1L shl 30 -> "%.2f GB".format(bytes / 1073741824.0)
    bytes > 1L shl 20 -> "%.1f MB".format(bytes / 1048576.0)
    else -> "%.0f KB".format(bytes / 1024.0)
}
