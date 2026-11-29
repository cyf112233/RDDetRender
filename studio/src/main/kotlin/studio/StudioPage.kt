package studio

import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import top.yukonga.miuix.kmp.basic.Button
import top.yukonga.miuix.kmp.basic.ButtonDefaults
import top.yukonga.miuix.kmp.basic.Card
import top.yukonga.miuix.kmp.basic.CardDefaults
import top.yukonga.miuix.kmp.basic.HorizontalDivider
import top.yukonga.miuix.kmp.basic.Icon
import top.yukonga.miuix.kmp.basic.LinearProgressIndicator
import top.yukonga.miuix.kmp.basic.ScrollBehavior
import top.yukonga.miuix.kmp.basic.SmallTitle
import top.yukonga.miuix.kmp.basic.Text
import top.yukonga.miuix.kmp.icon.MiuixIcons
import top.yukonga.miuix.kmp.icon.extended.Folder
import top.yukonga.miuix.kmp.icon.extended.Image
import top.yukonga.miuix.kmp.icon.extended.Pause
import top.yukonga.miuix.kmp.icon.extended.Play
import top.yukonga.miuix.kmp.preference.ArrowPreference
import top.yukonga.miuix.kmp.preference.SliderPreference
import top.yukonga.miuix.kmp.preference.SwitchPreference
import top.yukonga.miuix.kmp.theme.MiuixTheme

/**
 * Portrait render console, laid out with the Miuix home pattern: a status card, a preview card,
 * a primary action, then SmallTitle + Card + XxxPreference groups for tuning and task info.
 *
 * Scrolling deliberately uses only nestedScroll(...). The old build chained overScrollVertical()
 * on every page — on desktop that custom modifier consumes the mouse wheel before the LazyColumn
 * sees it, so the render-scale slider (further down the list) was unreachable. MiuixTheme already
 * installs overscroll globally, so the manual modifier is not needed here.
 */
@Composable
fun StudioPage(
    state: RenderState,
    preview: ImageBitmap?,
    fps: Float,
    scale: Float,
    bitrate: Float,
    logText: String,
    scrollBehavior: ScrollBehavior,
    onFps: (Float) -> Unit,
    onScale: (Float) -> Unit,
    onBitrate: (Float) -> Unit,
    onStart: () -> Unit,
    onCancel: () -> Unit,
    onOpenFolder: () -> Unit,
    onOpenRoot: () -> Unit,
) {
    LazyColumn(
        modifier = Modifier
            .fillMaxSize()
            .nestedScroll(scrollBehavior.nestedScrollConnection),
        contentPadding = PaddingValues(top = 4.dp, bottom = 24.dp),
        overscrollEffect = null,
    ) {
        item(key = "status") { StatusCard(state) }
        item(key = "preview") {
            PreviewStage(state, preview, Modifier.padding(horizontal = 12.dp).padding(top = 12.dp))
        }
        item(key = "action") { ActionRow(state, onStart, onCancel, onOpenFolder) }
        item(key = "stats") { StatRow(state) }

        item(key = "tune-title") { SmallTitle("渲染参数", insideMargin = groupTitleMargin()) }
        item(key = "tune") {
            Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp)) {
                SliderPreference(
                    value = fps,
                    onValueChange = onFps,
                    title = "目标帧率",
                    summary = "只影响输出与时间轴步进",
                    valueText = "${fps.toInt()} FPS",
                    valueRange = 15f..240f,
                    enabled = !state.busy,
                )
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                SliderPreference(
                    value = scale,
                    onValueChange = onScale,
                    title = "渲染倍率（画面分辨率）",
                    summary = describeScaleHint(scale),
                    valueText = describeScale(scale),
                    valueRange = 0f..12f,
                    enabled = !state.busy,
                )
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                SliderPreference(
                    value = bitrate,
                    onValueChange = onBitrate,
                    title = "输出码率",
                    summary = describeBitrateHint(bitrate),
                    valueText = describeBitrate(bitrate),
                    valueRange = 0f..100f,
                    enabled = !state.busy,
                )
            }
        }

        item(key = "task-title") { SmallTitle("任务", insideMargin = groupTitleMargin()) }
        item(key = "task") { TaskCard(state, onOpenRoot) }

        item(key = "log-title") { SmallTitle("实时日志", insideMargin = groupTitleMargin()) }
        item(key = "log") { LogCard(logText) }
    }
}

