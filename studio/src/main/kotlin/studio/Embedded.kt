package studio

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.ImageComposeScene
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.input.pointer.PointerButton
import androidx.compose.ui.input.pointer.PointerEventType
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.unit.Density
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.runBlocking
import org.jetbrains.skia.Bitmap
import org.jetbrains.skia.ColorAlphaType
import org.jetbrains.skia.ColorType
import org.jetbrains.skia.EncodedImageFormat
import org.jetbrains.skia.ImageInfo
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.Executors
import kotlin.math.max
import kotlin.math.min

/**
 * Embedded mode: the console has no window of its own.
 *
 * Compose still does the drawing - this is the real Miuix tree, measured and rasterised by the same
 * code the standalone window used - but instead of a Skiko swap chain it renders into an
 * [ImageComposeScene] (a CPU surface) and ships the raw pixels to the mod, which uploads them into a
 * Texture2D and blits it inside the game's frame. So "the game draws the UI" without re-implementing
 * Miuix in IMGUI.
 *
 * Why a CPU surface works here: the panel is a phone-shaped strip, not a full-screen view, and this
 * machine has no discrete GPU (Unity runs on WARP anyway). 588x1316 RGBA costs a few ms to rasterise
 * and ~3 MB to transfer per frame.
 */
@OptIn(ExperimentalComposeUiApi::class)
internal object Embed {

    /** Logical (dp) size of the strip; the pixel size follows the density. */
    const val WIDTH_DP = 420f
    const val HEIGHT_DP = 940f

    /** Miuix is a 3x-density phone skin; 1.4 keeps text crisp without inflating the rasterised area. */
    const val DENSITY = 1.4f

    /** The game starts with a 380 px wide strip; drag-resize scales the Compose surface by that. */
    const val BASE_PANEL_W = 380f

    val pixelWidth: Int get() = (WIDTH_DP * DENSITY).toInt()
    val pixelHeight: Int get() = (HEIGHT_DP * DENSITY).toInt()

    fun content(app: AppState): @Composable () -> Unit = {
        DetRenderTheme {
            Box(Modifier.fillMaxSize().background(MiuixBackground())) {
                App(
                    app = app,
                    window = null,
                    dragModifier = Modifier,
                    onMinimize = {},
                    onMaximize = {},
                    onClose = {},
                )
            }
        }
    }

    /** Read from the theme inside composition, for the one root Box. */
    @Composable
    private fun MiuixBackground() = top.yukonga.miuix.kmp.theme.MiuixTheme.colorScheme.background

    // ------------------------------------------------------------------ embedded transport

    /**
     * Two loopback sockets owned by the mod: port+1 accepts RGBA frames from here, port+2 carries
     * IMGUI pointer events back. Game exits -> writes fail -> this process exits with it.
     */
    fun runEmbedded() {
        // Compose's SnapshotStateObserver forbids measure/layout/draw on different threads. Pin the
        // renderer AND the scene's recomposer to one dedicated thread (Dispatchers.Default would
        // dispatch invalidation callbacks onto whichever worker happens to be free and crash).
        val executor = Executors.newSingleThreadExecutor { r -> Thread(r, "detrender-render") }
        val dispatcher = executor.asCoroutineDispatcher()
        try {
            runBlocking(dispatcher) { loop() }
        } finally {
            executor.shutdownNow()
        }
    }

