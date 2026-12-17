using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Il2CppInterop.Runtime;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatInputFieldObject;

namespace InGameTranslate
{
    /// <summary>
    /// Simple two-pane "input text -> translation" window (Chinese -> JA / EN / KO), opened from a
    /// toolbar button left of the record button.
    ///
    /// Typing: the source field is a real editable field. This game does not hand keyboard/IME
    /// events to runtime-made fields through its input module, so we feed the field ourselves:
    ///   1. drain IMGUI events (Event.PopEvent) - this is also how IME (pinyin) text arrives;
    ///   2. if nothing arrived, read the new Input System keyboard for plain ASCII.
    /// Whatever ends up in the field is translated ~0.7s after you stop typing.
    /// The clipboard button is the always-works fallback.
    /// </summary>
    internal static class TranslatePanel
    {
        private static GameObject _embedded, _panel;
        private static RectTransform _panelRt;
        private static bool _visible;

        /// <summary>Toggle with cfg EnableInputPanel (default on).</summary>
        internal static bool Enabled = true;

        private static readonly string[] LangCodes = { "ja", "en", "ko" };
        private static readonly string[] LangNames = { "\u65e5\u8bed", "\u82f1\u8bed", "\u97e9\u8bed" };  // 日语 / 英语 / 韩语
        private static int _langIndex;
        private static readonly List<GameObject> _langPills = new List<GameObject>();

        private static TMP_InputField _srcField, _dstField;
        private static RectTransform _srcRt, _dstRt;
        private static TMP_Text _srcTxt;
        private static Text _status;

        private static readonly object _lock = new object();
        private static int _job;
        private static bool _donePending;
        private static string _doneResult;
        private static bool _langDirty;

        // source-change -> debounced auto translate
        private static string _lastSrc = "";
        private static bool _srcDirty;
        private static float _srcChangedAt;

        // chat box (fallback input + "read chat box")
        private static Il2CppCommon.Prefabs.CommonInputField.CommonInputFieldBehaviour _chatInput;
        private static string _lastChatText;
        private static float _nextSample;

        // draggable window (EventTrigger based - the old self-computed path fought with it)
        private static bool _dragging;
        private static Vector2 _lastDragPos;
        private static bool _hasLastDragPos;
        private static MelonPreferences_Entry<float> _px, _py, _pw, _ph;
        private static MelonPreferences_Entry<bool> _prefVisible;
        private static MelonPreferences_Entry<float> _btnX, _btnY;
        private static MelonPreferences_Entry<bool> _btnMoved;
        private static bool _btnPlaced;

        private const float MAX_SRC_H = 96f;
        private const float AUTO_DELAY = 0.7f;
        private const float DEF_W = 520f, DEF_H = 468f;
        private const float MIN_W = 400f, MIN_H = 400f, MAX_W = 1400f, MAX_H = 1000f;

        internal static void InitPrefs(MelonPreferences_Category cat)
        {
            try
            {
                _px = cat.CreateEntry("TRPanelX", 0f, "Chinese->foreign panel X position");
                _py = cat.CreateEntry("TRPanelY", 0f, "Chinese->foreign panel Y position");
                _pw = cat.CreateEntry("TRPanelW", DEF_W, "Chinese->foreign panel width");
                _ph = cat.CreateEntry("TRPanelH", DEF_H, "Chinese->foreign panel height");
                _prefVisible = cat.CreateEntry("TRPanelVisible", false, "Keep the Chinese->foreign panel open (persistent window)");
                _btnX = cat.CreateEntry("TRBtnX", -74f, "Toolbar translate button X");
                _btnY = cat.CreateEntry("TRBtnY", -28f, "Toolbar translate button Y");
                _btnMoved = cat.CreateEntry("TRBtnMoved", false, "Toolbar translate button was moved by the user");
            }
            catch { }
        }

        // ================================================================
        //  lifecycle
        // ================================================================

        internal static void Tick()
        {
            try
            {
                if (!Enabled) { RemoveButton(); return; }
                // NOTE: no auto-restore on startup - the panel used to reopen by itself after being
                // left open once (cfg TRPanelVisible). The user wants it to always start closed.
                EmbedButton();
                if (_embedded != null && !_btnPlaced)
                {
                    var brt = _embedded.GetComponent<RectTransform>();
                    if (brt != null) ApplyButtonPos(brt);
                }
                SampleChatBox();
                if (!_visible) return;
                if (_panel == null) CreatePanel(RecordPanel.FindCanvas());
                if (_panel == null) return;
                if (_langDirty)
                {
                    _langDirty = false;
                    BuildLangRow();
                    if (!string.IsNullOrEmpty(_lastSrc)) RunOn(_lastSrc, "\u8f93\u5165\u6846");
                }
                AutoTranslate();
                ApplyResult();
            }
            catch { }
        }

        internal static void Toggle() { if (Enabled) SetVisible(!_visible); }

