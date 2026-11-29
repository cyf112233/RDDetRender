package studio

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import top.yukonga.miuix.kmp.basic.Button
import top.yukonga.miuix.kmp.basic.Card
import top.yukonga.miuix.kmp.basic.CardDefaults
import top.yukonga.miuix.kmp.basic.Icon
import top.yukonga.miuix.kmp.basic.MiuixScrollBehavior
import top.yukonga.miuix.kmp.basic.Text
import top.yukonga.miuix.kmp.icon.MiuixIcons
import top.yukonga.miuix.kmp.icon.extended.Folder
import top.yukonga.miuix.kmp.icon.extended.Refresh
import top.yukonga.miuix.kmp.icon.extended.Trim
import top.yukonga.miuix.kmp.icon.extended.Music
import top.yukonga.miuix.kmp.squircle.squircleSurface
import top.yukonga.miuix.kmp.theme.MiuixTheme
import java.io.File

data class RenderEntry(
    val dir: File,
    val name: String,
    val frames: Int,
    val fps: Int,
    val reason: String,
    val finished: String,
    val video: File?,
    val videoBytes: Long,
    val hasAudio: Boolean,
)

@Composable
fun LibraryPage(onOpen: (File) -> Unit) {
    val colors = MiuixTheme.colorScheme
    val scrollBehavior = MiuixScrollBehavior()
    var entries by remember { mutableStateOf<List<RenderEntry>>(emptyList()) }
    var loaded by remember { mutableStateOf(false) }
    var refreshToken by remember { mutableStateOf(0) }

    LaunchedEffect(refreshToken) {
        entries = withContext(Dispatchers.IO) { scanRenders(Bridge.outputRoot()) }
        loaded = true
    }

    // No overScrollVertical(): on desktop it consumes the mouse wheel before the list can scroll.
    LazyColumn(
        modifier = Modifier
            .fillMaxSize()
            .nestedScroll(scrollBehavior.nestedScrollConnection),
        contentPadding = PaddingValues(top = 8.dp, bottom = 28.dp),
        overscrollEffect = null,
    ) {
        item {
            Row(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp).padding(bottom = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Column(Modifier.weight(1f)) {
                    Text("成片库", style = MiuixTheme.textStyles.title3)
                    Text(
                        text = Bridge.outputRoot().absolutePath,
                        fontSize = 11.sp,
                        color = colors.onSurfaceVariantSummary,
                        modifier = Modifier.padding(top = 4.dp),
                    )
                }
                Button(onClick = { refreshToken++ }) {
                    Icon(MiuixIcons.Refresh, contentDescription = null, modifier = Modifier.size(16.dp))
                    Spacer(Modifier.width(6.dp))
                    Text("刷新")
                }
            }
        }

        if (loaded && entries.isEmpty()) {
            item {
                Card(
                    Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(top = 12.dp),
                    colors = CardDefaults.defaultColors(color = colors.surfaceContainer),
                ) {
                    Column(
                        Modifier.fillMaxWidth().padding(vertical = 56.dp),
                        horizontalAlignment = Alignment.CenterHorizontally,
                    ) {
                        Icon(
                            imageVector = MiuixIcons.Folder,
                            contentDescription = null,
                            tint = colors.disabledOnSurface,
                            modifier = Modifier.size(34.dp),
                        )
                        Spacer(Modifier.height(10.dp))
                        Text("还没有渲染结果", color = colors.onSurfaceVariantSummary, fontSize = 13.sp)
                        Text("在渲染台点击开始，完成后会自动出现在这里", color = colors.disabledOnSurface, fontSize = 11.sp)
                    }
                }
            }
        }

        items(entries, key = { it.dir.absolutePath }) { entry ->
            Card(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 10.dp),
                colors = CardDefaults.defaultColors(color = colors.surfaceContainer),
                onClick = { onOpen(entry.dir) },
            ) {
                Row(
                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Box(
                        modifier = Modifier.size(46.dp).squircleSurface(color = colors.primaryContainer, cornerRadius = 14.dp),
                        contentAlignment = Alignment.Center,
                    ) {
                        Icon(
                            imageVector = if (entry.video != null) MiuixIcons.Trim else MiuixIcons.Folder,
                            contentDescription = null,
                            tint = colors.primary,
                            modifier = Modifier.size(22.dp),
                        )
                    }
                    Spacer(Modifier.width(12.dp))
                    Column(Modifier.weight(1f)) {
                        Text(entry.name, fontSize = 15.sp, fontWeight = FontWeight.Medium, maxLines = 1)
                        Spacer(Modifier.height(3.dp))
                        Text(
                            // A portrait card is ~200dp of text wide: the full timestamp plus the
                            // frame count wrapped onto two lines and pushed the reason out of the
                            // card, so the date is shortened to "MM-dd HH:mm".
                            text = "${shortStamp(entry.finished)} · ${entry.frames} 帧 @ ${entry.fps}fps",
                            fontSize = 11.sp,
                            color = colors.onSurfaceVariantSummary,
                            maxLines = 1,
                        )
                        Spacer(Modifier.height(2.dp))
                        Text(
                            text = entry.reason.ifBlank { "—" },
                            fontSize = 11.sp,
                            color = colors.disabledOnSurface,
                            maxLines = 1,
                        )
                    }
                    Spacer(Modifier.width(8.dp))
                    Column(horizontalAlignment = Alignment.End) {
                        Text(
                            text = if (entry.video != null) formatBytes(entry.videoBytes) else "PNG",
                            fontSize = 12.sp,
                            color = if (entry.video != null) colors.primary else colors.onSurfaceVariantSummary,
                            fontWeight = FontWeight.SemiBold,
                        )
                        Spacer(Modifier.height(3.dp))
                        Icon(
                            imageVector = if (entry.hasAudio) MiuixIcons.Music else MiuixIcons.Folder,
                            contentDescription = null,
                            tint = colors.disabledOnSurface,
                            modifier = Modifier.size(13.dp),
                        )
                    }
                }
            }
        }
    }
}

