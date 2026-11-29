package studio

import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import top.yukonga.miuix.kmp.theme.MiuixTheme
import java.awt.GraphicsEnvironment
import java.awt.Point
import java.awt.Rectangle
import java.awt.Window
import kotlin.math.max

/**
 * Borderless window: Compose Desktop does not give undecorated windows a resize grip, so the eight
 * edges are hit-tested here and the AWT window bounds are driven directly.
 */
@Composable
fun WindowResizeLayer(window: Window, minWidth: Int = 1040, minHeight: Int = 680) {
    Box(Modifier.fillMaxSize()) {
        val grip = 5.dp
        val corner = 14.dp

        Box(Modifier.align(Alignment.CenterStart).width(grip).fillMaxHeight().resize(window, Edge.W, minWidth, minHeight))
        Box(Modifier.align(Alignment.CenterEnd).width(grip).fillMaxHeight().resize(window, Edge.E, minWidth, minHeight))
        Box(Modifier.align(Alignment.TopCenter).height(grip).fillMaxWidth().resize(window, Edge.N, minWidth, minHeight))
        Box(Modifier.align(Alignment.BottomCenter).height(grip).fillMaxWidth().resize(window, Edge.S, minWidth, minHeight))

        Box(Modifier.align(Alignment.TopStart).size(corner).resize(window, Edge.NW, minWidth, minHeight))
        Box(Modifier.align(Alignment.TopEnd).size(corner).resize(window, Edge.NE, minWidth, minHeight))
        Box(Modifier.align(Alignment.BottomStart).size(corner).resize(window, Edge.SW, minWidth, minHeight))
        Box(Modifier.align(Alignment.BottomEnd).size(corner).resize(window, Edge.SE, minWidth, minHeight))
    }
}

/**
 * Docked mode: the panel is a WS_CHILD of the game window, so AWT can no longer move it (its
 * "screen" coordinates are relative to the game's client area, and the game owns the placement).
 * The drag delta is forwarded instead: the mod applies it with SetWindowPos and stores the new
 * position as a fraction of the game window, which is what keeps the two in sync on resize.
 */
fun Modifier.dockDrag(): Modifier = this.pointerInput(Unit) {
    var ax = 0f
    var ay = 0f
    detectDragGestures(
        onDragStart = { ax = 0f; ay = 0f },
        onDragEnd = { ax = 0f; ay = 0f },
        onDragCancel = { ax = 0f; ay = 0f },
    ) { change, drag ->
        change.consume()
        ax += drag.x
        ay += drag.y
        val ix = ax.toInt()
        val iy = ay.toInt()
        if (ix != 0 || iy != 0) {
            ax -= ix
            ay -= iy
            Bridge.dockMove(ix, iy)
        }
    }
}

/** Docked mode: only the left edge resizes; the mod keeps the panel's right edge pinned. */
@Composable
fun DockResizeGrip(window: Window, minWidth: Int = 300) {
    Box(Modifier.fillMaxSize()) {
        Box(
            Modifier
                .align(Alignment.CenterStart)
                .width(6.dp)
                .fillMaxHeight()
                .dockResize(window, minWidth)
        )
    }
}

private fun Modifier.dockResize(window: Window, minWidth: Int): Modifier = this.pointerInput(Unit) {
    var startWidth = 0
    var dx = 0f
    detectDragGestures(
        onDragStart = {
            startWidth = window.width
            dx = 0f
        },
    ) { change, drag ->
        change.consume()
        dx += drag.x
        Bridge.dockResize(max(minWidth, startWidth - dx.toInt()))
    }
}

private enum class Edge { N, S, E, W, NE, NW, SE, SW }
private fun Modifier.resize(window: Window, edge: Edge, minWidth: Int, minHeight: Int): Modifier =
    this.pointerInput(edge) {
        var start: Rectangle? = null
        var dx = 0
        var dy = 0
        detectDragGestures(
            onDragStart = {
                start = window.bounds
                dx = 0
                dy = 0
            },
            onDragEnd = { start = null },
            onDragCancel = { start = null },
        ) { change, drag ->
            change.consume()
            val base = start ?: return@detectDragGestures
            dx += drag.x.toInt()
            dy += drag.y.toInt()

            var x = base.x
            var y = base.y
            var w = base.width
            var h = base.height

            if (edge == Edge.E || edge == Edge.NE || edge == Edge.SE) w = max(minWidth, base.width + dx)
            if (edge == Edge.W || edge == Edge.NW || edge == Edge.SW) {
                val nw = max(minWidth, base.width - dx)
                x = base.x + (base.width - nw)
                w = nw
            }
            if (edge == Edge.S || edge == Edge.SE || edge == Edge.SW) h = max(minHeight, base.height + dy)
            if (edge == Edge.N || edge == Edge.NE || edge == Edge.NW) {
                val nh = max(minHeight, base.height - dy)
                y = base.y + (base.height - nh)
                h = nh
            }
            window.setBounds(x, y, w, h)
        }
    }

/** Maximise to the work area, and restore to whatever the window had before. */
fun toggleMaximized(window: Window, previous: Array<Rectangle?>) {
    val saved = previous[0]
    if (saved == null) {
        previous[0] = window.bounds
        val area = GraphicsEnvironment.getLocalGraphicsEnvironment().maximumWindowBounds
        window.setBounds(area)
    } else {
        previous[0] = null
        window.bounds = saved
    }
}

/** Dragging a borderless window: move the AWT window with the pointer, double click to maximise. */
fun Modifier.windowDrag(window: Window, onDoubleTap: () -> Unit): Modifier =
    this
        .pointerInput(window) {
            detectDragGestures { change, drag ->
                change.consume()
                window.location = Point(window.x + drag.x.toInt(), window.y + drag.y.toInt())
            }
        }
        .pointerInput(window) {
            detectTapGestures(onDoubleTap = { onDoubleTap() })
        }

@Composable
internal fun WindowButton(glyph: String, hoverTint: Boolean = false, onClick: () -> Unit) {
    val colors = MiuixTheme.colorScheme
    Box(
        modifier = Modifier
            .size(width = 34.dp, height = 26.dp)
            .clickableNoRipple(onClick),
        contentAlignment = Alignment.Center,
    ) {
        top.yukonga.miuix.kmp.basic.Text(
            text = glyph,
            fontSize = 11.sp,
            color = if (hoverTint) colors.error else colors.onSurfaceVariantSummary,
        )
    }
}