        internal static void SetVisible(bool v)
        {
            if (!Enabled) v = false;
            _visible = v;
            if (v && _panel == null) CreatePanel(RecordPanel.FindCanvas());
            if (_panel != null) _panel.SetActive(v);
            UpdateButtonIcon();
            if (_prefVisible != null && _prefVisible.Value != v) { _prefVisible.Value = v; MelonPreferences.Save(); }
            if (v)
            {
                FocusSourceField();
                SetStatus("\u76f4\u63a5\u6253\u4e2d\u6587\uff0c\u505c\u624b\u7ea6 0.7 \u79d2\u81ea\u52a8\u7ffb\u8bd1");
                if (string.IsNullOrEmpty(_lastSrc) && !string.IsNullOrEmpty(_lastChatText))
                    SetField(_srcField, _srcRt, _srcTxt, _lastChatText, MAX_SRC_H);
            }
            else { lock (_lock) { _job++; _donePending = false; _doneResult = null; } }
        }

        /// <summary>Destroy the toolbar button if the feature is disabled (idempotent).</summary>
        private static void RemoveButton()
        {
            if (_embedded == null) return;
            try { GameObject.Destroy(_embedded); } catch { }
            _embedded = null;
            RecordPanel.ExtraLeftButton = null;
            SetVisible(false);
        }

        // ================================================================
        //  typing
        // ================================================================
        // The game DOES feed the selected TMP_InputField: TMP_InputField.OnUpdateSelected pops IMGUI
        // events and reads Input.compositionString (verified by disassembly, RVA 0x6EF9F80), and the
        // IME candidate window we saw in game is drawn by TMP itself. So we must NOT insert text
        // ourselves - doing that duplicated every pinyin letter (m_Text + composition display).

        /// <summary>True while the user is typing in our source field (block the game's camera keys).</summary>
        internal static bool IsTyping
        {
            get
            {
                try { return _visible && _srcField != null && _srcField.isFocused; }
                catch { return false; }
            }
        }

        private static void FocusSourceField()
        {
            try
            {
                if (_srcField == null) return;
                var es = EventSystem.current;
                if (es != null) es.SetSelectedGameObject(_srcField.gameObject);
                _srcField.ActivateInputField();
                Translator.VMsg("[InGameTranslate] TR: source field focused=" + (_srcField.isFocused ? "yes" : "no"));
            }
            catch { }
        }

        /// <summary>Translate shortly after typing stops.</summary>
        private static void AutoTranslate()
        {
            try
            {
                if (_srcField == null) return;
                string t = _srcField.text ?? "";
                if (t != _lastSrc)
                {
                    _lastSrc = t;
                    _srcDirty = true;
                    _srcChangedAt = Time.realtimeSinceStartup;
                    return;
                }
                if (_srcDirty && Time.realtimeSinceStartup - _srcChangedAt >= AUTO_DELAY)
                {
                    _srcDirty = false;
                    if (!string.IsNullOrEmpty(_lastSrc)) RunOn(_lastSrc, "\u8f93\u5165\u6846");
                }
            }
            catch { }
        }

        // ================================================================
        //  toolbar button (left of the record button)
        // ================================================================

        private static void EmbedButton()
        {
            if (_embedded != null) return;                       // already added; the user owns its position now
            try
            {
                var menu = GameObject.Find(RecordPanel.RightMenuPath);
                if (menu == null) return;
                Transform parent = menu.transform;

                var existing = parent.Find("IGT_TranslateButton");
                if (existing != null)
                {
                    _embedded = existing.gameObject;
                    RecordPanel.ExtraLeftButton = _embedded.GetComponent<RectTransform>();
                    return;
                }

                Vector2 size = new Vector2(24f, 24f);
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
                        if (rr != null) { size = rr.sizeDelta; aMin = rr.anchorMin; aMax = rr.anchorMax; piv = rr.pivot; }
                        break;
                    }
                }

                // Preferred: clone one of the game's own header buttons (native shell / hit area / hover).
                var clone = NativeToolbar.Clone(parent, templateName, "IGT_TranslateButton", "\u4e2d\u2192\u5916\u7ffb\u8bd1  (Ctrl+F11)", new Action(() => Toggle()));
                if (clone != null)
                {
                    var crt = clone.GetComponent<RectTransform>();
                    if (crt == null) crt = clone.AddComponent<RectTransform>();
                    crt.anchorMin = aMin; crt.anchorMax = aMax; crt.pivot = piv; crt.sizeDelta = size;
                    _embedded = clone;
                    RecordPanel.ExtraLeftButton = crt;
                    if (IconArt.Book != null) UpdateButtonIcon();           // closed / open depending on _visible
                    else NativeToolbar.SetGlyph(clone, "\u6587", 15);        // fallback: 文
                    ApplyButtonPos(crt);
                    Translator.VMsg("[InGameTranslate] TR: toolbar button created");
                    return;
                }

                var go = new GameObject("IGT_TranslateButton");
                go.transform.SetParent(parent, false);
                var rt = go.AddComponent<RectTransform>();
                rt.anchorMin = aMin; rt.anchorMax = aMax; rt.pivot = piv; rt.sizeDelta = size;
                go.AddComponent<LayoutElement>().ignoreLayout = true;

                var img = go.AddComponent<Image>();
                img.color = new Color(1, 1, 1, 0.001f);
                img.raycastTarget = true;

                var btn = go.AddComponent<Button>();
                btn.targetGraphic = img;
                btn.onClick.AddListener(new Action(() => Toggle()));

