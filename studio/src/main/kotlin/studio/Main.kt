package studio

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalWindowInfo
import androidx.compose.ui.res.loadImageBitmap
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Window
import androidx.compose.ui.window.WindowPosition
import androidx.compose.ui.window.application
import androidx.compose.ui.window.rememberWindowState
import dev.nucleusframework.graalvm.GraalVmInitializer
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import top.yukonga.miuix.kmp.basic.Icon
import top.yukonga.miuix.kmp.basic.IconButton
import top.yukonga.miuix.kmp.basic.MiuixScrollBehavior
import top.yukonga.miuix.kmp.basic.NavigationBar
import top.yukonga.miuix.kmp.basic.NavigationBarItem
import top.yukonga.miuix.kmp.basic.NavigationRail
import top.yukonga.miuix.kmp.basic.NavigationRailItem
import top.yukonga.miuix.kmp.basic.Scaffold
import top.yukonga.miuix.kmp.basic.Text
import top.yukonga.miuix.kmp.basic.TopAppBar
import top.yukonga.miuix.kmp.basic.rememberNavigationRailState
import top.yukonga.miuix.kmp.icon.MiuixIcons
import top.yukonga.miuix.kmp.icon.extended.Folder
import top.yukonga.miuix.kmp.icon.extended.Info
import top.yukonga.miuix.kmp.icon.extended.Recording
import top.yukonga.miuix.kmp.theme.MiuixTheme
import java.awt.Desktop
import java.awt.Frame
import java.awt.GraphicsEnvironment
import java.awt.Rectangle
import java.io.File
import kotlin.math.min

class AppState {
    var state by mutableStateOf(RenderState())
    var preview by mutableStateOf<ImageBitmap?>(null)
    var log by mutableStateOf("")
    var page by mutableStateOf(0)
    var fps by mutableStateOf(120f)
    var scale by mutableStateOf(8f)
    /** Video bitrate in Mbps; 0 = constant quality (CRF, uncapped size). */
    var bitrate by mutableStateOf(25f)
    var autoEncode by mutableStateOf(true)
    var syncedFromGame by mutableStateOf(false)
}

fun main(args: Array<String>) {
    // Inside a GraalVM image there is no java.home and no AWT native libs on java.library.path.
    // Nucleus's initializer points both at the folder holding this executable and loads
    // libfontmanager, which is exactly what the hand-written bootstrap used to do piecemeal.
    // On a normal JVM it is a no-op path, but isNativeImage() keeps it explicit.
    if (GraalVmInitializer.isNativeImage) GraalVmInitializer.initialize()
    selectRenderBackend()
    ensureJavaHome()
    System.getProperty("studio.embedtest")?.let { dir ->
        Embed.selfTest(dir)
        return
    }
    // Standalone window is the default again. The off-screen renderer (pixels pushed into the
    // game's frame) is kept behind --offscreen for experiments, but a separate window is what
    // keeps the console usable while the game holds the keyboard focus.
    val offscreen = args.contains("--offscreen") || System.getProperty("studio.offscreen") != null
    if (offscreen) Embed.runEmbedded() else runApp()
}

/**
 * Skiko's Windows backend defaults to Direct3D 12, which only exists on Windows 10 and newer.
 * On Windows 7 / 8.x the surface creation fails and the window never appears, so ask for the
 * OpenGL backend instead — every Win7 SP1 install with a graphics driver has OpenGL.
 *
 * The probe is `System32\d3d12.dll` rather than `os.version`: inside a native image the `os.*`
 * system properties are captured on the build machine (Windows 10 here), so they would keep
 * reporting 10.0 even while running on Windows 7. A file existence check happens at runtime and
 * is therefore correct. Windows 10+ keeps the default D3D12 path untouched.
 */
