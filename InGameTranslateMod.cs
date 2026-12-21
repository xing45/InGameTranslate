using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Il2CppTMPro;
using MelonLoader;
using ModSettingsHub.Api;
using UnityEngine;
using UnityEngine.InputSystem;

[assembly: MelonInfo(typeof(InGameTranslate.InGameTranslateMod), "\u5185\u7f6e\u7ffb\u8bd1", "0.9.89", "XingMang")]
[assembly: MelonGame("gogh Japan", "gogh")]

namespace InGameTranslate
{
    /// <summary>
    /// In-game translator. Hooks TMP_Text.set_text / SetText via Harmony postfix and
    /// replaces non-Chinese text with a Chinese translation (built-in dictionary first,
    /// online engine on a miss). One hook covers every TextMeshPro label in the game,
    /// including overhead nameplates / mission plates / the text-chat window.
    /// </summary>
    public class InGameTranslateMod : MelonMod
    {
        private const string HARMONY_ID = "com.ingametranslate";

        private HarmonyLib.Harmony _harmony;
        private bool _patchedSetter;
        private bool _patchedSetText;
        private bool _hookedSelection;
        private bool _hookedWheel;
        private bool _allPatchedReported;
        private float _nextRetry;
        private string _userDir;

        private MelonPreferences_Category _prefs;
        private MelonPreferences_Entry<bool> _prefEnabled;
        private MelonPreferences_Entry<bool> _prefOnline;
        private MelonPreferences_Entry<bool> _prefDict;
        private MelonPreferences_Entry<bool> _prefVerbose;
        private MelonPreferences_Entry<bool> _prefPlayerOnly;
        private MelonPreferences_Entry<bool> _prefShowOriginal;
        private MelonPreferences_Entry<bool> _prefInputPanel;
        private MelonPreferences_Entry<string> _prefDeepL;

        public override void OnInitializeMelon()
        {
            try
            {
                _userDir = Path.Combine(Directory.GetCurrentDirectory(), "UserData", "InGameTranslate");
                Directory.CreateDirectory(_userDir);

                _prefs = MelonPreferences.CreateCategory("InGameTranslate");
                _prefEnabled = _prefs.CreateEntry("Enabled", true, "Enable translation (Ctrl+T toggles at runtime)");
                _prefOnline = _prefs.CreateEntry("Online", true, "Use the online engine (Youdao) on dictionary misses");
                _prefDict = _prefs.CreateEntry("UseBuiltinDict", true, "Use the built-in dictionary exported from LunaTranslator");
                _prefVerbose = _prefs.CreateEntry("VerboseLog", false, "Verbose log (F3 toggles at runtime)");
                _prefPlayerOnly = _prefs.CreateEntry("OnlyPlayerContent", true, "Only translate player content (nameplate / mission / chat), not game UI");
                _prefShowOriginal = _prefs.CreateEntry("ShowOriginal", true, "Show the original text on a line above the translation");
                _prefInputPanel = _prefs.CreateEntry("EnableInputPanel", true, "Show the Chinese->JA/EN/KO input panel (toolbar button + Ctrl+F11)");
                _prefDeepL = _prefs.CreateEntry("DeepLKey", "",
                    "DeepL API key (free key ends with :fx). When set, DeepL is used before MyMemory and is much more accurate.");

                try { HotkeyStore.Register(new SimpleHotkeys("InGameTranslate", false, HkToggle, HkVerbose)); } catch { }

                Translator.Enabled = _prefEnabled.Value;
                Translator.OnlineEnabled = _prefOnline.Value;
                Translator.UseBuiltinDict = _prefDict.Value;
                Translator.Verbose = _prefVerbose.Value;
                Translator.OnlyPlayerContent = _prefPlayerOnly.Value;
                Translator.ShowOriginal = _prefShowOriginal.Value;
                TranslatePanel.Enabled = _prefInputPanel.Value;
                Translator.DeepLKey = _prefDeepL.Value;
                MelonLogger.Msg("[InGameTranslate] engine: " + (string.IsNullOrEmpty(Translator.DeepLKey)
                    ? "MyMemory (Youdao fallback)" : "DeepL"));

                Translator.Init(_userDir);
                ProfileCache.Init();
                RecordPanel.FindFont();
                RecordPanel.FindTmpFont();
                RecordPanel.InitPrefs(_prefs);
                TranslatePanel.InitPrefs(_prefs);
                TryPatch();
                TryHookSelection();
                TryHookCameraWheel();
                MelonLogger.Msg("[InGameTranslate] init done. enabled=" + Translator.Enabled
                    + " online=" + Translator.OnlineEnabled + " dict=" + Translator.UseBuiltinDict);
            }
            catch (Exception e)
            {
                MelonLogger.Error("[InGameTranslate] OnInitializeMelon failed: " + e);
            }
        }

