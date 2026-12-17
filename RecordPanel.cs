using System;
using System.Collections.Generic;
using System.Text;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace InGameTranslate
{
    /// <summary>
    /// In-game "translation record" panel, styled after the game's own UI
    /// (dark rounded panel + white pill buttons + star ornaments). Created
    /// procedurally, parented to whatever active Canvas we can find, and
    /// recreated automatically after a scene change.
    /// </summary>
    internal static class RecordPanel
    {
        private static Font _font;
        private static TMP_FontAsset _tmpFont;

        internal static TMP_FontAsset TmpFont { get { return _tmpFont; } }

        /// <summary>Second toolbar button (owned by TranslatePanel): the pill extends to cover it too.</summary>
        internal static RectTransform ExtraLeftButton;

        /// <summary>Extra panel (the Chinese->foreign window) whose area must also block game clicks / camera wheel.</summary>
        internal static RectTransform ExtraBlockRect;

        internal static Transform RecordButton { get { return _embedded != null ? _embedded.transform : null; } }
        private static GameObject _btn, _overlay, _panel, _listContent, _emptyText, _embedded;
        private static bool _visible;
        private static bool _fallbackRemoved;
        private static readonly List<TMP_InputField> _fields = new List<TMP_InputField>();
        private static readonly List<PendingRow> _pending = new List<PendingRow>();

        private sealed class PendingRow
        {
            public GameObject Go;
            public TMP_Text Txt;
            public RectTransform Field;
        }

        private static MelonPreferences_Entry<float> _px, _py;
        private static MelonPreferences_Entry<float> _pillExtra;

        internal static void InitPrefs(MelonPreferences_Category cat)
        {
            try
            {
                _px = cat.CreateEntry("ButtonX", -30f, "Record button X (fixed position)");
                _py = cat.CreateEntry("ButtonY", -28f, "Record button Y (fixed position)");
                _pillExtra = cat.CreateEntry("PillExtraLeft", 48f, "How far to extend the toolbar pill to the left (px)");
                _panelPx = cat.CreateEntry("RecordPanelX", 0f, "Record panel X position");
                _panelPy = cat.CreateEntry("RecordPanelY", 0f, "Record panel Y position");
            }
            catch { }
        }

        private const string ROOT_BTN = "IGT_RecordBtn";

        // The header icon bar (the pill holding the camera / eye buttons). We insert our
        // button before its first native button (the slot the user pointed at).
        internal const string RightMenuPath = "SceneContext/CommonCanvas/UIPartsGroup/Header/P_RoomTopRightMenuObject/Adjust/ViewGroup";

        // ================================================================
        //  font
        // ================================================================

        internal static void FindFont()
        {
            try
            {
                var fonts = Resources.FindObjectsOfTypeAll<Font>();
                if (fonts == null || fonts.Length == 0) return;
                foreach (var f in fonts)
                {
                    string n = f.name.ToLower();
                    if (n.Contains("noto") || n.Contains("cjk") || n.Contains("yahei") || n.Contains("simhei") || n.Contains("msyh"))
                    { _font = f; return; }
                }
                _font = fonts[0];
            }
            catch { }
        }

        internal static void FindTmpFont()
        {
            try
            {
                var texts = Resources.FindObjectsOfTypeAll<TextMeshProUGUI>();
                if (texts == null) return;
                TMP_FontAsset fallback = null;
                foreach (var t in texts)
                {
                    if (t == null) continue;
                    var f = t.font;
                    if (f == null) continue;
                    if (fallback == null) fallback = f;
                    string n = (f.name ?? "").ToLower();
                    if (n.Contains("noto") || n.Contains("cjk") || n.Contains("zh") || n.Contains("ja") || n.Contains("sc") || n.Contains("tc"))
                    { _tmpFont = f; return; }
                }
                _tmpFont = fallback;
            }
            catch { }
        }

        internal static void EnsureTmpFont()
        {
            if (_tmpFont != null) return;
            FindTmpFont();
            if (_tmpFont != null) return;
            try { _tmpFont = TMP_Settings.defaultFontAsset; } catch { }
            if (_tmpFont != null) return;
            try { _tmpFont = Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF"); } catch { }
        }

        internal static Font FNT
        {
            get
            {
                if (_font != null) return _font;
                try { _font = Font.CreateDynamicFontFromOSFont("Microsoft YaHei", 14); } catch { }
                return _font;
            }
        }

        // ================================================================
        //  procedural sprites (rounded rect / pill / circle / 4-point star)
        // ================================================================

        private static readonly Dictionary<string, Sprite> _sprCache = new Dictionary<string, Sprite>();

        internal static Sprite Cached(string key, Func<Sprite> gen)
        {            Sprite s;
            if (_sprCache.TryGetValue(key, out s) && s != null) return s;
            s = gen(); _sprCache[key] = s; return s;
        }

        internal static Sprite GenRect(int w, int h, int r, Color fill, Color? border, int bw)
        {
            float hw = w * 0.5f, hh = h * 0.5f;
            int maxR = (int)Mathf.Min(hw, hh); if (r > maxR) r = maxR;
            float oW = hw - r, oH = hh - r;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color32[w * h];
            Color bd = border.HasValue ? border.Value : fill;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float pxf = x + 0.5f - hw, pyf = y + 0.5f - hh;
                    float qx = Mathf.Max(Mathf.Abs(pxf) - oW, 0f);
                    float qy = Mathf.Max(Mathf.Abs(pyf) - oH, 0f);
                    float sd = Mathf.Sqrt(qx * qx + qy * qy) + Mathf.Min(Mathf.Max(Mathf.Abs(pxf) - oW, Mathf.Abs(pyf) - oH), 0f) - r;
                    float a = Mathf.Clamp01(0.5f - sd);
                    Color c = (border.HasValue && sd >= -bw) ? bd : fill;
                    px[y * w + x] = new Color32((byte)(c.r * 255f), (byte)(c.g * 255f), (byte)(c.b * 255f), (byte)(c.a * a * 255f));
                }
            tex.SetPixels32(px); tex.Apply(false);
            return Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), 1f);
        }

        internal static Sprite GenStar(int size)
        {
            float a = 0.30f;
            var vx = new float[] { 0f, a, 1f, a, 0f, -a, -1f, -a };
            var vy = new float[] { 1f, a, 0f, -a, -1f, -a, 0f, a };
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int hit = 0;
                    for (int sy = 0; sy < 2; sy++)
                        for (int sx = 0; sx < 2; sx++)
                        {
                            float nx = ((x + (sx == 0 ? 0.25f : 0.75f)) / size) * 2f - 1f;
                            float ny = ((y + (sy == 0 ? 0.25f : 0.75f)) / size) * 2f - 1f;
                            if (InPoly(vx, vy, nx, ny)) hit++;
                        }
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(hit * 63.75f));
                }
            tex.SetPixels32(px); tex.Apply(false);
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 1f);
        }

        private static bool InPoly(float[] vx, float[] vy, float x, float y)
        {
            bool ins = false;
            for (int i = 0, j = vx.Length - 1; i < vx.Length; j = i++)
                if ((vy[i] > y) != (vy[j] > y) && x < (vx[j] - vx[i]) * (y - vy[i]) / (vy[j] - vy[i]) + vx[i]) ins = !ins;
            return ins;
        }

        private static Sprite SpPanel() => Cached("panel", () => GenRect(560, 600, 16, new Color(0.045f, 0.06f, 0.085f, 0.95f), new Color(1, 1, 1, 0.14f), 1));
        private static Sprite SpX() => Cached("xb", () => GenRect(30, 30, 7, new Color(1, 1, 1, 0.09f), new Color(1, 1, 1, 0.30f), 1));
        private static Sprite SpPill(int w, int h) => Cached("pill" + w + "x" + h, () => GenRect(w, h, h / 2, new Color(0.96f, 0.96f, 0.97f, 1f), null, 0));
        private static Sprite SpPillDark(int w, int h) => Cached("pdk" + w + "x" + h, () => GenRect(w, h, h / 2, new Color(0.10f, 0.14f, 0.19f, 0.96f), new Color(1f, 1f, 1f, 0.95f), 2));
        private static Sprite SpStar(int s) => Cached("star" + s, () => GenStar(s));
        private static Sprite SpCircle(int d) => Cached("circ" + d, () => GenRect(d, d, d / 2, Color.white, null, 0));

        // ================================================================
        //  lifecycle
        // ================================================================

        internal static void Tick()
        {
            try
            {
                if (!_fallbackRemoved) { _fallbackRemoved = true; DestroyStandaloneButton(); }

                bool embedded = TryEmbed();
                if (embedded && _btn != null) DestroyStandaloneButton();

                Canvas canvas = (embedded && _embedded != null) ? _embedded.GetComponentInParent<Canvas>() : FindCanvas();
                if (canvas == null) return;

                if (_panel == null) CreatePanel(canvas);

                ExtendPill();
                RecheckRows();
                DragPanel();
                if (Translator.Verbose && !_loggedChildren && _embedded != null)
                {
                    _loggedChildren = true;
                    LogHeaderChildren(_embedded.transform.parent);
                }
            }
            catch { }
        }

        private static bool _loggedChildren;

        // ---------- extend the pill background leftwards to cover the record button ----------

        private static RectTransform _bgRt;
        private static bool _pillBaseReady, _bgStretched;
        private static Vector2 _bgBaseSize, _bgBasePos, _bgBaseOffsetMin;
        private static float _bgAnchorMinX;
        private static int _bgLog;

        private static void EnsurePillBase()
        {
            if (_pillBaseReady || _embedded == null) return;
            var par = _embedded.transform.parent;
            if (par == null) return;

            Transform bg = par.Find("BG");
            if (bg == null)
            {
                for (int i = 0; i < par.childCount; i++)
                {
                    var ch = par.GetChild(i);
                    if (ch != null && ch.name.StartsWith("BG", StringComparison.Ordinal)) { bg = ch; break; }
                }
            }
            if (bg == null)
            {
                var g = GameObject.Find(RightMenuPath + "/BG");
                if (g != null) bg = g.transform;
            }
            if (bg == null)
            {
                if (_bgLog++ < 3) MelonLogger.Warning("[InGameTranslate] pill BG not found under '" + par.name + "'");
                return;
            }
            var rt = bg.GetComponent<RectTransform>();
            if (rt == null)
            {
                if (_bgLog++ < 3) MelonLogger.Warning("[InGameTranslate] pill BG has no RectTransform");
                return;
            }
            _bgRt = rt;
            _bgBaseSize = rt.sizeDelta;
            _bgBasePos = rt.anchoredPosition;
            _bgBaseOffsetMin = rt.offsetMin;
            _bgAnchorMinX = rt.anchorMin.x;
            _bgStretched = rt.anchorMin != rt.anchorMax;
            try
            {
                var ble = bg.GetComponent<LayoutElement>();
                if (ble != null) ble.ignoreLayout = true;      // let our rect changes stick
            }
            catch { }
            _pillBaseReady = true;
        }

        internal static void ExtendPill()
        {
            try
            {
                EnsurePillBase();
                if (_bgRt == null || _embedded == null) return;

                var btnRt = _embedded.GetComponent<RectTransform>();
                // NOTE: Transform.parent only hands back the base Transform wrapper (IL2CPP proxies do
                // not expose the concrete type), so cast with TryCast when a RectTransform is needed.
                var par = _embedded.transform.parent;
                var parRt = par != null ? par.TryCast<RectTransform>() : null;
                if (btnRt == null || parRt == null) return;

                // Work entirely in the parent's local space. The old version measured the CURRENT
                // (already extended) bg against the buttons while applying the result against the bg's
                // BASE offsets, i.e. it fed on itself and converged to half the distance needed.
                float pw = parRt.rect.width;
                float origin = parRt.rect.xMin;
                float btnLeft = LeftEdge(btnRt, origin, pw);
                if (ExtraLeftButton != null) btnLeft = Mathf.Min(btnLeft, LeftEdge(ExtraLeftButton, origin, pw));

                float bgBaseLeft = origin + _bgAnchorMinX * pw + _bgBaseOffsetMin.x;
                const float margin = 24f;                 // keep the buttons inside the plate's flat middle
                float extra = _pillExtra != null ? _pillExtra.Value : 0f;
                float d = bgBaseLeft - (btnLeft - margin);
                if (d < extra) d = extra;
                if (d < 8f) d = 8f;
                if (d > 900f) d = 900f;

                if (_bgStretched)
                    _bgRt.offsetMin = new Vector2(_bgBaseOffsetMin.x - d, _bgBaseOffsetMin.y);
                else
                {
                    _bgRt.sizeDelta = new Vector2(_bgBaseSize.x + d, _bgBaseSize.y);
                    _bgRt.anchoredPosition = new Vector2(_bgBasePos.x - d * 0.5f, _bgBasePos.y);
                }

                if (Translator.Verbose && !_pillLogged)
                {
                    _pillLogged = true;
                    MelonLogger.Msg("[InGameTranslate] pill bg extend=" + d.ToString("0.#") + " btnLeft=" + btnLeft.ToString("0.#")
                        + " bgBaseLeft=" + bgBaseLeft.ToString("0.#") + " nowOffMin=" + V2(_bgRt.offsetMin));
                }
            }
            catch (Exception e)
            {
                if (_pillLog++ < 3) MelonLogger.Warning("[InGameTranslate] pill extend failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>Left edge of a child rect, expressed in its parent's local space.</summary>
        private static float LeftEdge(RectTransform rt, float origin, float parentWidth)
        {
            try
            {
                if (Mathf.Abs(rt.anchorMin.x - rt.anchorMax.x) > 0.0001f)      // stretched
                    return origin + rt.anchorMin.x * parentWidth + rt.offsetMin.x;
                return origin + rt.anchorMin.x * parentWidth + rt.anchoredPosition.x - rt.rect.width * rt.pivot.x;
            }
            catch { return origin; }
        }

        private static bool _pillLogged;
        private static int _pillLog;

        private static string V2(Vector2 v) { return "(" + v.x.ToString("0.##") + "," + v.y.ToString("0.##") + ")"; }

        // ---------- shared pointer read: new Input System -> generic Pointer -> legacy Input ----------
        // Reads used to fail silently (Mouse.current null / legacy Input throwing), which is why
        // window dragging did nothing. Now we try three sources and log which one works.

        internal static int ProbeLog;

        internal static bool ReadPointer(out Vector2 screen, out bool down, out bool held, out bool up)
        {
            screen = Vector2.zero; down = held = up = false;
            try
            {
                var m = Mouse.current;
                if (m != null)
                {
                    screen = m.position.ReadValue();
                    down = m.leftButton.wasPressedThisFrame;
                    held = m.leftButton.isPressed;
                    up = m.leftButton.wasReleasedThisFrame;
                    return true;
                }
                if (ProbeLog++ < 5) MelonLogger.Warning("[InGameTranslate] pointer: Mouse.current is null");
            }
            catch (Exception e)
            {
                if (ProbeLog++ < 5) MelonLogger.Warning("[InGameTranslate] pointer: Mouse.current threw " + e.GetType().Name);
            }

            try
            {
                var p = UnityEngine.InputSystem.Pointer.current;
                if (p != null)
                {
                    screen = p.position.ReadValue();
                    down = p.press.wasPressedThisFrame;
                    held = p.press.isPressed;
                    up = p.press.wasReleasedThisFrame;
                    Translator.VMsg("[InGameTranslate] pointer: using Pointer.current");
                    return true;
                }
            }
            catch (Exception e)
            {
                if (ProbeLog++ < 5) MelonLogger.Warning("[InGameTranslate] pointer: Pointer.current threw " + e.GetType().Name);
            }

            try
            {
                screen = Input.mousePosition;
                down = Input.GetMouseButtonDown(0);
                held = Input.GetMouseButton(0);
                up = Input.GetMouseButtonUp(0);
                Translator.VMsg("[InGameTranslate] pointer: using legacy Input");
                return true;
            }
            catch (Exception e)
            {
                if (ProbeLog++ < 5) MelonLogger.Warning("[InGameTranslate] pointer: legacy Input threw " + e.GetType().Name);
            }
            return false;
        }

        // ---------- toolbar button: copy any selected record text (button dragging removed on
        //            user request - the toolbar buttons now stay where they are) ----------

        internal static void DragUpdate()
        {
            try
            {
                if (_embedded == null) return;

                Vector2 screen;
                bool down, held, up;
                if (!ReadPointer(out screen, out down, out held, out up)) return;

                if (up) CopySelectionIfAny();
                try
                {
                    var kb = Keyboard.current;
                    if (kb != null && kb.cKey.wasPressedThisFrame && (kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed))
                        CopySelectionIfAny();
                }
                catch { }
            }
            catch { }
        }

        // ---------- drag the record panel window (anywhere except its text rows) ----------

        private static bool _panelDragging, _panelMayDrag;
        private static Vector2 _panelPressScreen, _panelPressPos;
        private static MelonPreferences_Entry<float> _panelPx, _panelPy;

        internal static void DragPanel()
        {
            try
            {
                if (_panel == null || !_panel.activeInHierarchy) return;
                var pr = _panel.GetComponent<RectTransform>();
                var parent = pr != null && pr.parent != null ? pr.parent.TryCast<RectTransform>() : null;
                if (pr == null || parent == null) return;

                Vector2 screen;
                bool down, held, up;
                if (!ReadPointer(out screen, out down, out held, out up)) return;

                if (down && RectTransformUtility.RectangleContainsScreenPoint(pr, screen, null) && !InsideAnyField(screen))
                {
                    _panelMayDrag = true;
                    _panelPressScreen = screen;
                    _panelPressPos = pr.anchoredPosition;
                }
                if (_panelMayDrag && held)
                {
                    if (!_panelDragging && (screen - _panelPressScreen).sqrMagnitude > 16f)
                        _panelDragging = true;
                    if (_panelDragging)
                    {
                        Vector2 local, localStart;
                        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, screen, null, out local)
                            && RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, _panelPressScreen, null, out localStart))
                            pr.anchoredPosition = _panelPressPos + (local - localStart);
                    }
                }
                if (up)
                {
                    if (_panelDragging)
                    {
                        if (_panelPx != null) _panelPx.Value = pr.anchoredPosition.x;
                        if (_panelPy != null) _panelPy.Value = pr.anchoredPosition.y;
                        MelonPreferences.Save();
                        Translator.VMsg("[InGameTranslate] record panel pos = (" + pr.anchoredPosition.x.ToString("0.#")
                            + "," + pr.anchoredPosition.y.ToString("0.#") + ")");
                    }
                    _panelDragging = false;
                    _panelMayDrag = false;
                }
            }
            catch { }
        }

        private static bool InsideAnyField(Vector2 screen)
        {
            try
            {
                for (int i = 0; i < _fields.Count; i++)
                {
                    var f = _fields[i];
                    if (f == null) continue;
                    var rt = f.GetComponent<RectTransform>();
                    if (rt != null && RectTransformUtility.RectangleContainsScreenPoint(rt, screen, null)) return true;
                }
            }
            catch { }
            return false;
        }

        private static void LogHeaderChildren(Transform parent)
        {
            try
            {
                if (parent == null) return;
                var sb = new StringBuilder();
                for (int i = 0; i < parent.childCount; i++)
                {
                    var ch = parent.GetChild(i);
                    var rr = ch.GetComponent<RectTransform>();
                    sb.Append(i).Append(':').Append(ch.name);
                    if (rr != null) sb.Append('(').Append(rr.sizeDelta.x.ToString("0")).Append('x').Append(rr.sizeDelta.y.ToString("0"))
                                      .Append(")@(").Append(rr.anchoredPosition.x.ToString("0")).Append(',').Append(rr.anchoredPosition.y.ToString("0")).Append(')');
                    sb.Append("  ");
                }
                Translator.VMsg("[InGameTranslate] header children: " + sb);
            }
            catch { }
        }

        // Insert a self-drawn button before the first native button ("P_*") in the header
        // icon bar, so it lands in the left-most slot without displacing BG.
        // 2026-12-01: when ChatLogSaver is installed it owns the record UI (one panel, one hotkey,
        // and its rows already carry the translation we produce). Keeping a second "翻译记录"
        // button made two windows show the same messages, so this one stands down.
        private static bool _peerChecked;
        private static bool _peerPresent;

        internal static bool PeerOwnsRecords()
        {
            if (_peerChecked) return _peerPresent;
            _peerChecked = true;
            try
            {
                var asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    var a = asms[i];
                    if (a == null) continue;
                    if (string.Equals(a.GetName().Name, "ChatLogSaver", StringComparison.Ordinal)) { _peerPresent = true; break; }
                }
            }
            catch { }
            return _peerPresent;
        }

        private static bool TryEmbed()
        {
            if (PeerOwnsRecords()) return true;   // ChatLogSaver draws the button and the panel
            if (_embedded != null) return true;
            try
            {
                var menu = GameObject.Find(RightMenuPath);
                if (menu == null) return false;
                Transform parent = menu.transform;

                var existing = parent.Find("IGT_RecordButton");
                if (existing != null) { _embedded = existing.gameObject; return true; }

                Vector2 size = new Vector2(48f, 48f);
                int insertAt = parent.childCount;
                string templateName = null;
                Vector2 aMin = Vector2.zero, aMax = Vector2.zero, piv = new Vector2(0.5f, 0.5f);
                for (int i = 0; i < parent.childCount; i++)
                {
                    var ch = parent.GetChild(i);
                    if (ch == null) continue;
                    if (ch.name.StartsWith("P_"))
                    {
                        templateName = ch.name;
                        var rr = ch.GetComponent<RectTransform>();
                        if (rr != null)
                        {
                            size = rr.sizeDelta;
                            aMin = rr.anchorMin; aMax = rr.anchorMax; piv = rr.pivot;
                        }
                        insertAt = i;
                        break;
                    }
                }

                // Preferred: clone one of the game's own header buttons (native shell / hit area / hover).
                var clone = NativeToolbar.Clone(parent, templateName, "IGT_RecordButton", "\u7ffb\u8bd1\u8bb0\u5f55  (Ctrl+F12)", new Action(() => Toggle()));
                if (clone != null)
                {
                    var crt = clone.GetComponent<RectTransform>();
                    if (crt == null) crt = clone.AddComponent<RectTransform>();
                    crt.anchorMin = aMin; crt.anchorMax = aMax; crt.pivot = piv; crt.sizeDelta = size;
                    crt.anchoredPosition = new Vector2(_px != null ? _px.Value : -30f, _py != null ? _py.Value : -28f);
                    try { clone.transform.SetSiblingIndex(insertAt); } catch { }
                    NativeToolbar.SetIcon(clone, IconArt.Magnifier != null ? IconArt.Magnifier : SpStar(22));
                    _embedded = clone;
                    _pillBaseReady = false; _bgRt = null;
                    return true;
                }

                var go = new GameObject("IGT_RecordButton");
                go.transform.SetParent(parent, false);
                try { go.transform.SetSiblingIndex(insertAt); } catch { }

                var rt = go.AddComponent<RectTransform>();
                rt.anchorMin = aMin; rt.anchorMax = aMax; rt.pivot = piv; rt.sizeDelta = size;
                float bx = _px != null ? _px.Value : -30f;
                float by = _py != null ? _py.Value : -28f;
                rt.anchoredPosition = new Vector2(bx, by);
                var le = go.AddComponent<LayoutElement>(); le.preferredWidth = size.x; le.preferredHeight = size.y; le.ignoreLayout = true;

                var img = go.AddComponent<Image>();
                img.color = new Color(1, 1, 1, 0.001f);
                img.raycastTarget = true;

                var btn = go.AddComponent<Button>();
                btn.targetGraphic = img;
                btn.onClick.AddListener(new Action(() => Toggle()));

                var ic = new GameObject("IGT_Icon");
                ic.transform.SetParent(go.transform, false);
                var ir = ic.AddComponent<RectTransform>();
                ir.anchorMin = ir.anchorMax = new Vector2(0.5f, 0.5f);
                ir.pivot = new Vector2(0.5f, 0.5f);
                ir.anchoredPosition = Vector2.zero;
                float isz = Mathf.Clamp(Mathf.Min(size.x, size.y) * 0.75f, 12f, 30f);
                ir.sizeDelta = new Vector2(isz, isz);
                var ii = ic.AddComponent<Image>();
                ii.sprite = IconArt.Magnifier != null ? IconArt.Magnifier : SpStar(22);
                ii.color = Color.white; ii.raycastTarget = false;
                ii.preserveAspect = true;

                go.transform.SetAsLastSibling();      // render/raycast on top so it stays clickable & draggable

                try
                {
                    var prt = parent.GetComponent<RectTransform>();
                    if (prt != null) LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
                }
                catch { }

                _embedded = go;
                _pillBaseReady = false; _bgRt = null;
                return true;
            }
            catch { return false; }
        }

        private static void DestroyStandaloneButton()
        {
            if (_btn != null) { try { GameObject.Destroy(_btn); } catch { } _btn = null; }
            var b = GameObject.Find(ROOT_BTN); if (b != null) { try { GameObject.Destroy(b); } catch { } }
        }

        internal static Canvas FindCanvas()
        {
            try
            {
                for (int s = 0; s < SceneManager.sceneCount; s++)
                {
                    var sc = SceneManager.GetSceneAt(s);
                    if (!sc.IsValid() || !sc.isLoaded) continue;
                    foreach (GameObject r in sc.GetRootGameObjects())
                    {
                        var cs = r.GetComponentsInChildren<Canvas>(true);
                        if (cs == null) continue;
                        foreach (var c in cs)
                            if (c != null && c.renderMode == RenderMode.ScreenSpaceOverlay && c.gameObject.activeInHierarchy) return c;
                    }
                }
            }
            catch { }
            return null;
        }

        internal static void Toggle() { SetVisible(!_visible); }

        /// <summary>True when the record panel is open and the pointer is over it (game clicks should be blocked).</summary>
        internal static bool IsPanelBlocking()
        {
            // Called from a Harmony prefix on camera input that runs every frame, so cache per frame.
            int frame = Time.frameCount;
            if (frame == _blockFrame) return _blockCached;
            _blockFrame = frame;
            _blockCached = ComputeBlocking();
            return _blockCached;
        }

        private static int _blockFrame = -1;
        private static bool _blockCached;

        private static bool ComputeBlocking()
        {
            try
            {
                Vector2 screen;
                try
                {
                    var m = Mouse.current;
                    screen = m != null ? m.position.ReadValue() : new Vector2(Input.mousePosition.x, Input.mousePosition.y);
                }
                catch { screen = new Vector2(Input.mousePosition.x, Input.mousePosition.y); }

                if (Over(_panel, screen)) return true;
                if (Over(ExtraBlockRect != null ? ExtraBlockRect.gameObject : null, screen)) return true;
                return false;
            }
            catch { return false; }
        }

        private static bool Over(GameObject go, Vector2 screen)
        {
            try
            {
                if (go == null || !go.activeInHierarchy) return false;
                var rt = go.GetComponent<RectTransform>();
                return rt != null && RectTransformUtility.RectangleContainsScreenPoint(rt, screen, null);
            }
            catch { return false; }
        }

        internal static void SetVisible(bool v)
        {
            if (v && PeerOwnsRecords()) return;   // one record window only
            _visible = v;
            if (_overlay != null) _overlay.SetActive(v);
            if (_panel != null) _panel.SetActive(v);
            if (v) Refresh();
        }

        // ================================================================
        // (the standalone bottom-left button was removed - the record button is embedded in the header bar)

        // ================================================================
        //  panel
        // ================================================================

        private static void CreatePanel(Canvas c)
        {
            if (_panel != null) return;

            _overlay = new GameObject("IGT_Overlay");
            _overlay.transform.SetParent(c.transform, false);
            var ovR = _overlay.AddComponent<RectTransform>(); ovR.anchorMin = Vector2.zero; ovR.anchorMax = Vector2.one; ovR.offsetMin = ovR.offsetMax = Vector2.zero;
            var ovBg = _overlay.AddComponent<Image>(); ovBg.color = new Color(0, 0, 0, 0.5f);
            var ovBtn = _overlay.AddComponent<Button>(); ovBtn.targetGraphic = ovBg;
            ovBtn.onClick.AddListener(new Action(() => SetVisible(false)));

            _panel = new GameObject("IGT_Panel");
            _panel.transform.SetParent(c.transform, false);
            var pr = _panel.AddComponent<RectTransform>();
            pr.anchorMin = pr.anchorMax = new Vector2(0.5f, 0.5f);
            pr.pivot = new Vector2(0.5f, 0.5f);
            pr.anchoredPosition = new Vector2(_panelPx != null ? _panelPx.Value : 0f, _panelPy != null ? _panelPy.Value : 0f);
            pr.sizeDelta = new Vector2(560, 600);

            var pBg = _panel.AddComponent<Image>();
            pBg.sprite = SpPanel(); pBg.type = Image.Type.Simple;

            var st = new GameObject("St"); st.transform.SetParent(_panel.transform, false);
            var stR = st.AddComponent<RectTransform>(); stR.anchorMin = stR.anchorMax = new Vector2(0, 1); stR.pivot = new Vector2(0, 0.5f); stR.anchoredPosition = new Vector2(16, -24); stR.sizeDelta = new Vector2(15, 15);
            var stI = st.AddComponent<Image>(); stI.sprite = SpStar(15); stI.type = Image.Type.Simple; stI.color = Color.white;

            var tt = new GameObject("Title"); tt.transform.SetParent(_panel.transform, false);
            var ttR = tt.AddComponent<RectTransform>(); ttR.anchorMin = new Vector2(0, 1); ttR.anchorMax = new Vector2(1, 1); ttR.pivot = new Vector2(0, 1); ttR.anchoredPosition = new Vector2(38, -11); ttR.sizeDelta = new Vector2(-90, 34);
            var ttTx = tt.AddComponent<Text>(); ttTx.text = "翻译记录"; ttTx.font = FNT; ttTx.fontSize = 17; ttTx.fontStyle = FontStyle.Normal; ttTx.alignment = TextAnchor.MiddleLeft; ttTx.color = Color.white;

            var xb = new GameObject("X"); xb.transform.SetParent(_panel.transform, false);
            var xbR = xb.AddComponent<RectTransform>(); xbR.anchorMin = xbR.anchorMax = new Vector2(1, 1); xbR.pivot = new Vector2(1, 1); xbR.anchoredPosition = new Vector2(-12, -9); xbR.sizeDelta = new Vector2(30, 30);
            var xBg = xb.AddComponent<Image>(); xBg.sprite = SpX(); xBg.type = Image.Type.Simple;
            var xBt = xb.AddComponent<Button>(); xBt.targetGraphic = xBg;
            xBt.onClick.AddListener(new Action(() => SetVisible(false)));
            var xt = new GameObject("Xt"); xt.transform.SetParent(xb.transform, false);
            var xtR = xt.AddComponent<RectTransform>(); xtR.anchorMin = Vector2.zero; xtR.anchorMax = Vector2.one; xtR.offsetMin = xtR.offsetMax = Vector2.zero;
            var xtTx = xt.AddComponent<Text>(); xtTx.text = "\u00d7"; xtTx.font = FNT; xtTx.fontSize = 17; xtTx.fontStyle = FontStyle.Normal; xtTx.alignment = TextAnchor.MiddleCenter; xtTx.color = Color.white;

            Sep(_panel.transform, 46);

            var so = new GameObject("Scroll"); so.transform.SetParent(_panel.transform, false);
            var soR = so.AddComponent<RectTransform>(); soR.anchorMin = Vector2.zero; soR.anchorMax = Vector2.one; soR.offsetMin = new Vector2(0, 56); soR.offsetMax = new Vector2(0, -52);
            var sr = so.AddComponent<ScrollRect>(); sr.horizontal = false; sr.vertical = true; sr.movementType = ScrollRect.MovementType.Clamped; sr.scrollSensitivity = 30f;

            var vp = new GameObject("VP"); vp.transform.SetParent(so.transform, false);
            var vpR = vp.AddComponent<RectTransform>(); vpR.anchorMin = Vector2.zero; vpR.anchorMax = Vector2.one; vpR.offsetMin = vpR.offsetMax = Vector2.zero;
            vp.AddComponent<Image>().color = new Color(0, 0, 0, 0.01f);
            vp.AddComponent<Mask>().showMaskGraphic = false;
            sr.viewport = vpR;

            var ct = new GameObject("CT"); ct.transform.SetParent(vp.transform, false);
            var ctR = ct.AddComponent<RectTransform>(); ctR.anchorMin = new Vector2(0, 1); ctR.anchorMax = new Vector2(1, 1); ctR.pivot = new Vector2(0.5f, 1); ctR.offsetMin = ctR.offsetMax = Vector2.zero;
            ct.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var lg = ct.AddComponent<VerticalLayoutGroup>(); lg.childForceExpandWidth = true; lg.childForceExpandHeight = false; lg.childControlWidth = true; lg.childControlHeight = true; lg.spacing = 2; lg.padding = new RectOffset(6, 6, 4, 4);
            sr.content = ctR;
            _listContent = ct;

            var sbGo = new GameObject("SB"); sbGo.transform.SetParent(so.transform, false);
            var sbR2 = sbGo.AddComponent<RectTransform>(); sbR2.anchorMin = new Vector2(1, 0); sbR2.anchorMax = Vector2.one; sbR2.offsetMin = new Vector2(-9, 8); sbR2.offsetMax = new Vector2(-3, -8);
            var sb = sbGo.AddComponent<Scrollbar>(); sb.direction = Scrollbar.Direction.BottomToTop;
            var sld = new GameObject("Sliding"); sld.transform.SetParent(sbGo.transform, false);
            var sldR = sld.AddComponent<RectTransform>(); sldR.anchorMin = Vector2.zero; sldR.anchorMax = Vector2.one; sldR.offsetMin = sldR.offsetMax = Vector2.zero;
            var hd = new GameObject("Handle"); hd.transform.SetParent(sld.transform, false);
            var hdR = hd.AddComponent<RectTransform>(); hdR.anchorMin = Vector2.zero; hdR.anchorMax = Vector2.one; hdR.offsetMin = hdR.offsetMax = Vector2.zero;
            var hdI = hd.AddComponent<Image>(); hdI.color = new Color(1, 1, 1, 0.35f);
            sb.handleRect = hdR; sb.targetGraphic = hdI;
            sr.verticalScrollbar = sb; sr.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;

            _emptyText = new GameObject("Empty"); _emptyText.transform.SetParent(ct.transform, false);
            var er = _emptyText.AddComponent<RectTransform>(); er.sizeDelta = new Vector2(0, 40);
            _emptyText.AddComponent<LayoutElement>().preferredHeight = 40;
            var et = _emptyText.AddComponent<Text>(); et.text = "暂无翻译记录"; et.font = FNT; et.fontSize = 13; et.alignment = TextAnchor.MiddleCenter; et.color = new Color(0.62f, 0.64f, 0.68f);

            var cb2 = new GameObject("CloseBtn"); cb2.transform.SetParent(_panel.transform, false);
            var cb2R = cb2.AddComponent<RectTransform>(); cb2R.anchorMin = cb2R.anchorMax = new Vector2(1, 0); cb2R.pivot = new Vector2(1, 0); cb2R.anchoredPosition = new Vector2(-14, 14); cb2R.sizeDelta = new Vector2(110, 36);
            var cb2Bg = cb2.AddComponent<Image>(); cb2Bg.sprite = SpPill(110, 36); cb2Bg.type = Image.Type.Simple;
            var cb2Bt = cb2.AddComponent<Button>(); cb2Bt.targetGraphic = cb2Bg;
            var cbCol = cb2Bt.colors; cbCol.normalColor = Color.white; cbCol.highlightedColor = new Color(0.90f, 0.90f, 0.92f); cbCol.pressedColor = new Color(0.82f, 0.82f, 0.85f); cbCol.fadeDuration = 0.08f; cb2Bt.colors = cbCol;
            cb2Bt.onClick.AddListener(new Action(() => SetVisible(false)));
            StarAt(cb2.transform, new Vector2(16, 18), new Color(0.55f, 0.55f, 0.60f));
            StarAt(cb2.transform, new Vector2(94, 18), new Color(0.55f, 0.55f, 0.60f));
            var cb2Tx = new GameObject("L"); cb2Tx.transform.SetParent(cb2.transform, false);
            var cb2TxR = cb2Tx.AddComponent<RectTransform>(); cb2TxR.anchorMin = Vector2.zero; cb2TxR.anchorMax = Vector2.one; cb2TxR.offsetMin = cb2TxR.offsetMax = Vector2.zero;
            var cb2TxT = cb2Tx.AddComponent<Text>(); cb2TxT.text = "关闭"; cb2TxT.font = FNT; cb2TxT.fontSize = 14; cb2TxT.fontStyle = FontStyle.Normal; cb2TxT.alignment = TextAnchor.MiddleCenter; cb2TxT.color = new Color(0.10f, 0.11f, 0.13f);

            var clr = new GameObject("ClearBtn"); clr.transform.SetParent(_panel.transform, false);
            var clrR = clr.AddComponent<RectTransform>(); clrR.anchorMin = clrR.anchorMax = new Vector2(0, 0); clrR.pivot = new Vector2(0, 0); clrR.anchoredPosition = new Vector2(14, 14); clrR.sizeDelta = new Vector2(112, 36);
            var clrBg = clr.AddComponent<Image>(); clrBg.sprite = SpPillDark(112, 36); clrBg.type = Image.Type.Simple;
            var clrBt = clr.AddComponent<Button>(); clrBt.targetGraphic = clrBg;
            clrBt.onClick.AddListener(new Action(() => { Translator.ClearRecords(); Refresh(); }));
            StarAt(clr.transform, new Vector2(18, 18), Color.white);
            StarAt(clr.transform, new Vector2(94, 18), Color.white);
            var clrTx = new GameObject("L"); clrTx.transform.SetParent(clr.transform, false);
            var clrTxR = clrTx.AddComponent<RectTransform>(); clrTxR.anchorMin = Vector2.zero; clrTxR.anchorMax = Vector2.one; clrTxR.offsetMin = clrTxR.offsetMax = Vector2.zero;
            var clrTxT = clrTx.AddComponent<Text>(); clrTxT.text = "清空"; clrTxT.font = FNT; clrTxT.fontSize = 14; clrTxT.fontStyle = FontStyle.Normal; clrTxT.alignment = TextAnchor.MiddleCenter; clrTxT.color = Color.white;

            var cpAll = new GameObject("CopyAllBtn"); cpAll.transform.SetParent(_panel.transform, false);
            var cpAllR = cpAll.AddComponent<RectTransform>(); cpAllR.anchorMin = cpAllR.anchorMax = new Vector2(0, 0); cpAllR.pivot = new Vector2(0, 0); cpAllR.anchoredPosition = new Vector2(136, 14); cpAllR.sizeDelta = new Vector2(112, 36);
            var cpAllBg = cpAll.AddComponent<Image>(); cpAllBg.sprite = SpPillDark(112, 36); cpAllBg.type = Image.Type.Simple;
            var cpAllBt = cpAll.AddComponent<Button>(); cpAllBt.targetGraphic = cpAllBg;
            cpAllBt.onClick.AddListener(new Action(() => CopyToClipboard(BuildAllText())));
            StarAt(cpAll.transform, new Vector2(18, 18), Color.white);
            StarAt(cpAll.transform, new Vector2(94, 18), Color.white);
            var cpAllTx = new GameObject("L"); cpAllTx.transform.SetParent(cpAll.transform, false);
            var cpAllTxR = cpAllTx.AddComponent<RectTransform>(); cpAllTxR.anchorMin = Vector2.zero; cpAllTxR.anchorMax = Vector2.one; cpAllTxR.offsetMin = cpAllTxR.offsetMax = Vector2.zero;
            var cpAllTxT = cpAllTx.AddComponent<Text>(); cpAllTxT.text = "复制全部"; cpAllTxT.font = FNT; cpAllTxT.fontSize = 13; cpAllTxT.fontStyle = FontStyle.Normal; cpAllTxT.alignment = TextAnchor.MiddleCenter; cpAllTxT.color = Color.white;

            _panel.SetActive(false);
            _overlay.SetActive(false);
        }

        private static void StarAt(Transform p, Vector2 pos, Color col)
        {
            var g = new GameObject("St"); g.transform.SetParent(p, false);
            var r = g.AddComponent<RectTransform>(); r.anchorMin = r.anchorMax = Vector2.zero; r.pivot = new Vector2(0.5f, 0.5f); r.anchoredPosition = pos; r.sizeDelta = new Vector2(10, 10);
            var i = g.AddComponent<Image>(); i.sprite = SpStar(10); i.type = Image.Type.Simple; i.color = col; i.raycastTarget = false;
        }

        private static void Sep(Transform p, float y)
        {
            var s = new GameObject("S"); s.transform.SetParent(p, false);
            var r = s.AddComponent<RectTransform>(); r.anchorMin = new Vector2(0, 1); r.anchorMax = new Vector2(1, 1); r.pivot = new Vector2(0.5f, 1); r.anchoredPosition = new Vector2(0, -y); r.sizeDelta = new Vector2(0, 1);
            s.AddComponent<Image>().color = new Color(1, 1, 1, 0.10f);
        }

        // ================================================================
        //  list
        // ================================================================

        private static void Refresh()
        {
            if (_listContent == null) return;
            _fields.Clear();
            _pending.Clear();
            for (int i = _listContent.transform.childCount - 1; i >= 0; i--)
            {
                var ch = _listContent.transform.GetChild(i);
                if (ch != null && ch.gameObject != _emptyText) GameObject.Destroy(ch.gameObject);
            }

            int n = Translator.RecordCount;
            if (n == 0) { if (_emptyText != null) _emptyText.SetActive(true); return; }
            if (_emptyText != null) _emptyText.SetActive(false);
            for (int i = n - 1; i >= 0; i--) AddItem(Translator.GetRecord(i));
        }

        /// <summary>Re-build the rows if the panel is open (used when records get a late sender,
        /// e.g. when our own profile arrives and fills in earlier rows).</summary>
        internal static void RefreshIfVisible()
        {
            try { if (_visible) Refresh(); } catch { }
        }

        /// <summary>
        /// Rows added this frame are re-measured once on the next frame: TMP occasionally reports
        /// 0 right after the first ForceMeshUpdate (font atlas still warming up), which would
        /// leave the row too short. Keeps the row height glued to the real line count.
        /// </summary>
        private static void RecheckRows()
        {
            if (_pending.Count == 0) return;
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var p = _pending[i];
                _pending.RemoveAt(i);
                try
                {
                    if (p.Go == null || p.Txt == null || p.Field == null) continue;
                    p.Txt.ForceMeshUpdate(true, true);
                    float need = p.Txt.preferredHeight;
                    if (need < 1f) continue;
                    float fieldH = need + 10f;
                    if (Mathf.Abs(fieldH - p.Field.sizeDelta.y) < 1f) continue;

                    p.Field.sizeDelta = new Vector2(p.Field.sizeDelta.x, fieldH);
                    var gr = p.Go.GetComponent<RectTransform>();
                    float h = 6 + NameRowH + 2 + fieldH + 10;
                    if (gr != null) gr.sizeDelta = new Vector2(gr.sizeDelta.x, h);
                    var le = p.Go.GetComponent<LayoutElement>();
                    if (le != null) le.preferredHeight = h;
                    if (Translator.Verbose)
                        Translator.VMsg("[InGameTranslate] row re-measured: " + fieldH.ToString("0.#"));
                }
                catch { }
            }
        }

        private static float SafePrefH(TMP_Text t)
        {
            try { return t != null ? t.preferredHeight : 0f; } catch { return 0f; }
        }

        private const float RowLeft = 54f;      // text starts right of the 34px avatar
        private const float RowTextW = 388f;
        private const float NameRowH = 20f;     // height of the sender-name line

        private static void AddItem(Translator.Rec r)
        {
            if (_listContent == null) return;
            EnsureTmpFont();
            if (_tmpFont == null) { AddItemPlain(r); return; }
            const float textW = RowTextW;

            var go = new GameObject("I"); go.transform.SetParent(_listContent.transform, false);
            var gr = go.AddComponent<RectTransform>();
            gr.anchorMin = new Vector2(0, 1); gr.anchorMax = new Vector2(1, 1); gr.pivot = new Vector2(0.5f, 1);

            AddAvatar(go.transform, ResolveIcon(r));

            // sender name (kept in its original language)
            var nm = new GameObject("N"); nm.transform.SetParent(go.transform, false);
            var nr = nm.AddComponent<RectTransform>();
            nr.anchorMin = new Vector2(0, 1); nr.anchorMax = new Vector2(1, 1); nr.pivot = new Vector2(0, 1);
            nr.anchoredPosition = new Vector2(RowLeft, -6); nr.sizeDelta = new Vector2(-(RowLeft + 76), NameRowH);
            var nmT = nm.AddComponent<Text>();
            nmT.text = string.IsNullOrEmpty(r.SenderName) ? "" : r.SenderName;
            nmT.font = FNT; nmT.fontSize = 14; nmT.fontStyle = FontStyle.Normal;
            nmT.alignment = TextAnchor.MiddleLeft; nmT.color = Color.white; nmT.raycastTarget = false;
            nmT.horizontalOverflow = HorizontalWrapMode.Overflow; nmT.verticalOverflow = VerticalWrapMode.Truncate;

            // Chinese player text is logged as a single line; foreign text shows original + translation.
            string fieldText = r.Engine == "orig" ? r.Source : ("\u300a" + r.Source + "\u300b\n" + r.Target);

            // read-only, selectable text field (the game's own TMP_InputField)
            var fgo = new GameObject("F"); fgo.SetActive(false); fgo.transform.SetParent(go.transform, false);
            var fr = fgo.AddComponent<RectTransform>();
            fr.anchorMin = fr.anchorMax = new Vector2(0, 1); fr.pivot = new Vector2(0, 1);
            fr.anchoredPosition = new Vector2(RowLeft, -(6 + NameRowH + 2)); fr.sizeDelta = new Vector2(textW, 24);
            var hit = fgo.AddComponent<Image>(); hit.color = new Color(1, 1, 1, 0.001f); hit.raycastTarget = true;

            var vp = new GameObject("Viewport"); vp.SetActive(false); vp.transform.SetParent(fgo.transform, false);
            var vpr = vp.AddComponent<RectTransform>();
            vpr.anchorMin = Vector2.zero; vpr.anchorMax = Vector2.one; vpr.pivot = new Vector2(0.5f, 0.5f);
            vpr.offsetMin = new Vector2(2, 2); vpr.offsetMax = new Vector2(-2, -2);

            var tg = new GameObject("Text"); tg.SetActive(false); tg.transform.SetParent(vp.transform, false);
            var tgr = tg.AddComponent<RectTransform>();
            tgr.anchorMin = Vector2.zero; tgr.anchorMax = Vector2.one; tgr.pivot = new Vector2(0.5f, 0.5f);
            tgr.offsetMin = Vector2.zero; tgr.offsetMax = Vector2.zero;
            var txt = tg.AddComponent<TextMeshProUGUI>();
            try
            {
                if (_tmpFont != null)
                {
                    txt.font = _tmpFont;
                    try { if (_tmpFont.material != null) txt.fontSharedMaterial = _tmpFont.material; } catch { }
                }
                txt.fontSize = 13;
                txt.alignment = TextAlignmentOptions.TopLeft;
                txt.color = Color.white;
                txt.richText = false;
                txt.raycastTarget = false;
                txt.enableWordWrapping = true;
                txt.overflowMode = TextOverflowModes.Overflow;
                txt.margin = Vector4.zero;
            }
            catch { }
            tg.SetActive(true);

            var f = fgo.AddComponent<TMP_InputField>();
            try
            {
                f.textViewport = vpr;
                f.textComponent = txt;
                f.targetGraphic = hit;
                f.lineType = TMP_InputField.LineType.MultiLineNewline;
                f.contentType = TMP_InputField.ContentType.Standard;
                f.richText = false;
                f.readOnly = true;
                f.interactable = true;
                f.caretWidth = 1;
                f.selectionColor = new Color(0.184f, 0.435f, 0.83f, 0.85f);
            }
            catch { }
            try { f.SetTextWithoutNotify(fieldText); } catch { }
            vp.SetActive(true);
            fgo.SetActive(true);
            _fields.Add(f);

            // Row height is measured from the REAL rendered text, after the field is active.
            // (Measuring the inactive TMP returned 0, so rows were only ~50px tall and the 4th
            // line of a record overlapped the next record. Fixed 2026-09-29.)
            float fieldH = 40f;
            try
            {
                txt.ForceMeshUpdate(true, true);
                float need = txt.preferredHeight;
                if (need < 1f) need = txt.GetPreferredValues(fieldText, textW - 4f, 0f).y;
                if (need >= 1f) fieldH = need + 10f;
            }
            catch { }
            if (Translator.Verbose)
                Translator.VMsg("[InGameTranslate] row measured: fieldH=" + fieldH.ToString("0.#")
                    + " pref=" + (SafePrefH(txt)).ToString("0.#") + " textW=" + textW.ToString("0.#"));

            fr.sizeDelta = new Vector2(textW, fieldH);

            float h = 6 + NameRowH + 2 + fieldH + 10;
            gr.sizeDelta = new Vector2(0, h);
            go.AddComponent<LayoutElement>().preferredHeight = h;
            _pending.Add(new PendingRow { Go = go, Txt = txt, Field = fr });

            var tag = new GameObject("Tag"); tag.transform.SetParent(go.transform, false);
            var tagR = tag.AddComponent<RectTransform>();
            tagR.anchorMin = tagR.anchorMax = new Vector2(1, 1); tagR.pivot = new Vector2(1, 1);
            tagR.anchoredPosition = new Vector2(-12, -6); tagR.sizeDelta = new Vector2(64, 18);
            var tagT = tag.AddComponent<Text>(); tagT.text = EngineLabel(r.Engine) + " " + r.Time.ToString("HH:mm"); tagT.font = FNT; tagT.fontSize = 11; tagT.fontStyle = FontStyle.Normal; tagT.alignment = TextAnchor.MiddleRight; tagT.color = new Color(0.58f, 0.70f, 0.60f);

            var sp = new GameObject("Sp"); sp.transform.SetParent(go.transform, false);
            var spR = sp.AddComponent<RectTransform>(); spR.anchorMin = new Vector2(0, 0); spR.anchorMax = new Vector2(1, 0); spR.pivot = new Vector2(0.5f, 0); spR.anchoredPosition = Vector2.zero; spR.sizeDelta = new Vector2(0, 1);
            sp.AddComponent<Image>().color = new Color(1, 1, 1, 0.14f);
        }

        /// <summary>Avatar sprite for a record: the chat cell's own sprite, else the profile-cache
        /// icon looked up by name (nameplates have no icon of their own).</summary>
        private static Sprite ResolveIcon(Translator.Rec r)
        {
            try
            {
                if (r.SenderIcon != null) return r.SenderIcon;
                if (!string.IsNullOrEmpty(r.SenderName))
                {
                    var s = ProfileCache.GetIconByName(r.SenderName);
                    if (s != null) { r.SenderIcon = s; return s; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>Circular avatar on the left of a row (masked square image, game style).</summary>
        private static void AddAvatar(Transform parent, Sprite icon)
        {
            const float size = 34f;
            var av = new GameObject("A"); av.transform.SetParent(parent, false);
            var ar = av.AddComponent<RectTransform>();
            ar.anchorMin = ar.anchorMax = new Vector2(0, 0.5f); ar.pivot = new Vector2(0, 0.5f);
            ar.anchoredPosition = new Vector2(12, 0); ar.sizeDelta = new Vector2(size, size);
            var avI = av.AddComponent<Image>();
            avI.sprite = SpCircle((int)size); avI.type = Image.Type.Simple;
            av.AddComponent<Mask>().showMaskGraphic = false;
            var avC = new GameObject("C"); avC.transform.SetParent(av.transform, false);
            var avCR = avC.AddComponent<RectTransform>();
            avCR.anchorMin = Vector2.zero; avCR.anchorMax = Vector2.one; avCR.offsetMin = avCR.offsetMax = Vector2.zero;
            var avCI = avC.AddComponent<Image>(); avCI.type = Image.Type.Simple; avCI.preserveAspect = true;
            if (icon != null) { avCI.sprite = icon; avCI.color = Color.white; }
            else avCI.color = new Color(0.16f, 0.24f, 0.35f);
        }

        /// <summary>Fallback row (legacy Text, no selection) used if no TMP font asset is available.</summary>
        private static void AddItemPlain(Translator.Rec r)
        {
            const float textW = RowTextW;
            var go = new GameObject("I"); go.transform.SetParent(_listContent.transform, false);
            var gr = go.AddComponent<RectTransform>();
            gr.anchorMin = new Vector2(0, 1); gr.anchorMax = new Vector2(1, 1); gr.pivot = new Vector2(0.5f, 1);

            AddAvatar(go.transform, ResolveIcon(r));

            var nm = new GameObject("N"); nm.transform.SetParent(go.transform, false);
            var nr = nm.AddComponent<RectTransform>();
            nr.anchorMin = new Vector2(0, 1); nr.anchorMax = new Vector2(1, 1); nr.pivot = new Vector2(0, 1);
            nr.anchoredPosition = new Vector2(RowLeft, -6); nr.sizeDelta = new Vector2(-(RowLeft + 76), NameRowH);
            var nmT = nm.AddComponent<Text>();
            nmT.text = string.IsNullOrEmpty(r.SenderName) ? "" : r.SenderName;
            nmT.font = FNT; nmT.fontSize = 14; nmT.fontStyle = FontStyle.Normal;
            nmT.alignment = TextAnchor.MiddleLeft; nmT.color = Color.white; nmT.raycastTarget = false;
            nmT.horizontalOverflow = HorizontalWrapMode.Overflow; nmT.verticalOverflow = VerticalWrapMode.Truncate;

            bool orig = r.Engine == "orig";
            float top = 6 + NameRowH + 2;

            var src = new GameObject("Src"); src.transform.SetParent(go.transform, false);
            var srcR = src.AddComponent<RectTransform>();
            srcR.anchorMin = srcR.anchorMax = new Vector2(0, 1); srcR.pivot = new Vector2(0, 1);
            srcR.anchoredPosition = new Vector2(RowLeft, -top); srcR.sizeDelta = new Vector2(textW, 20);
            var srcT = src.AddComponent<Text>(); srcT.text = orig ? "" : r.Source; srcT.font = FNT; srcT.fontSize = 13; srcT.fontStyle = FontStyle.Normal; srcT.alignment = TextAnchor.UpperLeft; srcT.color = new Color(0.70f, 0.73f, 0.78f);
            srcT.horizontalOverflow = HorizontalWrapMode.Wrap; srcT.verticalOverflow = VerticalWrapMode.Overflow;
            float srcH = orig ? 0f : Mathf.Max(18f, srcT.preferredHeight);
            srcR.sizeDelta = new Vector2(textW, srcH);

            var tra = new GameObject("Tra"); tra.transform.SetParent(go.transform, false);
            var traR = tra.AddComponent<RectTransform>();
            traR.anchorMin = traR.anchorMax = new Vector2(0, 1); traR.pivot = new Vector2(0, 1);
            traR.anchoredPosition = new Vector2(RowLeft, -(top + srcH + (orig ? 0f : 4f))); traR.sizeDelta = new Vector2(textW, 22);
            var traT = tra.AddComponent<Text>(); traT.text = orig ? r.Source : r.Target; traT.font = FNT; traT.fontSize = 15; traT.fontStyle = FontStyle.Normal; traT.alignment = TextAnchor.UpperLeft; traT.color = Color.white;
            traT.horizontalOverflow = HorizontalWrapMode.Wrap; traT.verticalOverflow = VerticalWrapMode.Overflow;
            float traH = Mathf.Max(20f, traT.preferredHeight);
            traR.sizeDelta = new Vector2(textW, traH);

            float h = top + srcH + (orig ? 0f : 4f) + traH + 12;
            gr.sizeDelta = new Vector2(0, h);
            go.AddComponent<LayoutElement>().preferredHeight = h;

            var tag = new GameObject("Tag"); tag.transform.SetParent(go.transform, false);
            var tagR = tag.AddComponent<RectTransform>();
            tagR.anchorMin = tagR.anchorMax = new Vector2(1, 1); tagR.pivot = new Vector2(1, 1);
            tagR.anchoredPosition = new Vector2(-12, -6); tagR.sizeDelta = new Vector2(64, 18);
            var tagT = tag.AddComponent<Text>(); tagT.text = EngineLabel(r.Engine) + " " + r.Time.ToString("HH:mm"); tagT.font = FNT; tagT.fontSize = 11; tagT.fontStyle = FontStyle.Normal; tagT.alignment = TextAnchor.MiddleRight; tagT.color = new Color(0.58f, 0.70f, 0.60f);

            var sp = new GameObject("Sp"); sp.transform.SetParent(go.transform, false);
            var spR = sp.AddComponent<RectTransform>(); spR.anchorMin = new Vector2(0, 0); spR.anchorMax = new Vector2(1, 0); spR.pivot = new Vector2(0.5f, 0); spR.anchoredPosition = Vector2.zero; spR.sizeDelta = new Vector2(0, 1);
            sp.AddComponent<Image>().color = new Color(1, 1, 1, 0.14f);
        }

        /// <summary>If the record field the user is actually in has a selection, copy it (read-only
        /// text still selectable). Only the focused/selected row is considered: TMP keeps a stale
        /// selection on a deselected field (verified - DeactivateInputField never clears the
        /// caret/select positions), so scanning every field would keep re-copying an old row.</summary>
        private static void CopySelectionIfAny()
        {
            try
            {
                var sel = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
                for (int i = 0; i < _fields.Count; i++)
                {
                    var f = _fields[i];
                    if (f == null) continue;
                    if (!f.isFocused && (sel == null || f.gameObject != sel)) continue;
                    int a = f.selectionAnchorPosition, b = f.selectionFocusPosition;
                    if (a == b) continue;
                    int s = Mathf.Min(a, b), e = Mathf.Max(a, b);
                    string t = f.text;
                    if (!string.IsNullOrEmpty(t) && s >= 0 && e <= t.Length && e > s)
                    {
                        CopyToClipboard(t.Substring(s, e - s));
                        return;
                    }
                }
            }
            catch { }
        }

        private static void CopyToClipboard(string s)
        {
            try { GUIUtility.systemCopyBuffer = s; } catch { }
        }

        private static string BuildAllText()
        {
            var sb = new StringBuilder();
            int n = Translator.RecordCount;
            for (int i = 0; i < n; i++)
            {
                var r = Translator.GetRecord(i);
                if (!string.IsNullOrEmpty(r.SenderName)) sb.Append('[').Append(r.SenderName).Append("] ");
                if (r.Engine == "orig") sb.Append(r.Source).Append("\n\n");
                else sb.Append('\u300a').Append(r.Source).Append('\u300b').Append('\n').Append(r.Target).Append("\n\n");
            }
            return sb.ToString();
        }

        private static string EngineLabel(string engine)
        {
            if (engine == "online") return "\u5728\u7ebf";   // 在线
            if (engine == "dict") return "\u8bcd\u5178";     // 词典
            if (engine == "cache") return "\u7f13\u5b58";    // 缓存
            if (engine == "orig") return "\u539f\u6587";     // 原文
            if (engine == "own") return "\u6211\u7684";      // 我的
            return engine;
        }
    }
}