/** Status card: the single most prominent item, following Miuix's status-card pattern. */
@Composable
private fun StatusCard(state: RenderState) {
    val colors = MiuixTheme.colorScheme
    val busy = state.busy
    val phaseText = when {
        !state.connected -> "未连接"
        state.phase == "preparing" -> "准备关卡"
        state.phase == "capturing" -> "正在渲染"
        state.phase == "finalizing" -> "正在写入 MP4"
        else -> "待机"
    }
    val phaseColor = when {
        !state.connected -> colors.disabledOnSurface
        state.phase == "capturing" -> colors.primary
        state.phase == "finalizing" -> colors.primary
        state.phase == "preparing" -> colors.primaryVariant
        else -> colors.onSurface
    }

    Card(
        modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp),
        colors = CardDefaults.defaultColors(color = colors.surfaceContainer),
    ) {
        Column(Modifier.padding(16.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(
                        text = state.level.ifBlank { "未打开关卡" },
                        style = MiuixTheme.textStyles.title4,
                        maxLines = 1,
                    )
                    Spacer(Modifier.height(4.dp))
                    Text(
                        text = state.status.ifBlank {
                            if (state.connected) "开始后自动跳过开场按键" else "启动游戏，在编辑器菜单打开 DetRender"
                        },
                        fontSize = 11.sp,
                        color = colors.onSurfaceVariantSummary,
                        maxLines = 2,
                    )
                }
                Spacer(Modifier.width(10.dp))
                Text(phaseText, fontSize = 11.sp, color = phaseColor)
            }

            Spacer(Modifier.height(16.dp))

            Row(verticalAlignment = Alignment.Bottom) {
                Text(
                    text = state.timecode,
                    fontSize = 36.sp,
                    fontWeight = FontWeight.SemiBold,
                    fontFamily = FontFamily.Monospace,
                    color = colors.onSurface,
                )
                Spacer(Modifier.weight(1f))
                Column(horizontalAlignment = Alignment.End) {
                    Text("FRAME", fontSize = 9.sp, letterSpacing = 1.6.sp, color = colors.disabledOnSurface)
                    Spacer(Modifier.height(2.dp))
                    Text(
                        text = if (state.frame > 0) "%,d".format(state.frame) else "0",
                        fontSize = 14.sp,
                        fontWeight = FontWeight.Medium,
                        fontFamily = FontFamily.Monospace,
                        color = colors.onSurface,
                    )
                }
            }

            Spacer(Modifier.height(12.dp))
            if (busy) {
                LinearProgressIndicator(progress = null, modifier = Modifier.fillMaxWidth(), height = 4.dp)
            }

            Spacer(Modifier.height(10.dp))
            Row(verticalAlignment = Alignment.CenterVertically) {
                MonoText(text = if (state.width > 0) "${state.width}×${state.height}" else "—", size = 11)
                Spacer(Modifier.width(8.dp))
                Text("·", fontSize = 11.sp, color = colors.disabledOnSurface)
                Spacer(Modifier.width(8.dp))
                MonoText("${state.fps} FPS", size = 11)
                Spacer(Modifier.weight(1f))
                if (busy) {
                    Text(
                        text = if (state.phase == "finalizing") "编码中"
                               else if (state.cps > 0.05) "%.1f 帧/秒".format(state.cps)
                               else "测量中",
                        fontSize = 11.sp,
                        fontWeight = FontWeight.Medium,
                        color = colors.primary,
                    )
                } else if (state.finish > 0) {
                    Text("结束事件 ${state.finish}", fontSize = 11.sp, color = colors.onSurfaceVariantSummary)
                }
            }
        }
    }
}

