using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using MelonLoader;
using UnityEngine;

namespace InGameTranslate
{
    /// <summary>
    /// Room player-profile cache (ported from the user's GraffitiLog mod).
    /// Two sources:
    ///   * inbound RoomMultiUserProfileMessage (other players) - used to give *nameplate* records an
    ///     avatar by name (the nameplate view exposes a name but no icon);
    ///   * outbound MyRoomMultiUserProfileSynchronizer.CreatePayload (your own profile) - used because
    ///     the game leaves YOUR OWN chat bubbles without a name/icon.
    /// </summary>
    internal static class ProfileCache
    {
        private const string HARMONY_ID = "com.ingametranslate.profile";
        private static HarmonyLib.Harmony _harmony;
        private static bool _hooked;
        private static float _nextTry;

        private static MethodInfo _envGetFrom, _envGetMessageType, _envGetPayload;

        private sealed class Entry
        {
            public string Name;
            public byte[] Icon;
            public Sprite Spr;
        }

        private static readonly Dictionary<string, Entry> ByName = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Entry> ById = new Dictionary<string, Entry>(StringComparer.Ordinal);

        // ---- own profile (the game does not fill your own name/icon on your own chat bubbles) ----
        private static HarmonyLib.Harmony _harmonyOwn;
        private static bool _ownHooked;
        private static float _nextOwnTry;
        private static string _myId, _myName;
        private static byte[] _myIcon;
        private static Sprite _mySpr;
        // Thread-safe snapshot of all known player names (own + others), longest first. Read by the
        // background translation workers so names are never handed to the online engine.
        private static volatile string[] _names = new string[0];
        // Names seen directly on chat cells / nameplates (main thread). This is the most reliable
        // source: the game sometimes never broadcasts our own profile, so _myName can stay null.
        private static readonly HashSet<string> _namesExtra = new HashSet<string>(StringComparer.Ordinal);

        // Captured early (constructor / request methods) so we can read your own name from
        // CustomAvatarNameVariable BEFORE the ~30s profile broadcast (the "own name unknown" gap).
        private static object _ownSyncInstance;
        private static float _nextEarlyOwnNameTry;
        private static HarmonyLib.Harmony _harmonyNameVar;
        private static bool _nameVarPatched;
        private static bool _diagInstLogged, _diagEarlyLogged;

        internal static string[] Names { get { var n = _names; return n != null ? n : new string[0]; } }

        /// <summary>Register a player name seen on the UI so it is protected from the translation engine.</summary>
        internal static void AddName(string name)
        {
            try
            {
                if (string.IsNullOrEmpty(name) || name.Length < 2) return;
                if (_namesExtra.Add(name)) RebuildNames();
            }
            catch { }
        }