private fun selectRenderBackend() {
    if (!System.getProperty("os.name").orEmpty().startsWith("Windows", ignoreCase = true)) return
    if (System.getProperty("skiko.renderApi") != null) return
    if (System.getenv("SKIKO_RENDER_API") != null) return
    val root = System.getenv("SystemRoot") ?: "C:\\Windows"
    if (File(root, "System32\\d3d12.dll").exists()) return
    System.setProperty("skiko.renderApi", "OPENGL")
    println("studio: Direct3D 12 is unavailable (pre-Windows-10), using the OpenGL renderer")
}

/**
 * AWT's Windows backend resolves `jawt.dll` as `<java.home>\bin\jawt.dll`. Inside a native image
 * there is no JDK home, so `java.home` is null and the load fails with
 * `Cannot open (null)\bin\jawt.dll`. Point it at the folder that holds this executable — we ship
 * `bin\jawt.dll` next to it — before anything touches AWT. On a normal JVM the property is already
 * set and this is a no-op.
 */
private fun ensureJavaHome() {
    if (System.getProperty("java.home") != null) return
    val dir = runCatching {
        ProcessHandle.current().info().command().orElse(null)
            ?.let { File(it).absoluteFile.parentFile }
    }.getOrNull() ?: File(".").absoluteFile
    System.setProperty("java.home", dir.absolutePath)
}

/**
 * The console opens portrait on purpose (that is the Miuix phone shape), but it is a resizable
 * desktop window and must adapt when stretched: < 600dp keeps the bottom NavigationBar and a
 * single centred column; >= 600dp switches to a NavigationRail and lets the content use the width
 * (up to a readable 720dp) instead of leaving two empty gutters. The switch is driven by the
 * official Miuix adaptive thresholds via LocalWindowInfo.
 *
 * Sizing traps avoided here: Toolkit.screenSize reports physical px while Compose measures dp, and
 * maximumWindowBounds already excludes the taskbar. The window is bounded to the work area on both
 * axes so the bottom bar is never off-screen.
 */
private fun runApp() = application {
    val workArea = GraphicsEnvironment.getLocalGraphicsEnvironment().maximumWindowBounds
    val requestedWidth = min(workArea.width - 24, 412).coerceAtLeast(340)
    val requestedHeight = min(workArea.height - 16, (requestedWidth * 2.0).toInt()).coerceAtLeast(560)

    val windowState = rememberWindowState(
        width = requestedWidth.dp,
        height = requestedHeight.dp,
        position = WindowPosition(Alignment.Center),
    )
    Window(
        onCloseRequest = ::exitApplication,
        title = "DetRender Studio — Rhythm Doctor",
        state = windowState,
        undecorated = true,
    ) {
        System.getProperty("studio.selftest")?.toLongOrNull()?.let { ms ->
            LaunchedEffect(Unit) {
                delay(ms)
                exitApplication()
            }
        }
        val adjusted = remember { booleanArrayOf(false) }
        val density = LocalDensity.current
        SideEffect {
            // Do NOT touch window.minimumSize here: WindowState.size is two-way and AWT would
            // clamp the window to the minimum the moment it is set. Chrome.kt enforces the floor
            // while dragging, which is the only place it is needed.
            if (!adjusted[0]) {
                adjusted[0] = true
                val area = GraphicsEnvironment.getLocalGraphicsEnvironment().maximumWindowBounds
                val w = min(requestedWidth, area.width)
                val h = min(requestedHeight, area.height)
                window.setBounds(
                    area.x + (area.width - w) / 2,
                    area.y + (area.height - h) / 2,
                    w,
                    h,
                )
                if (System.getProperty("studio.dump") != null) {
                    println("studio: workArea=" + area + " density=" + density.density +
                        " requested=" + requestedWidth + "x" + requestedHeight + " actual=" + window.bounds)
                }
            }
        }
        val previousBounds = remember { arrayOfNulls<Rectangle>(1) }
        val dragModifier = Modifier.windowDrag(window) { toggleMaximized(window, previousBounds) }
        DetRenderTheme {
            Box(Modifier.fillMaxSize().background(MiuixTheme.colorScheme.background)) {
                App(
                    app = remember { AppState() },
                    window = window,
                    dragModifier = dragModifier,
                    onMinimize = { window.extendedState = window.extendedState or Frame.ICONIFIED },
                    onMaximize = { toggleMaximized(window, previousBounds) },
                    onClose = ::exitApplication,
                )
            }
        }
    }
}