                var ic = new GameObject("IGT_Icon");
                ic.transform.SetParent(go.transform, false);
                var ir = ic.AddComponent<RectTransform>();
                ir.anchorMin = ir.anchorMax = new Vector2(0.5f, 0.5f); ir.pivot = new Vector2(0.5f, 0.5f);
                ir.anchoredPosition = Vector2.zero;
                ir.sizeDelta = new Vector2(size.x, size.y);
                var bookSprite = IconArt.Book;
                if (bookSprite != null)
                {
                    var bi = ic.AddComponent<Image>();
                    bi.sprite = bookSprite; bi.color = Color.white; bi.raycastTarget = false; bi.preserveAspect = true;
                }
                else
                {
                    var it = ic.AddComponent<TextMeshProUGUI>();
                    var gf = RecordPanel.TmpFont;
                    if (gf != null)
                    {
                        it.font = gf;
                        try { if (gf.material != null) it.fontSharedMaterial = gf.material; } catch { }
                    }
                    it.text = "\u6587";                                   // 文
                    it.fontSize = 15;
                    it.alignment = TextAlignmentOptions.Center;
                    it.color = Color.white;
                    it.raycastTarget = false;
                    it.enableWordWrapping = false;
                }

                go.transform.SetAsLastSibling();
                _embedded = go;
                RecordPanel.ExtraLeftButton = rt;
                ApplyButtonPos(rt);
                Translator.VMsg("[InGameTranslate] TR: toolbar button created");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] TR: create toolbar button failed: " + e.Message);
            }
        }

        /// <summary>Place our button: the user's saved position once they moved it, else next to the record button.</summary>
        private static void ApplyButtonPos(RectTransform rt)
        {
            try
            {
                if (rt == null) return;
                RecordPanel.ExtraLeftButton = rt;
                Vector2 p;
                if (_btnMoved != null && _btnMoved.Value && _btnX != null && _btnY != null)
                {
                    p = new Vector2(_btnX.Value, _btnY.Value);
                    _btnPlaced = true;
                }
                else
                {
                    var rec = RecordPanel.RecordButton;
                    var rr = rec != null ? rec.GetComponent<RectTransform>() : null;
                    if (rr != null)
                    {
                        p = rr.anchoredPosition + new Vector2(-44f, 0f);   // native toolbar buttons sit 44px apart
                        _btnPlaced = true;                                 // stop re-placing once the record button exists
                    }
                    else
                    {
                        p = new Vector2(_btnX != null ? _btnX.Value : -74f, _btnY != null ? _btnY.Value : -28f);
                        _btnPlaced = false;                                // record button not there yet - try again next frame
                    }
                }
                rt.anchoredPosition = p;
            }
            catch { }
        }

        /// <summary>Closed book while the panel is hidden, open book while it is open.</summary>
        private static void UpdateButtonIcon()
        {
            try
            {
                if (_embedded == null) return;
                var sp = _visible ? IconArt.BookOpen : IconArt.Book;
                if (sp == null) sp = IconArt.Book;
                if (sp == null) return;

                var ic = _embedded.transform.Find("IGT_Icon");      // self-drawn fallback keeps its icon on this node
                var img = ic != null ? ic.GetComponent<Image>() : null;
                if (img != null)
                {
                    img.sprite = sp;
                    img.color = Color.white;
                    img.preserveAspect = true;
                    return;
                }
                NativeToolbar.SetIcon(_embedded, sp);               // cloned native button: icon lives on its Button Image
            }
            catch { }
        }

        // ================================================================
        //  panel
        // ================================================================

        private static void CreatePanel(Canvas c)
        {
            if (_panel != null || c == null) return;
            try
            {
                float W = _pw != null ? _pw.Value : DEF_W;
                float H = _ph != null ? _ph.Value : DEF_H;
                float fw = W - 40f;

                _panel = new GameObject("IGT_TRPanel");
                _panel.transform.SetParent(c.transform, false);
                var pr = _panel.AddComponent<RectTransform>();
                _panelRt = pr;
                pr.anchorMin = pr.anchorMax = new Vector2(0.5f, 0.5f);
                pr.pivot = new Vector2(0.5f, 0.5f);
                pr.anchoredPosition = new Vector2(_px != null ? _px.Value : 0f, _py != null ? _py.Value : 0f);
                pr.sizeDelta = new Vector2(W, H);
                var pBg = _panel.AddComponent<Image>();
                // 2026-12-01: the window had no visible background - pBg.sprite came back null and an
                // Image with a null sprite draws nothing. Build the frame with a guaranteed fallback and
                // log which path was taken so a silent null cannot come back.
                Sprite frame = null;
                try { frame = RecordPanel.Cached("tr_panel9", MakePanel9); }
                catch (Exception e1) { MelonLogger.Warning("[InGameTranslate] TR: panel9 failed: " + e1.Message); }
                if (frame == null)
                {
                    try { frame = RecordPanel.Cached("tr_panel_flat", () => RecordPanel.GenRect(64, 64, 16, new Color(0.045f, 0.06f, 0.085f, 0.95f), new Color(1f, 1f, 1f, 0.14f), 2)); }
                    catch (Exception e2) { MelonLogger.Warning("[InGameTranslate] TR: panel flat failed: " + e2.Message); }
                    MelonLogger.Msg("[InGameTranslate] TR: panel bg = " + (frame == null ? "NULL" : "flat fallback"));
                }
                pBg.sprite = frame;
                pBg.type = frame != null && frame.border != Vector4.zero ? Image.Type.Sliced : Image.Type.Simple;
                pBg.color = Color.white;
                pBg.raycastTarget = true;
                RecordPanel.ExtraBlockRect = pr;      // wheel / clicks inside this panel are blocked too

                // Dragging through the UI event system: EventSystem hands us real pointer positions,
                // which is far more reliable than testing screen points against the rect ourselves.
                try
                {
                    var et = _panel.AddComponent<EventTrigger>();
                    AddTrigger(et, EventTriggerType.BeginDrag, OnBeginDragEvt);
                    AddTrigger(et, EventTriggerType.Drag, OnDragEvt);
                    AddTrigger(et, EventTriggerType.EndDrag, OnEndDragEvt);
                    Translator.VMsg("[InGameTranslate] TR: window drag via EventTrigger ready");
                }
                catch (Exception e)
                {
                    MelonLogger.Warning("[InGameTranslate] TR: EventTrigger drag unavailable: " + e.Message);
                }

                var st = Img(_panel.transform, "St", new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 0.5f), new Vector2(16, -24), new Vector2(15, 15),
                    RecordPanel.Cached("tr_star", () => RecordPanel.GenStar(15)), Color.white);
                st.raycastTarget = false;
                Label(_panel.transform, "Title", "\u4e2d \u2192 \u5916", new Vector2(0, 1), new Vector2(1, 1), new Vector2(0, 1),
                    new Vector2(40, -11), new Vector2(-90, 34), 17, Color.white, TextAnchor.MiddleLeft);   // indented so the star no longer sits on the arrow

                // invisible drag strip over the header is no longer needed (whole window drags),
                // but keep the header free of widgets so it stays an obvious place to grab.
                Pill(_panel.transform, "X", "\u00d7", new Vector2(1, 1), new Vector2(1, 1), new Vector2(1, 1),
                    new Vector2(-12, -9), new Vector2(30, 30), false, 15, () => SetVisible(false));

                Sep(_panel.transform, 46);

                // target language
                Label(_panel.transform, "LangLbl", "\u76ee\u6807\u8bed\u8a00", new Vector2(20, -56), new Vector2(200, 20), 13,
                    new Color(0.68f, 0.71f, 0.76f), TextAnchor.MiddleLeft);
                _langRowParent = _panel.transform;
                BuildLangRow();

                // input (editable!)
                Label(_panel.transform, "SrcLbl", "\u8f93\u5165\u6587\u672c\uff08\u70b9\u4e0b\u9762\u76f4\u63a5\u6253\u5b57\uff09",
                    new Vector2(20, -124), new Vector2(380, 20), 13, new Color(0.68f, 0.71f, 0.76f), TextAnchor.MiddleLeft);
                _srcField = MakeField(_panel.transform, "Src", new Vector2(20, -148), new Vector2(fw, 84), true, out _srcRt, out _srcTxt);

                // translation
                Label(_panel.transform, "DstLbl", "\u7ffb\u8bd1", new Vector2(20, -244), new Vector2(200, 20), 13,
                    new Color(0.68f, 0.71f, 0.76f), TextAnchor.MiddleLeft);
                _dstField = MakeField(_panel.transform, "Dst", new Vector2(20, -268), new Vector2(fw, Mathf.Max(60f, H - 330f)), false, out _dstRt, out _);

                _status = Label(_panel.transform, "Status", "", new Vector2(0, 0), new Vector2(0, 0), new Vector2(0, 0),
                    new Vector2(16, 54), new Vector2(400, 18), 12, new Color(0.85f, 0.72f, 0.45f), TextAnchor.MiddleLeft);

                Pill(_panel.transform, "CopyBtn", "\u590d\u5236\u8bd1\u6587", new Vector2(0, 0), new Vector2(0, 0), new Vector2(0, 0),
                    new Vector2(16, 14), new Vector2(120, 34), true, 14, () => CopyOut());
                Pill(_panel.transform, "ClearBtn", "\u6e05\u7a7a", new Vector2(0, 0), new Vector2(0, 0), new Vector2(0, 0),
                    new Vector2(146, 14), new Vector2(96, 34), false, 14, () => ClearAll());
                Pill(_panel.transform, "CloseBtn", "\u5173\u95ed", new Vector2(1, 0), new Vector2(1, 0), new Vector2(1, 0),
                    new Vector2(-34, 14), new Vector2(88, 34), false, 14, () => SetVisible(false));

                // ---- resize handles: right edge / bottom edge / bottom-right grip ----
                MakeResizeHandle("TRRzR", 1, new Vector2(1, 0), new Vector2(1, 1), new Vector2(-8, 0), new Vector2(0, -52));
                MakeResizeHandle("TRRzB", 2, new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 0), new Vector2(-22, 8));
                MakeResizeHandle("TRRzC", 3, new Vector2(1, 0), new Vector2(1, 0), new Vector2(-22, 2), new Vector2(-2, 22));
                MakeGripDots();

                Relayout();
                _panel.SetActive(false);
                Translator.VMsg("[InGameTranslate] TR: panel created (resizable)");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] TR: create panel failed: " + e);
                _panel = null;
            }
        }

        private static Transform _langRowParent;

        private static void BuildLangRow()
        {
            try
            {
                for (int i = 0; i < _langPills.Count; i++)
                    if (_langPills[i] != null) GameObject.Destroy(_langPills[i]);
                _langPills.Clear();
                if (_langRowParent == null) return;
                for (int i = 0; i < LangCodes.Length; i++)
                {
                    int idx = i;
                    bool sel = idx == _langIndex;
                    var go = Pill(_langRowParent, "Lang" + i, LangNames[i], new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1),
                        new Vector2(20 + i * 100, -80), new Vector2(92, 32), sel, 13,
                        () => { _langIndex = idx; _langDirty = true; });
                    _langPills.Add(go);
                }
            }
            catch { }
        }

        private static void ClearAll()
        {
            _lastSrc = "";
            _srcDirty = false;
            SetField(_srcField, _srcRt, _srcTxt, "", MAX_SRC_H);
            SetFieldText(_dstField, "");
            SetStatus("");
        }

        // ================================================================
        //  actions
        // ================================================================

        private static void RunOn(string src, string fromLabel)
        {
            SetField(_srcField, _srcRt, _srcTxt, src, MAX_SRC_H);
            SetFieldText(_dstField, "\u7ffb\u8bd1\u4e2d...");
            string lang = LangCodes[_langIndex];
            SetStatus("\u6b63\u5728\u7ffb\u8bd1\uff08" + fromLabel + " \u2192 " + LangNames[_langIndex] + "\uff09");
            if (Translator.Verbose) MelonLogger.Msg("[InGameTranslate] TR: translate to " + lang + " src=" + Preview(src));

            int id;
            lock (_lock) { id = ++_job; _donePending = false; _doneResult = null; }
            Task.Run(() =>
            {
                string r = null;
                try { r = Translator.TranslateOut(src, lang); }
                catch (Exception e) { MelonLogger.Warning("[InGameTranslate] TR: translate threw " + e.Message); }
                lock (_lock) { if (id == _job) { _doneResult = r; _donePending = true; } }
            });
        }

        private static void ApplyResult()
        {
            string r = null;
            bool pending;
            lock (_lock)
            {
                pending = _donePending;
                if (pending) { _donePending = false; r = _doneResult; _doneResult = null; }
            }
            if (!pending) return;
            if (r == null)
            {
                MelonLogger.Warning("[InGameTranslate] TR: translate returned null (engine/network)");
                SetStatus("\u7ffb\u8bd1\u5931\u8d25\uff08\u7f51\u7edc\u6216\u63a5\u53e3\u95ee\u9898\uff09\uff0c\u53ef\u518d\u8bd5\u4e00\u6b21");
                return;
            }
            if (Translator.Verbose) MelonLogger.Msg("[InGameTranslate] TR: result=" + Preview(r));
            SetFieldText(_dstField, r);
            SetStatus("\u8bd1\u6587\u5df2\u751f\u6210\uff0c\u53ef\u590d\u5236");
        }

        private static void CopyOut()
        {
            try
            {
                string s = _dstField != null ? _dstField.text : null;
                if (string.IsNullOrEmpty(s)) { SetStatus("\u6ca1\u6709\u53ef\u590d\u5236\u7684\u8bd1\u6587"); return; }
                GUIUtility.systemCopyBuffer = s;
                SetStatus("\u5df2\u590d\u5236\u5230\u526a\u8d34\u677f");
                Translator.VMsg("[InGameTranslate] TR: copied " + s.Length + " chars");
            }
            catch { }
        }

        private static void SetStatus(string s)
        {
            try { if (_status != null) _status.text = s; } catch { }
        }

        private static string Preview(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            s = s.Replace("\n", "\\n");
            return "\"" + (s.Length > 40 ? s.Substring(0, 40) + "..." : s) + "\"";
        }

        // ================================================================
        //  chat box (fallback / read)
        // ================================================================

        private static void SampleChatBox()
        {
            try
            {
                if (Time.realtimeSinceStartup < _nextSample) return;
                _nextSample = Time.realtimeSinceStartup + 0.25f;
                if (_chatInput == null) _chatInput = FindChatInput();
                if (_chatInput == null) return;
                string s = _chatInput.GetText;
                if (!string.IsNullOrEmpty(s)) _lastChatText = s;
            }
            catch { }
        }

        private static Il2CppCommon.Prefabs.CommonInputField.CommonInputFieldBehaviour FindChatInput()
        {
            try
            {
                var t = Il2CppType.From(typeof(TextChatInputFieldObjectView));
                var objs = Resources.FindObjectsOfTypeAll(t);
                if (objs != null)
                {
                    for (int i = 0; i < objs.Length; i++)
                    {
                        var o = objs[i];
                        if (o == null) continue;
                        var v = o.TryCast<TextChatInputFieldObjectView>();
                        if (v == null) continue;
                        var inf = v._inputField;
                        if (inf != null) return inf;
                    }
                }
            }
            catch { }
            return null;
        }

        // ================================================================
        //  window drag via the UI event system
        // ================================================================

        private static void AddTrigger(EventTrigger et, EventTriggerType type, Action<BaseEventData> cb)
        {
            var entry = new EventTrigger.Entry();
            entry.eventID = type;
            entry.callback.AddListener(cb);
            et.triggers.Add(entry);
        }

        private static void OnBeginDragEvt(BaseEventData bd)
        {
            try
            {
                var ped = bd != null ? bd.TryCast<PointerEventData>() : null;
                var pr = _panel != null ? _panel.GetComponent<RectTransform>() : null;
                if (ped == null || pr == null) return;
                _dragging = true;
                _lastDragPos = ped.position;
                _hasLastDragPos = true;
                Translator.VMsg("[InGameTranslate] TR: window drag begin at " + ped.position.x.ToString("0") + "," + ped.position.y.ToString("0"));
            }
            catch { }
        }

        private static void OnDragEvt(BaseEventData bd)
        {
            try
            {
                var ped = bd != null ? bd.TryCast<PointerEventData>() : null;
                if (ped == null || _panel == null) return;
                var pr = _panel.GetComponent<RectTransform>();
                if (pr == null) return;

                // Move by the pointer delta the EventSystem gives us (screen px -> canvas units).
                // No screen->local conversion at all, so there is nothing left to get wrong.
                float s = 1f;
                try
                {
                    var cv = pr.GetComponentInParent<Canvas>();
                    if (cv != null && cv.scaleFactor > 0.0001f) s = cv.scaleFactor;
                }
                catch { }

                Vector2 d = ped.delta;
                if (d.sqrMagnitude < 0.0001f && _hasLastDragPos) d = ped.position - _lastDragPos;   // fallback: our own last position
                _lastDragPos = ped.position;
                _hasLastDragPos = true;
                pr.anchoredPosition = pr.anchoredPosition + d / s;

                if (RecordPanel.ProbeLog < 12)
                {
                    RecordPanel.ProbeLog++;
                    Translator.VMsg("[InGameTranslate] TR: drag delta=" + d.ToString() + " scale=" + s.ToString("0.##")
                        + " pos=" + pr.anchoredPosition.ToString() + " now=" + ped.position.ToString());
                }
            }
            catch { }
        }

        private static void OnEndDragEvt(BaseEventData bd)
        {
            try
            {
                if (!_dragging || _panel == null) return;
                _dragging = false;
                var pr = _panel.GetComponent<RectTransform>();
                if (pr == null) return;
                if (_px != null) _px.Value = pr.anchoredPosition.x;
                if (_py != null) _py.Value = pr.anchoredPosition.y;
                MelonPreferences.Save();
                Translator.VMsg("[InGameTranslate] TR: panel pos = (" + pr.anchoredPosition.x.ToString("0.#")
                    + "," + pr.anchoredPosition.y.ToString("0.#") + ")");
            }
            catch { }
        }

        // ================================================================
        //  resizing: drag the right edge (1), bottom edge (2) or the corner grip (3)
        // ================================================================

        private static void MakeResizeHandle(string name, int mode, Vector2 aMin, Vector2 aMax, Vector2 offMin, Vector2 offMax)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_panel.transform, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin; rt.anchorMax = aMax; rt.offsetMin = offMin; rt.offsetMax = offMax;
            var img = go.AddComponent<Image>();
            img.color = new Color(1, 1, 1, 0.001f);
            img.raycastTarget = true;

            var et = go.AddComponent<EventTrigger>();
            AddTrigger(et, EventTriggerType.Drag, bd => ResizeDrag(mode, bd));
            AddTrigger(et, EventTriggerType.EndDrag, bd => ResizeEnd(mode, bd));
        }

        /// <summary>Three little dots in the bottom-right corner so the resize grip is discoverable.</summary>
        private static void MakeGripDots()
        {
            var dot = RecordPanel.Cached("tr_dot", () => RecordPanel.GenRect(8, 8, 4, Color.white, null, 0));
            for (int i = 0; i < 3; i++)
            {
                var d = Img(_panel.transform, "Grip" + i, new Vector2(1, 0), new Vector2(1, 0), new Vector2(0.5f, 0.5f),
                    new Vector2(-8 - i * 6, 8 + i * 6), new Vector2(4, 4), dot, new Color(1, 1, 1, 0.45f));
                d.raycastTarget = false;
            }
        }

        private static void ResizeDrag(int mode, BaseEventData bd)
        {
            try
            {
                if (_panelRt == null) return;
                var ped = bd != null ? bd.TryCast<PointerEventData>() : null;
                if (ped == null) return;

                float s = 1f;
                var cv = _panelRt.GetComponentInParent<Canvas>();
                if (cv != null && cv.scaleFactor > 0.0001f) s = cv.scaleFactor;
                Vector2 d = ped.delta / s;

                Vector2 size = _panelRt.sizeDelta;
                float dx = (mode & 1) != 0 ? d.x : 0f;        // right edge
                float dy = (mode & 2) != 0 ? -d.y : 0f;       // bottom edge (screen +y is up)
                float nw = Mathf.Clamp(size.x + dx, MIN_W, MAX_W);
                float nh = Mathf.Clamp(size.y + dy, MIN_H, MAX_H);
                float adx = nw - size.x, ady = nh - size.y;

                _panelRt.sizeDelta = new Vector2(nw, nh);
                // keep the opposite edges pinned (center anchors -> compensate by half the growth)
                _panelRt.anchoredPosition = new Vector2(_panelRt.anchoredPosition.x + adx * 0.5f,
                                                        _panelRt.anchoredPosition.y - ady * 0.5f);
                Relayout();
            }
            catch { }
        }

        private static void ResizeEnd(int mode, BaseEventData bd)
        {
            try
            {
                if (_panelRt == null) return;
                if (_pw != null) _pw.Value = _panelRt.sizeDelta.x;
                if (_ph != null) _ph.Value = _panelRt.sizeDelta.y;
                if (_px != null) _px.Value = _panelRt.anchoredPosition.x;
                if (_py != null) _py.Value = _panelRt.anchoredPosition.y;
                MelonPreferences.Save();
                Translator.VMsg("[InGameTranslate] TR: panel size = (" + _panelRt.sizeDelta.x.ToString("0")
                    + "," + _panelRt.sizeDelta.y.ToString("0") + ")");
            }
            catch { }
        }

        /// <summary>Stretch the two text panes to the current window size (everything else is anchored).</summary>
        private static void Relayout()
        {
            try
            {
                if (_panelRt == null) return;
                float w = _panelRt.sizeDelta.x, h = _panelRt.sizeDelta.y;
                float fw = Mathf.Max(120f, w - 40f);
                if (_srcRt != null) _srcRt.sizeDelta = new Vector2(fw, Mathf.Clamp(_srcRt.sizeDelta.y, 40f, MAX_SRC_H));
                if (_dstRt != null) _dstRt.sizeDelta = new Vector2(fw, Mathf.Max(60f, h - 330f));
            }
            catch { }
        }

        // ================================================================
        //  small UI helpers
        // ================================================================

        /// <summary>A 9-sliced version of the v0.9.6 panel frame (rounded dark rect, faint border) so the
        /// window can be resized without the corners stretching.</summary>
        private static Sprite MakePanel9()
        {
            const int S = 64, R = 16;
            var tex = new Texture2D(S, S, TextureFormat.RGBA32, false);
            var px = new Color32[S * S];
            Color fill = new Color(0.045f, 0.06f, 0.085f, 0.95f);
            Color bd = new Color(1f, 1f, 1f, 0.14f);
            float hw = S * 0.5f, hh = S * 0.5f, oW = hw - R, oH = hh - R;
            for (int y = 0; y < S; y++)
                for (int x = 0; x < S; x++)
                {
                    float pxf = x + 0.5f - hw, pyf = y + 0.5f - hh;
                    float qx = Mathf.Max(Mathf.Abs(pxf) - oW, 0f);
                    float qy = Mathf.Max(Mathf.Abs(pyf) - oH, 0f);
                    float sd = Mathf.Sqrt(qx * qx + qy * qy) + Mathf.Min(Mathf.Max(Mathf.Abs(pxf) - oW, Mathf.Abs(pyf) - oH), 0f) - R;
                    float a = Mathf.Clamp01(0.5f - sd);
                    Color c = sd >= -1f ? bd : fill;
                    px[y * S + x] = new Color32((byte)(c.r * 255f), (byte)(c.g * 255f), (byte)(c.b * 255f), (byte)(c.a * a * 255f));
                }
            tex.SetPixels32(px); tex.Apply(false);
            return Sprite.Create(tex, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(R, R, R, R));
        }

        private static Image Img(Transform parent, string name, Vector2 aMin, Vector2 aMax, Vector2 pivot, Vector2 pos, Vector2 size, Sprite sp, Color col)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin; rt.anchorMax = aMax; rt.pivot = pivot; rt.anchoredPosition = pos; rt.sizeDelta = size;
            var i = go.AddComponent<Image>();
            i.sprite = sp; i.type = Image.Type.Simple; i.color = col;
            return i;
        }

        private static Text Label(Transform parent, string name, string text, Vector2 pos, Vector2 size, int fontSize, Color col, TextAnchor align)
        {
            return Label(parent, name, text, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), pos, size, fontSize, col, align);
        }

        private static Text Label(Transform parent, string name, string text, Vector2 aMin, Vector2 aMax, Vector2 pivot,
            Vector2 pos, Vector2 size, int fontSize, Color col, TextAnchor align)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin; rt.anchorMax = aMax; rt.pivot = pivot;
            rt.anchoredPosition = pos; rt.sizeDelta = size;
            var t = go.AddComponent<Text>();
            t.text = text; t.font = RecordPanel.FNT; t.fontSize = fontSize;
            t.alignment = align; t.color = col;
            return t;
        }

        private static GameObject Pill(Transform parent, string name, string text, Vector2 aMin, Vector2 aMax, Vector2 pivot,
            Vector2 pos, Vector2 size, bool dark, int fontSize, Action onClick)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = aMin; rt.anchorMax = aMax; rt.pivot = pivot; rt.anchoredPosition = pos; rt.sizeDelta = size;

            int w = Mathf.Max(8, (int)size.x), h = Mathf.Max(8, (int)size.y);
            var img = go.AddComponent<Image>();
            img.sprite = dark
                ? RecordPanel.Cached("tr_pdk" + w + "x" + h, () => RecordPanel.GenRect(w, h, h / 2, new Color(0.10f, 0.14f, 0.19f, 0.96f), new Color(1f, 1f, 1f, 0.95f), 2))
                : RecordPanel.Cached("tr_pill" + w + "x" + h, () => RecordPanel.GenRect(w, h, h / 2, new Color(0.96f, 0.96f, 0.97f, 1f), null, 0));
            img.type = Image.Type.Simple;
            img.raycastTarget = true;

            var bt = go.AddComponent<Button>();
            bt.targetGraphic = img;
            if (onClick != null) bt.onClick.AddListener(onClick);

            var tx = new GameObject("L");
            tx.transform.SetParent(go.transform, false);
            var tr = tx.AddComponent<RectTransform>();
            tr.anchorMin = Vector2.zero; tr.anchorMax = Vector2.one; tr.offsetMin = tr.offsetMax = Vector2.zero;
            var tt = tx.AddComponent<Text>();
            tt.text = text; tt.font = RecordPanel.FNT; tt.fontSize = fontSize;
            tt.alignment = TextAnchor.MiddleCenter;
            tt.color = dark ? Color.white : new Color(0.10f, 0.11f, 0.13f);
            return go;
        }

        private static void Sep(Transform parent, float y)
        {
            var s = new GameObject("S");
            s.transform.SetParent(parent, false);
            var r = s.AddComponent<RectTransform>();
            r.anchorMin = new Vector2(0, 1); r.anchorMax = new Vector2(1, 1); r.pivot = new Vector2(0.5f, 1);
            r.anchoredPosition = new Vector2(0, -y); r.sizeDelta = new Vector2(0, 1);
            s.AddComponent<Image>().color = new Color(1, 1, 1, 0.10f);
        }

        private static TMP_InputField MakeField(Transform parent, string name, Vector2 pos, Vector2 size, bool editable,
            out RectTransform rt, out TMP_Text txt)
        {
            RecordPanel.EnsureTmpFont();
            var go = new GameObject(name); go.SetActive(false); go.transform.SetParent(parent, false);
            rt = go.AddComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = new Vector2(0, 1); rt.pivot = new Vector2(0, 1);
            rt.anchoredPosition = pos; rt.sizeDelta = size;
            var hit = go.AddComponent<Image>();
            hit.color = new Color(1, 1, 1, 0.05f); hit.raycastTarget = true;

            var vp = new GameObject("Viewport"); vp.SetActive(false); vp.transform.SetParent(go.transform, false);
            var vpr = vp.AddComponent<RectTransform>();
            vpr.anchorMin = Vector2.zero; vpr.anchorMax = Vector2.one; vpr.pivot = new Vector2(0.5f, 0.5f);
            vpr.offsetMin = new Vector2(6, 4); vpr.offsetMax = new Vector2(-6, -4);

            var tg = new GameObject("Text"); tg.SetActive(false); tg.transform.SetParent(vp.transform, false);
            var tgr = tg.AddComponent<RectTransform>();
            tgr.anchorMin = Vector2.zero; tgr.anchorMax = Vector2.one; tgr.offsetMin = tgr.offsetMax = Vector2.zero;
            var t = tg.AddComponent<TextMeshProUGUI>();
            var font = RecordPanel.TmpFont;
            try
            {
                if (font != null)
                {
                    t.font = font;
                    try { if (font.material != null) t.fontSharedMaterial = font.material; } catch { }
                }
                t.fontSize = 13;
                t.alignment = TextAlignmentOptions.TopLeft;
                t.color = Color.white;
                t.richText = false;
                t.raycastTarget = false;
                t.enableWordWrapping = true;
                t.overflowMode = TextOverflowModes.Overflow;
                t.margin = Vector4.zero;
            }
            catch { }
            tg.SetActive(true);

            var f = go.AddComponent<TMP_InputField>();
            try
            {
                f.textViewport = vpr;
                f.textComponent = t;
                f.targetGraphic = hit;
                f.lineType = TMP_InputField.LineType.MultiLineNewline;
                f.contentType = TMP_InputField.ContentType.Standard;
                f.richText = false;
                f.readOnly = !editable;
                f.interactable = true;
                f.caretWidth = 1;
                f.selectionColor = new Color(0.184f, 0.435f, 0.83f, 0.85f);
                if (editable) { try { f.pointSize = 13; } catch { } }
            }
            catch { }
            vp.SetActive(true);
            go.SetActive(true);
            txt = t;
            return f;
        }

        /// <summary>Set an input field's text without touching its rect (the translation pane is sized by Relayout).</summary>
        private static void SetFieldText(TMP_InputField f, string s)
        {
            try { if (f != null && f.text != (s ?? "")) f.SetTextWithoutNotify(s ?? ""); } catch { }
        }

        private static void SetField(TMP_InputField f, RectTransform rt, TMP_Text t, string s, float maxH)
        {
            try
            {
                if (f != null && f.text != (s ?? "")) f.SetTextWithoutNotify(s ?? "");   // don't disturb a field the user is typing in
            }
            catch { }
            try
            {
                if (t == null || rt == null) return;
                t.ForceMeshUpdate(true, true);
                float need = t.preferredHeight;
                if (need < 1f) need = 40f;
                rt.sizeDelta = new Vector2(rt.sizeDelta.x, Mathf.Clamp(need + 10f, 40f, maxH));
            }
            catch { }
        }
    }
}