/** "2026-11-22 23:22:23" -> "11-22 23:22"; anything unexpected is passed through. */
private fun shortStamp(finished: String): String {
    val parts = finished.trim().split(' ')
    if (parts.size < 2) return finished.ifBlank { "—" }
    val day = parts[0].removePrefix("20").takeLast(5)
    return "$day ${parts[1].take(5)}"
}

private fun scanRenders(root: File): List<RenderEntry> {
    val dirs = root.listFiles()?.filter { it.isDirectory } ?: return emptyList()
    return dirs.sortedByDescending { it.lastModified() }.take(60).map { dir ->
        val info = File(dir, "render_info.txt")
        var frames = 0
        var fps = 0
        var reason = ""
        var finished = ""
        var audio = ""
        if (info.isFile) {
            try {
                info.readLines().forEach { raw ->
                    val line = raw.trim()
                    val key = line.substringBefore(':', "").trim()
                    val value = line.substringAfter(':', "").trim()
                    when (key) {
                        "frames" -> frames = value.toIntOrNull() ?: frames
                        "fps" -> fps = value.toIntOrNull() ?: fps
                        "reason" -> reason = value
                        "finished" -> finished = value
                        "audio" -> audio = value
                    }
                }
            } catch (_: Throwable) {
            }
        }
        val video = File(dir, "out.mp4").takeIf { it.isFile }
        RenderEntry(
            dir = dir,
            name = dir.name.replace(Regex("_\\d{8}_\\d{6}$"), ""),
            frames = frames,
            fps = fps,
            reason = reason,
            finished = finished,
            video = video,
            videoBytes = video?.length() ?: 0L,
            hasAudio = audio.isNotEmpty() && audio != "<none>",
        )
    }
}
