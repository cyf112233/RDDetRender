// RDDetRender - offline deterministic renderer for Rhythm Doctor's level editor.
// Adds a "Deterministic Render" entry to the editor dropdown menu.
//
// Design notes (why it works):
//  * The level itself is driven by scrConductor, which reads UnityEngine.AudioSettings.dspTime.
//    A patcher (src/Patcher.cs) rewrites every dspTime call site inside Assembly-CSharp.dll to
//    call RenderClock.DspTime() instead. While rendering, that returns a synthetic clock that
//    advances exactly 1/fps per rendered frame, so gameplay is frame-locked and reproducible.
//  * Time.captureFramerate = fps makes Time.deltaTime / Time.unscaledDeltaTime constant too,
//    which locks every tween / animation to the same grid.
//  * Most levels wait for a player press before starting (scnGame.Update, GameState.PreStart).
//    We bypass that gate by using the editor's own "play as soon as it reloads" path, which
//    calls scnGame.StartTheGame() directly - same trick the editor's play button uses.
//  * Frames are read back from scnEditor.gameView.texture (the editor preview RenderTexture),
//    so the captured image contains the game only - no editor UI, no window chrome.
//  * The readback is piped as raw RGB24 into ffmpeg's stdin by FramePipeline, so nothing is
//    encoded on the main thread and no PNG sequence has to be written and decoded again.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.UI;
using RDLevelEditor;
using Debug = UnityEngine.Debug;

