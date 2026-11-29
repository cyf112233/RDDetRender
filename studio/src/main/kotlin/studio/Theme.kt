package studio

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.runtime.Composable
import top.yukonga.miuix.kmp.theme.MiuixTheme
import top.yukonga.miuix.kmp.theme.darkColorScheme
import top.yukonga.miuix.kmp.theme.lightColorScheme

/**
 * Miuix 官方配色，不做任何覆盖。
 *
 * 之前为了贴 Rhythm Doctor 的琥珀色，手写了整套 [top.yukonga.miuix.kmp.theme.Colors]（primary、
 * 各类 disabled、surface 层级……）。结果是主题与 Miuix 的明暗推导、对比度规则脱钩，浅色模式下
 * 尤其容易读出「Material 蓝混琥珀」的杂色。现在统一交回库本身：调色板、禁用态、容器层级都由
 * `lightColorScheme()` / `darkColorScheme()` 提供，跟随系统明暗。
 *
 * 游戏本体是黑底琥珀，但那是游戏画面；控制台按 Miuix 规范走，只在预览画布上保留视频本身的黑色。
 */
@Composable
fun DetRenderTheme(content: @Composable () -> Unit) {
    MiuixTheme(
        colors = if (isSystemInDarkTheme()) darkColorScheme() else lightColorScheme(),
        content = content,
    )
}