        public override void OnUpdate()
        {
            try
            {
                Translator.Pump();
                ProfileCache.Tick();
                TranslatePanel.Tick();
                RecordPanel.Tick();
                RecordPanel.DragUpdate();

                if (!TranslatePanel.IsTyping && KeyCtrlT())
                {
                    Translator.Enabled = !Translator.Enabled;
                    _prefEnabled.Value = Translator.Enabled;
                    MelonPreferences.Save();
                    MelonLogger.Msg("[InGameTranslate] translation " + (Translator.Enabled ? "ON" : "OFF"));
                    if (Translator.Enabled) Translator.RescanPlayerText();   // catch texts missed while off
                }
                if (KeyF3())
                {
                    Translator.Verbose = !Translator.Verbose;
                    _prefVerbose.Value = Translator.Verbose;
                    MelonPreferences.Save();
                    MelonLogger.Msg("[InGameTranslate] verbose " + (Translator.Verbose ? "ON" : "OFF"));
                }

                Translator.SaveLearned(false);

                if ((!(_patchedSetter && _patchedSetText) || !_hookedSelection || !_hookedWheel) && Time.realtimeSinceStartup >= _nextRetry)
                {
                    _nextRetry = Time.realtimeSinceStartup + 2f;
                    TryPatch();
                    TryHookSelection();
                    TryHookCameraWheel();
                }
            }
            catch (Exception e)
            {
                if (Translator.Verbose) MelonLogger.Warning("[InGameTranslate] OnUpdate: " + e.Message);
            }
        }

        public override void OnDeinitializeMelon()
        {
            Translator.SaveLearned(true);
        }

        public override void OnApplicationQuit()
        {
            Translator.SaveLearned(true);
        }

        // ---------- patching ----------

        private void TryPatch()
        {
            if (_harmony == null) _harmony = new HarmonyLib.Harmony(HARMONY_ID);
            if (!_patchedSetter) _patchedSetter = Patch("set_text", new[] { typeof(string) });
            if (!_patchedSetText) _patchedSetText = Patch("SetText", new[] { typeof(string), typeof(bool) });

            if (_patchedSetter && _patchedSetText && !_allPatchedReported)
            {
                _allPatchedReported = true;
                MelonLogger.Msg("[InGameTranslate] hooked TMP_Text.set_text + SetText(string,bool)");
            }
        }

        // ---------- block game clicks while the record panel is open ----------

        private void TryHookSelection()
        {
            if (_hookedSelection) return;
            try
            {
                Type t = FindTypeByName("CurrentSelectRoomObjectSetter");
                if (t == null)
                {
                    if (Translator.Verbose) MelonLogger.Msg("[InGameTranslate] selection type not found yet");
                    return;
                }
                MethodInfo target = null;
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType.Name == "RoomItemPlacementId") { target = m; break; }
                }
                if (target == null)
                {
                    MelonLogger.Warning("[InGameTranslate] selection type found but SetSelectRoomObject(RoomItemPlacementId) not found");
                    _hookedSelection = true;
                    return;
                }