@Composable
private fun ActionRow(
    state: RenderState,
    onStart: () -> Unit,
    onCancel: () -> Unit,
    onOpenFolder: () -> Unit,
) {
    Row(
        modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp),
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        if (state.busy) {
            Button(
                onClick = onCancel,
                modifier = Modifier.weight(1f).height(48.dp),
                colors = ButtonDefaults.buttonColors(
                    color = MiuixTheme.colorScheme.error,
                    contentColor = MiuixTheme.colorScheme.onError,
                ),
            ) {
                Icon(MiuixIcons.Pause, contentDescription = null,
                    tint = MiuixTheme.colorScheme.onError, modifier = Modifier.size(17.dp))
                Spacer(Modifier.width(6.dp))
                Text("取消渲染", fontWeight = FontWeight.SemiBold)
            }
        } else {
            Button(
                onClick = onStart,
                modifier = Modifier.weight(1f).height(48.dp),
                enabled = state.connected && state.editor,
                colors = ButtonDefaults.buttonColors(
                    color = MiuixTheme.colorScheme.primary,
                    contentColor = MiuixTheme.colorScheme.onPrimary,
                ),
            ) {
                Icon(MiuixIcons.Play, contentDescription = null,
                    tint = MiuixTheme.colorScheme.onPrimary, modifier = Modifier.size(17.dp))
                Spacer(Modifier.width(6.dp))
                Text(
                    if (state.connected && state.editor) "开始离线渲染" else "等待编辑器关卡",
                    fontWeight = FontWeight.SemiBold,
                )
            }
        }
        Button(
            onClick = onOpenFolder,
            modifier = Modifier.height(48.dp),
            enabled = state.folder.isNotEmpty(),
        ) {
            Icon(MiuixIcons.Folder, contentDescription = null, modifier = Modifier.size(17.dp))
        }
    }
}

@Composable
private fun StatRow(state: RenderState) {
    Row(
        modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp),
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        CompactStat("已渲染", if (state.frame > 0) "%,d".format(state.frame) else "0", "帧", Modifier.weight(1f))
        CompactStat("速度", if (state.capturing && state.cps > 0.05) "%.1f".format(state.cps) else "—", "帧/秒", Modifier.weight(1f))
        CompactStat("小节", if (state.bars >= 0) state.bars.toString() else "—", "BAR", Modifier.weight(1f))
    }
}

@Composable
private fun TaskCard(state: RenderState, onOpenRoot: () -> Unit) {
    Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp)) {
        ArrowPreference(title = "关卡", summary = state.level.ifBlank { "未打开关卡" }, enabled = false)
        HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
        ArrowPreference(title = "输出", summary = state.folder.ifEmpty { "渲染开始后生成" }, enabled = false)
        HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
        ArrowPreference(
            title = "管线",
            summary = state.mode.ifEmpty { "rgba → ffmpeg → out.mp4" },
            enabled = false,
        )
        HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
        ArrowPreference(
            title = "打开 DetRender 根目录",
            summary = Bridge.outputRoot().absolutePath,
            onClick = onOpenRoot,
        )
    }
}

@Composable
private fun LogCard(logText: String) {
    Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp)) {
        Text(
            text = logText.ifBlank { "暂无日志" },
            modifier = Modifier.padding(16.dp),
            color = MiuixTheme.colorScheme.onSurfaceVariantSummary,
            fontFamily = FontFamily.Monospace,
            fontSize = 10.sp,
            lineHeight = 15.sp,
        )
    }
}

private fun groupTitleMargin() = PaddingValues(start = 28.dp, end = 28.dp, top = 16.dp, bottom = 8.dp)

private fun describeScale(scale: Float): String {
    val s = scale.toInt()
    return if (s <= 0) "跟随窗口" else "${352 * s}×${198 * s}"
}

/** Puts the pixel count next to the cost, because "12x" alone says nothing about either. */
private fun describeScaleHint(scale: Float): String {
    val s = scale.toInt()
    return when {
        s <= 0 -> "使用编辑器窗口当前尺寸"
        s >= 10 -> "4K 级画面，软件渲染下每帧要数百毫秒"
        s >= 7 -> "2K 级画面，速度与清晰度折中"
        s >= 4 -> "1080p 级画面，推荐用于看节奏"
        else -> "低倍率预览，出片前用来对时间轴"
    }
}

/**
 * Bitrate is shown as a size budget rather than a number of bits: "25 Mbps" means nothing to most
 * people, "≈188 MB/分钟" tells them what the file will weigh, which is the whole point of the
 * control. 0 is the old constant-quality mode and is labelled as such.
 */
private fun describeBitrate(bitrate: Float): String {
    val mbps = bitrate.toInt()
    return if (mbps <= 0) "自动" else "$mbps Mbps"
}