private data class TabSpec(val label: String, val icon: androidx.compose.ui.graphics.vector.ImageVector)

private val Tabs = listOf(
    TabSpec("渲染台", MiuixIcons.Recording),
    TabSpec("成片库", MiuixIcons.Folder),
    TabSpec("信息", MiuixIcons.Info),
)

@Composable
internal fun App(
    app: AppState,
    window: java.awt.Window?,
    dragModifier: Modifier,
    onMinimize: () -> Unit,
    onMaximize: () -> Unit,
    onClose: () -> Unit,
) {
    val startPage = System.getProperty("studio.page")?.toIntOrNull()?.coerceIn(0, Tabs.size - 1) ?: app.page
    val pager = rememberPagerState(initialPage = startPage, pageCount = { Tabs.size })
    val scope = rememberCoroutineScope()
    val scrollBehavior = MiuixScrollBehavior()

    // Miuix adaptive threshold: >= 600dp and not tall-and-thin switches to a NavigationRail.
    val widthDp = with(LocalDensity.current) { LocalWindowInfo.current.containerSize.width.toDp() }
    // Docked inside the game window: the window controls belong to the game, the tab bar is in the
    // way at dock widths, and AWT must not move the window - the mod owns the geometry.
    val docked = app.state.docked
    val isWide = widthDp >= 600.dp && !docked

    LaunchedEffect(pager.currentPage) { app.page = pager.currentPage }

    // Follow the game's lifetime: once we have actually talked to the in-game bridge, losing it
    // for a few consecutive polls means the game exited (or its bridge died), so close with it.
    // We deliberately require a prior successful connection: opening the panel before the game
    // must keep showing the "waiting" state instead of quitting on us.
    var everConnected by remember { mutableStateOf(false) }
    var missedPolls by remember { mutableStateOf(0) }

    LaunchedEffect(Unit) {
        while (true) {
            val snapshot = withContext(Dispatchers.IO) { Bridge.state() }
            app.state = snapshot
            if (snapshot.connected) {
                everConnected = true
                missedPolls = 0
                if (!app.syncedFromGame) {
                    app.fps = snapshot.fps.toFloat()
                    app.scale = snapshot.scale.toFloat()
                    app.bitrate = snapshot.bitrate / 1000f
                    app.autoEncode = snapshot.autoEncode
                    app.syncedFromGame = true
                }
                if (snapshot.capturing) {
                    val bytes = withContext(Dispatchers.IO) { Bridge.preview() }
                    if (bytes != null && bytes.isNotEmpty()) {
                        val bitmap = withContext(Dispatchers.IO) {
                            runCatching { loadImageBitmap(bytes.inputStream()) }.getOrNull()
                        }
                        if (bitmap != null) app.preview = bitmap
                    }
                }
                if (app.page == 0) app.log = withContext(Dispatchers.IO) { Bridge.log() }
            } else if (everConnected) {
                missedPolls++
                if (missedPolls >= 5) {
                    // ~4.5 s of silence at the idle 900 ms cadence. Long enough to survive a
                    // hiccup or a bridge restart, short enough to feel like one application.
                    onClose()
                    break
                }
            }
            delay(if (snapshot.capturing) 320 else 900)
        }
    }

    val topBar: @Composable () -> Unit = {
        TopAppBar(
            title = Tabs[pager.currentPage.coerceIn(0, Tabs.size - 1)].label,
            largeTitle = "DetRender",
            subtitle = if (app.state.connected) "已连接 · ${app.state.version}" else "等待游戏内渲染器",
            modifier = if (docked) Modifier.dockDrag() else dragModifier,
            scrollBehavior = scrollBehavior,
            actions = {
                if (!docked && window != null) {
                    WindowButton("—", onClick = onMinimize)
                    WindowButton("▢", onClick = onMaximize)
                    WindowButton("✕", hoverTint = true, onClick = onClose)
                }
            },
        )
    }

    val pagerContent: @Composable (androidx.compose.foundation.layout.PaddingValues) -> Unit = { inner ->
        HorizontalPager(
            state = pager,
            modifier = Modifier.fillMaxSize().padding(inner),
            verticalAlignment = Alignment.Top,
        ) { page ->
            // Portrait keeps a phone measure; wide layouts use the room (up to 720dp) instead.
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.TopCenter) {
                Box(
                    Modifier
                        .fillMaxHeight()
                        .widthIn(max = if (isWide) 720.dp else 520.dp)
                        .fillMaxWidth(),
                ) {
                    when (page) {
                        0 -> StudioPage(
                            state = app.state,
                            preview = app.preview,
                            fps = app.fps,
                            scale = app.scale,
                            bitrate = app.bitrate,
                            logText = app.log,
                            scrollBehavior = scrollBehavior,
                            onFps = { app.fps = it },
                            onScale = { app.scale = it },
                            onBitrate = { app.bitrate = it },
                            onStart = {
                                Bridge.start(app.fps.toInt(), app.scale.toInt(), (app.bitrate * 1000).toInt())
                            },
                            onCancel = { Bridge.cancel() },
                            onOpenFolder = {
                                app.state.folder.takeIf { it.isNotBlank() }?.let { openPath(File(it)) }
                            },
                            onOpenRoot = { openPath(Bridge.outputRoot()) },
                        )

                        1 -> LibraryPage(onOpen = { openPath(it) })
                        else -> InfoPage(state = app.state, scrollBehavior = scrollBehavior, onOpen = { openPath(it) })
                    }
                }
            }
        }
    }

    if (isWide) {
        Row(Modifier.fillMaxSize()) {
            val railState = rememberNavigationRailState()
            NavigationRail(state = railState) {
                Tabs.forEachIndexed { index, tab ->
                    NavigationRailItem(
                        selected = pager.currentPage == index,
                        onClick = { scope.launch { pager.animateScrollToPage(index) } },
                        icon = tab.icon,
                        label = tab.label,
                    )
                }
            }
            Box(Modifier.weight(1f).fillMaxHeight()) {
                Scaffold(topBar = topBar) { inner -> pagerContent(inner) }
            }
        }
    } else {
        Scaffold(
            topBar = topBar,
            bottomBar = {
                // Docked: no three-view buttons - the pages are swiped, which keeps the whole
                // height for content in a 400 px wide dock.
                if (!docked) {
                    NavigationBar {
                        Tabs.forEachIndexed { index, tab ->
                            NavigationBarItem(
                                selected = pager.currentPage == index,
                                onClick = { scope.launch { pager.animateScrollToPage(index) } },
                                icon = tab.icon,
                                label = tab.label,
                            )
                        }
                    }
                }
            },
        ) { inner -> pagerContent(inner) }
    }

    // The window chrome only exists in standalone mode; embedded, the mod owns the geometry.
    if (window != null) {
        if (docked) DockResizeGrip(window, minWidth = 300)
        else WindowResizeLayer(window, minWidth = 340, minHeight = 520)
    }
}

private fun openPath(file: File) {
    runCatching {
        if (!file.exists()) return
        if (Desktop.isDesktopSupported()) Desktop.getDesktop().open(file)
        else ProcessBuilder("explorer.exe", file.absolutePath).start()
    }.onFailure {
        runCatching { ProcessBuilder("explorer.exe", file.absolutePath).start() }
    }
}
