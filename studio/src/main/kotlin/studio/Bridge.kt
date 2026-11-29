package studio

import java.io.File
import java.net.URI
import java.net.http.HttpClient
import java.net.http.HttpRequest
import java.net.http.HttpResponse
import java.time.Duration

/** Snapshot of what the in-game renderer is doing. */
data class RenderState(
    val connected: Boolean = false,
    val version: String = "",
    val phase: String = "offline",      // offline | idle | preparing | capturing
    val status: String = "",
    val frame: Int = 0,
    val fps: Int = 120,
    val scale: Int = 12,
    val autoEncode: Boolean = true,
    val editor: Boolean = false,
    val docked: Boolean = false,
    val finish: Int = 0,
    val budget: Int = 0,
    val bars: Int = -1,
    val width: Int = 0,
    val height: Int = 0,
    val level: String = "",
    val folder: String = "",
    val audio: String = "",
    val audioStart: Double = 0.0,
    val elapsed: Double = 0.0,
    val cps: Double = 0.0,
    val mode: String = "",
    val preset: String = "",
    /** Video bitrate target in kbps; 0 means constant quality (CRF). */
    val bitrate: Int = 0,
    val latencyMs: Int = 0,
) {
    val busy: Boolean get() = phase == "capturing" || phase == "preparing" || phase == "finalizing"
    val capturing: Boolean get() = phase == "capturing"

    val timecode: String
        get() {
            val f = fps.coerceAtLeast(1)
            val totalMs = frame.toLong() * 1000L / f
            val ms = totalMs % 1000
            val totalSec = totalMs / 1000
            return "%02d:%02d.%03d".format(totalSec / 60, totalSec % 60, ms)
        }

    val megaPixels: String
        get() = if (width <= 0) "—" else "%.1f MP".format(width * height / 1_000_000.0)
}

object Bridge {

    var baseUrl: String = "http://127.0.0.1:" + resolvePort()
        private set

    private val client: HttpClient = HttpClient.newBuilder()
        .connectTimeout(Duration.ofMillis(600))
        .version(HttpClient.Version.HTTP_1_1)
        .build()

    fun retarget(port: Int) {
        baseUrl = "http://127.0.0.1:$port"
    }

    fun state(): RenderState {
        val started = System.nanoTime()
        val (code, body) = get("/state")
        if (code != 200) return RenderState(connected = false)
        val map = Json.parse(body)
        if (map["ok"] != true) return RenderState(connected = false)
        val latency = ((System.nanoTime() - started) / 1_000_000).toInt()
        return RenderState(
            connected = true,
            version = map.str("version"),
            phase = map.str("phase", "idle"),
            status = map.str("status"),
            frame = map.num("frame"),
            fps = map.num("fps", 60),
            scale = map.num("scale", 1),
            autoEncode = map.bool("autoencode", true),
            editor = map.bool("editor"),
            docked = map.bool("docked"),
            finish = map.num("finish"),
            budget = map.num("budget"),
            bars = map.num("bars", -1),
            width = map.num("width"),
            height = map.num("height"),
            level = map.str("level", ""),
            folder = map.str("folder"),
            audio = map.str("audio"),
            audioStart = map.dbl("audioStart"),
            elapsed = map.dbl("elapsed"),
            cps = map.dbl("cps"),
            mode = map.str("mode"),
            preset = map.str("preset"),
            bitrate = map.num("bitrate"),
            latencyMs = latency,
        )
    }

    fun preview(): ByteArray? {
        val (code, body) = get("/preview.jpg", bytes = true)
        if (code != 200) return null
        return body.toByteArray(Charsets.ISO_8859_1)
    }

    fun log(): String = get("/log").second

    /** MP4 output is mandatory in the mod; "autoencode" is only kept for older builds. */
    fun start(fps: Int, scale: Int, bitrateKbps: Int) {
        post("/start", """{"fps":$fps,"scale":$scale,"bitrate":$bitrateKbps,"autoencode":true}""")
    }

    fun cancel() = post("/cancel", "{}")

    /** Docked mode: the game owns the geometry (the panel is a WS_CHILD of its window). */
    fun dockMove(dx: Int, dy: Int) = post("/dock/move", """{"dx":$dx,"dy":$dy}""")

    fun dockResize(width: Int) = post("/dock/resize", """{"width":$width}""")

    fun dock(on: Boolean) = post("/dock", """{"on":$on}""")

    fun saveConfig(fps: Int, scale: Int, bitrateKbps: Int) {
        post("/config", """{"fps":$fps,"scale":$scale,"bitrate":$bitrateKbps,"autoencode":true}""")
    }

    private fun get(path: String, bytes: Boolean = false): Pair<Int, String> {
        return try {
            val request = HttpRequest.newBuilder(URI.create(baseUrl + path))
                .timeout(Duration.ofMillis(1500))
                .GET()
                .build()
            val response = client.send(request, HttpResponse.BodyHandlers.ofByteArray())
            val text = if (bytes) String(response.body(), Charsets.ISO_8859_1)
            else String(response.body(), Charsets.UTF_8)
            response.statusCode() to text
        } catch (t: Throwable) {
            0 to ""
        }
    }

    private fun post(path: String, json: String) {
        try {
            val request = HttpRequest.newBuilder(URI.create(baseUrl + path))
                .timeout(Duration.ofMillis(1500))
                .header("Content-Type", "application/json")
                .POST(HttpRequest.BodyPublishers.ofString(json))
                .build()
            client.send(request, HttpResponse.BodyHandlers.discarding())
        } catch (_: Throwable) {
        }
    }

    // ------------------------------------------------------------------ paths

    /** config.txt lives next to the mod, one level above the packaged app. */
    fun configFile(): File? {
        val candidates = listOf(
            File(System.getProperty("user.dir"), "config.txt"),
            File(System.getProperty("user.dir"), "../config.txt"),
            File(System.getProperty("user.dir"), "../../config.txt"),
        )
        return candidates.firstOrNull { it.isFile }
    }

    fun configValue(key: String): String? {
        val file = configFile() ?: return null
        return try {
            file.readLines().map { it.trim() }
                .firstOrNull { it.startsWith("$key=") }
                ?.substringAfter('=')?.trim()
        } catch (_: Throwable) {
            null
        }
    }

    fun resolvePort(): Int {
        System.getenv("DETRENDER_PORT")?.toIntOrNull()?.let { return it }
        return configValue("port")?.toIntOrNull() ?: 51789
    }

    fun outputRoot(): File {
        val override = configValue("root")
        if (!override.isNullOrBlank()) return File(override)
        val home = System.getProperty("user.home")
        val candidates = listOf(
            File(home, "Documents/Rhythm Doctor/DetRender"),
            File(home, "OneDrive/Documents/Rhythm Doctor/DetRender"),
            File(home, "OneDrive/文档/Rhythm Doctor/DetRender"),
            File(home, "文档/Rhythm Doctor/DetRender"),
        )
        return candidates.firstOrNull { it.isDirectory } ?: candidates.first()
    }
}