// Must match the AssemblyNameReference the patcher injects into Assembly-CSharp.dll.
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace RDDetRender
{
    /// <summary>
    /// Minimal Win32 glue for giving the game window the focus when a render starts. The panel
    /// (a separate process) is what the user last clicked, so Windows leaves it foreground;
    /// Unity then runs unfocused, which can throttle WaitForEndOfFrame and stall the capture.
    /// Windows refuses a plain SetForegroundWindow from a process that is not already foreground -
    /// which is exactly the situation here: the user clicked "start" in the separate studio window,
    /// so the studio owns the foreground and Unity is in the background. Attaching our input thread
    /// to the foreground thread makes Windows treat the call as coming from the foreground; the
    /// ALT keypress fallback handles the cases where that is still refused. The manager retries for
    /// a few seconds afterwards, so a transient refusal cannot leave the game unfocused.
    /// </summary>
    internal static class WindowFocus
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint from, uint to, bool attach);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        private const int SW_RESTORE = 9;
        private const byte VK_MENU = 0x12;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_SHOWWINDOW = 0x0040;

        public static bool IsGameForeground
        {
            get
            {
                try { return GetForegroundWindow() == Process.GetCurrentProcess().MainWindowHandle; }
                catch (Exception) { return false; }
            }
        }

        public static void GiveFocusToGame()
        {
            try
            {
                IntPtr game = Process.GetCurrentProcess().MainWindowHandle;
                if (game == IntPtr.Zero)
                {
                    Debug.Log("focus: no main window handle, skipping");
                    return;
                }
                if (GetForegroundWindow() == game) return;

                ShowWindow(game, SW_RESTORE);
                uint ignored;
                uint gameThread = GetWindowThreadProcessId(game, out ignored);
                uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out ignored);
                bool attached = false;
                if (fgThread != 0 && gameThread != fgThread)
                    attached = AttachThreadInput(gameThread, fgThread, true);

                BringWindowToTop(game);
                SetWindowPos(game, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                bool ok = SetForegroundWindow(game);

                // Last resort: a synthetic ALT press resets Windows' foreground-lock timeout.
                if (!ok && !IsGameForeground)
                {
                    keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
                    keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                    ok = SetForegroundWindow(game);
                }
                if (attached) AttachThreadInput(gameThread, fgThread, false);

                Debug.Log("focus: game window " + (IsGameForeground ? "is foreground" :
                          ("not foreground (SetForegroundWindow=" + ok + ")")));
            }
            catch (Exception e) { Debug.Log("focus: " + e.Message); }
        }
    }

    /// <summary>
    /// Docks the Compose panel inside the game window.
    ///
    /// Win32 allows a window of one process to become a WS_CHILD of another process's window
    /// (SetParent), so no native plugin is needed on the Unity side: the panel keeps rendering with
    /// its own swap chain, it is clipped by the game window and it disappears with it. What we must
    /// do ourselves is everything Windows will not do for a reparented window:
    ///
    ///   * strip WS_POPUP/WS_CAPTION/WS_THICKFRAME and add WS_CHILD, otherwise the frame stays and
    ///     the window is not clipped;
    ///   * keep the geometry in *normalised* coordinates, so a resize of the game window scales the
    ///     panel by the same ratio instead of leaving it floating at a stale pixel offset;
    ///   * move/resize it on request (the panel sends drag deltas over the bridge, because a child
    ///     window cannot be dragged by its own AWT frame any more);
    ///   * stop it from ever *activating*. This is the whole point of docking: the panel is a
    ///     control strip next to a rhythm game, and if clicking it took the keyboard focus the
    ///     player could not hit a single note afterwards. WS_EX_NOACTIVATE makes Windows deliver
    ///     clicks to the panel without changing the foreground window, so the game keeps focus;
    ///     then, because a focused window is the only one that receives WM_MOUSEWHEEL, the wheel
    ///     is forwarded to the panel by hand (WheelTick) instead of being ignored.
    ///
    /// Everything is best-effort: if any call fails the panel simply stays where it is, which is
    /// exactly the old detached behaviour.
    /// </summary>
    internal static class StudioDock
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT r);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr child);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT p);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT p);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;
        private const int WS_CHILD = 0x40000000;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_CAPTION = 0x00C00000;
        private const int WS_THICKFRAME = 0x00040000;
        private const int WS_SYSMENU = 0x00080000;
        private const int WS_EX_APPWINDOW = 0x00040000;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOZORDER = 0x0004;
        private const int SW_SHOW = 5;
        private const int VK_LBUTTON = 0x01;

        public static bool Enabled;
        public static bool IsDocked { get { return s_panel != IntPtr.Zero && GetParent(s_panel) == s_game; } }

        private static IntPtr s_panel;
        private static IntPtr s_game;
        private static int s_panelPid;
        private static int s_clientW, s_clientH;

        // geometry as a fraction of the game client area, so a resize scales the panel with it
        private static double s_nx, s_ny, s_nw, s_nh = 1.0;
        private static bool s_hasPlace;

        private static int s_ticks;
        private static bool s_wheelBroken;
        private static string s_lastLog;

        private static void Report(string msg)
        {
            if (msg == s_lastLog) return;
            s_lastLog = msg;
            Debug.Log("[RDDetRender] dock: " + msg);
        }

        /// <summary>Called every frame from DetRenderManager; does its own throttling.</summary>
        public static void Tick()
        {
            if ((s_ticks++ % 12) != 0) return;

            if (!Enabled)
            {
                if (IsDocked) Detach();
                return;
            }
            try
            {
                if (Screen.fullScreen)
                {
                    if (IsDocked) Detach();
                    return;
                }

                s_game = Process.GetCurrentProcess().MainWindowHandle;
                if (s_game == IntPtr.Zero) return;

                if (s_panel != IntPtr.Zero && !IsWindow(s_panel)) s_panel = IntPtr.Zero;

                if (s_panel == IntPtr.Zero)
                {
                    // process enumeration is not free: look for the panel about once a second
                    if ((s_ticks / 12) % 5 != 0) return;
                    s_panel = FindStudioWindow();
                    if (s_panel == IntPtr.Zero) return;
                    s_hasPlace = false;
                    s_clientW = s_clientH = 0;
                }

                if (!IsDocked)
                {
                    if (!Embed()) return;
                }
                else if (!IsWindowVisible(s_panel))
                {
                    ShowWindow(s_panel, SW_SHOW);
                }

                ReclaimFocus();

                RECT c;
                if (!GetClientRect(s_game, out c)) return;
                int cw = c.Right - c.Left, ch = c.Bottom - c.Top;
                if (cw <= 0 || ch <= 0) return;
                if (cw != s_clientW || ch != s_clientH) Layout(cw, ch);
            }
            catch (Exception e) { Report("tick failed: " + e.Message); }
        }

        /// <summary>
        /// Safety net for the few moments where the panel can still end up foreground: it is a
        /// normal AWT window for the first second of its life (before we find and dock it), and
        /// Alt+Tab still lists nothing but the game now. If the panel's process ever holds the
        /// foreground while the user is not pressing a button, hand it back to the game.
        /// </summary>
        private static void ReclaimFocus()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == s_game || s_panelPid == 0) return;
            int pid;
            GetWindowThreadProcessId(fg, out pid);
            if (pid != s_panelPid) return;
            // do not yank focus in the middle of a click, that would swallow the drag
            if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0) return;
            WindowFocus.GiveFocusToGame();
            Report("focus returned to the game (panel was foreground)");
        }

        /// <summary>
        /// A non-focused window never receives WM_MOUSEWHEEL - Windows sends it to the focus
        /// window, which is the game. So the wheel over the panel is read from Unity's input and
        /// posted to the panel ourselves; the game keeps keyboard focus and the panel still
        /// scrolls. Called every frame (the check is two cheap Win32 calls when idle).
        /// </summary>
        public static void WheelTick()
        {
            if (!IsDocked) return;
            try
            {
                float dy = Input.mouseScrollDelta.y;
                if (dy > -0.01f && dy < 0.01f) return;

                POINT pt;
                if (!GetCursorPos(out pt)) return;
                IntPtr under = WindowFromPoint(pt);
                if (under != s_panel && !IsChild(s_panel, under)) return;

                int notches = Mathf.RoundToInt(dy);
                if (notches == 0) notches = dy > 0f ? 1 : -1;
                if (notches > 6) notches = 6;
                if (notches < -6) notches = -6;

                int wp = (notches * 120) << 16;                       // HIWORD = wheel delta
                int lp = ((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF);   // screen coordinates
                PostMessage(s_panel, WM_MOUSEWHEEL, new IntPtr(wp), new IntPtr(lp));
            }
            catch (Exception e)
            {
                if (s_wheelBroken) return;
                s_wheelBroken = true;   // e.g. the project uses the new Input System only
                Report("wheel forwarding disabled: " + e.Message);
            }
        }

        private static IntPtr FindStudioWindow()
        {
            Process[] all = Process.GetProcessesByName("RDDetRenderStudio");
            for (int i = 0; i < all.Length; i++)
            {
                IntPtr h = all[i].MainWindowHandle;
                if (h != IntPtr.Zero && IsWindow(h))
                {
                    s_panelPid = all[i].Id;
                    return h;
                }
            }
            return IntPtr.Zero;
        }

        private static bool Embed()
        {
            RECT c;
            if (!GetClientRect(s_game, out c)) return false;
            int cw = c.Right - c.Left, ch = c.Bottom - c.Top;
            if (cw < 320 || ch < 240) return false;

            int style = GetWindowLong(s_panel, GWL_STYLE);
            style = (style | WS_CHILD) & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU);
            SetWindowLong(s_panel, GWL_STYLE, style);
            // WS_EX_NOACTIVATE is what keeps the game focused when the panel is clicked; the
            // AWT frame must also stop pretending to be a taskbar window.
            int ex = GetWindowLong(s_panel, GWL_EXSTYLE);
            SetWindowLong(s_panel, GWL_EXSTYLE, (ex & ~WS_EX_APPWINDOW) | WS_EX_NOACTIVATE);

            if (SetParent(s_panel, s_game) == IntPtr.Zero && GetParent(s_panel) != s_game)
            {
                Report("SetParent refused, keeping the panel detached");
                return false;
            }

            s_clientW = cw;
            s_clientH = ch;
            if (!s_hasPlace)
            {
                // first dock: right edge, full height, ~30% of the width but never below 340 px
                int w = Mathf.Clamp(cw * 3 / 10, 340, Mathf.Min(720, cw - 200));
                s_nx = (cw - w) / (double)cw;
                s_ny = 0.0;
                s_nw = w / (double)cw;
                s_nh = 1.0;
                s_hasPlace = true;
            }
            Layout(cw, ch);
            // the panel is a normal window for the first second of its life and may have grabbed
            // the foreground while starting up - give it back before the player notices
            WindowFocus.GiveFocusToGame();
            Report("panel embedded (" + cw + "x" + ch + "), noactivate");
            return true;
        }

        private static void Layout(int cw, int ch)
        {
            s_clientW = cw;
            s_clientH = ch;
            if (!s_hasPlace) { s_hasPlace = true; s_nw = 0.3; s_nh = 1.0; s_nx = 0.7; s_ny = 0.0; }

            int w = Mathf.Clamp((int)Math.Round(s_nw * cw), 300, cw);
            int h = Mathf.Clamp((int)Math.Round(s_nh * ch), 200, ch);
            int x = Mathf.Clamp((int)Math.Round(s_nx * cw), 0, cw - w);
            int y = Mathf.Clamp((int)Math.Round(s_ny * ch), 0, ch - h);
            s_nx = x / (double)cw;
            s_ny = y / (double)ch;
            s_nw = w / (double)cw;
            s_nh = h / (double)ch;
            SetWindowPos(s_panel, IntPtr.Zero, x, y, w, h, SWP_FRAMECHANGED | SWP_NOACTIVATE | SWP_NOZORDER);
        }

        /// <summary>Drag delta in pixels, sent by the panel's top bar gesture.</summary>
        public static void Move(int dx, int dy)
        {
            if (!IsDocked || s_clientW <= 0 || s_clientH <= 0) return;
            int w = (int)Math.Round(s_nw * s_clientW), h = (int)Math.Round(s_nh * s_clientH);
            int x = (int)Math.Round(s_nx * s_clientW) + dx;
            int y = (int)Math.Round(s_ny * s_clientH) + dy;
            x = Mathf.Clamp(x, 0, Mathf.Max(0, s_clientW - w));
            y = Mathf.Clamp(y, 0, Mathf.Max(0, s_clientH - h));
            s_nx = x / (double)s_clientW;
            s_ny = y / (double)s_clientH;
            SetWindowPos(s_panel, IntPtr.Zero, x, y, w, h, SWP_NOACTIVATE | SWP_NOZORDER);
        }

        /// <summary>Width in pixels, sent by the panel's left-edge grip.</summary>
        public static void Resize(int width)
        {
            if (!IsDocked || s_clientW <= 0) return;
            int w = Mathf.Clamp(width, 300, s_clientW);
            int right = (int)Math.Round((s_nx + s_nw) * s_clientW);
            int x = Mathf.Clamp(right - w, 0, Mathf.Max(0, s_clientW - w));
            s_nx = x / (double)s_clientW;
            s_nw = w / (double)s_clientW;
            s_ny = 0.0; s_nh = 1.0;
            SetWindowPos(s_panel, IntPtr.Zero, x, 0, w, s_clientH, SWP_NOACTIVATE | SWP_NOZORDER);
        }

        public static void Detach()
        {
            if (s_panel == IntPtr.Zero || !IsWindow(s_panel)) { s_panel = IntPtr.Zero; return; }
            int style = GetWindowLong(s_panel, GWL_STYLE);
            style = (style & ~WS_CHILD) | WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU;
            SetWindowLong(s_panel, GWL_STYLE, style);
            SetParent(s_panel, IntPtr.Zero);
            RECT c;
            int w = 412, h = 700;
            int x = 120, y = 80;
            if (GetClientRect(s_game, out c) && s_game != IntPtr.Zero)
            {
                w = Mathf.Max(340, (int)Math.Round(s_nw * (c.Right - c.Left)));
                h = Mathf.Max(400, c.Bottom - c.Top);
            }
            SetWindowPos(s_panel, IntPtr.Zero, x, y, w, h, SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
            s_hasPlace = false;
            Report("panel detached");
        }

        public static void Forget()
        {
            s_panel = IntPtr.Zero;
            s_hasPlace = false;
        }
    }

    /// <summary>
    /// Replacement clock for UnityEngine.AudioSettings.dspTime inside the game assemblies.
    ///
    /// Both Assembly-CSharp.dll and TempoStudio.Core.dll are rewritten to call this instead.
    /// TempoStudio is the piece that drives the BPM-synced sprites, and before it was patched
    /// those animations ran on the real dspTime while the picture advanced 1/fps per frame - at
    /// 120 fps captured against ~12 real fps they played roughly ten times too fast.
    ///
    /// The value is a pure function of Time.frameCount, so the main thread can compute it on
    /// demand (identical to the old behaviour). TempoStudio also reads the clock from the audio
    /// thread, where Time.frameCount is illegal, so a cached copy is published every frame and
    /// used off-thread.
    /// </summary>
    public static class RenderClock
    {
        private static bool s_active;
        private static bool s_frozen;
        private static double s_base;
        private static int s_baseFrame;
        private static double s_step = 1.0 / 60.0;
        private static long s_calls;
        private static double s_now;          // published for the audio thread
        private static int s_mainThread;

        public static bool Active { get { return s_active; } }
        public static long Calls { get { return s_calls; } }

        /// <summary>Current synthetic time without counting as a game call (used by diagnostics).</summary>
        public static double Value { get { return s_active ? Refresh() : AudioSettings.dspTime; } }

        public static void Begin(int fps)
        {
            s_step = 1.0 / (fps > 0 ? fps : 60);
            s_base = AudioSettings.dspTime;
            s_baseFrame = Time.frameCount;
            s_calls = 0;
            s_frozen = false;
            s_mainThread = Thread.CurrentThread.ManagedThreadId;
            s_active = true;
            s_now = s_base;
        }

        public static void End()
        {
            s_active = false;
            s_frozen = false;
        }

        /// <summary>Freezes the synthetic clock (used while the capture loop is being torn down).</summary>
        public static void Freeze(bool frozen)
        {
            if (!s_active || frozen == s_frozen) return;
            if (frozen)
            {
                s_base = Refresh();
                s_baseFrame = Time.frameCount;
                s_frozen = true;
            }
            else
            {
                s_baseFrame = Time.frameCount;
                s_frozen = false;
            }
        }

        /// <summary>Republishes the clock for listeners off the main thread. One call per frame.</summary>
        public static void Tick()
        {
            if (s_active && !s_frozen) Refresh();
        }

        private static double Refresh()
        {
            if (s_frozen) return s_base;
            s_now = s_base + (double)(Time.frameCount - s_baseFrame) * s_step;
            return s_now;
        }

        // Called from patched game code. Never throws, never allocates.
        public static double DspTime()
        {
            if (!s_active) return AudioSettings.dspTime;
            s_calls++;
            // Time.frameCount is main-thread only; the audio thread reads the published value.
            return Thread.CurrentThread.ManagedThreadId == s_mainThread ? Refresh() : s_now;
        }

        /// <summary>
        /// Time.realtimeSinceStartup, on the render clock. Wall time is the one thing Unity's
        /// captureFramerate does not slow down, so every consumer of it (DOTween's unscaled
        /// delta, a handful of game effects) kept running at real speed while the picture was
        /// being stepped 1/fps at a time.
        /// </summary>
        public static double Realtime()
        {
            if (!s_active) return Time.realtimeSinceStartupAsDouble;
            s_calls++;
            double now = Thread.CurrentThread.ManagedThreadId == s_mainThread ? Refresh() : s_now;
            return now - s_base;
        }

        public static float RealtimeF()
        {
            return (float)Realtime();
        }

        /// <summary>
        /// Time.timeSinceLevelLoad on the render clock. Several per-frame animations (the beat
        /// sprite flash, level-intro timers) read this instead of dspTime, and it is wall-clock
        /// based, so it kept real speed while the picture was stepped 1/fps at a time.
        /// </summary>
        public static float LevelTimeF()
        {
            if (!s_active) return Time.timeSinceLevelLoad;
            s_calls++;
            double now = Thread.CurrentThread.ManagedThreadId == s_mainThread ? Refresh() : s_now;
            return (float)(now - s_base);
        }

        /// <summary>Time.unscaledTime on the render clock.</summary>
        public static float UnscaledTimeF()
        {
            if (!s_active) return Time.unscaledTime;
            s_calls++;
            double now = Thread.CurrentThread.ManagedThreadId == s_mainThread ? Refresh() : s_now;
            return (float)(now - s_base);
        }

        /// <summary>
        /// Time.deltaTime / Time.unscaledDeltaTime as the fixed render step. captureFramerate
        /// already pins these, but the game (or a level reload) resets it for a frame now and
        /// then, and that one frame is enough to let a tween jump.
        /// </summary>
        public static float FrameStepF()
        {
            if (!s_active) return Time.deltaTime;
            // timeScale still has to apply, or a level's own slow-motion / pause would be ignored.
            return (float)(s_step * Time.timeScale);
        }

        /// <summary>Time.unscaledDeltaTime: the raw render step, immune to timeScale.</summary>
        public static float UnscaledStepF()
        {
            if (!s_active) return Time.unscaledDeltaTime;
            return (float)s_step;
        }

        /// <summary>
        /// Drives the built-in shader clock from the frame counter. Unity feeds _Time from wall
        /// time, which is why shader-side animation (scroll, dissolve, distortion) runs fast in a
        /// slowed render; writing the globals ourselves keeps them on the same clock as the level.
        /// </summary>
        public static void ApplyShaderTime(int frame, int fps)
        {
            float t = (float)(frame / (double)(fps > 0 ? fps : 60));
            Shader.SetGlobalVector("_Time", new Vector4(t / 20f, t, t * 2f, t * 3f));
            Shader.SetGlobalVector("_SinTime", new Vector4(Mathf.Sin(t / 8f), Mathf.Sin(t / 4f), Mathf.Sin(t / 2f), Mathf.Sin(t)));
            Shader.SetGlobalVector("_CosTime", new Vector4(Mathf.Cos(t / 8f), Mathf.Cos(t / 4f), Mathf.Cos(t / 2f), Mathf.Cos(t)));
        }
    }

    /// <summary>
    /// Patched into LevelEvent_FinishLevel.Run(). Counting executed "finish level" events is the only
    /// end-of-level signal the game itself provides, and a level may declare several of them, so the
    /// renderer waits for the third one (see DetRenderManager.CaptureLoop).
    /// </summary>
    public static class EndCounter
    {
        private static int s_count;
        private static bool s_armed;

        public static int Count { get { return s_count; } }

        public static void Arm()
        {
            s_count = 0;
            s_armed = true;
        }

        public static void Disarm()
        {
            s_armed = false;
        }

        // Called from patched game code. Never throws, never allocates.
        public static void OnFinishLevel()
        {
            if (s_armed) s_count++;
        }
    }

    /// <summary>
    /// Timestamps every one-shot the game plays.
    ///
    /// Hooking AudioManager instead of LevelEvent_PlaySound is what makes the "Sounds" tab, the
    /// beat sound, the counting sound and the hitsound all come out of one place: scrConductor
    /// funnels every one of them into AudioManager._Play(name, time, ...) or
    /// AudioManager._PlayFromExternalClip(clip, time, ...), and both receive the *scheduled* dsp
    /// time - which is the synthetic render clock, so the timestamp is exactly the frame the sound
    /// belongs to.
    ///
    /// No audio is captured (Unity's mixer does not run at render speed). A cue is only recorded
    /// here; the PCM is looked up afterwards (file on disk, or a one-time dump of the AudioClip)
    /// and mixed by ffmpeg. Nothing may throw into the game's play path, so everything is guarded.
    /// </summary>
    public static class SoundLog
    {
        public struct Cue
        {
            public double clock;        // synthetic dsp time the sound is scheduled for
            public string name;         // AudioManager's sound name / level filename
            public AudioClip clip;      // set for PlayExternal (a clip already loaded by the game)
            public float volume;        // AudioSource volume, 1 = as-is
            public float pitch;         // AudioSource pitch, 1 = as-is
            public float pan;           // -1..1
            public float startSec;      // start truncation inside the clip
            public float maxSec;        // 0 = play the whole clip; >0 caps loop samples
            public bool loop;           // maxSec came from a real hold window, not a name guess
        }

        private static bool s_active;
        private static readonly List<Cue> s_cues = new List<Cue>(256);
        private static int s_events;
        private static int s_skipped;
        private static int s_filtered;

        // Hold-clap window. Beat.PlayHeldClapSound(holdStart, holdEnd) is the only place the game
        // hands a loop sample a real end time (it schedules the hold-start sound at holdStart and
        // then AudioSource.SetScheduledEndTime(holdEnd + bar base)), so the sound lasts exactly
        // holdEnd - holdStart seconds. The hook in BepInExPatcher brackets the call; every cue
        // added in between belongs to that hold.
        private static int s_holdDepth;
        private static float s_holdSeconds;
        private static bool s_holdFirst;
        private static int s_holds;
        private static double s_holdTotal;

        public static bool Active { get { return s_active; } }
        public static int Events { get { return s_events; } }
        public static int Skipped { get { return s_skipped; } }
        public static int Filtered { get { return s_filtered; } }
        public static int Count { get { return s_cues.Count; } }
        public static int Holds { get { return s_holds; } }
        public static double HoldSeconds { get { return s_holdTotal; } }

        public static void Begin()
        {
            s_active = true;
            s_events = 0;
            s_skipped = 0;
            s_filtered = 0;
            s_holds = 0;
            s_holdTotal = 0;
            s_holdDepth = 0;
            s_holdSeconds = 0f;
            s_holdFirst = false;
            s_cues.Clear();
        }

        public static void End() { s_active = false; }

        public static List<Cue> Snapshot() { return new List<Cue>(s_cues); }

        // ---- called from patched game code; all four signatures are fixed by the IL we emit ----

        /// <summary>AudioManager._Play(string, double, float, group, float, float, float, bool)</summary>
        public static void OnPlay(string snd, double time, float volume, float pitch, float pan, float startSec)
        {
            Add(snd, null, time, volume, pitch, pan, startSec);
        }

        /// <summary>AudioManager._PlayImmediately(string, float, group, float, float, bool, bool, bool)</summary>
        public static void OnPlayNow(string snd, float volume, float pitch, float pan)
        {
            Add(snd, null, RenderClock.Value, volume, pitch, pan, 0f);
        }

        /// <summary>AudioManager._PlayFromExternalClip(clip, double, float, bool, group, float, float)</summary>
        public static void OnPlayClip(AudioClip clip, double time, float volume, float pitch, float pan)
        {
            Add(clip != null ? clip.name : null, clip, time, volume, pitch, pan, 0f);
        }

        /// <summary>
        /// Beat.PlayHeldClapSound(float holdStart, float holdEnd) - injected at the top of the method
        /// by BepInExPatcher. The two times are level seconds; only their difference is needed, so
        /// no bar base has to be resolved here.
        /// </summary>
        public static void OnHeldClapBegin(float holdStart, float holdEnd)
        {
            if (!s_active) return;
            try
            {
                float secs = holdEnd - holdStart;
                if (float.IsNaN(secs) || float.IsInfinity(secs) || secs <= 0f) return;
                s_holdDepth = 1;            // assigned, not incremented: a lost End() self-heals
                s_holdSeconds = secs;
                s_holdFirst = true;
                s_holds++;
                s_holdTotal += secs;
            }
            catch { }
        }

        /// <summary>Injected before every ret of Beat.PlayHeldClapSound.</summary>
        public static void OnHeldClapEnd()
        {
            s_holdDepth = 0;
            s_holdSeconds = 0f;
            s_holdFirst = false;
        }

        private static void Add(string name, AudioClip clip, double clock, float volume, float pitch, float pan, float startSec)
        {
            if (!s_active) return;
            try
            {
                if (string.IsNullOrEmpty(name) && clip == null) { s_skipped++; return; }
                if (s_cues.Count >= 20000) { s_skipped++; return; }
                // The editor always schedules one metronome AudioSource per crotchet in
                // LevelBase.basePreactions. It is muted for gameplay, but the scheduling still goes
                // through AudioManager._Play, so without this filter its clicks end up in the mix.
                // Level-authored beat sounds use different names and are left alone.
                if (IsEditorMetronome(name)) { s_filtered++; return; }
                // built-in clips only exist in memory: take the PCM while it is still loaded
                if (clip != null) SfxBank.FromClip(clip);

                Cue c = new Cue();
                c.clock = clock;
                c.name = name;
                c.clip = clip;
                c.volume = volume;
                c.pitch = pitch;
                c.pan = pan;
                c.startSec = startSec;
                c.maxSec = LoopSampleCap(name);
                // Inside a real hold window the length of the sound is known exactly, so the
                // name-based guess above is replaced (and reported) instead of silently capping a
                // 24 s tambourine loop at 3 s, or a 9.6 s windup at 4 s.
                if (s_holdDepth > 0 && s_holdSeconds > 0.05f && (s_holdFirst || IsLoopSample(name)))
                {
                    c.maxSec = s_holdSeconds;
                    c.loop = true;
                    s_holdFirst = false;
                }
                s_cues.Add(c);
                s_events++;
            }
            catch { s_skipped++; }
        }

        /// <summary>
        /// Editor metronome clicks scheduled by LevelBase.basePreactions (sndMetronomeClickLow/Mid/
        /// High). These are a preview aid, not level content, and must never reach the render mix.
        /// The match is deliberately narrow - "MetronomeClick" - so a level's own Sounds-tab file
        /// with "metronome" in its filename is not filtered by accident.
        /// </summary>
        private static bool IsEditorMetronome(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf("MetronomeClick", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Hold-start sounds are loop samples in the game (sndHoldStartTamb is ~24.9 s and
        /// sndHoldWindupLongStart 9.6 s, both played for as long as the hold lasts). Baking the
        /// sample in full and mixing it once makes that one cue cover the whole song, so the length
        /// has to be the hold length.
        ///
        /// The real length comes from OnHeldClapBegin (Beat.PlayHeldClapSound). This is only the
        /// fallback for a level whose hold sounds reach the mixer through a path that has no end
        /// time at all - then a short attack is better than a 25 s loop.
        /// </summary>
        private static float LoopSampleCap(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0f;
            if (IsLoopSample(name)) return 3f;
            return 0f;
        }

        /// <summary>Sound names the game uses for the repeating part of a hold.</summary>
        private static bool IsLoopSample(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf("HoldStart", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.IndexOf("HoldWindup", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.IndexOf("Windup", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name.IndexOf("DrumRoll", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }

    /// <summary>
    /// Turns sound names / live AudioClips into files ffmpeg can read.
    ///
    /// Custom level sounds are plain files next to the .rdlevel and are used as they are. Built-in
    /// sounds (sndClap, counting voices, ...) only exist inside resources.assets, so the samples are
    /// taken from the loaded AudioClip once per render (AudioClip.GetData) and written as a 16-bit
    /// wav next to the frames. Clips that Unity keeps compressed/streaming cannot be read that way;
    /// they are reported once and simply left out of the mix instead of corrupting it.
    /// </summary>
    internal static class SfxBank
    {
        private static readonly Dictionary<string, string> s_paths = new Dictionary<string, string>();
        private static string s_dir;
        private static readonly HashSet<string> s_failed = new HashSet<string>();

        public static void Begin(string renderFolder)
        {
            s_paths.Clear();
            s_failed.Clear();
            try
            {
                s_dir = Path.Combine(renderFolder, "sfx");
                Directory.CreateDirectory(s_dir);
            }
            catch { s_dir = null; }
        }

        public static void End() { }

        public static bool Known(string name)
        {
            return !string.IsNullOrEmpty(name) && s_paths.ContainsKey("n:" + name);
        }

        /// <summary>Dumps a live clip's PCM (once) and returns the wav path, or null.</summary>
        public static string FromClip(AudioClip clip)
        {
            if (clip == null || s_dir == null) return null;
            string key = "c:" + clip.GetInstanceID();
            string path;
            if (s_paths.TryGetValue(key, out path)) return path.Length == 0 ? null : path;
            if (s_failed.Contains(key)) return null;

            // A real-time decoded WAV from SfxBaker wins over GetData (which fails on the MP3
            // one-shots). Named by clip so both built-ins and loaded external clips are covered.
            string baked = SfxBaker.Cached(clip.name);
            if (baked != null) { s_paths[key] = baked; return baked; }

            try
            {
                int channels = clip.channels;
                int samples = clip.samples;
                if (channels <= 0 || samples <= 0 || clip.frequency <= 0) { s_failed.Add(key); return null; }
                // one-shots are short; anything song-length is not something we want to expand
                if ((long)samples > (long)clip.frequency * 30L) { s_failed.Add(key); return null; }

                float[] data = new float[(long)samples * channels];
                if (!clip.GetData(data, 0)) { s_failed.Add(key); return null; }

                string file = Path.Combine(s_dir, Sanitize(string.IsNullOrEmpty(clip.name) ? "clip" : clip.name) +
                                                  "-" + clip.GetInstanceID().ToString(CultureInfo.InvariantCulture) + ".wav");
                WriteWav(file, data, channels, clip.frequency);
                s_paths[key] = file;
                return file;
            }
            catch (Exception e)
            {
                s_failed.Add(key);
                Debug.LogWarning("[RDDetRender] sfx dump failed: " + e.Message);
                return null;
            }
        }

        /// <summary>Resolves a built-in sound name through AudioManager's own library.</summary>
        public static string FromName(string name)
        {
            if (string.IsNullOrEmpty(name) || s_dir == null) return null;
            string key = "n:" + name;
            string path;
            if (s_paths.TryGetValue(key, out path)) return path.Length == 0 ? null : path;
            if (s_failed.Contains(key)) return null;

            string baked = SfxBaker.Cached(name);
            if (baked != null) { s_paths[key] = baked; return baked; }

            try
            {
                AudioClip clip = LookupClip(name);
                if (clip == null) { s_failed.Add(key); return null; }
                string file = FromClip(clip);
                s_paths[key] = file ?? string.Empty;
                return file;
            }
            catch (Exception e)
            {
                s_failed.Add(key);
                Debug.LogWarning("[RDDetRender] sfx lookup failed for '" + name + "': " + e.Message);
                return null;
            }
        }

        private static AudioClip LookupClip(string name)
        {
            AudioManager am = UnityEngine.Object.FindObjectOfType<AudioManager>();
            if (am == null) return null;

            Type t = typeof(AudioManager);
            System.Reflection.FieldInfo lib = t.GetField("audioLib",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (lib != null)
            {
                Dictionary<string, AudioClip> dict = lib.GetValue(am) as Dictionary<string, AudioClip>;
                AudioClip hit;
                if (dict != null)
                {
                    if (dict.TryGetValue(name, out hit) && hit != null) return hit;
                    string shortName = Path.GetFileName(name);
                    if (dict.TryGetValue(shortName, out hit) && hit != null) return hit;
                }
            }

            System.Reflection.MethodInfo find = t.GetMethod("FindOrLoadAudioClip",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (find != null) return find.Invoke(am, new object[] { name }) as AudioClip;
            return null;
        }

        private static string Sanitize(string name)
        {
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
                else sb.Append('_');
            }
            string s = sb.ToString();
            if (s.Length > 48) s = s.Substring(0, 48);
            return s.Length == 0 ? "clip" : s;
        }

        /// <summary>16-bit PCM wav; ffmpeg accepts it everywhere and it keeps the file small.</summary>
        private static void WriteWav(string path, float[] data, int channels, int rate)
        {
            int frames = data.Length / channels;
            int dataBytes = frames * channels * 2;
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (BinaryWriter w = new BinaryWriter(fs))
            {
                w.Write(new char[] { 'R', 'I', 'F', 'F' });
                w.Write(36 + dataBytes);
                w.Write(new char[] { 'W', 'A', 'V', 'E' });
                w.Write(new char[] { 'f', 'm', 't', ' ' });
                w.Write(16);
                w.Write((short)1);
                w.Write((short)channels);
                w.Write(rate);
                w.Write(rate * channels * 2);
                w.Write((short)(channels * 2));
                w.Write((short)16);
                w.Write(new char[] { 'd', 'a', 't', 'a' });
                w.Write(dataBytes);
                for (int i = 0; i < data.Length; i++)
                {
                    float v = data[i];
                    if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                    w.Write((short)Math.Round(v * 32767f));
                }
            }
        }
    }

    /// <summary>
    /// A deliberately tiny HTTP/1.1 server so the Compose control panel can drive the renderer.
    /// TcpListener is used instead of HttpListener because http.sys needs a URL reservation, which
    /// would require running the game as administrator.
    /// </summary>
    public static class BridgeServer
    {
        public const int DefaultPort = 51789;

        private static TcpListener s_listener;
        private static Thread s_thread;
        private static volatile bool s_running;

        public static int Port = DefaultPort;
        public static bool Running { get { return s_running; } }

        // wired up by DetRenderManager
        public static Func<string> StateProvider;
        public static Func<byte[]> PreviewProvider;
        public static Func<int, string> LogProvider;
        public static Action<string, string> CommandSink;   // (path, body)

        public static void Start(int port)
        {
            if (s_running) return;
            Port = port;
            s_listener = new TcpListener(IPAddress.Loopback, port);
            s_listener.Start();
            s_running = true;
            s_thread = new Thread(Loop);
            s_thread.IsBackground = true;
            s_thread.Name = "RDDetRenderBridge";
            s_thread.Start();
            Debug.Log("[RDDetRender] bridge listening on 127.0.0.1:" + port);
        }

        public static void Stop()
        {
            s_running = false;
            try { if (s_listener != null) s_listener.Stop(); } catch { }
            s_listener = null;
        }

        private static void Loop()
        {
            while (s_running)
            {
                TcpClient client;
                try { client = s_listener.AcceptTcpClient(); }
                catch { return; }        // listener stopped
                ThreadPool.QueueUserWorkItem(delegate(object o) { Handle((TcpClient)o); }, client);
            }
        }

        private static void Handle(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 4000;
                NetworkStream ns = client.GetStream();
                ns.ReadTimeout = 4000;

                // ---- request line + headers ----
                byte[] buffer = new byte[8192];
                int used = 0;
                int headerEnd = -1;
                while (used < buffer.Length)
                {
                    int n = ns.Read(buffer, used, buffer.Length - used);
                    if (n <= 0) break;
                    used += n;
                    headerEnd = IndexOfHeaderEnd(buffer, used);
                    if (headerEnd >= 0) break;
                }
                if (headerEnd < 0) { client.Close(); return; }

                string head = Encoding.ASCII.GetString(buffer, 0, headerEnd);
                string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                string[] first = lines[0].Split(' ');
                if (first.Length < 2) { client.Close(); return; }
                string method = first[0];
                string path = first[1];
                int q = path.IndexOf('?');
                if (q >= 0) path = path.Substring(0, q);

                int contentLength = 0;
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0) continue;
                    if (string.Equals(lines[i].Substring(0, colon).Trim(), "Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(lines[i].Substring(colon + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
                }

                // ---- body ----
                string body = string.Empty;
                if (contentLength > 0 && contentLength < 65536)
                {
                    MemoryStream ms = new MemoryStream(contentLength);
                    int already = used - (headerEnd + 4);
                    if (already > 0) ms.Write(buffer, headerEnd + 4, Math.Min(already, contentLength));
                    while (ms.Length < contentLength)
                    {
                        int n = ns.Read(buffer, 0, buffer.Length);
                        if (n <= 0) break;
                        ms.Write(buffer, 0, n);
                    }
                    body = Encoding.UTF8.GetString(ms.ToArray());
                }

                if (method == "GET" && path == "/state")
                {
                    string json = StateProvider != null ? StateProvider() : "{\"ok\":false}";
                    Write(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), false);
                }
                else if (method == "GET" && path == "/preview.jpg")
                {
                    byte[] jpg = PreviewProvider != null ? PreviewProvider() : null;
                    if (jpg == null || jpg.Length == 0) Write(ns, 404, "text/plain", Encoding.UTF8.GetBytes("no frame"), false);
                    else Write(ns, 200, "image/jpeg", jpg, false);
                }
                else if (method == "GET" && path == "/log")
                {
                    string text = LogProvider != null ? LogProvider(160) : string.Empty;
                    Write(ns, 200, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text), false);
                }
                else if (method == "POST")
                {
                    if (CommandSink != null) CommandSink(path, body);
                    Write(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":true}"), false);
                }
                else
                {
                    Write(ns, 404, "text/plain", Encoding.UTF8.GetBytes("not found"), false);
                }
            }
            catch (Exception e)
            {
                try { Debug.LogWarning("[RDDetRender] bridge: " + e.Message); } catch { }
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static int IndexOfHeaderEnd(byte[] b, int len)
        {
            for (int i = 3; i < len; i++)
                if (b[i - 3] == 13 && b[i - 2] == 10 && b[i - 1] == 13 && b[i] == 10) return i - 3;
            return -1;
        }

        private static void Write(NetworkStream ns, int code, string type, byte[] body, bool gzip)
        {
            string reason = code == 200 ? "OK" : (code == 404 ? "Not Found" : "Error");
            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
            sb.Append("Content-Type: ").Append(type).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(head, 0, head.Length);
            ns.Write(body, 0, body.Length);
            ns.Flush();
        }
    }

    public static class Bootstrap
    {
        private static bool s_init;

        public static void Init()
        {
            if (s_init) return;
            s_init = true;
            try
            {
                var go = new GameObject("RDDetRender");
                go.hideFlags = HideFlags.DontSave;
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<DetRenderManager>();
                Debug.Log("[RDDetRender] bootstrap ok");
            }
            catch (Exception e)
            {
                Debug.LogError("[RDDetRender] bootstrap failed: " + e);
            }
        }
    }

    public class DetRenderManager : MonoBehaviour
    {
        public const string Version = "1.2.0";
        private const string LogPath = "DetRender/log.txt";

        private enum Phase { Idle, Preparing, Capturing, Finalizing }

        public static DetRenderManager Instance;

        // ---- config (persisted in DetRender/config.txt) ----
        private int _fps = 60;
        private int _scale = 8;          // matches the panel's default; 12 = 4K, 8 = 2816x1584
        private bool _autoEncode = true;   // MP4 is mandatory; kept for bridge/config compatibility
        private int _port = BridgeServer.DefaultPort;
        private bool _dock = true;       // embed the Compose panel into the game window

        // ---- bridge ----
        private readonly ConcurrentQueue<string[]> _commands = new ConcurrentQueue<string[]>();
        private volatile string _stateJson = "{\"ok\":false}";
        private readonly object _previewLock = new object();
        private byte[] _previewBytes;
        private RenderTexture _previewRt;
        private Texture2D _previewTex;
        private DateTime _startedAt;

        // ---- runtime state ----
        private Phase _phase = Phase.Idle;
        private volatile bool _finalizeDone;   // set by the encoder thread once out.mp4 is complete
        private bool _needReload;
        private string _status = "idle";
        private DateTime _focusUntil = DateTime.MinValue;   // keep re-taking focus after "start"

        private RenderTexture _rt;
        private Texture2D _tex;
        private string _folder;
        private int _frame;
        private int _rankFrames;
        private int _pausedFrames;
        private int _prepFrames;
        private int _lastBar = -1;
        private int _barStuckFrames;
        private int _maxFrames = 60 * 60 * 30;
        // The level's last sounds (applause is a 4.7 s sample, the rank line about 1 s) start on the
        // same beat as the final finish-level event. Stopping the capture right there cut them to
        // the few frames that were left, which is the "the ending has no sound" report.
        private int _tailStartFrame = -1;
        private int _tailScanFrame = -1000;
        private double _tailSoundEnd;
        private long _clockCallsAtStart;
        private int _unfreezeFrame;
        private scnGame _previousGame;

        // ---- capture pipeline ----
        private FramePipeline _sink;
        private byte[] _pending;              // readback waiting for the encoder to be up
        private long _captureStartTicks;
        private float _captureFps;
        private string _sinkNote = "";
        // ultra fast on purpose: libx264 shares the eight cores with the rasteriser, and at 4K the
        // encode is not the bottleneck - starving the render loop is. CRF still holds the quality.
        private string _preset = "ultrafast";
        private int _crf = 17;
        // 0 = constant quality (CRF). Anything else is a hard average-bitrate target in kbps, which
        // is what keeps a 240 fps render from ballooning: CRF spends bits per frame, and four times
        // as many frames is four times the file. 25 Mbps is the default because the previous
        // uncapped behaviour turned a 2.5 minute clip into 1.7 GB.
        private int _bitrateKbps = 25000;

        // ---- diagnostics ----
        private double _lastReadbackMs;
        private double _perfReadbackMs;
        private double _perfTotalMs;
        private int _perfFrames;
        private int _clockDriftFixes;

        // ---- audio ----
        private string _audioFile;
        private double _audioStart;      // where frame 0 sits inside the song file
        private double _songOffset;      // PlaySong "offset" (seconds), part of the chart's timing
        private double _chartAtFrame0;   // songFileTimeVisual sampled at frame 0
        private double _calibVAtFrame0;
        private double _headerAtFrame0;  // headerDS + headerPre
        private double _clockAtFrame0;   // synthetic clock value of frame 0
        private readonly List<SfxCue> _sfx = new List<SfxCue>();
        private readonly Dictionary<string, double> _sfxDurCache = new Dictionary<string, double>();
        // sample channel count per sfx file; mono needs a different up-mix than aformat's
        private readonly Dictionary<string, int> _sfxChanCache = new Dictionary<string, int>();
        // name -> resolved file (or null) for the live outro scan, which runs while capturing
        private readonly Dictionary<string, string> _cuePathCache = new Dictionary<string, string>();
        private int _sfxUnresolved;
        private int _sfxDropped;         // cues over MaxSfx; anything >0 means the tail is cut
        private int _mixFrames;          // frame count frozen at Finish, read by the mixdown thread

        // A busy level schedules a one-shot per note and a beat sound per beat - thousands of cues.
        // The mixdown opens every distinct sound file once per pass and fans it out with asplit, so
        // the cue count costs memory, not ffmpeg inputs. This is only a sanity bound; hitting it
        // would silently cut the tail of the song, which is exactly the bug this replaced.
        private const int MaxSfx = 200000;

        /// <summary>
        /// Tail behaviour after the level's final finish-level event. The closing sounds start on that
        /// same beat and the applause sample alone is 4.7 s, so cutting there lops off almost all of
        /// them. The capture keeps running until the last scheduled cue has actually finished playing
        /// (or the hard cap is hit), which adapts to levels with longer outros.
        ///
        /// The minimum is small on purpose: the stop condition is the real end of the last sample, so
        /// a level whose outro is a single short click should not pay for three extra seconds of
        /// 4K frames. OutroPad only covers the encoder's own tail (AAC frames, sample rounding).
        /// </summary>
        private const float OutroMinSeconds = 0.5f;
        private const float OutroPad = 0.30f;
        private const float MaxTailSeconds = 45f;

        /// <summary>One PlaySound event resolved to a file on disk and a time on the video timeline.</summary>
        private sealed class SfxCue
        {
            public string file;
            public string name;          // game-side sound name, for the cue dump
            public double time;          // seconds from the first rendered frame
            public float gain = 1f;
            public float pitch = 1f;
            public float pan;
            public float startSec;       // skip into the source clip
            public float maxSec;         // 0 = whole clip; >0 stops the cue (loop samples)
            public bool held;            // maxSec is a real hold length (Beat.PlayHeldClapSound)
        }

        private int _oldCaptureFramerate;
        private int _oldVSync;
        private int _oldTargetFrameRate;
        private float _oldVolume;
        private bool _oldAuto;
        private bool _oldPauseOnFocusLost;
        private int _oldScale;


        // ---- editor menu ----
        private scnEditor _editor;
        private GameObject _row;
        private Text _rowLabel;
        private TMPro.TMP_Text _rowLabelTmp;
        private bool _injected;
        private int _injectAttempts;

        private const string RowLabel = "Deterministic Render";
        private const string RowObjectName = "RDDetRenderMenuRow";

        private void Awake()
        {
            Instance = this;
            LoadConfig();
            // The console is now part of the game's own frame: the legacy SetParent window is kept
            // in the source as a fallback but the Miuix surface is composited in-engine.
            StudioDock.Enabled = false;
            Log("v" + Version + " loaded. fps=" + _fps + " scale=" + _scale + " in-game ui=on");
            ReportHooks();
            StartBridge();
            StudioLink.Start(_port);
        }

        /// <summary>
        /// The preloader rewrites the game's methods in memory, and a stale patcher DLL (or a game
        /// update that moved a method) is otherwise invisible: the render still works, hold sounds
        /// are just cut short again. Scanning the patched bodies at startup turns that into one
        /// line in log.txt.
        /// </summary>
        private static void ReportHooks()
        {
            try
            {
                System.Reflection.Assembly asm = typeof(scnEditor).Assembly;
                CheckHook(asm, "Beat", "PlayHeldClapSound", "RDDetRender.SoundLog", "OnHeldClapBegin");
                CheckHook(asm, "AudioManager", "_Play", "RDDetRender.SoundLog", "OnPlay");
            }
            catch (Exception e) { Log("hook check failed: " + e.Message); }
        }

        private static void CheckHook(System.Reflection.Assembly asm, string typeName, string methodName,
                                      string hookType, string hookMethod)
        {
            Type t = asm.GetType(typeName, false);
            if (t == null) { Log("hook: type " + typeName + " not found"); return; }
            System.Reflection.MethodInfo mi = t.GetMethod(methodName,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (mi == null) { Log("hook: " + typeName + "." + methodName + " not found"); return; }
            System.Reflection.MethodBody body = mi.GetMethodBody();
            byte[] il = body != null ? body.GetILAsByteArray() : null;
            if (il == null) { Log("hook: " + typeName + "." + methodName + " has no IL body"); return; }

            Module module = mi.Module;
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x28 && il[i] != 0x6F) continue;   // call / callvirt + 4-byte token
                System.Reflection.MethodBase target;
                try { target = module.ResolveMethod(BitConverter.ToInt32(il, i + 1)); }
                catch { continue; }
                if (target == null || target.DeclaringType == null) continue;
                if (target.DeclaringType.FullName != hookType || target.Name != hookMethod) continue;
                Log("hook: " + typeName + "." + methodName + " -> " + hookType + "." + hookMethod + " ok");
                return;
            }
            Log("hook: " + typeName + "." + methodName + " MISSING " + hookType + "." + hookMethod +
                " - patcher out of date, restart the game after rebuilding");
        }

        private void OnDestroy()
        {
            BridgeServer.Stop();
            StudioLink.Stop();
        }

        private void StartBridge()
        {
            try
            {
                BridgeServer.StateProvider = SnapshotState;
                BridgeServer.PreviewProvider = GetPreview;
                BridgeServer.LogProvider = ReadLogTail;
                BridgeServer.CommandSink = EnqueueCommand;
                BridgeServer.Start(_port);
            }
            catch (Exception e)
            {
                Log("bridge failed to start on port " + _port + ": " + e.Message);
            }
        }

        private void Update()
        {
            DrainCommands();

            // The encoder thread flips this when ffmpeg has written the moov atom and the sfx
            // mix-down is done.  Until then the panel must keep showing "writing mp4" instead of
            // dropping back to idle while ffmpeg is still chewing on the file.
            if (_finalizeDone)
            {
                _finalizeDone = false;
                _phase = Phase.Idle;
                _status = "finished";
            }

            // The start button lives in a separate window, so Windows hands it the foreground.
            // Keep nudging focus back for a few seconds in case the first grab was refused.
            if (_focusUntil > DateTime.UtcNow && !WindowFocus.IsGameForeground && Time.frameCount % 12 == 0)
                WindowFocus.GiveFocusToGame();

            try
            {
                if (_phase == Phase.Preparing) PrepareTick();
                else if (_phase == Phase.Capturing)
                {
                    // Before the frame is drawn, not after: whatever the shaders read this frame
                    // must already be the slowed time.
                    RenderClock.ApplyShaderTime(_frame, _fps);
                    CaptureTick();
                }
            }
            catch (Exception e)
            {
                Log("render exception: " + e);
                Finish("exception");
            }

            try { EditorMenuTick(); }
            catch (Exception e) { Log("menu exception: " + e); _injected = false; }

            try { StudioDock.Tick(); }
            catch (Exception e) { Log("dock exception: " + e.Message); }

            if (_unfreezeFrame > 0 && Time.frameCount >= _unfreezeFrame)
            {
                _unfreezeFrame = 0;
                RenderClock.End();
            }

            if (Input.GetKeyDown(KeyCode.F9) && (_phase == Phase.Preparing || _phase == Phase.Capturing))
            {
                Finish("cancelled by user (F9)");
            }

            if (Time.frameCount % 4 == 0) SnapshotState();
        }

        internal void SaveViewConfig()
        {
            try
            {
                string[] lines = File.Exists(ConfigPath) ? File.ReadAllLines(ConfigPath) : new string[0];
                var kept = new List<string>();
                foreach (string line in lines)
                {
                    string t = line.Trim();
                    string key = t.IndexOf('=') > 0 ? t.Substring(0, t.IndexOf('=')).Trim().ToLowerInvariant() : "";
                    if (key != "uix" && key != "uiy" && key != "uiw" && key != "uishow") kept.Add(line);
                }
                kept.Add("uix=" + StudioView.ConfigX);
                kept.Add("uiy=" + StudioView.ConfigY);
                kept.Add("uiw=" + StudioView.ConfigW);
                kept.Add("uishow=" + StudioView.ConfigShow);
                File.WriteAllLines(ConfigPath, kept);
            }
            catch (Exception e) { Log("view config write failed: " + e.Message); }
        }

        // =====================================================================================
        // Bridge: state snapshot, preview frames, commands
        // =====================================================================================
        private void EnqueueCommand(string path, string body)
        {
            _commands.Enqueue(new string[] { path, body ?? string.Empty });
        }

        private void DrainCommands()
        {
            string[] cmd;
            while (_commands.TryDequeue(out cmd))
            {
                try { HandleCommand(cmd[0], cmd[1]); }
                catch (Exception e) { Log("command " + cmd[0] + " failed: " + e.Message); }
            }
        }

        private void HandleCommand(string path, string body)
        {
            switch (path)
            {
                case "/start":
                    // The button was clicked in the separate studio window, so take the keyboard
                    // back immediately - even if the request cannot start a render (no level open).
                    _focusUntil = DateTime.UtcNow.AddSeconds(5);
                    WindowFocus.GiveFocusToGame();
                    if (_phase != Phase.Idle) return;
                    _fps = Mathf.Clamp(JsonInt(body, "fps", _fps), 1, 480);
                    _scale = Mathf.Clamp(JsonInt(body, "scale", _scale), 0, 16);
                    _bitrateKbps = Mathf.Clamp(JsonInt(body, "bitrate", _bitrateKbps), 0, 800000);
                    Log("studio requested render");
                    StartRender();
                    break;

                case "/cancel":
                    if (_phase != Phase.Idle) Finish("cancelled from studio");
                    break;

                case "/config":
                    _fps = Mathf.Clamp(JsonInt(body, "fps", _fps), 1, 480);
                    _scale = Mathf.Clamp(JsonInt(body, "scale", _scale), 0, 16);
                    _bitrateKbps = Mathf.Clamp(JsonInt(body, "bitrate", _bitrateKbps), 0, 800000);
                    SaveConfig();
                    break;

                case "/dock":
                    // {"on":true|false} - the panel toggles docking itself.
                    _dock = JsonBool(body, "on", _dock);
                    StudioDock.Enabled = _dock;
                    if (!_dock) StudioDock.Detach();
                    SaveConfig();
                    Log("dock: " + (_dock ? "on" : "off"));
                    break;

                case "/dock/move":
                    // {"dx":px,"dy":px} from the Miuix top-bar drag gesture.
                    StudioView.Move(JsonInt(body, "dx", 0), JsonInt(body, "dy", 0));
                    StudioDock.Move(JsonInt(body, "dx", 0), JsonInt(body, "dy", 0));
                    break;

                case "/dock/resize":
                    // {"width":px} from the panel's left-edge grip; the game keeps the aspect ratio.
                    StudioView.Resize(JsonInt(body, "width", 0));
                    StudioDock.Resize(JsonInt(body, "width", 0));
                    StudioLink.Send("z " + StudioView.ConfigW);
                    break;

                case "/ping":
                    break;
            }
        }

        private string SnapshotState()
        {
            StringBuilder sb = new StringBuilder(640);
            sb.Append("{\"ok\":true");
            sb.Append(",\"version\":\"").Append(Version).Append('"');
            sb.Append(",\"phase\":\"").Append(
                _phase == Phase.Idle ? "idle" :
                _phase == Phase.Preparing ? "preparing" :
                _phase == Phase.Finalizing ? "finalizing" : "capturing").Append('"');
            sb.Append(",\"status\":\"").Append(Escape(_status)).Append('"');
            sb.Append(",\"frame\":").Append(_frame);
            sb.Append(",\"fps\":").Append(_fps);
            sb.Append(",\"scale\":").Append(_scale);
            sb.Append(",\"autoencode\":").Append(_autoEncode ? "true" : "false");
            sb.Append(",\"port\":").Append(_port);
            sb.Append(",\"editor\":").Append(scnEditor.instance != null ? "true" : "false");
            sb.Append(",\"docked\":").Append(StudioDock.IsDocked ? "true" : "false");
            sb.Append(",\"finish\":").Append(EndCounter.Count);
            sb.Append(",\"budget\":").Append(_maxFrames);
            sb.Append(",\"bars\":").Append(_lastBar);
            sb.Append(",\"hasPreview\":").Append(_previewBytes != null ? "true" : "false");
            sb.Append(",\"width\":").Append(GetCaptureWidth());
            sb.Append(",\"height\":").Append(GetCaptureHeight());
            sb.Append(",\"level\":\"").Append(Escape(CurrentLevelName())).Append('"');
            sb.Append(",\"folder\":\"").Append(Escape(_folder ?? string.Empty)).Append('"');
            sb.Append(",\"audio\":\"").Append(Escape(_audioFile ?? string.Empty)).Append('"');
            // read-only clock diagnostics (audio-delay investigation)
            sb.Append(",\"latency\":").Append(DiagFloat("RDCalibration", "latency").ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append(",\"calibV\":").Append(DiagFloat("RDCalibration", "calibration_v").ToString("0.0000", CultureInfo.InvariantCulture));
            {
                scrConductor c = scrConductor.instance;
                if (c != null)
                {
                    sb.Append(",\"audioPos\":").Append(c.audioPos.ToString("0.0000", CultureInfo.InvariantCulture));
                    sb.Append(",\"songFileTimeVisual\":").Append(c.songFileTimeVisual.ToString("0.0000", CultureInfo.InvariantCulture));
                    sb.Append(",\"startOfSong\":").Append(DiagField(c, "startOfSong").ToString("0.0000", CultureInfo.InvariantCulture));
                    sb.Append(",\"headerDS\":").Append(DiagField(c, "songHeaderLengthDSpeedAdjusted").ToString("0.0000", CultureInfo.InvariantCulture));
                    sb.Append(",\"headerPre\":").Append(DiagField(c, "songHeaderLengthPrebar").ToString("0.0000", CultureInfo.InvariantCulture));
                }
            }
            sb.Append(",\"audioStart\":").Append(_audioStart.ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append(",\"clockAtFrame0\":").Append(_clockAtFrame0.ToString("0.0000", CultureInfo.InvariantCulture));
            sb.Append(",\"audioStart\":").Append(_audioStart.ToString("0.000", CultureInfo.InvariantCulture));
            sb.Append(",\"elapsed\":").Append(_phase == Phase.Idle ? "0" : ((DateTime.UtcNow - _startedAt).TotalSeconds).ToString("0.0", CultureInfo.InvariantCulture));
            sb.Append(",\"cps\":").Append(_captureFps.ToString("0.0", CultureInfo.InvariantCulture));
            sb.Append(",\"mode\":\"").Append(Escape(_sinkNote)).Append('"');
            sb.Append(",\"preset\":\"").Append(Escape(_preset)).Append('"');
            sb.Append(",\"crf\":").Append(_crf);
            sb.Append(",\"bitrate\":").Append(_bitrateKbps);
            sb.Append('}');
            _stateJson = sb.ToString();
            return _stateJson;
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        // ---- read-only reflection probes for audio-delay diagnostics ----
        private static float DiagFloat(string typeName, string fieldName)
        {
            try
            {
                Type t = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    t = a.GetType(typeName);
                    if (t != null) break;
                }
                if (t == null) return 0f;
                FieldInfo f = t.GetField(fieldName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) return 0f;
                object v = f.GetValue(null);
                return v is float ? (float)v : 0f;
            }
            catch { return 0f; }
        }

        private static double DiagField(object target, string fieldName)
        {
            try
            {
                if (target == null) return 0.0;
                FieldInfo f = target.GetType().GetField(fieldName,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) return 0.0;
                object v = f.GetValue(target);
                if (v is double) return (double)v;
                if (v is float) return (float)v;
                return 0.0;
            }
            catch { return 0.0; }
        }

        private string CurrentLevelName()
        {
            try
            {
                scnGame game = scnGame.instance;
                if (game != null && !string.IsNullOrEmpty(game.levelIdentifier)) return game.levelIdentifier;
                scnEditor ed = scnEditor.instance;
                if (ed != null && !string.IsNullOrEmpty(ed.openedFilePath)) return Path.GetFileNameWithoutExtension(ed.openedFilePath);
            }
            catch { }
            return "—";
        }

        private int GetCaptureWidth()
        {
            if (_rt != null) return _rt.width;
            return _scale <= 0 ? Screen.width : 352 * _scale;
        }

        private int GetCaptureHeight()
        {
            if (_rt != null) return _rt.height;
            return _scale <= 0 ? Screen.height : 198 * _scale;
        }

        private byte[] GetPreview()
        {
            lock (_previewLock) { return _previewBytes; }
        }

        /// <summary>Downscales the live preview render texture into a small JPEG for the panel.</summary>
        private void EncodePreview()
        {
            if (_rt == null) return;
            int pw = 640;
            int ph = Mathf.Max(2, Mathf.RoundToInt(640f * _rt.height / Mathf.Max(1, _rt.width)));
            try
            {
                if (_previewRt == null || _previewRt.width != pw || _previewRt.height != ph)
                {
                    if (_previewRt != null) { UnityEngine.Object.Destroy(_previewRt); _previewRt = null; }
                    if (_previewTex != null) { UnityEngine.Object.Destroy(_previewTex); _previewTex = null; }
                    _previewRt = new RenderTexture(pw, ph, 0, RenderTextureFormat.ARGB32);
                    _previewRt.hideFlags = HideFlags.HideAndDontSave;
                    _previewTex = new Texture2D(pw, ph, TextureFormat.RGB24, false);
                    _previewTex.hideFlags = HideFlags.HideAndDontSave;
                }

                Graphics.Blit(_rt, _previewRt);
                RenderTexture previous = RenderTexture.active;
                RenderTexture.active = _previewRt;
                _previewTex.ReadPixels(new Rect(0f, 0f, pw, ph), 0, 0, false);
                RenderTexture.active = previous;

                byte[] jpg = _previewTex.EncodeToJPG(72);
                lock (_previewLock) { _previewBytes = jpg; }
            }
            catch (Exception e) { Log("preview encode failed: " + e.Message); }
        }

        private static string ReadLogTail(int lines)
        {
            try
            {
                if (!File.Exists(LogPath)) return string.Empty;
                string[] all;
                using (FileStream fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                {
                    all = sr.ReadToEnd().Split(new string[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                }
                int from = Mathf.Max(0, all.Length - lines);
                StringBuilder sb = new StringBuilder();
                for (int i = from; i < all.Length; i++) sb.Append(all[i]).Append('\n');
                return sb.ToString();
            }
            catch { return string.Empty; }
        }

        private static int JsonInt(string json, string key, int fallback)
        {
            string v = JsonValue(json, key);
            int n;
            if (v != null && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
            return fallback;
        }

        private static bool JsonBool(string json, string key, bool fallback)
        {
            string v = JsonValue(json, key);
            if (v == null) return fallback;
            return v == "true" || v == "1";
        }

        private static string JsonValue(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int at = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (at < 0) return null;
            int colon = json.IndexOf(':', at);
            if (colon < 0) return null;
            int i = colon + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            int end = i;
            while (end < json.Length && json[end] != ',' && json[end] != '}') end++;
            return json.Substring(i, end - i).Trim().Trim('"');
        }

        /// <summary>Starts the Compose control panel if it is not already running.</summary>
        private bool TryLaunchStudio()
        {
            try
            {
                Process[] running = Process.GetProcessesByName("RDDetRenderStudio");
                if (running.Length > 0) return true;

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                bool windows = Path.DirectorySeparatorChar == '\\';

                if (windows)
                {
                    // GraalVM native image build (self-contained, no JRE), then the jpackage app
                    // image, then the loose builds used while developing.
                    string[] exes = new string[]
                    {
                        Path.Combine(baseDir, "DetRender", "panel-native", "RDDetRenderStudio.exe"),
                        Path.Combine(baseDir, "DetRender", "panel", "RDDetRenderStudio.exe"),
                        Path.Combine(baseDir, "DetRender", "studio", "panel", "RDDetRenderStudio.exe"),
                        Path.Combine(baseDir, "DetRender", "studio", "RDDetRenderStudio.exe"),
                    };
                    for (int i = 0; i < exes.Length; i++)
                    {
                        if (!File.Exists(exes[i])) continue;
                        ProcessStartInfo psi = new ProcessStartInfo(exes[i]);
                        psi.WorkingDirectory = Path.GetDirectoryName(exes[i]);
                        // Standalone window: the panel is clickable on its own, and the game takes
                        // the keyboard back the moment a render starts.
                        psi.UseShellExecute = true;
                        Process.Start(psi);
                        Log("studio launched: " + exes[i]);
                        return true;
                    }
                }
                else
                {
                    // macOS / Linux: native images and jpackage images are per-platform artefacts,
                    // so the shipped build is the jar set (panel-jvm). A locally built jpackage
                    // app image still wins, because it carries its own runtime.
                    string[] apps = new string[]
                    {
                        Path.Combine(baseDir, "DetRender", "panel", "RDDetRenderStudio.app", "Contents", "MacOS", "RDDetRenderStudio"),
                        Path.Combine(baseDir, "DetRender", "panel", "bin", "RDDetRenderStudio"),
                        Path.Combine(baseDir, "DetRender", "panel-native", "RDDetRenderStudio"),
                    };
                    for (int i = 0; i < apps.Length; i++)
                    {
                        if (!File.Exists(apps[i])) continue;
                        ProcessStartInfo psi = new ProcessStartInfo(apps[i]);
                        psi.WorkingDirectory = Path.GetDirectoryName(apps[i]);
                        psi.UseShellExecute = true;
                        Process.Start(psi);
                        Log("studio launched: " + apps[i]);
                        return true;
                    }

                    string[] scripts = new string[]
                    {
                        Path.Combine(baseDir, "DetRender", "panel-jvm", "run.sh"),
                    };
                    for (int i = 0; i < scripts.Length; i++)
                    {
                        if (!File.Exists(scripts[i])) continue;
                        ProcessStartInfo psi = new ProcessStartInfo("/bin/sh");
                        psi.Arguments = "\"" + scripts[i] + "\"";
                        psi.WorkingDirectory = Path.GetDirectoryName(scripts[i]);
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        Process.Start(psi);
                        Log("studio launched: " + scripts[i] + " (java)");
                        return true;
                    }
                }

                Log("studio executable not found; build the panel first (panel-jvm or panel-native)");
            }
            catch (Exception e) { Log("could not launch studio: " + e.Message); }
            return false;
        }

        // =====================================================================================
        // Editor menu injection
        // =====================================================================================
        private void EditorMenuTick()
        {
            var ed = scnEditor.instance;
            if (!ReferenceEquals(ed, _editor))
            {
                _editor = ed;
                _injected = false;
                _row = null;
                _rowLabel = null;
                _rowLabelTmp = null;
                _injectAttempts = 0;
            }
            if (_editor == null) return;

            if (_injected)
            {
                if (_row == null)   // the editor scene was rebuilt - inject again
                {
                    _injected = false;
                    _rowLabel = null;
                    _rowLabelTmp = null;
                    _injectAttempts = 0;
                    return;
                }
                if (_rowLabel != null && _rowLabel.text != RowLabel) _rowLabel.text = RowLabel;
                else if (_rowLabelTmp != null && _rowLabelTmp.text != RowLabel) _rowLabelTmp.text = RowLabel;
                return;
            }

            if (_injectAttempts > 600) return;
            _injectAttempts++;
            InjectRow(_editor);
        }

        private void InjectRow(scnEditor ed)
        {
            if (ed.mainMenu == null) return;
            Transform root = ed.mainMenu.transform;

            // The dropdown is a scroll view: MainMenu -> Content -> one object per row.
            // The row has to go into that inner container, never into MainMenu itself.
            Transform parent = FindRowParent(root);
            if (parent == null || parent.childCount == 0) return;

            // Use the first ordinary entry as the template: the last one may be a slider or a
            // special widget rather than a plain menu row.
            Transform template = null;
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform c = parent.GetChild(i);
                if (!c.gameObject.activeSelf) continue;
                if (c.name == RowObjectName) continue;
                if (c.GetComponentInChildren<Button>(true) == null) continue;
                if (c.GetComponentsInChildren<Text>(true).Length == 0 &&
                    c.GetComponentsInChildren<TMPro.TMP_Text>(true).Length == 0) continue;
                if (c.GetComponentsInChildren<Slider>(true).Length > 0) continue;
                template = c;
                break;
            }
            if (template == null) return;

            GameObject clone = UnityEngine.Object.Instantiate(template.gameObject, parent);
            clone.name = RowObjectName;
            clone.SetActive(true);

            // With a layout group the position is automatic, so put the row where it is visible
            // (right under the first entry) instead of at the very bottom of a scroll view.
            if (parent.GetComponent<LayoutGroup>() != null && parent.childCount > 1)
                clone.transform.SetSiblingIndex(1);
            else
                clone.transform.SetAsLastSibling();

            // Drop every prefab-wired listener so the clone does not trigger the original action.
            Button button = clone.GetComponentInChildren<Button>(true);
            if (button != null)
            {
                button.onClick = new Button.ButtonClickedEvent();
                button.onClick.AddListener(new UnityEngine.Events.UnityAction(OnMenuRowClick));
                button.interactable = true;
            }

            SetRowLabel(clone);
            PlaceRow(parent, clone);

            _row = clone;
            _injected = true;
            Log("menu row injected into " + root.name + "/" + parent.name + " (template: " + template.name + ")");
            DumpParent(parent);
        }

        /// <summary>Finds the container that actually holds the dropdown rows.</summary>
        private static Transform FindRowParent(Transform root)
        {
            // The container whose direct children are the menu rows: the one with the most
            // button-carrying direct children. Works no matter how deep the scroll view nests.
            Transform best = null;
            int bestCount = 0;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                int n = 0;
                for (int j = 0; j < all[i].childCount; j++)
                {
                    Transform c = all[i].GetChild(j);
                    if (c.name == RowObjectName) continue;
                    if (c.GetComponentInChildren<Button>(true) != null) n++;
                }
                if (n > bestCount) { bestCount = n; best = all[i]; }
            }
            return (bestCount >= 2) ? best : root;
        }

        /// <summary>Takes the left-most label of the row (that is the menu item text) and blanks the rest.</summary>
        private void SetRowLabel(GameObject row)
        {
            _rowLabel = null;
            _rowLabelTmp = null;

            Transform rowT = row.transform;
            Component best = null;
            float bestX = float.MaxValue;

            Text[] texts = row.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i] == null) continue;
                float x = rowT.InverseTransformPoint(texts[i].transform.position).x;
                if (x < bestX) { bestX = x; best = texts[i]; }
            }
            TMPro.TMP_Text[] tmps = row.GetComponentsInChildren<TMPro.TMP_Text>(true);
            for (int i = 0; i < tmps.Length; i++)
            {
                if (tmps[i] == null) continue;
                float x = rowT.InverseTransformPoint(tmps[i].transform.position).x;
                if (x < bestX) { bestX = x; best = tmps[i]; }
            }
            if (best == null) return;

            if (best is Text) { _rowLabel = (Text)best; _rowLabel.text = RowLabel; }
            else { _rowLabelTmp = (TMPro.TMP_Text)best; _rowLabelTmp.text = RowLabel; }

            for (int i = 0; i < texts.Length; i++)
                if (texts[i] != null && !ReferenceEquals(texts[i], best)) texts[i].text = string.Empty;
            for (int i = 0; i < tmps.Length; i++)
                if (tmps[i] != null && !ReferenceEquals(tmps[i], best)) tmps[i].text = string.Empty;
        }

        private void PlaceRow(Transform parent, GameObject clone)
        {
            RectTransform parentRt = parent as RectTransform;
            RectTransform myRt = clone.transform as RectTransform;
            if (parentRt == null || myRt == null) return;

            LayoutGroup group = parent.GetComponent<LayoutGroup>();
            if (group != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(parentRt);
                return;
            }

            // No layout group: append below the lowest row, measured from the gap of two real rows.
            RectTransform lowest = null;
            float lowestY = float.MaxValue;
            float nextY = float.MaxValue;
            for (int i = 0; i < parent.childCount; i++)
            {
                RectTransform rt = parent.GetChild(i) as RectTransform;
                if (rt == null || rt == myRt || !rt.gameObject.activeSelf) continue;
                float y = rt.anchoredPosition.y;
                if (y < lowestY) { nextY = lowestY; lowestY = y; lowest = rt; }
                else if (y < nextY) { nextY = y; }
            }
            if (lowest == null) return;

            float step = Mathf.Abs(nextY - lowestY);
            if (step < 1f) step = Mathf.Max(1f, lowest.rect.height);

            myRt.anchorMin = lowest.anchorMin;
            myRt.anchorMax = lowest.anchorMax;
            myRt.pivot = lowest.pivot;
            myRt.sizeDelta = lowest.sizeDelta;
            myRt.anchoredPosition = new Vector2(lowest.anchoredPosition.x, lowestY - step);

            Vector2 size = parentRt.sizeDelta;
            parentRt.sizeDelta = new Vector2(size.x, size.y + step);
            if (parentRt.pivot.y < 0.75f) parentRt.anchoredPosition += new Vector2(0f, -step * 0.5f);
        }

        private void DumpParent(Transform parent)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("rows in ").Append(parent.name).Append(" (").Append(parent.childCount).Append("):");
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform c = parent.GetChild(i);
                RectTransform rt = c as RectTransform;
                sb.Append(' ').Append(c.name);
                if (!c.gameObject.activeSelf) sb.Append("(off)");
                if (rt != null) sb.Append('@').Append(rt.anchoredPosition.y.ToString("0.#", CultureInfo.InvariantCulture));
            }
            Log(sb.ToString());
        }

        private void OnMenuRowClick()
        {
            // Close the dropdown the same way its own entries do, so the panel is not hidden behind it.
            try
            {
                if (_editor != null && _editor.mainMenu != null) _editor.mainMenu.SetActive(false);
            }
            catch { }
            Log("menu row clicked");
            // The render console is its own window; there is no in-game panel any more.
            if (!TryLaunchStudio()) Log("studio is missing, nothing to open");
        }

        // =====================================================================================
        // Render pipeline
        // =====================================================================================
        private void StartRender()
        {
            if (_phase != Phase.Idle) return;
            if (scnEditor.instance == null)
            {
                _status = "open a level in the editor first";
                return;
            }

            // Decode the built-in one-shots BEFORE the synthetic clock is armed and before the
            // listener is muted - this is the only window where Unity's audio thread plays in real
            // time. Results are cached on disk, so only the first render pays the decode cost.
            _status = "decoding built-in sounds";
            try
            {
                // The mixdown ffmpeg runs with WorkingDirectory = render folder, so every cached
                // wav path handed to it must be absolute. Application.dataPath is <game>/Rhythm Doctor_Data.
                string gameRoot = Path.GetDirectoryName(Application.dataPath);
                SfxBaker.Prepare(Path.Combine(gameRoot, "DetRender", "sfxcache"));
                SfxBaker.BakeAll(120000f);
                string bakeReport = SfxBaker.Report();
                if (bakeReport.Length > 0) Log(bakeReport);
            }
            catch (Exception e) { Log("sfx bake exception: " + e.Message); }

            SaveConfig();
            _focusUntil = DateTime.UtcNow.AddSeconds(5);
            WindowFocus.GiveFocusToGame();   // the panel was last clicked; hand focus back before capturing
            _status = "preparing";
            _startedAt = DateTime.UtcNow;
            _frame = 0;
            _rankFrames = 0;
            _pausedFrames = 0;
            _prepFrames = 0;
            _lastBar = -1;
            _barStuckFrames = 0;
            _clockDriftFixes = 0;
            _perfFrames = 0;
            _perfReadbackMs = 0.0;
            _perfTotalMs = 0.0;
            _lastReadbackMs = 0.0;
            _maxFrames = Mathf.Max(60, _fps * 600);   // hard cap: 10 minutes of video

            _oldCaptureFramerate = Time.captureFramerate;
            _oldVSync = QualitySettings.vSyncCount;
            _oldTargetFrameRate = Application.targetFrameRate;
            _oldVolume = AudioListener.volume;
            _oldAuto = DebugSettings.instance.Auto;
            _oldPauseOnFocusLost = DebugSettings.instance.PauseOnFocusLost;
            _oldScale = Persistence.GetRenderTextureScale();

            Persistence.SetRenderTextureScale(_scale);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = _fps;     // the game's own frame clock must match the capture rate,
            Time.captureFramerate = _fps;           // otherwise fixed-step logic and frames drift apart
            AudioListener.volume = 0f;              // the synthetic clock is not the audio clock
            DebugSettings.instance.Auto = true;     // autoplay
            DebugSettings.instance.PauseOnFocusLost = false;

            RenderClock.Begin(_fps);
            _clockCallsAtStart = RenderClock.Calls;
            EndCounter.Arm();
            _audioFile = null;
            _audioStart = 0.0;
            _songOffset = 0.0;
            _chartAtFrame0 = 0.0;
            _calibVAtFrame0 = 0.0;
            _headerAtFrame0 = 0.0;
            _clockAtFrame0 = 0.0;
            _sfx.Clear();
            _sfxUnresolved = 0;
            _mixFrames = 0;
            SoundLog.Begin();               // PlaySound events are timestamped for the mixdown

            _previousGame = scnGame.instance;
            ForcePlaySpeed1();
            _needReload = true;
            _phase = Phase.Preparing;
            Log("render requested: fps=" + _fps + " scale=" + _scale);
        }

        // The editor's "play as soon as it reloads" path reuses the speed of the last manual play
        // (shift-play = 1.5x) and the bar the timeline was scrubbed to. A render has to be a full
        // run at exactly 1x.
        private void ForcePlaySpeed1()
        {
            try
            {
                scnEditor ed = scnEditor.instance;
                if (ed == null) return;
                ed.startBar = 0;                     // render from the very first bar
                FieldInfo fi = typeof(scnEditor).GetField("speedToPlayAfterLoading", BindingFlags.Instance | BindingFlags.NonPublic);
                if (fi != null && fi.FieldType == typeof(float)) fi.SetValue(ed, 1f);
            }
            catch (Exception e) { Log("could not force play speed: " + e.Message); }
        }

        private void PrepareTick()
        {
            _prepFrames++;
            if (_prepFrames > 60 * 240)
            {
                Finish("timeout while preparing the level");
                return;
            }

            scnEditor ed = scnEditor.instance;
            if (ed == null)
            {
                Finish("editor closed");
                return;
            }

            if (_needReload)
            {
                if (ed.game != null && !ed.game.levelFinishedLoading) return; // busy, retry next frame
                ed.playAsSoonItReloads = true;
                ed.ReloadGameScene(true, false);
                if (ed.reloadingGame) _needReload = false;   // the editor accepted the reload
                _status = "loading level";
                return;
            }

            scnGame game = scnGame.instance;
            if (game == null) return;
            if (ReferenceEquals(game, _previousGame)) return;   // old scene, still unloading
            if (!game.levelFinishedLoading) return;
            if (!game.started) return;   // editor calls StartPlaying() once loading finished
            if (game.paused) return;

            RenderTexture rt = (ed.gameView != null && ed.gameView.texture != null) ? ed.gameView.texture as RenderTexture : null;
            if (rt == null)
            {
                Finish("no preview render texture found");
                return;
            }

            _rt = rt;
            // RGBA32, not RGB24: this is the format the render target can be copied out in. Asking
            // ReadPixels for packed RGB makes the driver run a repack pass over 10 million pixels,
            // which cost more than the frame itself on a software rasteriser.
            _tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            _tex.filterMode = FilterMode.Point;
            _folder = MakeOutputFolder();
            Directory.CreateDirectory(_folder);
            SfxBank.Begin(_folder);          // built-in sound PCM is dumped next to the frames
            _frame = 0;

            string exe = ResolveFfmpeg();
            if (!FfmpegWorks(exe))
            {
                Finish("ffmpeg not found - MP4 output is mandatory");
                Log("ERROR: ffmpeg not found. Put ffmpeg.exe in DetRender\\tools\\ffmpeg or on PATH.");
                return;
            }
            _sink = FramePipeline.ForPipe(rt.width, rt.height, 4);
            _sinkNote = "stream rgba -> out.mp4";

            _phase = Phase.Capturing;
            _status = "capturing " + rt.width + "x" + rt.height;
            _captureStartTicks = Stopwatch.GetTimestamp();
            _captureFps = 0f;
            EndCounter.Arm();
            Log("capture start " + rt.width + "x" + rt.height + " -> " + _folder + " [" + _sinkNote + "]");
            StartCoroutine(CaptureLoop());
        }

        private IEnumerator CaptureLoop()
        {
            while (_phase == Phase.Capturing)
            {
                yield return new WaitForEndOfFrame();
                if (_phase != Phase.Capturing) break;

                long frameStart = Stopwatch.GetTimestamp();
                HoldFrameClock();
                RenderClock.Tick();     // publish the clock for TempoStudio's audio-thread readers

                try
                {
                    CaptureFrame();
                    if (_frame == 0)
                    {
                        RecordAudioStart();   // where inside the song file frame 0 sits
                        OpenEncoder();        // ffmpeg needs the audio offset, so it starts here
                    }
                    CommitFrame();
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                    Finish("frame write failed: " + e.Message);
                    break;
                }

                if (_sink != null && _sink.Failed)
                {
                    Finish("encoder stopped: " + _sink.Error);
                    break;
                }

                _frame++;
                float secs = (float)((Stopwatch.GetTimestamp() - _captureStartTicks) / (double)Stopwatch.Frequency);
                if (secs > 0.2f) _captureFps = _frame / secs;

                // One JPEG per 12 frames is more than a 4 Hz status poll can show, and every one of
                // them costs a full-size blit plus an encode on the main thread.
                if ((_frame % 12) == 0) EncodePreview();
                PerfTick(frameStart);

                scnGame game = scnGame.instance;
                if (game == null) { Finish("level scene unloaded"); break; }

                // The third "finish level" event ends the level. A level usually declares one or two,
                // so this is a fast exit when it fires and the other checks stay as fallbacks.
                // It does NOT end the render immediately: the ending sounds fire on this same beat,
                // and stopping here left the applause at 0.4 s out of 4.7 s.
                if (EndCounter.Count >= 3)
                {
                    if (_tailStartFrame < 0)
                    {
                        _tailStartFrame = _frame;
                        _maxFrames = Math.Max(_maxFrames, _frame + Mathf.CeilToInt(MaxTailSeconds * _fps));
                        Log("level end reached at frame " + _frame +
                            ", recording the outro until the last sound has played (min " +
                            OutroMinSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s, max " +
                            MaxTailSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s)");
                    }
                    else
                    {
                        // Rescanning every frame would walk thousands of cues for nothing; the end
                        // of the last cue only moves when a new sound starts, so 15 frames is plenty.
                        if (_frame - _tailScanFrame >= 15)
                        {
                            _tailScanFrame = _frame;
                            // Live variant: _sfx is only resolved after the last frame, so the
                            // timeline has to be measured from the raw log while capturing.
                            _tailSoundEnd = SfxTimelineEndLive();
                        }

                        double tailSec = (_frame - _tailStartFrame) / (double)_fps;
                        double now = _frame / (double)_fps;
                        if ((tailSec >= OutroMinSeconds && now >= _tailSoundEnd + OutroPad) ||
                            tailSec >= MaxTailSeconds)
                        {
                            Finish("third finish-level event reached (+" +
                                   tailSec.ToString("0.0", CultureInfo.InvariantCulture) +
                                   "s outro, last sound ends at " +
                                   _tailSoundEnd.ToString("0.00", CultureInfo.InvariantCulture) + "s)");
                            break;
                        }
                    }
                }

                bool inTail = _tailStartFrame >= 0;

                if (!inTail && game.gameState == GameState.RankShown)
                {
                    _rankFrames++;
                    if (_rankFrames > Mathf.Max(30, _fps)) { Finish("rank screen reached"); break; }
                }
                else if (!inTail) _rankFrames = 0;

                // End of level: the timeline stops advancing. The threshold has to follow the current
                // tempo - a slow level has bars several seconds long, and a fixed 4s window would cut
                // it off mid-level. Only trusted after the pre-roll so the first frames cannot trigger it.
                scrConductor conductor = scrConductor.instance;
                int bar = conductor != null ? conductor.barNumberMonotonic : -1;
                if (bar == _lastBar) _barStuckFrames++;
                else { _barStuckFrames = 0; _lastBar = bar; }

                float barSeconds = (conductor != null && conductor.barLength > 0.05f) ? conductor.barLength : 4f;
                float stallSeconds = barSeconds * 2f + 2f;
                if (!inTail && _barStuckFrames > Mathf.CeilToInt(stallSeconds * _fps) && _frame > _fps * 8)
                {
                    Finish("level finished (no bar advanced for " + stallSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s)");
                    break;
                }

                if (!inTail && game.paused)
                {
                    _pausedFrames++;
                    if (_pausedFrames > _fps * 10) { Finish("level stayed paused"); break; }
                }
                else if (!inTail) _pausedFrames = 0;

                if (_frame >= _maxFrames) { Finish("frame limit reached"); break; }
            }
        }

        /// <summary>
        /// The only work the capture loop does per frame: fetch a pooled buffer (this blocks while the
        /// encoder is busy - that is the backpressure) and copy the readback into it. Everything that
        /// used to cost hundreds of milliseconds here now happens on FramePipeline's threads.
        /// </summary>
        private void CaptureFrame()
        {
            if (_tex == null || _rt == null || _sink == null) return;
            byte[] buffer = _sink.Rent();
            if (buffer == null) return;

            long t0 = Stopwatch.GetTimestamp();
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = _rt;
            _tex.ReadPixels(new Rect(0f, 0f, _rt.width, _rt.height), 0, 0, false);
            RenderTexture.active = previous;   // no Apply(): the texture is never drawn, that would only
                                               // push 40 MB straight back to the GPU every frame
            _tex.GetRawTextureData<byte>().CopyTo(buffer);
            _pending = buffer;
            _lastReadbackMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }

        /// <summary>
        /// Keeps the game's frame clock glued to the synthetic one.
        ///
        /// This is the fix for "the rows speed up while rendering". Time.captureFramerate is what
        /// makes Time.deltaTime a constant 1/fps, and every tween in the level is driven by it,
        /// while the song position comes from the patched dspTime. Anything the game (or a level
        /// reload) does to reset captureFramerate leaves deltaTime on real time: at 2 captured
        /// frames per second that is half a second of animation per frame, so rows and scroll
        /// effects visibly race ahead of the music. Re-asserting it costs one static write.
        /// </summary>
        private void HoldFrameClock()
        {
            if (Time.captureFramerate != _fps)
            {
                Time.captureFramerate = _fps;
                _clockDriftFixes++;
                if (_clockDriftFixes <= 4)
                    Log("frame clock reset by the game, restored to 1/" + _fps + "s (fix #" + _clockDriftFixes + ")");
            }
            if (Application.targetFrameRate != _fps) Application.targetFrameRate = _fps;
        }

        /// <summary>One diagnostic line per 60 frames plus a few clock probes at the start.</summary>
        private void PerfTick(long frameStart)
        {
            double total = (Stopwatch.GetTimestamp() - frameStart) * 1000.0 / Stopwatch.Frequency;
            _perfReadbackMs += _lastReadbackMs;
            _perfTotalMs += total;
            _perfFrames++;

            if (_frame <= 45 && (_frame % 15) == 0) ProbeClock();

            if (_perfFrames < 60) return;
            double n = _perfFrames;
            double avgTotal = _perfTotalMs / n;
            Log("perf: " + (_perfReadbackMs / n).ToString("0.0", CultureInfo.InvariantCulture) + " ms readback / " +
                avgTotal.ToString("0.0", CultureInfo.InvariantCulture) + " ms per frame = " +
                (avgTotal > 0.01 ? (1000.0 / avgTotal).ToString("0.0", CultureInfo.InvariantCulture) : "?") + " fps" +
                (_clockDriftFixes > 0 ? " (clock fixes: " + _clockDriftFixes + ")" : ""));
            _perfFrames = 0;
            _perfReadbackMs = 0.0;
            _perfTotalMs = 0.0;
        }

        private void ProbeClock()
        {
            try
            {
                scrConductor c = scrConductor.instance;
                Log("probe f=" + _frame +
                    " dt=" + Time.deltaTime.ToString("0.00000", CultureInfo.InvariantCulture) +
                    " time=" + Time.time.ToString("0.000", CultureInfo.InvariantCulture) +
                    " clock=" + RenderClock.Value.ToString("0.000", CultureInfo.InvariantCulture) +
                    " tempo=" + TempoStudioClock().ToString("0.000", CultureInfo.InvariantCulture) +
                    (c != null
                        ? " song=" + c.songFileTimeVisual.ToString("0.000", CultureInfo.InvariantCulture) +
                          " bar=" + c.barNumberMonotonic
                        : " song=?"));
            }
            catch (Exception e) { Log("probe failed: " + e.Message); }
        }

        /// <summary>
        /// Reads TempoStudio.TSUnity's clock through reflection. It is the clock the BPM-synced
        /// sprites use, and it is only correct if it tracks the synthetic render clock (NaN when
        /// the type is not loaded, e.g. before a level is open).
        /// </summary>
        private static double TempoStudioClock()
        {
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                Type ts = null;
                for (int i = 0; i < asms.Length; i++)
                {
                    if (asms[i].GetName().Name != "TempoStudio.Core") continue;
                    ts = asms[i].GetType("TempoStudio.TSUnity");
                    if (ts != null) break;
                }
                if (ts == null) return double.NaN;
                MethodInfo[] ms = ts.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < ms.Length; i++)
                {
                    if (ms[i].Name != "_getclock" || ms[i].GetParameters().Length != 0) continue;
                    object v = ms[i].Invoke(null, null);
                    return v == null ? double.NaN : Convert.ToDouble(v, CultureInfo.InvariantCulture);
                }
            }
            catch { }
            return double.NaN;
        }

        private void CommitFrame()
        {
            if (_pending == null) return;
            _sink.Submit(_pending, _frame);
            _pending = null;
        }

        private void OpenEncoder()
        {
            if (_sink == null || !_sink.Piped) return;
            string exe = ResolveFfmpeg();
            string args = BuildPipeArgs(_rt.width, _rt.height);
            string error = _sink.StartEncoder(exe, args, _folder);
            if (error != null) Log("ffmpeg could not be started: " + error);
            else Log("ffmpeg streaming " + _rt.width + "x" + _rt.height + " rgb24 -> out.mp4");
        }

        private void CaptureTick()
        {
            if (scnEditor.instance == null) Finish("editor closed");
        }

        // ------------------------------------------------------------------ audio
        // The synthetic clock replaces dspTime, so nothing is actually audible while rendering and
        // FMOD cannot be advanced offline. Instead the frame grid is mapped back onto the song file:
        // frame N is at (audioStart + N/fps) seconds inside the track, which makes the encoded
        // soundtrack sample-accurate against the picture. See BuildEncodeArgs().
        private void RecordAudioStart()
        {
            _audioFile = FindSongFile(out _songOffset);
            _audioStart = 0.0;
            double chartTime = 0.0;
            scrConductor conductor = scrConductor.instance;
            if (conductor != null)
            {
                // songFileTimeVisual is the chart position (it already takes the player's visual
                // calibration out), but it does NOT include the PlaySong "offset" - that one is the
                // level's own audio offset, in milliseconds, and it has to be added before the value
                // can be used as a position inside the song file.
                double t = conductor.songFileTimeVisual;
                if (!double.IsNaN(t) && !double.IsInfinity(t) && t > -120.0 && t < 600.0) chartTime = t;
            }
            // songFileTimeVisual = dspTime - calibration_v - startOfSong - headerDS - headerPre.
            // Audio events (and therefore AudioManager._Play) schedule at dsp = S + beat:
            // scrExecuteOnCertainBeat fires at S + beat - latency, then scrConductor.Play adds
            // latency back. Visual events fire at dsp = S + beat + calibration_v instead, so the
            // picture is calibration_v LATER than the sound. A render should line the two up, so
            // the song file mapping omits calibration_v and the sfx cues get it added instead.
            // latency cancels out. PlaySong.offset is already folded into headerDS/headerPre.
            double calibV = DiagFloat("RDCalibration", "calibration_v");
            double headerDS = conductor != null ? DiagField(conductor, "songHeaderLengthDSpeedAdjusted") : 0.0;
            double headerPre = conductor != null ? DiagField(conductor, "songHeaderLengthPrebar") : 0.0;
            _chartAtFrame0 = chartTime;
            _calibVAtFrame0 = calibV;
            _headerAtFrame0 = headerDS + headerPre;
            _audioStart = chartTime + 2.0 * _headerAtFrame0;
            _clockAtFrame0 = RenderClock.Value;

            Log("audio: start=" + _audioStart.ToString("0.000", CultureInfo.InvariantCulture) +
                " (chart=" + chartTime.ToString("0.000", CultureInfo.InvariantCulture) +
                " calibV=" + calibV.ToString("0.000", CultureInfo.InvariantCulture) +
                " headerDS=" + headerDS.ToString("0.000", CultureInfo.InvariantCulture) +
                " headerPre=" + headerPre.ToString("0.000", CultureInfo.InvariantCulture) +
                " songOffset=" + _songOffset.ToString("0.000", CultureInfo.InvariantCulture) + ")" +
                " file=" + (_audioFile == null ? "<none>" : _audioFile));
        }

        /// <summary>The song that plays alongside a custom level lives next to the .rdlevel file.</summary>
        private string FindSongFile(out double songOffset)
        {
            songOffset = 0.0;
            try
            {
                scnEditor ed = scnEditor.instance;
                if (ed == null || string.IsNullOrEmpty(ed.openedFilePath)) return null;
                string dir = Path.GetDirectoryName(ed.openedFilePath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

                scnGame game = scnGame.instance;
                if (game != null && game.currentLevel != null && game.currentLevel.levelEvents != null)
                {
                    foreach (LevelEvent_Base e in game.currentLevel.levelEvents)
                    {
                        LevelEvent_PlaySong play = e as LevelEvent_PlaySong;
                        if (play == null) continue;
                        string name = play.song.filename;
                        if (string.IsNullOrEmpty(name)) continue;
                        songOffset = ToSeconds(play.song.offset);
                        string path = Path.Combine(dir, name);
                        if (File.Exists(path)) return path;
                        path = Path.Combine(dir, Path.GetFileName(name));
                        if (File.Exists(path)) return path;
                        break;
                    }
                }

                // fall back to any audio file sitting next to the level
                string[] exts = new string[] { ".ogg", ".wav", ".mp3" };
                foreach (string f in Directory.GetFiles(dir))
                {
                    string ext = Path.GetExtension(f);
                    for (int i = 0; i < exts.Length; i++)
                    {
                        if (string.Equals(ext, exts[i], StringComparison.OrdinalIgnoreCase)) return f;
                    }
                }
            }
            catch (Exception e) { Log("audio lookup failed: " + e.Message); }
            return null;
        }

        /// <summary>Milliseconds in the level file, seconds everywhere else.</summary>
        private static double ToSeconds(float milliseconds) { return milliseconds / 1000.0; }

        private string LevelDirectory()
        {
            try
            {
                scnEditor ed = scnEditor.instance;
                if (ed == null || string.IsNullOrEmpty(ed.openedFilePath)) return null;
                return Path.GetDirectoryName(ed.openedFilePath);
            }
            catch { return null; }
        }

        /// <summary>
        /// Turns the PlaySound events collected during the render into concrete (file, time-on-video)
        /// pairs. Events whose sound is a built-in game asset cannot be resolved to a file on disk and
        /// are reported instead of silently dropped, so render_info.txt always explains the mix.
        /// </summary>
        private void ResolveSfxCues()
        {
            _sfx.Clear();
            _sfxDropped = 0;
            List<SoundLog.Cue> raw = SoundLog.Snapshot();
            if (raw.Count == 0) return;

            string dir = LevelDirectory();
            int unresolved = 0;
            int builtin = 0;
            int clamped = 0;
            int missing = 0;
            StringBuilder builtinNames = new StringBuilder();

            for (int i = 0; i < raw.Count; i++)
            {
                SoundLog.Cue c = raw[i];
                string path = null;

                // 1. a file next to the .rdlevel (custom sounds win: they are the authored intent)
                if (!string.IsNullOrEmpty(c.name)) path = ResolveSoundFile(dir, c.name);
                if (path == null && c.clip != null)
                    path = ResolveSoundFile(dir, c.clip.name);

                // 2. built-in asset: its PCM from the live clip, or through AudioManager's library
                if (path == null)
                {
                    path = c.clip != null ? SfxBank.FromClip(c.clip) : SfxBank.FromName(c.name);
                    if (path != null) builtin++;
                }
                if (path == null)
                {
                    missing++;
                    if (c.name != null && builtinNames.Length < 120) builtinNames.Append(c.name).Append(' ');
                    unresolved++;
                    continue;
                }

                SfxCue cue = new SfxCue();
                cue.file = path;
                cue.name = !string.IsNullOrEmpty(c.name) ? c.name
                         : (c.clip != null ? c.clip.name : Path.GetFileName(path));
                // Audio cues are scheduled calibration_v earlier than the picture that goes with
                // them (see RecordAudioStart). Delay every cue so the mix lines up with the frames.
                cue.time = c.clock - _clockAtFrame0 + _calibVAtFrame0;
                cue.startSec = c.startSec;
                cue.maxSec = c.maxSec;
                cue.held = c.loop;
                if (cue.time < 0.0)
                {
                    // the sound was scheduled before the first captured frame: drop the part of the
                    // clip that already played instead of moving the whole cue later
                    double late = -cue.time;
                    if (late > 8.0) { clamped++; continue; }
                    cue.startSec += (float)late;
                    // a capped (hold) cue has a fixed end; seeking in must shorten it, not shift it
                    if (cue.maxSec > 0.01f) cue.maxSec = Math.Max(0.02f, cue.maxSec - (float)late);
                    cue.time = 0.0;
                    clamped++;
                }
                cue.gain = Mathf.Clamp(c.volume, 0f, 4f);
                cue.pitch = c.pitch > 0.01f ? Mathf.Clamp(c.pitch, 0.25f, 4f) : 1f;
                cue.pan = Mathf.Clamp(c.pan, -1f, 1f);
                _sfx.Add(cue);

                if (_sfx.Count >= MaxSfx) { _sfxDropped = raw.Count - i - 1; break; }
            }
            if (_sfx.Count > 0) _sfx.Sort(delegate (SfxCue a, SfxCue b) { return a.time.CompareTo(b.time); });
            _sfxUnresolved = unresolved;

            // Report which sounds actually got mixed, most frequent first. This makes it obvious
            // when an editor-only helper (e.g. the metronome) leaked into the render.
            try
            {
                Dictionary<string, int> counts = new Dictionary<string, int>();
                for (int i = 0; i < raw.Count; i++)
                {
                    SoundLog.Cue c = raw[i];
                    string n = !string.IsNullOrEmpty(c.name) ? c.name :
                               (c.clip != null ? c.clip.name : "<unknown>");
                    int v;
                    counts.TryGetValue(n, out v);
                    counts[n] = v + 1;
                }
                List<KeyValuePair<string, int>> top = new List<KeyValuePair<string, int>>(counts);
                top.Sort(delegate (KeyValuePair<string, int> a, KeyValuePair<string, int> b)
                         { return b.Value.CompareTo(a.Value); });
                StringBuilder names = new StringBuilder();
                for (int i = 0; i < top.Count && i < 24; i++)
                    names.Append(top[i].Key).Append('=').Append(top[i].Value).Append(' ');
                Log("sfx names: " + names.ToString().Trim());
            }
            catch { }

            Log("sfx: " + _sfx.Count + " of " + raw.Count + " sound(s) mixed (" + builtin + " from game assets)" +
                (SoundLog.Filtered > 0 ? ", " + SoundLog.Filtered + " editor metronome filtered" : string.Empty) +
                (unresolved > 0 ? ", " + unresolved + " not resolvable" : string.Empty) +
                (clamped > 0 ? ", " + clamped + " before frame 0" : string.Empty) +
                (SoundLog.Holds > 0
                    ? ", " + SoundLog.Holds + " hold(s) recorded (" +
                      SoundLog.HoldSeconds.ToString("0.00", CultureInfo.InvariantCulture) + "s)"
                    : string.Empty) +
                (_sfxDropped > 0 ? ", " + _sfxDropped + " DROPPED (over MaxSfx)" : string.Empty));
            if (_sfxDropped > 0) Log("sfx: too many cues, the tail of the song lost its sounds");
            if (missing > 0) Log("sfx: no pcm for " + builtinNames.ToString().Trim());
        }

        private static string ResolveSoundFile(string dir, string name)
        {
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return null;
            try
            {
                string direct = Path.Combine(dir, name);
                if (File.Exists(direct)) return direct;
                string local = Path.Combine(dir, Path.GetFileName(name));
                if (File.Exists(local)) return local;
                if (Path.GetExtension(name).Length == 0)
                {
                    string[] exts = new string[] { ".ogg", ".wav", ".mp3" };
                    for (int i = 0; i < exts.Length; i++)
                    {
                        if (File.Exists(local + exts[i])) return local + exts[i];
                        if (File.Exists(direct + exts[i])) return direct + exts[i];
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Reports what the encoder actually produced: size, length and the resulting bitrate.
        /// Moving the panel's bitrate slider is otherwise a guessing game - this is the line that
        /// tells you whether 25 Mbps was honoured or ffmpeg overshot.
        /// </summary>
        private void LogOutputSize(string encoderError)
        {
            if (!string.IsNullOrEmpty(encoderError)) return;
            try
            {
                string path = Path.Combine(_folder, "out.mp4");
                if (!File.Exists(path) || _mixFrames <= 0) return;
                double secs = _mixFrames / (double)_fps;
                long bytes = new FileInfo(path).Length;
                double mb = bytes / 1048576.0;
                double mbps = secs > 0.1 ? bytes * 8.0 / secs / 1e6 : 0.0;
                Log("video: " + mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB / " +
                    secs.ToString("0.00", CultureInfo.InvariantCulture) + "s = " +
                    mbps.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps" +
                    (_bitrateKbps > 0
                        ? " (target " + (_bitrateKbps / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps)"
                        : " (CRF " + _crf + ", set a bitrate to cap the size)"));
            }
            catch (Exception e) { Log("video size probe failed: " + e.Message); }
        }

        /// <summary>
        /// Adds the one-shot sounds to the finished mp4. Runs on FramePipeline's finalise thread, i.e.
        /// after out.mp4 is closed and the moov atom exists, so a broken filter here can never damage
        /// the picture - the worst case is that out.mp4 keeps the song-only soundtrack.
        ///
        /// Two stages, because a level easily produces several hundred cues (a hit sound per note,
        /// a beat sound per beat): the cues are first folded into a single stem 128 at a time, and
        /// only the stem is mixed with the song. One ffmpeg input per cue would cap the mix at a few
        /// dozen sounds and make the command line unusable.
        ///
        /// Times are the ones the sounds had on the synthetic clock, converted to seconds after
        /// frame 0, which is exactly where they belong on the video timeline. The player's own audio
        /// latency is deliberately NOT part of this: it compensates a sound card, not a video file.
        /// </summary>
        private void MixdownSfx(string encoderError)
        {
            if (_sfx.Count == 0) return;
            if (!string.IsNullOrEmpty(encoderError))
            {
                Log("sfx: skipped, encoder failed (" + encoderError + ")");
                return;
            }
            if (_mixFrames <= 0) return;
            string outPath = Path.Combine(_folder, "out.mp4");
            if (!File.Exists(outPath)) { Log("sfx: no out.mp4 to mix into"); return; }

            string exe = ResolveFfmpeg();
            if (!FfmpegWorks(exe)) { Log("sfx: skipped, ffmpeg unavailable"); return; }

            double duration = _mixFrames / (double)_fps;
            Log("sfx: mixing " + _sfx.Count + " sound(s) into the soundtrack");
            double soundEnd = LogSfxTimeline(duration);

            // The soundtrack is never shorter than the last sample. Normally the outro already ran
            // far enough and mixLength == duration; if a cue still ends past the picture (a level
            // that stops on a quick finish-level event), the audio wins and the last frame freezes
            // instead of the sound being cut. Wrong-looking video is a smaller sin than missing audio.
            double mixLength = Math.Max(duration, soundEnd + OutroPad);
            if (mixLength > duration + 0.01)
            {
                Log("sfx: last sound ends at " + soundEnd.ToString("0.00", CultureInfo.InvariantCulture) +
                    "s, " + (mixLength - duration).ToString("0.00", CultureInfo.InvariantCulture) +
                    "s past the picture - the audio is kept whole and the last frame holds");
            }

            string stem = BuildSfxStem(exe, mixLength);
            if (stem == null) return;

            string tmpPath = Path.Combine(_folder, "out.sfx.mp4");
            bool hasSong = !string.IsNullOrEmpty(_audioFile) && File.Exists(_audioFile);

            StringBuilder args = new StringBuilder(1024);
            args.Append("-hide_banner -loglevel warning -y -nostdin");
            args.Append(" -i \"").Append(outPath).Append('"');       // 0: picture (+ song)
            args.Append(" -i \"").Append(stem).Append('"');          // 1: one-shot stem

            // amix has no "normalize" option in this build: it divides by the number of inputs, so
            // every branch is scaled by that count first. Both branches are padded with apad so no
            // input ever ends and amix never re-normalises mid-stream.
            StringBuilder graph = new StringBuilder(256);
            int baseInput = 0;
            if (!hasSong)
            {
                args.Append(" -f lavfi -i anullsrc=r=48000:cl=stereo");   // 2: silence under the sfx
                baseInput = 2;
            }
            graph.Append('[').Append(baseInput).Append(":a]aformat=channel_layouts=stereo,apad,volume=2[base]");
            graph.Append(";[1:a]aformat=channel_layouts=stereo,aresample=48000,apad,volume=2[sfx]");
            graph.Append(";[base][sfx]amix=inputs=2[a]");

            args.Append(" -filter_complex \"").Append(graph).Append('"');
            // -t instead of -shortest: the audio graph is infinite (apad), so the length has to come
            // from the picture. -shortest + apad is exactly the combination that never terminates.
            args.Append(" -map 0:v -map \"[a]\" -c:v copy -c:a aac -b:a 192k -t ")
                .Append(mixLength.ToString("0.000", CultureInfo.InvariantCulture))
                .Append(" -movflags +faststart \"").Append(tmpPath).Append('"');

            string tail;
            if (!RunFfmpeg(exe, args.ToString(), 300000, out tail) || !File.Exists(tmpPath))
            {
                Log("sfx: final mix failed " + Trim(tail, 400) + " - keeping the song-only soundtrack");
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                try { if (File.Exists(stem)) File.Delete(stem); } catch { }
                return;
            }

            try
            {
                // Copy over the picture rather than delete+move: on Windows a file that was closed a
                // moment ago can sit in "delete pending" for a few ms, and the Move then fails with
                // "file already exists" - after the original was already gone. Copy(overwrite) has no
                // such window, and if it fails the finished mix is still on disk under its own name.
                File.Copy(tmpPath, outPath, true);
                try { File.Delete(tmpPath); } catch { }
                Log("sfx: mixed into out.mp4 (+" + _sfx.Count + " sounds, " + Path.GetFileName(stem) + ")");
            }
            catch (Exception e)
            {
                Log("sfx: out.mp4 is locked (" + e.Message + ") - the finished mix is " +
                    Path.GetFileName(tmpPath));
            }
        }

        /// <summary>
        /// Length of a cached cue sample in seconds, 0 when the header cannot be read. The sfx cache
        /// is always a plain 44-byte-header PCM wav, so the header is all that is needed.
        /// </summary>
        private double SfxFileSeconds(string path)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            double cached;
            if (_sfxDurCache.TryGetValue(path, out cached)) return cached;

            double secs = 0;
            try
            {
                using (FileStream fs = File.OpenRead(path))
                {
                    byte[] head = new byte[44];
                    if (fs.Read(head, 0, head.Length) >= 44)
                    {
                        int channels = BitConverter.ToInt16(head, 22);
                        int rate = BitConverter.ToInt32(head, 24);
                        int bits = BitConverter.ToInt16(head, 34);
                        int frame = channels * bits / 8;
                        if (frame > 0 && rate > 0) secs = (fs.Length - 44) / (double)(rate * frame);
                    }
                }
            }
            catch { }

            _sfxDurCache[path] = secs;
            return secs;
        }

        /// <summary>
        /// Channel count of a cue sample: 1 mono, 2 stereo, -1 other, 0 unknown.
        ///
        /// The bake cache is a plain 44-byte-header PCM wav (SfxBaker/SfxBank write it), so the
        /// header answers for free. A level can also point a cue straight at a wav/ogg/mp3 in its
        /// own folder; those are asked to ffmpeg once and then cached, because the up-mix has to
        /// know whether the sample is mono.
        /// </summary>
        private int SfxFileChannels(string path, string ffmpeg)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            int cached;
            if (_sfxChanCache.TryGetValue(path, out cached)) return cached;

            int channels = 0;
            try
            {
                using (FileStream fs = File.OpenRead(path))
                {
                    byte[] head = new byte[44];
                    if (fs.Read(head, 0, head.Length) >= 44 &&
                        head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F' &&
                        head[8] == 'W' && head[9] == 'A' && head[10] == 'V' && head[11] == 'E')
                        channels = BitConverter.ToInt16(head, 22);
                }
                if (channels == 0 && !string.IsNullOrEmpty(ffmpeg) && File.Exists(ffmpeg))
                    channels = ProbeChannelsFfmpeg(ffmpeg, path);
            }
            catch { }

            _sfxChanCache[path] = channels;
            return channels;
        }

        /// <summary>Reads the channel layout out of ffmpeg's "Stream ... Audio: ... Hz, mono" line.</summary>
        private int ProbeChannelsFfmpeg(string ffmpeg, string path)
        {
            string tail;
            RunFfmpeg(ffmpeg, "-hide_banner -nostdin -i \"" + path + "\"", 8000, out tail);
            if (string.IsNullOrEmpty(tail)) return 0;
            string[] lines = tail.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.IndexOf("Audio:", StringComparison.Ordinal) < 0) continue;
                int hz = line.IndexOf(" Hz, ", StringComparison.Ordinal);
                if (hz < 0) continue;
                int comma = line.IndexOf(',', hz + 5);
                string layout = (comma > hz ? line.Substring(hz + 5, comma - hz - 5) : line.Substring(hz + 5)).Trim();
                if (layout == "mono") return 1;
                if (layout == "stereo") return 2;
                return -1;
            }
            return 0;
        }

        /// <summary>
        /// A timeline position where the last scheduled cue stops sounding, using the resolved cue
        /// list. Only valid after ResolveSfxCues() (i.e. at mixdown time).
        /// </summary>
        private double SfxTimelineEnd()
        {
            double end = 0;
            for (int i = 0; i < _sfx.Count; i++)
            {
                SfxCue c = _sfx[i];
                double e = c.time + CueSeconds(c.file, c.pitch, c.startSec, c.maxSec, c.held);
                if (e > end) end = e;
            }
            return end;
        }

        /// <summary>
        /// Same measurement taken straight from the raw cue log, so the capture loop can use it.
        ///
        /// This is the piece that was missing: the outro stop condition used to ask _sfx, which is
        /// only filled by ResolveSfxCues() after the final frame, so it always answered 0 and the
        /// render stopped on a fixed timer while a 4.7 s applause sample was still playing. File
        /// lookups are cached by sound name; without the cache this would stat the disk ~6000 times
        /// every 15 frames.
        /// </summary>
        private double SfxTimelineEndLive()
        {
            List<SoundLog.Cue> raw = SoundLog.Snapshot();
            if (raw.Count == 0) return 0;
            string dir = LevelDirectory();
            double end = 0;
            for (int i = 0; i < raw.Count; i++)
            {
                SoundLog.Cue c = raw[i];
                string path = CueFile(c, dir);
                if (path == null) continue;
                double time = c.clock - _clockAtFrame0 + _calibVAtFrame0;
                float startSec = c.startSec;
                if (time < -0.01)
                {
                    startSec += (float)(-time);
                    time = 0.0;
                }
                double e = time + CueSeconds(path, c.pitch, startSec, c.maxSec, c.loop);
                if (e > end) end = e;
            }
            return end;
        }

        /// <summary>
        /// How long a cue will sound: sample length, pitch-shifted, minus the seek-in, capped.
        ///
        /// A cue recorded inside a hold window (loop = true) has a length the game decided, not one
        /// the file limits: the game plays the sample on a looping AudioSource and stops it at
        /// holdEnd. ffmpeg loops it the same way (see BuildSfxStem), so the hold length wins even
        /// when it is longer than the sample - otherwise a 20 s hold on a 9.6 s windup would go
        /// silent halfway through.
        /// </summary>
        private double CueSeconds(string path, float pitch, float startSec, float maxSec, bool loop)
        {
            double len = SfxFileSeconds(path);
            if (len <= 0) return 0;
            if (pitch > 0.05f) len /= pitch;
            if (startSec > 0.01f) len -= startSec;
            if (len < 0) len = 0;
            if (maxSec > 0.01f && (loop || maxSec < len)) len = maxSec;
            return len;
        }

        /// <summary>True when this hold outlasts its sample, i.e. the game loops the sample.</summary>
        private bool NeedsLoop(SfxCue c)
        {
            if (!c.held || c.maxSec <= 0.01f) return false;
            double len = SfxFileSeconds(c.file);
            if (len <= 0) return false;
            if (c.pitch > 0.05f) len /= c.pitch;
            return c.startSec + c.maxSec > len + 0.02;
        }

        /// <summary>Cue -> file on disk, with the same fallbacks ResolveSfxCues uses, memoised by name.</summary>
        private string CueFile(SoundLog.Cue c, string dir)
        {
            string key = (c.name ?? string.Empty) + "\u0001" + (c.clip != null ? c.clip.name : string.Empty);
            string cached;
            if (_cuePathCache.TryGetValue(key, out cached)) return cached;

            string path = null;
            try
            {
                if (!string.IsNullOrEmpty(c.name)) path = ResolveSoundFile(dir, c.name);
                if (path == null && c.clip != null) path = ResolveSoundFile(dir, c.clip.name);
                if (path == null) path = c.clip != null ? SfxBank.FromClip(c.clip) : SfxBank.FromName(c.name);
            }
            catch { path = null; }

            _cuePathCache[key] = path;
            return path;
        }

        /// <summary>
        /// Folds all cues into one 48 kHz stereo wav. Each pass opens every distinct sound file once
        /// and fans it out with asplit, so a level that schedules thousands of one-shots still costs
        /// a handful of decoders rather than one per cue. Returns null (and leaves the picture
        /// untouched) if any pass fails.
        /// </summary>
        private string BuildSfxStem(string exe, double duration)
        {
            const int PerPass = 128;
            string cur = null;
            int pass = 0;

            for (int start = 0; start < _sfx.Count; start += PerPass)
            {
                int count = Math.Min(PerPass, _sfx.Count - start);
                string n = (count + 1).ToString(CultureInfo.InvariantCulture);
                string outPath = Path.Combine(_folder, "sfx_stem_" + pass + ".wav");
                string graphPath = Path.Combine(_folder, "sfx_graph_" + pass + ".txt");

                StringBuilder a = new StringBuilder(1024);
                a.Append("-hide_banner -loglevel warning -y -nostdin");
                if (cur == null) a.Append(" -f lavfi -i anullsrc=r=48000:cl=stereo");
                else a.Append(" -i \"").Append(cur).Append('"');

                // One input per distinct file in this pass: cues that share a sound share the
                // decoded stream. 900 shaker hits must not mean 900 decoders.
                //
                // A hold whose length exceeds its sample is looped by the game, so such an input is
                // opened with -stream_loop -1. Every branch of that input then gets an explicit
                // atrim end, otherwise it would run forever. The pass output is bounded by -t
                // anyway (the pad/amix graph is already unbounded).
                Dictionary<string, bool> loopForFile = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < count; i++)
                {
                    SfxCue c = _sfx[start + i];
                    if (!NeedsLoop(c)) continue;
                    loopForFile[c.file] = true;
                }

                Dictionary<string, int> inputOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                HashSet<int> looped = new HashSet<int>();
                int[] cueInput = new int[count];
                int nextInput = 1;
                for (int i = 0; i < count; i++)
                {
                    string f = _sfx[start + i].file;
                    int idx;
                    if (!inputOf.TryGetValue(f, out idx))
                    {
                        idx = nextInput++;
                        inputOf[f] = idx;
                        bool loopInput = loopForFile.ContainsKey(f);
                        if (loopInput) looped.Add(idx);
                        a.Append(loopInput ? " -stream_loop -1 -i \"" : " -i \"").Append(f).Append('"');
                    }
                    cueInput[i] = idx;
                }
                int[] fanout = new int[nextInput];
                for (int i = 0; i < count; i++) fanout[cueInput[i]]++;
                bool[] monoIn = new bool[nextInput];
                for (int i = 0; i < count; i++)
                    monoIn[cueInput[i]] = SfxFileChannels(_sfx[start + i].file, exe) == 1;

                StringBuilder g = new StringBuilder(65536);
                g.Append("[0:a]aformat=channel_layouts=stereo,aresample=48000,apad,volume=").Append(n).Append("[base]");

                for (int k = 1; k < nextInput; k++)
                {
                    int m = fanout[k];
                    if (m <= 0) continue;
                    g.Append(";[").Append(k).Append(":a]");
                    // aformat's mono -> stereo up-mix is power preserving: each side gets 1/sqrt(2),
                    // i.e. 3 dB down. Unity plays a mono clip straight into both speakers at full
                    // level, and the song (already stereo) passes through aformat untouched, so using
                    // aformat here made every mono sound 3 dB quieter than the game mixes it - that is
                    // the "sfx got quiet" difference. pan duplicates the channel instead, at unity.
                    if (monoIn[k]) g.Append("pan=stereo|c0=c0|c1=c0,aresample=48000");
                    else g.Append("aformat=channel_layouts=stereo,aresample=48000");
                    if (m == 1) g.Append("[f").Append(k).Append(']');
                    else
                    {
                        g.Append(",asplit=").Append(m);
                        for (int j = 0; j < m; j++) g.Append("[f").Append(k).Append('_').Append(j).Append(']');
                    }
                }

                StringBuilder outs = new StringBuilder(count * 6);
                int[] slot = new int[nextInput];
                for (int i = 0; i < count; i++)
                {
                    SfxCue c = _sfx[start + i];
                    int k = cueInput[i];
                    int s = slot[k]++;
                    g.Append(";[f").Append(k);
                    if (fanout[k] > 1) g.Append('_').Append(s);
                    g.Append(']');

                    // Trimming used to be input-side (-ss/-t). With a shared input it has to run
                    // inside the branch, on the source timeline, before the pitch shift.
                    if (c.startSec > 0.005f || c.maxSec > 0.01f || looped.Contains(k))
                    {
                        g.Append("atrim=start=").Append(c.startSec.ToString("0.###", CultureInfo.InvariantCulture));
                        // capped (hold) cues have a fixed end; a looped input needs an end on every
                        // branch, and a normal cue's end is simply its sample length
                        if (c.maxSec > 0.01f)
                            g.Append(":end=").Append((c.startSec + c.maxSec).ToString("0.###", CultureInfo.InvariantCulture));
                        else if (looped.Contains(k))
                            g.Append(":end=").Append((c.startSec + SfxFileSeconds(c.file)).ToString("0.###", CultureInfo.InvariantCulture));
                        g.Append(",asetpts=PTS-STARTPTS");
                    }
                    else g.Append("anull");

                    if (Math.Abs(c.pitch - 1f) > 0.005f)
                    {
                        // already 48 kHz here, so the rate shift only changes pitch/length
                        g.Append(",asetrate=")
                         .Append(((int)Math.Round(48000.0 * c.pitch)).ToString(CultureInfo.InvariantCulture))
                         .Append(",aresample=48000");
                    }
                    if (Math.Abs(c.gain - 1f) > 0.005f)
                        g.Append(",volume=").Append(c.gain.ToString("0.###", CultureInfo.InvariantCulture));
                    if (Math.Abs(c.pan) > 0.005f)
                    {
                        // "--filter_complex" 里的 pan 表达式只接受 "系数*c0" 这种写法，c0*系数 会
                        // 报 "Syntax error near *0.5"（这版 ffmpeg 的表达式解析器如此）。
                        g.Append(",pan=stereo|c0=").Append((1.0 - c.pan).ToString("0.###", CultureInfo.InvariantCulture))
                         .Append("*c0|c1=").Append((1.0 + c.pan).ToString("0.###", CultureInfo.InvariantCulture)).Append("*c1");
                    }
                    int delay = (int)Math.Round(c.time * 1000.0);
                    if (delay > 0) g.Append(",adelay=").Append(delay).Append('|').Append(delay);
                    g.Append(",apad,volume=").Append(n).Append("[s").Append(i).Append(']');
                    outs.Append("[s").Append(i).Append(']');
                }

                g.Append(";[base]").Append(outs).Append("amix=inputs=").Append(n).Append("[a]");

                // A busy pass would blow past the 32k Windows command line, so the graph goes to a
                // script file. Only the -i list stays on the command line and that is short.
                try { File.WriteAllText(graphPath, g.ToString(), new UTF8Encoding(false)); }
                catch (Exception e) { Log("sfx: cannot write filter graph " + e.Message); return null; }

                a.Append(" -filter_complex_script \"").Append(graphPath).Append('"');
                a.Append(" -map \"[a]\" -c:a pcm_s16le -ar 48000 -ac 2 -t ")
                 .Append(duration.ToString("0.000", CultureInfo.InvariantCulture))
                 .Append(" \"").Append(outPath).Append('"');

                string tail;
                if (!RunFfmpeg(exe, a.ToString(), 300000, out tail) || !File.Exists(outPath))
                {
                    Log("sfx: stem pass " + pass + " failed " + Trim(tail, 300));
                    return null;
                }
                try { File.Delete(graphPath); } catch { }
                if (cur != null) { try { File.Delete(cur); } catch { } }
                cur = outPath;
                pass++;
            }
            return cur;
        }

        /// <summary>
        /// Writes the cue list and the biggest holes in it. "A section lost its sounds" is invisible
        /// in a cue count (the tail of the song can be silent because the chart ended, or because the
        /// cues landed somewhere else), so the timeline is dumped instead of guessed at: sfx_cues.csv
        /// holds every cue in video seconds, and the log names the gaps longer than 1.5 s.
        /// </summary>
        private double LogSfxTimeline(double duration)
        {
            try
            {
                StringBuilder csv = new StringBuilder(64 * _sfx.Count);
                csv.AppendLine("time,held/capped,name,file,volume,pitch,pan,start,max");
                for (int i = 0; i < _sfx.Count; i++)
                {
                    SfxCue c = _sfx[i];
                    csv.Append(c.time.ToString("0.000", CultureInfo.InvariantCulture)).Append(',')
                       .Append(c.held ? "held" : (c.maxSec > 0 ? "capped" : "")).Append(',')
                       .Append('"').Append((c.name ?? "").Replace("\"", "'")).Append('"').Append(',')
                       .Append('"').Append(Path.GetFileName(c.file)).Append('"').Append(',')
                       .Append(c.gain.ToString("0.000", CultureInfo.InvariantCulture)).Append(',')
                       .Append(c.pitch.ToString("0.000", CultureInfo.InvariantCulture)).Append(',')
                       .Append(c.pan.ToString("0.000", CultureInfo.InvariantCulture)).Append(',')
                       .Append(c.startSec.ToString("0.000", CultureInfo.InvariantCulture)).Append(',')
                       .Append(c.maxSec.ToString("0.000", CultureInfo.InvariantCulture));
                    csv.AppendLine();
                }
                File.WriteAllText(Path.Combine(_folder, "sfx_cues.csv"), csv.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e) { Log("sfx: cue dump failed " + e.Message); }

            if (_sfx.Count == 0) return 0;
            double first = _sfx[0].time;
            double last = _sfx[_sfx.Count - 1].time;
            int beyond = 0;
            int clipped = 0;         // cues whose sound would still be playing past the picture
            int capped = 0;          // loop samples cut by the name-based fallback
            int held = 0;            // loop samples cut at their real hold length
            int looped = 0;          // holds longer than their sample: ffmpeg repeats the sample
            double soundEnd = 0;
            List<KeyValuePair<double, double>> holes = new List<KeyValuePair<double, double>>();
            for (int i = 0; i < _sfx.Count; i++)
            {
                SfxCue c = _sfx[i];
                double end = c.time + CueSeconds(c.file, c.pitch, c.startSec, c.maxSec, c.held);
                if (end > soundEnd) soundEnd = end;
                if (end > duration + 0.01) clipped++;
                if (c.held) { held++; if (NeedsLoop(c)) looped++; }
                else if (c.maxSec > 0.01f) capped++;
                if (i == 0) continue;
                double gap = c.time - _sfx[i - 1].time;
                if (gap > 1.5) holes.Add(new KeyValuePair<double, double>(_sfx[i - 1].time, gap));
                if (c.time > duration) beyond++;
            }
            holes.Sort(delegate (KeyValuePair<double, double> a, KeyValuePair<double, double> b)
                       { return b.Value.CompareTo(a.Value); });

            StringBuilder sb = new StringBuilder(160);
            sb.Append("sfx: cues ")
              .Append(first.ToString("0.0", CultureInfo.InvariantCulture)).Append('s')
              .Append(" .. ").Append(last.ToString("0.0", CultureInfo.InvariantCulture)).Append('s')
              .Append(", last sample ends ")
              .Append(soundEnd.ToString("0.00", CultureInfo.InvariantCulture)).Append("s")
              .Append(", video ").Append(duration.ToString("0.0", CultureInfo.InvariantCulture)).Append('s');
            if (beyond > 0) sb.Append(", ").Append(beyond).Append(" cue(s) start after the video ends");
            if (clipped > 0) sb.Append(", ").Append(clipped).Append(" cue(s) run past the picture");
            if (held > 0)
                sb.Append(", ").Append(held).Append(" hold sample(s) at their real length (")
                  .Append(SoundLog.Holds).Append(" hold(s), ")
                  .Append(SoundLog.HoldSeconds.ToString("0.00", CultureInfo.InvariantCulture)).Append("s total)");
            if (looped > 0) sb.Append(", ").Append(looped).Append(" repeated because the hold outlasts the sample");
            if (capped > 0) sb.Append(", ").Append(capped).Append(" loop sample(s) capped by name guess");
            if (holes.Count > 0)
            {
                sb.Append(", holes>");
                int shown = Math.Min(6, holes.Count);
                for (int i = 0; i < shown; i++)
                {
                    sb.Append(' ').Append(holes[i].Key.ToString("0.0", CultureInfo.InvariantCulture))
                      .Append('+').Append(holes[i].Value.ToString("0.0", CultureInfo.InvariantCulture));
                }
                if (holes.Count > shown) sb.Append(" (+").Append(holes.Count - shown).Append(" more)");
            }
            Log(sb.ToString());

            // The outro is exactly where "a stretch lost its sounds" keeps showing up, so name the
            // cues that were scheduled there instead of only counting them.
            try
            {
                StringBuilder tail = new StringBuilder();
                int shown = 0;
                for (int i = _sfx.Count - 1; i >= 0 && shown < 14; i--)
                {
                    if (_sfx[i].time < duration - 15.0) break;
                    tail.Insert(0, _sfx[i].time.ToString("0.0", CultureInfo.InvariantCulture) + "s " +
                                   Path.GetFileNameWithoutExtension(_sfx[i].name ?? "") + "  ");
                    shown++;
                }
                if (shown > 0) Log("sfx: last 15s -> " + tail.ToString().Trim());
            }
            catch { }

            return soundEnd;
        }

        private bool RunFfmpeg(string exe, string args, int timeoutMs, out string tail)
        {
            tail = string.Empty;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.WorkingDirectory = _folder;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    StringBuilder err = new StringBuilder();
                    p.ErrorDataReceived += delegate (object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        lock (err)
                        {
                            err.AppendLine(e.Data);
                            if (err.Length > 8000) err.Remove(0, err.Length - 8000);
                        }
                    };
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        tail = "timed out after " + timeoutMs + " ms";
                        return false;
                    }
                    lock (err) { tail = err.ToString(); }
                    return p.ExitCode == 0;
                }
            }
            catch (Exception e)
            {
                tail = e.Message;
                return false;
            }
        }

        private static string Trim(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= max ? s : s.Substring(s.Length - max);
        }

        private string MakeOutputFolder()
        {
            string levelName = "level";
            scnGame game = scnGame.instance;
            if (game != null && !string.IsNullOrEmpty(game.levelIdentifier)) levelName = game.levelIdentifier;
            else
            {
                // When the level is driven from the editor the identifier can still be blank,
                // but the editor always knows which file it has open.
                try
                {
                    scnEditor ed = scnEditor.instance;
                    if (ed != null && !string.IsNullOrEmpty(ed.openedFilePath))
                    {
                        levelName = Path.GetFileNameWithoutExtension(ed.openedFilePath);
                    }
                }
                catch { }
            }
            levelName = Sanitize(levelName);
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Rhythm Doctor", "DetRender");
            return Path.Combine(root, levelName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
        }

        private static string Sanitize(string name)
        {
            char[] bad = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                sb.Append(Array.IndexOf(bad, c) >= 0 ? '_' : c);
            }
            string result = sb.ToString().Trim();
            return result.Length == 0 ? "level" : result;
        }

        private void Finish(string reason)
        {
            if (_phase == Phase.Idle || _phase == Phase.Finalizing) return;
            bool wasCapturing = _phase == Phase.Capturing;
            // Stay in Finalizing until the encoder thread reports completion: ffmpeg still has to
            // flush the pipe, write the moov atom and mix the sfx stems, which can take a while.
            _phase = Phase.Finalizing;
            _status = reason;
            StopAllCoroutines();
            EndCounter.Disarm();

            // Hand the pipeline over and let it drain on its own thread: joining the workers and
            // waiting for ffmpeg to write the moov atom can take seconds, and the editor's frame
            // loop must not be frozen for that.
            FramePipeline sink = _sink;
            _sink = null;
            _pending = null;
            SoundLog.End();
            _mixFrames = _frame;
            ResolveSfxCues();               // the full list is only known once the last frame is in
            if (sink != null)
            {
                sink.Close("capture", Log, delegate (string err)
                {
                    try
                    {
                        LogOutputSize(err);
                        MixdownSfx(err);
                    }
                    finally { _finalizeDone = true; }
                });
            }
            else
            {
                _finalizeDone = true;       // nothing was encoding; Update() clears the phase
            }

            Time.captureFramerate = _oldCaptureFramerate;
            QualitySettings.vSyncCount = _oldVSync;
            Application.targetFrameRate = _oldTargetFrameRate;
            AudioListener.volume = _oldVolume;
            DebugSettings.instance.Auto = _oldAuto;
            DebugSettings.instance.PauseOnFocusLost = _oldPauseOnFocusLost;
            Persistence.SetRenderTextureScale(_oldScale);

            if (_tex != null) { UnityEngine.Object.Destroy(_tex); _tex = null; }
            if (_previewRt != null) { UnityEngine.Object.Destroy(_previewRt); _previewRt = null; }
            if (_previewTex != null) { UnityEngine.Object.Destroy(_previewTex); _previewTex = null; }
            lock (_previewLock) { _previewBytes = null; }
            _rt = null;

            // The level's timeline was running on the synthetic clock, so switching straight back to
            // the real audio clock would make every bar number jump. Reload the preview instead and
            // only then release the clock.
            if (wasCapturing && scnEditor.instance != null)
            {
                RenderClock.Freeze(true);
                _unfreezeFrame = Time.frameCount + 5;
                try
                {
                    scnEditor.instance.playAsSoonItReloads = false;
                    scnEditor.instance.ReloadGameScene(false, false);
                }
                catch (Exception e) { Log("reload after render failed: " + e.Message); }
            }
            else
            {
                RenderClock.End();
            }

            WriteReport(reason);
            Log("render finished: " + reason + " frames=" + _frame);

            // Finishing is triggered from the studio window too (cancel / completed), so the game
            // must take the keyboard back at the end just as it does at the start.
            _focusUntil = DateTime.UtcNow.AddSeconds(5);
            WindowFocus.GiveFocusToGame();
        }

        private void WriteReport(string reason)
        {
            try
            {
                if (string.IsNullOrEmpty(_folder)) return;
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("RDDetRender " + Version);
                sb.AppendLine("reason      : " + reason);
                sb.AppendLine("frames      : " + _frame);
                sb.AppendLine("fps         : " + _fps);
                sb.AppendLine("scale       : " + _scale);
                sb.AppendLine("video rate  : " + (_bitrateKbps > 0
                    ? (_bitrateKbps / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps target (ABR)"
                    : "CRF " + _crf + " (no size cap)"));
                sb.AppendLine("mode        : " + _sinkNote);
                sb.AppendLine("speed       : " + _captureFps.ToString("0.0", CultureInfo.InvariantCulture) + " frames/s captured");
                sb.AppendLine("clock calls : " + (RenderClock.Calls - _clockCallsAtStart));
                sb.AppendLine("finishLevel : " + EndCounter.Count);
                sb.AppendLine("audio       : " + (_audioFile == null ? "<none>" : _audioFile));
                sb.AppendLine("audio start : " + _audioStart.ToString("0.000", CultureInfo.InvariantCulture) +
                              "s (chart " + _chartAtFrame0.ToString("0.000", CultureInfo.InvariantCulture) +
                              " + 2*header " + _headerAtFrame0.ToString("0.000", CultureInfo.InvariantCulture) +
                              "; calibV " + _calibVAtFrame0.ToString("0.000", CultureInfo.InvariantCulture) +
                              " applied to sfx cues; song offset " + _songOffset.ToString("0.000", CultureInfo.InvariantCulture) +
                              " is already in header)");
                sb.AppendLine("sfx events  : " + _sfx.Count + " mixed, " + _sfxUnresolved + " not found (built-in sounds)" +
                              (_sfxDropped > 0 ? ", " + _sfxDropped + " DROPPED over the cue limit" : string.Empty));
                sb.AppendLine("hold claps  : " + SoundLog.Holds + " interval(s), " +
                              SoundLog.HoldSeconds.ToString("0.00", CultureInfo.InvariantCulture) +
                              "s total (Beat.PlayHeldClapSound hook)");
                sb.AppendLine("finished    : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                sb.AppendLine();

                sb.AppendLine("video       : out.mp4 (encoded straight from the readback, no PNG pass)");
                File.WriteAllText(Path.Combine(_folder, "render_info.txt"), sb.ToString());
            }
            catch (Exception e)
            {
                Log("report failed: " + e);
            }
        }

        /// <summary>
        /// The game process has no useful PATH of its own, so a bundled ffmpeg under
        /// DetRender\tools\ffmpeg is preferred over whatever happens to be on the system PATH.
        /// </summary>
        private static string ResolveFfmpeg()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = new string[]
            {
                Path.Combine(baseDir, "DetRender", "tools", "ffmpeg", "ffmpeg.exe"),
                Path.Combine(baseDir, "DetRender", "tools", "ffmpeg", "bin", "ffmpeg.exe"),
                // macOS / Linux builds of the same layout (install.sh relies on the system binary,
                // but a dropped-in build under DetRender\tools\ffmpeg wins over PATH).
                Path.Combine(baseDir, "DetRender", "tools", "ffmpeg", "ffmpeg"),
                Path.Combine(baseDir, "DetRender", "tools", "ffmpeg", "bin", "ffmpeg"),
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                try { if (File.Exists(candidates[i])) return candidates[i]; }
                catch { }
            }
            return "ffmpeg";
        }

        /// <summary>
        /// True when the resolved binary actually runs. Starting a render with a broken encoder would
        /// leave us with a folder full of nothing, so the mode is decided up front, not on frame 0.
        /// </summary>
        private static bool FfmpegWorks(string exe)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, "-hide_banner -version");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(8000))
                    {
                        try { p.Kill(); } catch { }
                        return false;
                    }
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        /// <summary>
        /// Arguments for the streaming path: raw RGB24 frames arrive on stdin (bottom-up, as Unity
        /// stores them, hence vflip) and libx264 multiplexes them into out.mp4 while the next frame
        /// is still being rendered.
        /// </summary>
        private string BuildPipeArgs(int width, int height)
        {
            StringBuilder a = new StringBuilder(512);
            a.Append("-hide_banner -loglevel warning -y -nostdin");
            a.Append(" -f rawvideo -pix_fmt rgba");
            a.Append(" -s ").Append(width).Append("x").Append(height);
            a.Append(" -framerate ").Append(_fps);
            a.Append(" -i pipe:0");

            bool hasAudio = !string.IsNullOrEmpty(_audioFile) && File.Exists(_audioFile);
            string video = "[0:v]vflip[v]";
            if (hasAudio)
            {
                string song = "\"" + _audioFile + "\"";
                if (_audioStart >= 0.005)
                {
                    a.Append(" -ss ").Append(_audioStart.ToString("0.000", CultureInfo.InvariantCulture));
                    a.Append(" -i ").Append(song);
                    a.Append(" -filter_complex \"").Append(video).Append(";[1:a]anull[a]\"");
                }
                else if (_audioStart <= -0.005)
                {
                    int delay = (int)Math.Round(-_audioStart * 1000.0);
                    a.Append(" -i ").Append(song);
                    a.Append(" -filter_complex \"").Append(video).Append(";[1:a]adelay=")
                     .Append(delay).Append("|").Append(delay).Append("[a]\"");
                }
                else
                {
                    a.Append(" -i ").Append(song);
                    a.Append(" -filter_complex \"").Append(video).Append(";[1:a]anull[a]\"");
                }
                a.Append(" -map \"[v]\" -map \"[a]\"");
            }
            else
            {
                a.Append(" -filter_complex \"").Append(video).Append("\" -map \"[v]\"");
            }

            a.Append(" -c:v libx264 -preset ").Append(_preset);
            AppendRateControl(a);
            a.Append(" -pix_fmt yuv420p -g ").Append(Mathf.Max(1, _fps * 2));
            if (hasAudio) a.Append(" -c:a aac -b:a 192k -shortest");
            a.Append(" -movflags +faststart out.mp4");
            return a.ToString();
        }

        /// <summary>
        /// Builds the ffmpeg argument list. When a song file was found the soundtrack is rebuilt on the
        /// frame grid instead of being captured: the video is F/fps seconds long and frame 0 sits at
        /// audioStart seconds inside the track, so the audio is seeked there and trimmed to -shortest.
        /// </summary>
        private string BuildEncodeArgs()
        {
            StringBuilder args = new StringBuilder();
            args.Append("-y -framerate ").Append(_fps).Append(" -i frame_%05d.png");

            bool hasAudio = !string.IsNullOrEmpty(_audioFile) && File.Exists(_audioFile);
            if (!hasAudio)
            {
                args.Append(" -c:v libx264 -pix_fmt yuv420p");
                AppendRateControl(args);
                args.Append(" out.mp4");
                return args.ToString();
            }

            string song = "\"" + _audioFile + "\"";
            if (_audioStart >= 0.005)
            {
                // the level starts somewhere in the middle of the track
                args.Append(" -ss ").Append(_audioStart.ToString("0.000", CultureInfo.InvariantCulture));
                args.Append(" -i ").Append(song);
                args.Append(" -map 0:v -map 1:a");
                // No apad: an infinite audio stream makes -shortest hang on the bundled ffmpeg.
            }
            else if (_audioStart <= -0.005)
            {
                // pre-roll before the music starts: pad the front with silence
                int delay = (int)Math.Round(-_audioStart * 1000.0);
                args.Append(" -i ").Append(song);
                args.Append(" -filter_complex \"[1:a]adelay=").Append(delay).Append("|").Append(delay).Append("[a]\"");
                args.Append(" -map 0:v -map \"[a]\"");
            }
            else
            {
                args.Append(" -i ").Append(song);
                args.Append(" -map 0:v -map 1:a");
                // No apad here either - see the note above.
            }

            args.Append(" -c:v libx264 -pix_fmt yuv420p");
            AppendRateControl(args);
            args.Append(" -c:a aac -b:a 192k -shortest out.mp4");
            return args.ToString();
        }

        /// <summary>
        /// Video rate control shared by the streaming and the PNG paths.
        ///
        /// Bitrate 0 means CRF: the encoder spends whatever a frame needs, so at 240 fps a busy
        /// level writes 30 Mbps and up and one 2.5 minute clip lands in the gigabytes. A non-zero
        /// value is an ABR target (maxrate pinned to the same number so a spike cannot overshoot
        /// the file budget); 25 Mbps stays visually lossless at 1080p60 and is generous at 4K.
        /// </summary>
        private void AppendRateControl(StringBuilder a)
        {
            if (_bitrateKbps > 0)
            {
                string k = _bitrateKbps.ToString(CultureInfo.InvariantCulture);
                a.Append(" -b:v ").Append(k).Append("k -maxrate ").Append(k).Append("k -bufsize ")
                 .Append((_bitrateKbps * 2).ToString(CultureInfo.InvariantCulture)).Append('k');
            }
            else
            {
                a.Append(" -crf ").Append(_crf.ToString(CultureInfo.InvariantCulture));
            }
        }

        private void TryEncode(string exe)
        {
            try
            {
                string args = BuildEncodeArgs();
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.WorkingDirectory = _folder;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
                Log("ffmpeg encode started (" + exe + ") " + args);
            }
            catch (Exception e)
            {
                Log("ffmpeg not available (" + e.GetType().Name + "), PNG sequence kept");
            }
        }

        // =====================================================================================
        // config + logging
        // =====================================================================================
        private static string ConfigPath { get { return "DetRender/config.txt"; } }

        private void LoadConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return;
                string[] lines = File.ReadAllLines(ConfigPath);
                string vx = null, vy = null, vw = null, vshow = null;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string val = line.Substring(eq + 1).Trim();
                    int n;
                    if (key == "fps" && int.TryParse(val, out n)) _fps = Mathf.Clamp(n, 1, 480);
                    else if (key == "scale" && int.TryParse(val, out n)) _scale = Mathf.Clamp(n, 0, 16);
                    else if (key == "port" && int.TryParse(val, out n) && n > 1024 && n < 65535) _port = n;
                    else if (key == "dock") _dock = val == "1" || val.ToLowerInvariant() == "true";
                    else if (key == "crf" && int.TryParse(val, out n)) _crf = Mathf.Clamp(n, 0, 51);
                    else if (key == "bitrate" && int.TryParse(val, out n)) _bitrateKbps = Mathf.Clamp(n, 0, 800000);
                    else if (key == "preset" && val.Length > 0) _preset = val.Trim();
                    else if (key == "uix") vx = val;
                    else if (key == "uiy") vy = val;
                    else if (key == "uiw") vw = val;
                    else if (key == "uishow") vshow = val;
                }
                StudioView.LoadConfig(vx ?? "", vy ?? "", vw ?? "", vshow ?? "");
            }
            catch (Exception e) { Log("config read failed: " + e.Message); }
        }

        private void SaveConfig()
        {
            try
            {
                Directory.CreateDirectory("DetRender");
                File.WriteAllText(ConfigPath,
                    "fps=" + _fps + Environment.NewLine +
                    "scale=" + _scale + Environment.NewLine +
                    "autoencode=1" + Environment.NewLine +
                    "dock=" + (_dock ? "1" : "0") + Environment.NewLine +
                    "preset=" + _preset + Environment.NewLine +
                    "crf=" + _crf + Environment.NewLine +
                    "bitrate=" + _bitrateKbps + Environment.NewLine +
                    "port=" + _port + Environment.NewLine +
                    "uix=" + StudioView.ConfigX + Environment.NewLine +
                    "uiy=" + StudioView.ConfigY + Environment.NewLine +
                    "uiw=" + StudioView.ConfigW + Environment.NewLine +
                    "uishow=" + StudioView.ConfigShow + Environment.NewLine);
            }
            catch (Exception e) { Log("config write failed: " + e.Message); }
        }

        private static void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + message;
            Debug.Log("[RDDetRender] " + message);
            try
            {
                Directory.CreateDirectory("DetRender");
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch { }
        }
    }
}
