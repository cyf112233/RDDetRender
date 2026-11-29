package studio

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.runtime.Composable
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
import top.yukonga.miuix.kmp.basic.Button
import top.yukonga.miuix.kmp.basic.Card
import top.yukonga.miuix.kmp.basic.HorizontalDivider
import top.yukonga.miuix.kmp.basic.ScrollBehavior
import top.yukonga.miuix.kmp.basic.SmallTitle
import top.yukonga.miuix.kmp.basic.Text
import top.yukonga.miuix.kmp.basic.TextField
import top.yukonga.miuix.kmp.preference.ArrowPreference
import top.yukonga.miuix.kmp.theme.MiuixTheme
import java.io.File

@Composable
fun InfoPage(state: RenderState, scrollBehavior: ScrollBehavior, onOpen: (File) -> Unit) {
    val colors = MiuixTheme.colorScheme
    var portText by remember { mutableStateOf(Bridge.resolvePort().toString()) }
    val ffmpeg = remember { findFfmpeg() }

    LazyColumn(
        modifier = Modifier.fillMaxSize().nestedScroll(scrollBehavior.nestedScrollConnection),
        contentPadding = PaddingValues(top = 4.dp, bottom = 24.dp),
        overscrollEffect = null,
    ) {
        item(key = "connect-title") { SmallTitle("连接") }
        item(key = "connect") {
            Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp)) {
                ArrowPreference(title = "桥接地址", summary = Bridge.baseUrl, enabled = false)
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                ArrowPreference(
                    title = "状态",
                    summary = if (state.connected) "已连接 · ${state.latencyMs} ms" else "未连接",
                    enabled = false,
                )
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                ArrowPreference(title = "mod 版本", summary = state.version.ifEmpty { "—" }, enabled = false)
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                Column(Modifier.padding(16.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        TextField(
                            value = portText,
                            onValueChange = { portText = it.filter { c -> c.isDigit() }.take(5) },
                            label = "端口",
                            singleLine = true,
                            modifier = Modifier.weight(1f),
                        )
                        Spacer(Modifier.width(10.dp))
                        Button(onClick = { portText.toIntOrNull()?.let { Bridge.retarget(it) } }) { Text("重连") }
                    }
                    Text(
                        "默认 51789，与 DetRender/config.txt 的 port= 保持一致",
                        fontSize = 11.sp,
                        color = colors.disabledOnSurface,
                        modifier = Modifier.padding(top = 8.dp),
                    )
                }
            }
        }

        item(key = "env-title") { SmallTitle("运行环境") }
        item(key = "env") {
            Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp)) {
                ArrowPreference(
                    title = "游戏",
                    summary = if (state.connected) "运行中" else "未检测到（先启动游戏）",
                    enabled = false,
                )
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                ArrowPreference(
                    title = "编辑器",
                    summary = if (!state.connected) "—" else if (state.editor) "关卡已打开" else "未打开关卡",
                    enabled = false,
                )
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                ArrowPreference(
                    title = "ffmpeg",
                    summary = ffmpeg?.absolutePath ?: "未找到，仅保留 PNG 序列",
                    enabled = false,
                )
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                ArrowPreference(
                    title = "输出根目录",
                    summary = Bridge.outputRoot().absolutePath,
                    enabled = false,
                )
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                Row(
                    modifier = Modifier.fillMaxWidth().padding(16.dp),
                    horizontalArrangement = Arrangement.spacedBy(10.dp),
                ) {
                    Button(onClick = { onOpen(Bridge.outputRoot()) }, modifier = Modifier.weight(1f)) { Text("输出目录") }
                    Button(onClick = { onOpen(Bridge.outputRoot().parentFile) }, modifier = Modifier.weight(1f)) { Text("游戏目录") }
                }
            }
        }

        item(key = "keys-title") { SmallTitle("快捷键") }
        item(key = "keys") {
            Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp)) {
                ArrowPreference(title = "F9", summary = "取消当前渲染", enabled = false)
                HorizontalDivider(Modifier.fillMaxWidth().padding(horizontal = 16.dp))
                ArrowPreference(title = "编辑器菜单", summary = "Deterministic Render → 唤起本窗口", enabled = false)
            }
        }

        item(key = "about-title") { SmallTitle("关于") }
        item(key = "about") {
            Card(Modifier.fillMaxWidth().padding(horizontal = 12.dp).padding(bottom = 12.dp)) {
                Column(Modifier.padding(16.dp)) {
                    Text("DetRender Studio 1.2.0", fontWeight = FontWeight.SemiBold, fontSize = 14.sp)
                    Spacer(Modifier.height(6.dp))
                    Text(
                        "离线确定性渲染：接管 dspTime 时钟、按帧捕获编辑器预览纹理、按帧号回贴音轨。" +
                            "遇到第三个「结束关卡」事件、Rank 画面停稳或小节停滞时自动收尾。",
                        fontSize = 12.sp,
                        color = colors.onSurfaceVariantSummary,
                        lineHeight = 19.sp,
                    )
                    Spacer(Modifier.height(10.dp))
                    Text(
                        "界面：Compose Multiplatform + Miuix（HyperOS 设计规范）",
                        fontSize = 11.sp,
                        color = colors.disabledOnSurface,
                    )
                }
            }
        }
    }
}

private fun findFfmpeg(): File? {
    val dir = System.getProperty("user.dir")
    val roots = listOf(File(dir), File(dir, ".."), File(dir, "../.."))
    for (root in roots) {
        listOf(
            File(root, "tools/ffmpeg/ffmpeg.exe"),
            File(root, "tools/ffmpeg/bin/ffmpeg.exe"),
            File(root, "../tools/ffmpeg/ffmpeg.exe"),
        ).forEach { if (it.isFile) return it }
    }
    return null
}