        private static void RebuildNames()
        {
            try
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var k in ByName.Keys) if (!string.IsNullOrEmpty(k) && k.Length >= 2) set.Add(k);
                foreach (var k in _namesExtra) if (!string.IsNullOrEmpty(k) && k.Length >= 2) set.Add(k);
                if (!string.IsNullOrEmpty(_myName) && _myName.Length >= 2) set.Add(_myName);
                var arr = new string[set.Count];
                set.CopyTo(arr);
                Array.Sort(arr, (a, b) => b.Length.CompareTo(a.Length));   // longest first
                _names = arr;
            }
            catch { }
        }

        internal static void Init()
        {
            try { if (_harmony == null) _harmony = new HarmonyLib.Harmony(HARMONY_ID); } catch { }
            try { if (_harmonyOwn == null) _harmonyOwn = new HarmonyLib.Harmony(HARMONY_ID + ".own"); } catch { }
            try { if (_harmonyNameVar == null) _harmonyNameVar = new HarmonyLib.Harmony(HARMONY_ID + ".namevar"); } catch { }
        }

        /// <summary>Retries the patch until the domain types are loaded (they appear with the room scene).</summary>
        internal static void Tick()
        {
            if (!_hooked && Time.realtimeSinceStartup >= _nextTry)
            {
                _nextTry = Time.realtimeSinceStartup + 5f;
                TryPatch();
            }
            if (!_ownHooked && Time.realtimeSinceStartup >= _nextOwnTry)
            {
                _nextOwnTry = Time.realtimeSinceStartup + 5f;
                TryPatchOwn();
            }
            if (!_nameVarPatched) TryPatchNameVar();
            // Read your own name from CustomAvatarNameVariable as soon as the synchronizer exists,
            // instead of waiting ~30s for the game to broadcast your profile.
            if (string.IsNullOrEmpty(_myName) && _ownSyncInstance != null && Time.realtimeSinceStartup >= _nextEarlyOwnNameTry)
            {
                _nextEarlyOwnNameTry = Time.realtimeSinceStartup + 3f;
                TryReadOwnNameEarly();
            }
        }

        private static void TryPatch()
        {
            try
            {
                if (_harmony == null) Init();
                if (_harmony == null) return;

                Type st = FindType("RoomMultiUserProfileMessageEnvelopeSender");
                if (st == null) return;

                MethodInfo tm = null;
                foreach (MethodInfo m in st.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.GetParameters().Length == 2 && m.Name.Contains("Send")) { tm = m; break; }
                }
                if (tm == null) return;

                if (!IsPatchedByUs(tm, HARMONY_ID))
                {
                    MethodInfo post = typeof(ProfileCache).GetMethod(nameof(OnSend), BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(tm, postfix: new HarmonyMethod(post));
                }

                Type et = FindType("MessageEnvelope");
                if (et != null)
                {
                    try { _envGetFrom = et.GetProperty("From", BindingFlags.Instance | BindingFlags.Public) != null ? et.GetProperty("From", BindingFlags.Instance | BindingFlags.Public).GetGetMethod() : null; } catch { }
                    try { _envGetMessageType = et.GetProperty("MessageType", BindingFlags.Instance | BindingFlags.Public) != null ? et.GetProperty("MessageType", BindingFlags.Instance | BindingFlags.Public).GetGetMethod() : null; } catch { }
                    try { _envGetPayload = et.GetProperty("Payload", BindingFlags.Instance | BindingFlags.Public) != null ? et.GetProperty("Payload", BindingFlags.Instance | BindingFlags.Public).GetGetMethod() : null; } catch { }
                }

                _hooked = true;
                MelonLogger.Msg("[InGameTranslate] profile hook ready (nameplate avatars)");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] profile hook: " + e.Message);
            }
        }

        /// <summary>Postfix on RoomMultiUserProfileMessageEnvelopeSender.Send(BaseId from, MessageEnvelope envelope).</summary>
        private static void OnSend(object __0, object __1)
        {
            try
            {
                if (__1 == null) return;
                long mt = 0;
                string pl = null, fr = null;
                if (_envGetMessageType != null) mt = Convert.ToInt64(_envGetMessageType.Invoke(__1, null));
                if (_envGetPayload != null) pl = _envGetPayload.Invoke(__1, null) as string;
                if (_envGetFrom != null) fr = _envGetFrom.Invoke(__1, null) as string;
                if (mt != 3 || string.IsNullOrEmpty(pl)) return;   // 3 = RoomMultiUserProfile

                string un = EJS(pl, "UserName");
                if (string.IsNullOrEmpty(un)) return;
                string id = Unescape(EJS(pl, "TargetId"));
                if (string.IsNullOrEmpty(id)) id = ExtUid(__0);
                if (string.IsNullOrEmpty(id)) id = fr;
                Cache(id, Unescape(un), DecodeIcon(EJS(pl, "UserIconBytes")));
            }
            catch { }
        }

        private static void Cache(string id, string name, byte[] icon)
        {
            if (string.IsNullOrEmpty(name)) return;
            Entry e = null;
            if (!string.IsNullOrEmpty(id)) ById.TryGetValue(id, out e);
            if (e == null) ByName.TryGetValue(name, out e);
            if (e == null) e = new Entry();
            if (string.IsNullOrEmpty(e.Name)) e.Name = name;
            if ((e.Icon == null || e.Icon.Length == 0) && icon != null && icon.Length > 0) e.Icon = icon;
            if (!string.IsNullOrEmpty(id)) ById[id] = e;
            ByName[name] = e;
            RebuildNames();
        }

        internal static Sprite GetIconByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            Entry e;
            if (!ByName.TryGetValue(name, out e)) return null;
            return EnsureSprite(e);
        }

        private static Sprite EnsureSprite(Entry e)
        {
            if (e == null) return null;
            if (e.Spr != null) return e.Spr;
            if (e.Icon == null || e.Icon.Length == 0) return null;
            try
            {
                e.Spr = MakeSprite(e.Icon);
                return e.Spr;
            }
            catch { }
            return null;
        }

        private static Sprite MakeSprite(byte[] data)
        {
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (ImageConversion.LoadImage(t, data))
                return Sprite.Create(t, new Rect(0, 0, t.width, t.height), new Vector2(0.5f, 0.5f));
            return null;
        }

        // ---------- own profile (your own name / avatar) ----------
        // The game does not fill `_nameText`/`_iconImage` on YOUR OWN chat messages, so records of
        // your messages had no name/avatar. The own profile is only broadcast outbound
        // (MyRoomMultiUserProfileSynchronizer.CreatePayload), so we capture it there.

        private static void TryPatchOwn()
        {
            try
            {
                if (_harmonyOwn == null) Init();
                if (_harmonyOwn == null) return;
                Type tt = FindType("MyRoomMultiUserProfileSynchronizer");
                if (tt == null) return;
                MethodInfo pm = null;
                foreach (MethodInfo m in tt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.Name == "CreatePayload" && m.GetParameters().Length == 0) { pm = m; break; }
                }
                if (pm == null) return;
                string owner = HARMONY_ID + ".own";
                if (!IsPatchedByUs(pm, owner))
                {
                    MethodInfo post = typeof(ProfileCache).GetMethod(nameof(OnMyProfileCreated), BindingFlags.Static | BindingFlags.NonPublic);
                    _harmonyOwn.Patch(pm, postfix: new HarmonyMethod(post));
                }

                // Also capture the instance early (constructor / sync request) so we can read your own
                // name from CustomAvatarNameVariable without waiting for the ~30s broadcast.
                MethodInfo instPost = typeof(ProfileCache).GetMethod(nameof(OnOwnSyncInstance), BindingFlags.Static | BindingFlags.NonPublic);
                try
                {
                    foreach (ConstructorInfo c in tt.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                        if (c.GetParameters().Length > 0 && !IsPatchedByUs(c, owner))
                            _harmonyOwn.Patch(c, postfix: new HarmonyMethod(instPost));
                }
                catch { }
                foreach (MethodInfo m in tt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.Name == "RequestMyRoomUserProfileSynchronization" && !IsPatchedByUs(m, owner))
                    {
                        try { _harmonyOwn.Patch(m, postfix: new HarmonyMethod(instPost)); } catch { }
                    }
                }

                _ownHooked = true;
                MelonLogger.Msg("[InGameTranslate] own profile hook ready (my name/avatar)");
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] own profile hook: " + e.Message);
            }
        }

        private static void OnMyProfileCreated(string __result, object __instance)
        {
            try
            {
                string json = __result;
                if (!_ownDiag)
                {
                    _ownDiag = true;
                    string pv = json ?? "";
                    if (pv.Length > 400) pv = pv.Substring(0, 400) + "...";
                    NpDiagWrite("OWNPAYLOAD len=" + (json != null ? json.Length : -1) + " json=" + pv);
                }
                if (string.IsNullOrEmpty(json)) return;
                string id = GetMyIdFromInstance(__instance);
                if (!string.IsNullOrEmpty(id)) _myId = id; else id = _myId;

                string un = EJS(json, "UserName");
                if (string.IsNullOrEmpty(un))
                {
                    object reader = GetMemberValue(__instance, "CustomAvatarNameVariableReader");
                    un = GetMemberValue(InvokeNoArg(reader, "Read"), "AvatarName") as string;
                }
                if (!string.IsNullOrEmpty(un)) _myName = un;
                RebuildNames();

                byte[] icon = DecodeIcon(EJS(json, "UserIconBytes"));
                if (icon != null && icon.Length > 0) { _myIcon = icon; _mySpr = null; }

                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(_myName)) Cache(id, _myName, _myIcon);
                NpDiagWrite("OWN captured name=" + _myName + " iconLen=" + (_myIcon != null ? _myIcon.Length : 0));
            }
            catch { }
        }

        /// <summary>Postfix on the synchronizer's constructor / RequestMyRoomUserProfileSynchronization:
        /// just remember the instance so we can read the own name early.</summary>
        private static void OnOwnSyncInstance(object __instance)
        {
            try
            {
                if (__instance != null) _ownSyncInstance = __instance;
                if (!_diagInstLogged) { _diagInstLogged = true; NpDiagWrite("OWNINST captured=" + (__instance != null)); }
            }
            catch { }
        }

        /// <summary>Hook CustomAvatarNameVariable.CreateVariable: the own-name variable already holds the
        /// name when the game creates it, so we learn your own name without any profile broadcast.</summary>
        private static void TryPatchNameVar()
        {
            try
            {
                if (_harmonyNameVar == null) Init();
                if (_harmonyNameVar == null) return;
                Type vt = FindType("CustomAvatarNameVariable");
                if (vt == null) return;
                MethodInfo cv = vt.GetMethod("CreateVariable", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (cv == null) { _nameVarPatched = true; NpDiagWrite("NAMEVAR CreateVariable not found"); return; }
                string owner = HARMONY_ID + ".namevar";
                if (!IsPatchedByUs(cv, owner))
                {
                    MethodInfo post = typeof(ProfileCache).GetMethod(nameof(OnCustomNameVar), BindingFlags.Static | BindingFlags.NonPublic);
                    _harmonyNameVar.Patch(cv, postfix: new HarmonyMethod(post));
                    NpDiagWrite("NAMEVAR hook applied");
                }
                _nameVarPatched = true;
            }
            catch (Exception e)
            {
                _nameVarPatched = true;
                NpDiagWrite("NAMEVAR patch failed: " + e.Message);
            }
        }

        /// <summary>Postfix on CustomAvatarNameVariable.CreateVariable(CustomAvatarNameVariable initialValue).</summary>
        private static void OnCustomNameVar(object __0)
        {
            try
            {
                string n = GetMemberValue(__0, "AvatarName") as string;
                if (string.IsNullOrEmpty(n)) return;
                if (n != _myName) { _myName = n; RebuildNames(); }
                NpDiagWrite("NAMEVAR captured name=" + n);
            }
            catch { }
        }

        /// <summary>Reads your own display name from CustomAvatarNameVariable (available as soon as the
        /// avatar data loads) - closes the "own name unknown for the first ~30s" gap that let the
        /// engine translate your own name when another player mentioned it.</summary>
        private static void TryReadOwnNameEarly()
        {
            try
            {
                object inst = _ownSyncInstance;
                if (inst == null) return;
                object reader = GetMemberValue(inst, "CustomAvatarNameVariableReader");
                string un = reader != null ? (GetMemberValue(InvokeNoArg(reader, "Read"), "AvatarName") as string) : null;
                if (!_diagEarlyLogged)
                {
                    _diagEarlyLogged = true;
                    NpDiagWrite("EARLYOWN reader=" + (reader != null) + " name=" + (un ?? "null"));
                }
                if (string.IsNullOrEmpty(un)) return;
                if (un == _myName) return;
                _myName = un;
                RebuildNames();
            }
            catch { }
        }

        private static void NpDiagWrite(string line)
        {
            try
            {
                if (Translator.DiagPath == null) return;
                File.AppendAllText(Translator.DiagPath, DateTime.Now.ToString("HH:mm:ss") + "\t" + line + "\n", new UTF8Encoding(false));
            }
            catch { }
        }

        private static bool _ownDiag;

        /// <summary>Own display name + avatar (may be null until the room broadcasts your profile).</summary>
        internal static void GetOwn(out string name, out Sprite icon)
        {
            name = _myName;
            icon = _mySpr;
            try
            {
                if (icon == null && _myIcon != null && _myIcon.Length > 0) { _mySpr = MakeSprite(_myIcon); icon = _mySpr; }
            }
            catch { }
        }

        private static string GetMyIdFromInstance(object inst)
        {
            try { return InvokeNoArg(GetMemberValue(inst, "NetworkSessionManager"), "GetMyId") as string; }
            catch { return null; }
        }

        private static object InvokeNoArg(object o, string name)
        {
            if (o == null) return null;
            try
            {
                Type t = o.GetType();
                MethodInfo m = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null)
                {
                    foreach (Type it in t.GetInterfaces()) { m = it.GetMethod(name); if (m != null) break; }
                }
                return m != null ? m.Invoke(o, null) : null;
            }
            catch { return null; }
        }

        private static object GetMemberValue(object o, string name)
        {
            if (o == null || string.IsNullOrEmpty(name)) return null;
            try
            {
                Type t = o.GetType();
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo f = t.GetField("_" + name + "_k__BackingField", F); if (f != null) return f.GetValue(o);
                f = t.GetField("<" + name + ">k__BackingField", F); if (f != null) return f.GetValue(o);
                f = t.GetField(name, F); if (f != null) return f.GetValue(o);
                PropertyInfo p = t.GetProperty(name, F); if (p != null) return p.GetValue(o);
                p = t.GetProperty("_" + name + "_k__BackingField", F); if (p != null) return p.GetValue(o);
            }
            catch { }
            return null;
        }

        // ---------- helpers (ported from GraffitiLog) ----------

        private static Type[] SafeGetTypes(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                var l = new List<Type>();
                foreach (Type t in ex.Types) if (t != null) l.Add(t);
                return l.ToArray();
            }
            catch { return Array.Empty<Type>(); }
        }

        private static Type FindType(string name)
        {
            try { Assembly.Load("Il2CppDomainAssemblyDefinition"); } catch { }
            try { Assembly.Load("Il2CppViewAssemblyDefinition"); } catch { }
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    foreach (Type t in SafeGetTypes(asm))
                        if (t != null && t.Name == name && !t.IsInterface && !t.IsAbstract) return t;
                }
                catch { }
            }
            return null;
        }

        private static bool IsPatchedByUs(MethodBase m, string owner)
        {
            try
            {
                var pi = HarmonyLib.Harmony.GetPatchInfo(m);
                if (pi == null) return false;
                foreach (var p in pi.Prefixes) if (p.owner == owner) return true;
                foreach (var p in pi.Postfixes) if (p.owner == owner) return true;
            }
            catch { }
            return false;
        }

        private static string ExtUid(object o)
        {
            if (o == null) return null;
            try
            {
                Type t = o.GetType();
                PropertyInfo p = t.GetProperty("Id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p != null)
                {
                    string v = p.GetValue(o) as string;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
                FieldInfo f = t.GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null)
                {
                    string v = f.GetValue(o) as string;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }
            catch { }
            return null;
        }

        private static byte[] DecodeIcon(string v)
        {
            if (string.IsNullOrEmpty(v)) return null;
            try { return Convert.FromBase64String(v); } catch { }
            try
            {
                string s = v.Trim();
                if (s.Length > 2 && s[0] == '[' && s[s.Length - 1] == ']')
                {
                    string[] parts = s.Substring(1, s.Length - 2).Split(',');
                    var ms = new List<byte>(parts.Length);
                    foreach (string q in parts)
                    {
                        int n;
                        if (!int.TryParse(q.Trim(), out n)) return null;
                        ms.Add((byte)n);
                    }
                    if (ms.Count > 0) return ms.ToArray();
                }
            }
            catch { }
            return null;
        }

        /// <summary>Minimal JSON string reader (case-insensitive key, skips escaped quotes).</summary>
        private static string EJS(string j, string k)
        {
            if (string.IsNullOrEmpty(j)) return null;
            int i = j.IndexOf("\"" + k + "\"", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            int c = j.IndexOf(':', i + k.Length + 2);
            if (c < 0) return null;
            int v = c + 1;
            while (v < j.Length && (j[v] == ' ' || j[v] == '\t')) v++;
            if (v >= j.Length || j[v] != '"') return null;
            int e = v + 1;
            while (e < j.Length)
            {
                if (j[e] == '\\') { e += 2; continue; }
                if (j[e] == '"') break;
                e++;
            }
            return e > v + 1 ? j.Substring(v + 1, e - v - 1) : null;
        }

        private static string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Replace("\\\"", "\"").Replace("\\/", "/").Replace("\\\\", "\\");
        }
    }
}