    private fun CoroutineScope.loop() {
        val port = Bridge.resolvePort()
        val frames = connect("frame", port + 1) ?: return
        val events = connect("event", port + 2) ?: return
        val frameOut = frames.getOutputStream()
        val eventIn = events.getInputStream()
        val eventOut = events.getOutputStream()

        // The studio's 4-byte event hello; the mod waits for it before reading commands.
        eventOut.write(byteArrayOf(0x52, 0x44, 0x49, 0x31))  // "RDI1"
        eventOut.flush()

        val app = AppState()
        var w = pixelWidth
        var h = pixelHeight
        val scene = ImageComposeScene(
            width = w,
            height = h,
            density = Density(DENSITY),
            coroutineContext = coroutineContext,
            content = content(app),
        )
        var info = ImageInfo(w, h, ColorType.RGBA_8888, ColorAlphaType.UNPREMUL)
        var bitmap = Bitmap().also { check(it.allocPixels(info)) { "bitmap alloc" } }
        var flip = ByteArray(w * h * 4)
        val header = ByteBuffer.allocate(16).order(ByteOrder.LITTLE_ENDIAN)
        val commands = ConcurrentLinkedQueue<String>()
        var seq = 0

        // Parse on a reader thread, apply on the render thread: ImageComposeScene is not shared.
        val reader = Thread({
            try {
                BufferedReader(InputStreamReader(eventIn, Charsets.US_ASCII)).use { br ->
                    while (true) {
                        val line = br.readLine() ?: break
                        commands.add(line)
                    }
                }
            } catch (_: Throwable) {
            }
        }, "detrender-events-in").apply { isDaemon = true }
        reader.start()

        println("studio: embedded on 127.0.0.1:$port, surface ${w}x${h} @ ${DENSITY}x")

        var last = 0L
        var first = true
        var sent = 0
        var tRender = 0L
        var tRead = 0L
        var tShip = 0L
        while (true) {
            // --- geometry changes requested by the in-game resize grip -----------------------
            val resize = commands.filter { it.startsWith("z ") }.lastOrNull()
            if (resize != null) {
                commands.removeIf { it.startsWith("z ") }
                val requested = resize.substring(2).trim().toFloatOrNull()
                if (requested != null) {
                    val nw = (requested / BASE_PANEL_W * w).toInt().coerceIn(420, 1600)
                    if (nw != w) {
                        w = nw
                        scene.constraints = Constraints.fixed(w, h)
                        info = ImageInfo(w, h, ColorType.RGBA_8888, ColorAlphaType.UNPREMUL)
                        bitmap = Bitmap().also { check(it.allocPixels(info)) { "bitmap resize" } }
                        flip = ByteArray(w * h * 4)
                        println("studio: surface -> ${w}x${h}")
                    }
                }
            }

            // --- input -----------------------------------------------------------------------
            var cmd: String?
            while (true) {
                cmd = commands.poll() ?: break
                val p = cmd.trim().split(' ')
                if (p.size < 3) continue
                val x = p[1].toFloatOrNull() ?: continue
                val y = p[2].toFloatOrNull() ?: continue
                if (x < 0f || y < 0f || x > w || y > h) continue
                val at = Offset(x, y)
                when (p[0]) {
                    "m" -> scene.sendPointerEvent(PointerEventType.Move, at)
                    "d" -> scene.sendPointerEvent(
                        PointerEventType.Press, at,
                        button = when (p.getOrNull(3)) {
                            "2" -> PointerButton.Secondary
                            "4" -> PointerButton.Tertiary
                            else -> PointerButton.Primary
                        },
                    )
                    "u" -> scene.sendPointerEvent(
                        PointerEventType.Release, at,
                        button = when (p.getOrNull(3)) {
                            "2" -> PointerButton.Secondary
                            "4" -> PointerButton.Tertiary
                            else -> PointerButton.Primary
                        },
                    )
                    "w" -> {
                        val dy = p[3].toFloatOrNull() ?: 0f
                        scene.sendPointerEvent(PointerEventType.Scroll, at, scrollDelta = Offset(0f, dy))
                    }
                }
            }

            // --- rasterise --------------------------------------------------------------------
            val now = System.nanoTime()
            if (!first && now - last < 28_000_000L) {  // <= 35 Hz
                Thread.sleep(2)
                continue
            }
            first = false
            last = now

            val t0 = System.nanoTime()
            val image = scene.render(now)
            tRender += System.nanoTime() - t0
            val iw = image.width
            val ih = image.height
            if (iw != w || ih != h) {
                w = iw
                h = ih
                info = ImageInfo(w, h, ColorType.RGBA_8888, ColorAlphaType.UNPREMUL)
                bitmap = Bitmap().also { check(it.allocPixels(info)) { "bitmap sync" } }
                flip = ByteArray(max(w, 1) * max(h, 1) * 4)
            }
            val t1 = System.nanoTime()
            if (!image.readPixels(bitmap)) continue
            val raw = bitmap.readPixels(info, w * 4, 0, 0) ?: continue
            flipRows(raw, flip, w, h)
            tRead += System.nanoTime() - t1

            // --- ship -------------------------------------------------------------------------
            val t2 = System.nanoTime()
            header.clear()
            header.putInt(0x31464452)  // RDF1
            header.putInt(w)
            header.putInt(h)
            header.putInt(seq++)
            try {
                frameOut.write(header.array())
                frameOut.write(flip, 0, w * h * 4)
                frameOut.flush()
                sent++
                tShip += System.nanoTime() - t2
                if (sent % 20 == 0) println("studio: frame $sent avg render=" +
                    (tRender / sent / 1_000_000) + "ms read+flip=" + (tRead / sent / 1_000_000) +
                    "ms ship=" + (tShip / sent / 1_000_000) + "ms")
            } catch (t: Throwable) {
                println("studio: game frame sink gone (${t.message}); exiting")
                break
            }
        }
        scene.close()
    }

