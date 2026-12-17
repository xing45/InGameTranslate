using System;
using Il2CppInterop.Runtime;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;

namespace InGameTranslate
{
    /// <summary>
    /// Adds our two toolbar buttons by CLONING one of the game's own header buttons (the same trick
    /// BetterCamera uses), so the shell / hit area / hover are exactly native.
    ///
    /// Verified live structure of the template:
    ///   P_SwitchFOVSliderShownButtonObject [RectTransform, GameObjectContext, ...Installer, ...View, DefaultGameObjectKernel]
    ///     CommonButton [RectTransform, CanvasRenderer, CommonButtonBehaviour]
    ///       Button [RectTransform, CanvasRenderer, GraphicColorSynchronizer, ButtonHoverColorSynchronizer, Image, Button, PointerCollisionEventProvideBehaviour]
    ///     P_HoveredTipsObject [ ...native tooltip text... ]
    ///
    /// IMPORTANT (learned the hard way): the click path relies on the native components, so we strip
    /// ONLY the template button's own wiring (its Installer / View / zenject context, i.e. the FOV
    /// action) and leave CommonButtonBehaviour & co. alone. Stripping everything made the button
    /// unclickable (v0.9.10).
    ///
    /// Like BetterCamera we then take the button over: clear its listeners and add ours. If anything
    /// is missing Clone() returns null and the caller keeps its self-drawn fallback.
    /// </summary>
    internal static class NativeToolbar
    {
        private static bool _warned;

        internal static GameObject Clone(Transform parent, string templateName, string newName, string tooltip, Action onClick)
        {
            try
            {
                if (parent == null || string.IsNullOrEmpty(templateName)) return null;
                var tmpl = parent.Find(templateName);
                if (tmpl == null) return null;

                var clone = UnityEngine.Object.Instantiate<GameObject>(tmpl.gameObject, parent);
                if (clone == null) return null;
                clone.name = newName;
                try { clone.transform.SetParent(parent, false); } catch { }   // be explicit: the interop Instantiate(parent) overload is unreliable
                try { clone.SetActive(false); } catch { }

                StripTemplateWiring(clone);
                SetTooltip(clone, tooltip);

                var btn = FirstButton(clone);
                if (btn == null)
                {
                    try { UnityEngine.Object.Destroy(clone); } catch { }
                    Warn("clone of " + templateName + " has no usable Button");
                    return null;
                }
                try { btn.onClick.RemoveAllListeners(); } catch { }
                if (onClick != null) btn.onClick.AddListener(onClick);
                btn.interactable = true;

                var le = clone.GetComponent<LayoutElement>();
                if (le == null) le = clone.AddComponent<LayoutElement>();
                le.ignoreLayout = true;

                clone.SetActive(true);
                clone.transform.SetAsLastSibling();
                Translator.VMsg("[InGameTranslate] TR: cloned native button '" + newName + "' from " + templateName);
                return clone;
            }
            catch (Exception e)
            {
                Warn("clone '" + templateName + "' failed: " + e.Message);
                return null;
            }
        }

        /// <summary>Put our sprite on the button's own icon Image (the template has no Icon* child).</summary>
        internal static void SetIcon(GameObject clone, Sprite icon)
        {
            try
            {
                var img = ButtonGraphic(clone);
                if (img == null) return;
                img.sprite = icon;
                img.color = Color.white;
                img.type = Image.Type.Simple;
                img.preserveAspect = true;
                img.raycastTarget = true;
                img.enabled = true;
            }
            catch { }
        }

        /// <summary>Blank the native icon Image and draw our own glyph instead (the 中→外 button).</summary>
        internal static void SetGlyph(GameObject clone, string text, float fontSize)
        {
            try
            {
                if (clone == null) return;
                var img = ButtonGraphic(clone);
                if (img != null)
                {
                    img.sprite = null;
                    img.color = new Color(1, 1, 1, 0.001f);   // stays as the raycast target
                }
                var go = new GameObject("IGT_Glyph");
                go.transform.SetParent(clone.transform, false);
                var rt = go.AddComponent<RectTransform>();
                rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
                rt.offsetMin = rt.offsetMax = Vector2.zero;
                RecordPanel.EnsureTmpFont();
                var t = go.AddComponent<Il2CppTMPro.TextMeshProUGUI>();
                var f = RecordPanel.TmpFont;
                if (f != null)
                {
                    t.font = f;
                    try { if (f.material != null) t.fontSharedMaterial = f.material; } catch { }
                }
                t.text = text;
                t.fontSize = fontSize;
                t.alignment = Il2CppTMPro.TextAlignmentOptions.Center;
                t.color = Color.white;
                t.raycastTarget = false;
                t.enableWordWrapping = false;
            }
            catch { }
        }