private fun describeBitrateHint(bitrate: Float): String {
    val mbps = bitrate.toInt()
    if (mbps <= 0) return "恒定质量：画面最好，但 240 FPS 时文件动辄上 G"
    val mbPerMin = mbps * 60 / 8
    val note = when {
        mbps >= 60 -> "近乎无损"
        mbps >= 30 -> "高质量"
        mbps >= 15 -> "日常够用"
        else -> "体积优先"
    }
    return "$note · 约 $mbPerMin MB / 分钟，拖到 0 恢复自动"
}

@Composable
private fun PreviewStage(
    state: RenderState,
    bitmap: ImageBitmap?,
    modifier: Modifier = Modifier,
) {
    val colors = MiuixTheme.colorScheme
    val transition = rememberInfiniteTransition(label = "stage")
    val sweep by transition.animateFloat(
        initialValue = 0f,
        targetValue = 1f,
        animationSpec = infiniteRepeatable(tween(3200, easing = LinearEasing), RepeatMode.Restart),
        label = "sweep",
    )
    val blink by transition.animateFloat(
        initialValue = 0.25f,
        targetValue = 1f,
        animationSpec = infiniteRepeatable(tween(720, easing = LinearEasing), RepeatMode.Reverse),
        label = "blink",
    )

    Card(
        modifier = modifier.fillMaxWidth(),
        colors = CardDefaults.defaultColors(color = colors.surfaceContainer),
    ) {
        Box(Modifier.fillMaxWidth().aspectRatio(16f / 9f)) {
            if (bitmap != null) {
                Image(
                    bitmap = bitmap,
                    contentDescription = "live preview",
                    modifier = Modifier.fillMaxSize(),
                    contentScale = ContentScale.Crop,
                )
            } else {
                Canvas(Modifier.fillMaxSize()) {
                    val step = 32f
                    var x = 0f
                    while (x < size.width) {
                        drawLine(colors.outline.copy(alpha = 0.12f), Offset(x, 0f), Offset(x, size.height), 1f)
                        x += step
                    }
                    var y = 0f
                    while (y < size.height) {
                        drawLine(colors.outline.copy(alpha = 0.12f), Offset(0f, y), Offset(size.width, y), 1f)
                        y += step
                    }
                }
                Column(
                    modifier = Modifier.align(Alignment.Center),
                    horizontalAlignment = Alignment.CenterHorizontally,
                ) {
                    Icon(
                        imageVector = MiuixIcons.Image,
                        contentDescription = null,
                        tint = colors.disabledOnSurface,
                        modifier = Modifier.size(30.dp),
                    )
                    Spacer(Modifier.height(8.dp))
                    Text("等待预览", color = colors.onSurfaceVariantSummary, fontSize = 12.sp)
                }
            }

            if (state.capturing && bitmap != null) {
                Canvas(Modifier.fillMaxSize()) {
                    val band = size.height * 0.18f
                    val y = size.height * sweep
                    drawRect(
                        brush = Brush.verticalGradient(
                            listOf(
                                Color.Transparent,
                                colors.primary.copy(alpha = 0.10f),
                                colors.primary.copy(alpha = 0.22f),
                                Color.Transparent,
                            ),
                            startY = y - band / 2f,
                            endY = y + band / 2f,
                        ),
                        topLeft = Offset(0f, (y - band / 2f).coerceAtLeast(0f)),
                        size = Size(size.width, band),
                    )
                }
            }

            Row(
                modifier = Modifier.fillMaxWidth().padding(12.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Row(
                    modifier = Modifier.padding(horizontal = 7.dp, vertical = 4.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Canvas(Modifier.size(6.dp)) {
                        drawCircle(color = if (state.capturing) colors.error.copy(alpha = blink) else colors.disabledOnSurface)
                    }
                    Spacer(Modifier.width(5.dp))
                    MonoText(
                        text = if (state.capturing) "REC" else "STANDBY",
                        size = 9,
                        color = colors.onSurface,
                        weight = FontWeight.SemiBold,
                    )
                }
                Spacer(Modifier.weight(1f))
                if (state.busy) {
                    MonoText("${state.bars} BAR", size = 9, color = colors.onSurface)
                }
            }
        }
    }
}
