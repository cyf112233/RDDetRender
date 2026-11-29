// The render console as it appears inside the game.
//
// The UI itself is NOT drawn here. A separate studio process rasterises the real Miuix/Compose tree
// off-screen (see Embedded.kt) and streams RGBA frames over StudioLink. This file owns the four
// things only the game can do:
//   * upload each frame into a Texture2D and blit it inside the game's own back buffer,
//   * give the pointer to Compose by forwarding IMGUI events back over the link,
//   * keep the panel geometry (position, size, visibility) under the game's control,
//   * hide the panel from UnityEngine.Input so dragging a Compose slider never drops a note.
//
// One window, one focus target: the game never loses keyboard focus to a console window.

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace RDDetRender
{
    internal static class StudioView
    {
        public static bool Visible = true;
        public static float PanelX = -1f;       // screen pixels, -1 = "right edge"
        public static float PanelY = 18f;
        public static float PanelW = 380f;

        public static bool WantsMouse { get { return Visible && s_wantsMouse; } }

        public static void Toggle()
        {
            Visible = !Visible;
            if (!Visible) s_wantsMouse = false;
        }

        private static Texture2D _tex;
        private static int _texW, _texH, _lastSeq = -1;
        private static bool s_wantsMouse;
        private static Rect s_lastRect;
        private static int s_buttons;
        private static bool s_hover;

        private static readonly Color Shadow = new Color(0f, 0f, 0f, 0.34f);
        private static readonly Color FrameColor = new Color(0.055f, 0.055f, 0.062f, 1f);
        private static readonly Dictionary<string, Texture2D> s_tex = new Dictionary<string, Texture2D>();

        public static void Tick(DetRenderManager m)
        {
            if (Input.GetKeyDown(KeyCode.F8)) { Toggle(); m.SaveViewConfig(); }

            if (!Visible) { s_wantsMouse = false; return; }
            Vector3 mouse = Input.mousePosition;
            Vector2 p = new Vector2(mouse.x, Screen.height - mouse.y);
            s_hover = s_lastRect.width > 1f && s_lastRect.Contains(p);
            s_wantsMouse = s_hover;
        }

        /// <summary>Upload the newest frame. Main thread only.</summary>
        private static void Upload()
        {
            byte[] px;
            int w, h, seq;
            if (!StudioLink.TakeFrame(out px, out w, out h, out seq)) return;
            if (seq == _lastSeq && _tex != null) return;
            _lastSeq = seq;

            if (_tex == null || _tex.width != w || _tex.height != h)
            {
                if (_tex != null) UnityEngine.Object.Destroy(_tex);
                _tex = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
                _tex.hideFlags = HideFlags.HideAndDontSave;
                _tex.wrapMode = TextureWrapMode.Clamp;
                _tex.filterMode = FilterMode.Bilinear;
                _texW = w;
                _texH = h;
            }
            try
            {
                _tex.LoadRawTextureData(px);
                _tex.Apply(false, false);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[RDDetRender] studio texture upload: " + e.Message);
            }
        }

        private static Texture2D Rounded(Color c, int r)
        {
            string key = ((int)(c.r * 255) << 24 | (int)(c.g * 255) << 16 | (int)(c.b * 255) << 8 | (int)(c.a * 255)).ToString("X8") + ":" + r;
            Texture2D t;
            if (s_tex.TryGetValue(key, out t) && t != null) return t;
            int size = r * 2 + 4;
            t = new Texture2D(size, size, TextureFormat.ARGB32, false);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.wrapMode = TextureWrapMode.Clamp;
            Color[] px = new Color[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float cx = Mathf.Clamp(x + 0.5f, r, size - r);
                    float cy = Mathf.Clamp(y + 0.5f, r, size - r);
                    float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(cx, cy)) - r;
                    px[y * size + x] = new Color(c.r, c.g, c.b, c.a * Mathf.Clamp01(0.5f - d));
                }
            t.SetPixels(px);
            t.Apply(false, false);
            s_tex[key] = t;
            return t;
        }

        private static void Card(Rect r, Color c, int radius)
        {
            GUIStyle st = new GUIStyle();
            st.normal.background = Rounded(c, radius);
            st.border = new RectOffset(radius, radius, radius, radius);
            GUI.Box(r, GUIContent.none, st);
        }

        /// <summary>
        /// Geometry from the width the Compose side asked for, with the aspect ratio of the latest
        /// frame. The strip never deforms: when the game window is short it gets narrower instead.
        /// </summary>
        private static Rect Geometry()
        {
            float aspect = (_texW > 0 && _texH > 0) ? (float)_texH / _texW : 2.22f;
            float w = Mathf.Clamp(PanelW, 300f, Mathf.Max(300f, Screen.width - 24f));
            float h = w * aspect;
            float maxH = Mathf.Max(240f, Screen.height - 36f);
            if (h > maxH) { h = maxH; w = h / aspect; }
            if (PanelX < 0f) PanelX = Mathf.Max(8f, Screen.width - w - 18f);
            PanelX = Mathf.Clamp(PanelX, 0f, Mathf.Max(0f, Screen.width - w));
            PanelY = Mathf.Clamp(PanelY, 0f, Mathf.Max(0f, Screen.height - h));
            return new Rect(PanelX, PanelY, w, h);
        }

        /// <summary>IMGUI event -> Compose pointer event, in rasteriser pixel coordinates.</summary>
        private static void Forward(Event e, Rect r, EventType type)
        {
            if (_texW <= 0 || _texH <= 0) return;
            float x = (e.mousePosition.x - r.x) / Mathf.Max(1f, r.width) * _texW;
            float y = (e.mousePosition.y - r.y) / Mathf.Max(1f, r.height) * _texH;
            if (x < 0f || y < 0f || x > _texW || y > _texH) return;
            int b = e.button < 0 ? s_buttons : (1 << e.button);
            string tag;
            if (type == EventType.MouseDown) { s_buttons |= b; tag = "d"; }
            else if (type == EventType.MouseUp) { s_buttons &= ~b; tag = "u"; }
            else if (type == EventType.ScrollWheel)
            {
                float dy = e.delta.y * 90f;
                StudioLink.Send("w " + x.ToString("0", CultureInfo.InvariantCulture) + " " +
                                y.ToString("0", CultureInfo.InvariantCulture) + " " +
                                dy.ToString("0.###", CultureInfo.InvariantCulture));
                e.Use();
                return;
            }
            else tag = "m";
            StudioLink.Send(tag + " " + x.ToString("0", CultureInfo.InvariantCulture) + " " +
                            y.ToString("0", CultureInfo.InvariantCulture) + " " + b);
            e.Use();
        }

        public static void Draw(DetRenderManager m)
        {
            if (!Visible) return;
            Upload();

            GUI.depth = -1000;   // on top of the editor's own IMGUI
            Rect r = Geometry();
            s_lastRect = r;

            Event e = Event.current;
            if (_tex != null && r.Contains(e.mousePosition))
            {
                if (e.type == EventType.MouseDown || e.type == EventType.MouseUp ||
                    e.type == EventType.MouseDrag || e.type == EventType.MouseMove)
                    Forward(e, r, e.type);
                else if (e.type == EventType.ScrollWheel)
                    Forward(e, r, e.type);
            }
            if (e.type == EventType.MouseUp) s_buttons = 0;

            Card(new Rect(r.x - 5f, r.y - 5f, r.width + 10f, r.height + 10f), Shadow, 22);
            Card(r, FrameColor, 16);
            if (_tex != null)
            {
                GUI.DrawTexture(new Rect(r.x + 1f, r.y + 1f, r.width - 2f, r.height - 2f),
                                _tex, ScaleMode.StretchToFill, false);
            }
        }

        public static void Move(float dx, float dy)
        {
            PanelX += dx;
            PanelY += dy;
        }

        /// <summary>Width change requested by the Compose left-edge grip; keep the old right edge.</summary>
        public static void Resize(float newWidth)
        {
            float right = PanelX + PanelW;
            PanelW = Mathf.Clamp(newWidth, 300f, Mathf.Max(300f, Screen.width - 20f));
            PanelX = Mathf.Clamp(right - PanelW, 0f, Mathf.Max(0f, Screen.width - PanelW));
        }

        public static void LoadConfig(string x, string y, string w, string show)
        {
            float vx, vy, vw;
            if (float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out vx) && vx >= 0f) PanelX = vx;
            if (float.TryParse(y, NumberStyles.Float, CultureInfo.InvariantCulture, out vy) && vy >= 0f) PanelY = vy;
            if (float.TryParse(w, NumberStyles.Float, CultureInfo.InvariantCulture, out vw) && vw >= 300f) PanelW = vw;
            Visible = show != "0";
        }

        public static string ConfigX { get { return PanelX.ToString("0", CultureInfo.InvariantCulture); } }
        public static string ConfigY { get { return PanelY.ToString("0", CultureInfo.InvariantCulture); } }
        public static string ConfigW { get { return PanelW.ToString("0", CultureInfo.InvariantCulture); } }
        public static string ConfigShow { get { return Visible ? "1" : "0"; } }
    }

    /// <summary>
    /// Stand-in for UnityEngine.Input used by the patched game assembly. While the pointer is over
    /// the in-game panel the editor must not see the click. Only Assembly-CSharp call sites are
    /// redirected (see Patcher.PatchInputGuard), so our own calls are unaffected.
    /// </summary>
    public static class InputGuard
    {
        public static bool GetMouseButtonDown(int button)
        {
            return !StudioView.WantsMouse && Input.GetMouseButtonDown(button);
        }

        public static bool GetMouseButton(int button)
        {
            return !StudioView.WantsMouse && Input.GetMouseButton(button);
        }

        public static bool GetMouseButtonUp(int button)
        {
            return !StudioView.WantsMouse && Input.GetMouseButtonUp(button);
        }

        public static Vector2 get_mouseScrollDelta()
        {
            return StudioView.WantsMouse ? Vector2.zero : Input.mouseScrollDelta;
        }
    }
}