                if (_harmony == null) _harmony = new HarmonyLib.Harmony(HARMONY_ID);
                MethodInfo pre = typeof(Patches).GetMethod("SelectionPrefix", BindingFlags.Static | BindingFlags.NonPublic);
                _harmony.Patch(target, prefix: new HarmonyMethod(pre));
                _hookedSelection = true;
                MelonLogger.Msg("[InGameTranslate] hooked selection setter (panel blocks clicks behind it)");
            }
            catch (Exception e)
            {
                if (_selLog++ < 3) MelonLogger.Warning("[InGameTranslate] selection hook: " + e.Message);
            }
        }

        private int _selLog;

        // ---------- block the mouse wheel from moving the room camera while over the panel ----------
        // RoomCameraController reads the wheel through IRoomCameraInputProvider:
        //   GetCameraMoveInputByScroll() (wheel bound to CameraMove) and
        //   GetZoomInputByScroll()       (wheel bound to Zoom)         [RoomCameraMouseScrollControlType]
        // Blocking both getters covers either binding.

        private void TryHookCameraWheel()
        {
            if (_hookedWheel) return;
            try
            {
                Type t = FindTypeByName("RoomCameraInputManager");
                if (t == null)
                {
                    if (Translator.Verbose) MelonLogger.Msg("[InGameTranslate] RoomCameraInputManager not found yet");
                    return;
                }
                if (_harmony == null) _harmony = new HarmonyLib.Harmony(HARMONY_ID);

                bool move = PatchWheel(t, "GetCameraMoveInputByScroll", "CameraMoveScrollPrefix");
                bool zoom = PatchWheel(t, "GetZoomInputByScroll", "ZoomScrollPrefix");
                bool keyMove = PatchWheel(t, "GetCameraMoveInputByKey", "CameraMoveScrollPrefix");
                bool keyRot = PatchWheel(t, "GetCameraRotationInputByKey", "CameraRotationPrefix");
                bool keyZoom = PatchWheel(t, "GetZoomInputByKey", "ZoomScrollPrefix");
                if (move || zoom || keyMove || keyRot || keyZoom)
                {
                    _hookedWheel = true;
                    MelonLogger.Msg("[InGameTranslate] hooked room camera input (panel blocks scroll+WASD) scrollMove=" + move
                        + " scrollZoom=" + zoom + " keyMove=" + keyMove + " keyRot=" + keyRot + " keyZoom=" + keyZoom);
                }
            }
            catch (Exception e)
            {
                if (_wheelLog++ < 3) MelonLogger.Warning("[InGameTranslate] camera wheel hook: " + e.Message);
            }
        }

        private int _wheelLog;

        private bool PatchWheel(Type t, string method, string prefixName)
        {
            try
            {
                MethodInfo target = null;
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name == method && m.GetParameters().Length == 0) { target = m; break; }
                }
                if (target == null) return false;
                MethodInfo pre = typeof(Patches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
                if (pre == null) return false;
                _harmony.Patch(target, prefix: new HarmonyMethod(pre));
                return true;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] patch " + method + " failed: " + e.Message);
                return false;
            }
        }

        private static Type FindTypeByName(string simple)
        {
            try
            {
                Assembly.Load("Il2CppDomainAssemblyDefinition");
                Assembly.Load("Il2CppViewAssemblyDefinition");
                Assembly.Load("Il2CppInstallerAssemblyDefinition");
            }
            catch { }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch { continue; }
                if (types == null) continue;
                foreach (var t in types)
                    if (t != null && t.Name == simple) return t;
            }
            return null;
        }

        private bool Patch(string name, Type[] args)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(TMP_Text), name, args);
                if (target == null) return false;
                MethodInfo post = typeof(Patches).GetMethod("Postfix", BindingFlags.Static | BindingFlags.NonPublic);
                _harmony.Patch(target, postfix: new HarmonyMethod(post));
                if (Translator.Verbose) MelonLogger.Msg("[InGameTranslate] patched TMP_Text." + name);
                return true;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] patch " + name + " failed: " + e.Message);
                return false;
            }
        }

        // ---------- hotkeys (Hub 可改键) ----------
        static readonly HotkeySpec HkToggle = new HotkeySpec("toggle", "开/关翻译", KeyCode.T, HotkeyMods.Ctrl);
        static readonly HotkeySpec HkVerbose = new HotkeySpec("verbose", "详细日志", KeyCode.F3);

        private static bool KeyCtrlT()
        {
            try { return HotkeyStore.Down("InGameTranslate", HkToggle); } catch { return false; }
        }

        private static bool KeyF3()
        {
            try { return HotkeyStore.Down("InGameTranslate", HkVerbose); } catch { return false; }
        }
    }

    /// <summary>Harmony postfix shared by the TMP text-setting methods.</summary>
    internal static class Patches
    {
        [ThreadStatic] private static int _depth;

        private static void Postfix(TMP_Text __instance, string __0)
        {
            if (_depth > 4) return;               // runaway-recursion safety net
            _depth++;
            try { Translator.OnTextSet(__instance, __0); }
            catch { }
            finally { _depth--; }
        }

        /// <summary>Prefix on the game's room-object selection: block it when the record panel is under the pointer.</summary>
        private static bool SelectionPrefix()
        {
            try { if (RecordPanel.IsPanelBlocking()) return false; } catch { }
            return true;
        }

        /// <summary>Blocked when the pointer is over one of our panels OR the user is typing in the input panel.</summary>
        private static bool Blocked()
        {
            try { return RecordPanel.IsPanelBlocking() || TranslatePanel.IsTyping; } catch { return false; }
        }

        /// <summary>Same, for the mouse wheel that would otherwise move the room camera (CameraMove binding).</summary>
        private static bool CameraMoveScrollPrefix(ref Vector3 __result)
        {
            try { if (Blocked()) { __result = Vector3.zero; return false; } } catch { }
            return true;
        }

        /// <summary>Same, for camera rotation keys (Q/E or similar).</summary>
        private static bool CameraRotationPrefix(ref Vector2 __result)
        {
            try { if (Blocked()) { __result = Vector2.zero; return false; } } catch { }
            return true;
        }

        /// <summary>Same, for the mouse wheel / keys bound to zoom.</summary>
        private static bool ZoomScrollPrefix(ref float __result)
        {
            try { if (Blocked()) { __result = 0f; return false; } } catch { }
            return true;
        }
    }
}