        // ================================================================
        //  internals
        // ================================================================

        /// <summary>Remove only the template button's own wiring (FOV action) - keep the click path.</summary>
        private static void StripTemplateWiring(GameObject go)
        {
            try
            {
                // keep the native hover tooltip node (P_HoveredTipsObject); SetTooltip() only rewrites its text
                var all = go.GetComponentsInChildren<MonoBehaviour>(true);
                if (all == null) return;
                for (int i = 0; i < all.Length; i++)
                {
                    var mb = all[i];
                    if (mb == null) continue;
                    string tn = RealTypeName(mb);
                    if (string.IsNullOrEmpty(tn)) continue;
                    bool wiring = tn.IndexOf("Installer", StringComparison.Ordinal) >= 0
                               || tn.EndsWith("View", StringComparison.Ordinal)
                               || tn == "GameObjectContext"
                               || tn == "DefaultGameObjectKernel";
                    if (!wiring) continue;
                    try { UnityEngine.Object.Destroy(mb); } catch { }
                }
            }
            catch { }
        }

        /// <summary>Keep the native hover tooltip but replace its (localized) text with ours.</summary>
        private static void SetTooltip(GameObject clone, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                var tip = clone.transform.Find("P_HoveredTipsObject");
                if (tip == null) return;

                // the tooltip text is driven by Unity Localization + a game behaviour; kill those so
                // our text is not overwritten, then set the text ourselves.
                string[] kill = { "LocalizeStringEvent", "LocalizeTmpFontEvent", "CommonLocalizeTextBehaviour" };
                var mbs = tip.GetComponentsInChildren<MonoBehaviour>(true);
                if (mbs != null)
                    for (int i = 0; i < mbs.Length; i++)
                    {
                        var mb = mbs[i];
                        if (mb == null) continue;
                        var tn = RealTypeName(mb);
                        if (tn == null) continue;
                        if (Array.IndexOf(kill, tn) >= 0) { try { UnityEngine.Object.Destroy(mb); } catch { } }
                    }

                var texts = tip.GetComponentsInChildren<TextMeshProUGUI>(true);
                if (texts != null)
                    for (int i = 0; i < texts.Length; i++)
                        if (texts[i] != null) texts[i].text = text;
            }
            catch { }
        }

        private static Button FirstButton(GameObject go)
        {
            try
            {
                var bs = go.GetComponentsInChildren<Button>(true);
                if (bs != null)
                    for (int i = 0; i < bs.Length; i++) if (bs[i] != null) return bs[i];
            }
            catch { }
            return null;
        }

        private static Image ButtonGraphic(GameObject clone)
        {
            if (clone == null) return null;
            try
            {
                var btn = FirstButton(clone);
                if (btn != null)
                {
                    var tg = btn.targetGraphic;
                    var im = tg != null ? tg.TryCast<Image>() : null;
                    if (im == null) im = btn.GetComponent<Image>();
                    if (im != null) return im;
                }
                var imgs = clone.GetComponentsInChildren<Image>(true);
                if (imgs != null)
                    for (int i = 0; i < imgs.Length; i++) if (imgs[i] != null) return imgs[i];
            }
            catch { }
            return null;
        }

        /// <summary>The real il2cpp type name (wrapper GetType() only reports the base type).</summary>
        private static string RealTypeName(Component c)
        {
            try
            {
                var t = c.GetIl2CppType();
                return t != null ? t.Name : null;
            }
            catch { return null; }
        }

        private static void Warn(string msg)
        {
            if (_warned) return;
            _warned = true;
            MelonLogger.Warning("[InGameTranslate] TR: native toolbar button " + msg + " (falling back to self-drawn)");
        }
    }
}