    /** Unity textures have row 0 at the bottom; Skia returns row 0 at the top. */
    private fun flipRows(src: ByteArray, dst: ByteArray, w: Int, h: Int) {
        val stride = w * 4
        for (y in 0 until h) {
            System.arraycopy(src, (h - 1 - y) * stride, dst, y * stride, stride)
        }
    }

    private fun connect(name: String, port: Int): Socket? {
        val deadline = System.currentTimeMillis() + 30_000
        while (System.currentTimeMillis() < deadline) {
            try {
                val s = Socket()
                s.tcpNoDelay = true
                s.connect(InetSocketAddress(InetAddress.getLoopbackAddress(), port), 1000)
                println("studio: $name socket connected on $port")
                return s
            } catch (_: Throwable) {
                Thread.sleep(400)
            }
        }
        System.err.println("studio: $name socket timeout on $port - is the game running?")
        return null
    }

    // ------------------------------------------------------------------ build-time sanity check

    /** `-Dstudio.embedtest=<dir>`: rasterise a few frames to PNG and exit. */
    fun selfTest(dir: String, frames: Int = 3) {
        val app = AppState()
        val w = pixelWidth
        val h = pixelHeight
        val scene = ImageComposeScene(w, h, Density(DENSITY), content = content(app))
        val (bmp, info) = newBitmap(w, h)
        val out = File(dir).apply { mkdirs() }
        val started = System.nanoTime()
        repeat(frames) { i ->
            val t0 = System.nanoTime()
            val image = scene.render(System.nanoTime())
            val t1 = System.nanoTime()
            val png = image.encodeToData(EncodedImageFormat.PNG) ?: return@repeat
            File(out, "frame$i.png").writeBytes(png.bytes)
            check(image.readPixels(bmp)) { "readPixels failed" }
            println("studio: frame $i rendered in " + (t1 - t0) / 1_000_000 + " ms, " + png.bytes.size + " bytes png")
        }
        val raw = bmp.readPixels(info, w * 4, 0, 0)
        println("studio: raw rgba " + w + "x" + h + " = " + (raw?.size ?: -1) + " bytes, total " +
            (System.nanoTime() - started) / 1_000_000 + " ms")
        scene.close()
    }

    private fun newBitmap(w: Int, h: Int): Pair<Bitmap, ImageInfo> {
        val info = ImageInfo(w, h, ColorType.RGBA_8888, ColorAlphaType.UNPREMUL)
        val bmp = Bitmap()
        bmp.allocPixels(info)
        return bmp to info
    }
}
