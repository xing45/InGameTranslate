using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;
using NpView = Il2CppProject.HomeScene.RoomMultiScene.MultiRoomSubAvatarNameplateObject.MultiRoomSubAvatarNameplateObjectView;

namespace InGameTranslate
{
    /// <summary>
    /// Core translation service: built-in dictionary (exported from LunaTranslator's gogh
    /// translation memory) + optional online engine (Youdao desktop dict, same endpoint
    /// LunaTranslator's youdaodict.py uses). All TMP text passes through OnTextSet().
    /// </summary>
    internal static class Translator
    {
        private const string YOUDAO_KEY = "cybibtzhdwayqjmrncst";
        private const int MAX_LEN = 400;
        private const int CACHE_VERSION = 13;   // 13: clear entries produced by the over-broad pure-Han JP rule (2026-10-23)

        internal static readonly Dictionary<string, string> Dict = new Dictionary<string, string>(StringComparer.Ordinal);
        // Traditional -> Simplified Han map (embedded t2s.tsv). Traditional Chinese player text
        // is converted offline on the main thread and shown like a translation, so every
        // on-screen Chinese ends up Simplified (user request, 2026-10-04).
        private static readonly Dictionary<char, char> T2S = new Dictionary<char, char>();
        internal static readonly Dictionary<string, string> Cache = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Translated = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Pending = new HashSet<string>(StringComparer.Ordinal);
        // Failures used to be a permanent blacklist, so one network hiccup left that exact text
        // untranslated forever (e.g. a Japanese chat line while the English one went through).
        // Now every failure is retried after a delay, up to a few times.
        private static readonly Dictionary<string, float> FailedUntil = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> FailCount = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float> PendingSince = new Dictionary<string, float>(StringComparer.Ordinal);
        private const float RETRY_DELAY = 15f;
        private const int MAX_RETRY = 5;
        // Texts whose online request failed, and when to retry automatically (waiters stay registered).
        private static readonly Dictionary<string, float> RetryAt = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<Waiter>> Waiters = new Dictionary<string, List<Waiter>>(StringComparer.Ordinal);
        private static readonly HashSet<string> InQueue = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Queue<ApplyJob> ApplyQueue = new Queue<ApplyJob>();
        private static readonly ConcurrentQueue<Result> Results = new ConcurrentQueue<Result>();
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly SemaphoreSlim OnlineGate = new SemaphoreSlim(4, 4);
        private const int MAX_WAITERS = 800;

        internal static bool Enabled = true;
        internal static bool OnlineEnabled = true;
        internal static string DeepLKey = "";
        internal static bool UseBuiltinDict = true;
        internal static bool Verbose = false;

        /// <summary>Log a line only when verbose (F3) is on - keeps the console quiet by default.</summary>
        internal static void VMsg(string s)
        {
            if (Verbose) MelonLogger.Msg(s);
        }
        internal static bool OnlyPlayerContent = true;
        internal static bool ShowOriginal = true;

        private static bool _suppress;
        private static bool _dirty;
        private static float _lastSave;
        private static string _learnedPath;
        private static string _recordPath;
        private static string _seenPath;
        private static string _glossaryPath;
        private static string _npDiagPath;
        private static DateTime _glossaryTime = DateTime.MinValue;
        private static float _nextGlossaryCheck;
        private static FixRule[] Glossary = new FixRule[0];

        // Outbound fixed table (Chinese -> JA/EN/KO). Loaded on the main thread into an immutable
        // array so the background TranslateOut can read it without locking.
        private static string _outGlossaryPath;
        private static DateTime _outGlossaryTime = DateTime.MinValue;
        private static float _nextOutGlossaryCheck;
        private static OutRule[] OutRules = new OutRule[0];
        // Whole-sentence fixed translations (embedded out_fixed.tsv, key = lang + \u0001 + Chinese).
        // Checked before the engine so sentences it keeps mistranslating come out exactly right.
        private static readonly Dictionary<string, string> OutFixed = new Dictionary<string, string>(StringComparer.Ordinal);
        // Whole-sentence fixed INBOUND translations (embedded in_fixed.tsv, key = Japanese).
        // A short reply like "です！" made the engine return a bare "!", so pin the whole sentence.
        private static readonly Dictionary<string, string> InFixed = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly char[] FixedTail = { '。', '！', '？', '!', '?', '.', '~', '～', '…', ' ', '）', ')' };
        private static readonly StringBuilder RecordBuf = new StringBuilder();
        private static readonly StringBuilder SeenBuf = new StringBuilder();
        private static readonly HashSet<string> SeenSet = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> RecordSet = new HashSet<string>(StringComparer.Ordinal);

        private sealed class Result
        {
            public string Original;
            public string Value;
        }

        private sealed class ApplyJob
        {
            public TMP_Text Inst;
            public string Text;
            public SenderInfo Sender;
            public string Preset;   // precomputed translation (our own outbound message coming back)
            public string Engine;   // record label for the Preset path; null => "own"
        }

        /// <summary>Who sent a piece of player text (chat cell / nameplate), captured when the
        /// game sets that text so a pooled cell cannot make us blame the wrong speaker later.</summary>
        private sealed class SenderInfo
        {
            public string Name;
            public Sprite Icon;
            public bool IsOwn;   // text belongs to the local player (own chat bubble / own mission plate)
        }

        private sealed class Waiter
        {
            public TMP_Text Inst;
            public SenderInfo Sender;
        }

        private sealed class OutRule
        {
            public string From;   // Chinese word/phrase
            public string Lang;   // ja / en / ko / *
            public string To;     // replacement injected into the source before translation
            public string Display; // optional 4th column: final text to substitute into the result
                                   // (needed when the engine would drop/mangle the injected word, e.g. hiragana)
        }

        internal sealed class Rec
        {
            public DateTime Time;
            public string Source;
            public string Target;
            public string Engine;
            public string SenderName;
            public Sprite SenderIcon;
            public bool OwnPending;   // local player's text logged before our own profile was broadcast
        }

        private static readonly List<Rec> Recs = new List<Rec>();
        private const int MAX_RECS = 500;

        internal static int RecordCount { get { return Recs.Count; } }
        internal static Rec GetRecord(int i) { return Recs[i]; }
        internal static string DiagPath { get { return _npDiagPath; } }
        internal static void ClearRecords() { Recs.Clear(); }

        // ---------- lifecycle ----------

        internal static void Init(string userDataDir)
        {
            _learnedPath = Path.Combine(userDataDir, "learned.tsv");
            _recordPath = Path.Combine(userDataDir, "record.tsv");
            _seenPath = Path.Combine(userDataDir, "seen.tsv");
            _glossaryPath = Path.Combine(userDataDir, "glossary.tsv");
            _outGlossaryPath = Path.Combine(userDataDir, "out_glossary.tsv");
            _npDiagPath = Path.Combine(userDataDir, "npdiag.tsv");
            try { File.WriteAllText(_npDiagPath, "", new UTF8Encoding(false)); } catch { }
            try
            {
                if (!File.Exists(_glossaryPath))
                    File.WriteAllText(_glossaryPath,
                        "# translation fix table: one rule per line, 'wrong<TAB>right' (empty right = delete it)\r\n"
                        + "# optional 3rd column: only apply when the original text contains that word\r\n"
                        + "\u963f\u51e1\u8fbe\t\u5934\u50cf\r\n"      // 阿凡达 -> 头像 (Youdao renders Korean 아바타 as the movie title)
                        + "\uc544\ubc14\ud0c0\t\u5934\u50cf\r\n",     // 아바타 -> 头像
                        new UTF8Encoding(false));
            }
            catch { }
            try
            {
                if (!File.Exists(_outGlossaryPath))
                    File.WriteAllText(_outGlossaryPath,
                        "# outbound fix table (Chinese -> JA/EN/KO): source<TAB>lang<TAB>replacement  (lang = ja / en / ko / *)\r\n"
                        + "\u5934\u50cf\tja\t\u30a2\u30d0\u30bf\u30fc\r\n"
                        + "\u5934\u50cf\ten\tavatar\r\n"
                        + "\u5934\u50cf\tko\t\uc544\ubc14\ud0c0\r\n"
                        + "\u52a0\u6cb9\tja\t\u9811\u5f35\u3063\u3066\uff01\r\n"   // 加油 -> 頑張って！
                        + "\u52a0\u6cb9\ten\tCome on!\r\n"
                        + "\u52a0\u6cb9\tko\t\ud798\ub0b4!\r\n"
                        + "\u55ef\u55ef\tja\t\u3046\u3093\u3046\u3093\r\n"        // 嗯嗯 -> うんうん
                        + "\u55ef\u55ef\ten\tMm-hmm\r\n"
                        + "\u55ef\u55ef\tko\t\uc751\uc751\r\n",
                        new UTF8Encoding(false));
            }
            catch { }
            try
            {
                string verPath = Path.Combine(userDataDir, "cachever.txt");
                string cur = File.Exists(verPath) ? File.ReadAllText(verPath).Trim() : "";
                if (cur != CACHE_VERSION.ToString())
                {
                    try { if (File.Exists(_learnedPath)) File.Delete(_learnedPath); } catch { }
                    File.WriteAllText(verPath, CACHE_VERSION.ToString(), new UTF8Encoding(false));
                    MelonLogger.Msg("[InGameTranslate] cache version changed -> cleared learned.tsv");
                }
            }
            catch { }
            LoadBuiltin();
            LoadOutFixed();
            LoadInFixed();
            LoadT2S();
            LoadLearned();
            _lastSave = Time.realtimeSinceStartup;
        }

        internal static void SaveLearned(bool force)
        {
            if (!_dirty && !force) return;
            if (!force && Time.realtimeSinceStartup - _lastSave < 120f) return;
            _lastSave = Time.realtimeSinceStartup;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_learnedPath));
                var sb = new StringBuilder();
                foreach (var kv in Cache) sb.Append(Esc(kv.Key)).Append('\t').Append(Esc(kv.Value)).Append('\n');
                File.WriteAllText(_learnedPath, sb.ToString(), new UTF8Encoding(false));
                FlushRecords();
                _dirty = false;
            }
            catch (Exception e)
            {
                if (Verbose) MelonLogger.Warning("[InGameTranslate] save learned failed: " + e.Message);
            }
        }

        // ---------- dictionary files ----------

        private static void LoadBuiltin()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string res = null;
                foreach (var n in asm.GetManifestResourceNames())
                {
                    if (n.EndsWith("dict.tsv", StringComparison.OrdinalIgnoreCase)) { res = n; break; }
                }
                if (res == null) { MelonLogger.Warning("[InGameTranslate] embedded dict.tsv not found"); return; }
                using (var s = asm.GetManifestResourceStream(res))
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length == 0) continue;
                        int t = line.IndexOf('\t');
                        if (t <= 0 || t >= line.Length - 1) continue;
                        string k = line.Substring(0, t);
                        string v = line.Substring(t + 1);
                        if (k != v) Dict[k] = v;
                    }
                }
                MelonLogger.Msg("[InGameTranslate] builtin dict entries: " + Dict.Count);
            }
            catch (Exception e)
            {
                MelonLogger.Error("[InGameTranslate] load builtin dict failed: " + e);
            }
        }

        /// <summary>Loads the embedded Traditional -> Simplified character table (t2s.tsv,
        /// one "trad&lt;TAB&gt;simp" pair per line). Derived offline from zhconv's zh2Hans data.</summary>
        private static void LoadT2S()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string res = null;
                foreach (var n in asm.GetManifestResourceNames())
                {
                    if (n.EndsWith("t2s.tsv", StringComparison.OrdinalIgnoreCase)) { res = n; break; }
                }
                if (res == null) { MelonLogger.Warning("[InGameTranslate] embedded t2s.tsv not found"); return; }
                using (var s = asm.GetManifestResourceStream(res))
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length < 3 || line[1] != '\t') continue;
                        char k = line[0], v = line[2];
                        if (k != v) T2S[k] = v;
                    }
                }
                MelonLogger.Msg("[InGameTranslate] t2s entries: " + T2S.Count);
            }
            catch (Exception e)
            {
                MelonLogger.Error("[InGameTranslate] load t2s failed: " + e);
            }
        }

        /// <summary>Converts Traditional Han characters to Simplified with the built-in table.
        /// Non-Han characters (Latin, kana, punctuation) pass through untouched, and the input
        /// string is returned as-is when there is nothing to convert.</summary>
        private static string ToSimplified(string s)
        {
            if (T2S.Count == 0 || string.IsNullOrEmpty(s)) return s;
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                char v;
                if (T2S.TryGetValue(c, out v) && v != c)
                {
                    if (sb == null) sb = new StringBuilder(s.Length + 8).Append(s, 0, i);
                    sb.Append(v);
                }
                else if (sb != null)
                {
                    sb.Append(c);
                }
            }
            return sb == null ? s : sb.ToString();
        }

        private static void LoadLearned()
        {
            try
            {
                if (!File.Exists(_learnedPath)) return;
                int n = 0;
                foreach (var line in File.ReadLines(_learnedPath, Encoding.UTF8))
                {
                    if (line.Length == 0) continue;
                    int t = line.IndexOf('\t');
                    if (t <= 0 || t >= line.Length - 1) continue;
                    string k = Unesc(line.Substring(0, t));
                    string v = Unesc(line.Substring(t + 1));
                    if (k.Length > 0 && v.Length > 0 && k != v) { Cache[k] = v; Translated.Add(v); n++; }
                }
                MelonLogger.Msg("[InGameTranslate] learned cache entries: " + n);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] load learned failed: " + e.Message);
            }
        }

        private static string Esc(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "").Replace("\n", "\\n");
        }

        private static string Unesc(string s)
        {
            return s.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\\", "\\");
        }

        // ---------- translation fix table (glossary) ----------

        /// <summary>One inbound correction: replace <see cref="Wrong"/> with <see cref="Right"/> in the
        /// Chinese translation, optionally only when the Japanese source contains
        /// <see cref="OnlyWhenSourceHas"/> (e.g. はなせ -> 放开我, never 話せ -> 放开我).</summary>
        private sealed class FixRule
        {
            public string Wrong;
            public string Right;
            public string OnlyWhenSourceHas;
        }

        // Built-in inbound corrections. Pinned in code (not only in glossary.tsv) so they also
        // work on a fresh install and when the user's file has no such line.
        private static readonly FixRule[] BuiltinGlossary = new FixRule[]
        {
            // はなせ / 放せ = "let me go". Youdao reads the bare kana as 話せ and returns "说出来".
            new FixRule { Wrong = "\u8bf4\u51fa\u6765", Right = "\u653e\u5f00\u6211", OnlyWhenSourceHas = "\u306f\u306a\u305b" },
            new FixRule { Wrong = "\u8bf4\u51fa\u6765", Right = "\u653e\u5f00\u6211", OnlyWhenSourceHas = "\u653e\u305b" },
            // 寝るまでまったり = "chill until bedtime". The engine reads まったり as 寝 and
            // returns 一直睡到睡觉 / 躺着睡觉, so pin the real meaning.
            new FixRule { Wrong = "\u4e00\u76f4\u7761\u5230\u7761\u89c9", Right = "\u7761\u524d\u4e00\u76f4\u60a0\u95f2\u5730\u5f85\u7740", OnlyWhenSourceHas = "\u307e\u3063\u305f\u308a" },
            new FixRule { Wrong = "\u8eba\u7740\u7761\u89c9", Right = "\u7761\u524d\u4e00\u76f4\u60a0\u95f2\u5730\u5f85\u7740", OnlyWhenSourceHas = "\u307e\u3063\u305f\u308a" },
            // マヨスパ is a proper noun (room/term): keep the original, don't transliterate it.
            new FixRule { Wrong = "\u9a6c\u7ea6\u65af\u5e15", Right = "\u30de\u30e8\u30b9\u30d1", OnlyWhenSourceHas = "\u30de\u30e8\u30b9\u30d1" },
            new FixRule { Wrong = "\u8ff7\u60d1spa", Right = "\u30de\u30e8\u30b9\u30d1", OnlyWhenSourceHas = "\u30de\u30e8\u30b9\u30d1" },
            // MTG in this game is "meeting"; the engine renders it as the card game.
            new FixRule { Wrong = "\u4e07\u667a\u724c", Right = "MTG", OnlyWhenSourceHas = "MTG" },
            new FixRule { Wrong = "\u9b54\u6cd5\u98ce\u4e91\u4f1a", Right = "MTG", OnlyWhenSourceHas = "MTG" },
            // おしごとハッピー残業 = "happy at work, still doing overtime".
            new FixRule { Wrong = "\u5feb\u4e50\u5de5\u4f5c\u52a0\u73ed", Right = "\u5de5\u4f5c\u5f00\u5fc3\uff0c\u52a0\u73ed\u4e2d", OnlyWhenSourceHas = "\u304a\u3057\u3054\u3068\u30cf\u30c3\u30d4\u30fc" },
            new FixRule { Wrong = "\u5de5\u4f5c\u5feb\u4e50\u52a0\u73ed", Right = "\u5de5\u4f5c\u5f00\u5fc3\uff0c\u52a0\u73ed\u4e2d", OnlyWhenSourceHas = "\u304a\u3057\u3054\u3068\u30cf\u30c3\u30d4\u30fc" },
            new FixRule { Wrong = "\u5feb\u4e50\u7684\u5de5\u4f5c\u52a0\u73ed", Right = "\u5de5\u4f5c\u5f00\u5fc3\uff0c\u52a0\u73ed\u4e2d", OnlyWhenSourceHas = "\u304a\u3057\u3054\u3068\u30cf\u30c3\u30d4\u30fc" },
            // おシャワ = shower (user wording: 洗澡); 腹パンおしご = full belly, off to work.
            new FixRule { Wrong = "\u4e43\u6c99\u534e", Right = "\u6d17\u6fa1", OnlyWhenSourceHas = "\u304a\u30b7\u30e3\u30ef" },
            new FixRule { Wrong = "\u57ab\u809a\u5b50", Right = "\u5403\u9971\u4e86\u53bb\u5de5\u4f5c", OnlyWhenSourceHas = "\u8179\u30d1\u30f3" },
            // SNSでどんなカスタムしているか情報収集しなければ -> the engine asked "what info to collect".
            new FixRule { Wrong = "\u8981\u6536\u96c6\u600e\u6837\u7684\u5b9a\u5236\u4fe1\u606f", Right = "\u5f97\u6536\u96c6\u5927\u5bb6\u505a\u4e86\u4ec0\u4e48\u81ea\u5b9a\u4e49\u88c5\u626e\u7684\u60c5\u62a5", OnlyWhenSourceHas = "\u60c5\u5831\u53ce\u96c6" },
            new FixRule { Wrong = "\u8981\u6536\u96c6\u4ec0\u4e48\u6837\u7684\u5b9a\u5236\u4fe1\u606f", Right = "\u5f97\u6536\u96c6\u5927\u5bb6\u505a\u4e86\u4ec0\u4e48\u81ea\u5b9a\u4e49\u88c5\u626e\u7684\u60c5\u62a5", OnlyWhenSourceHas = "\u60c5\u5831\u53ce\u96c6" },
        };

        private static void LoadGlossaryIfChanged()
        {
            try
            {
                if (Time.realtimeSinceStartup < _nextGlossaryCheck) return;
                _nextGlossaryCheck = Time.realtimeSinceStartup + 5f;
                if (_glossaryPath == null) return;
                var t = File.Exists(_glossaryPath) ? File.GetLastWriteTimeUtc(_glossaryPath) : DateTime.MinValue;
                if (t == _glossaryTime && Glossary.Length > 0) return;
                _glossaryTime = t;
                var list = new List<FixRule>(BuiltinGlossary);
                if (File.Exists(_glossaryPath))
                {
                    foreach (var line in File.ReadLines(_glossaryPath, Encoding.UTF8))
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        string[] p = line.Split('\t');
                        string wrong = p[0];
                        string right = p.Length > 1 ? p[1] : "";
                        string cond = p.Length > 2 && p[2].Length > 0 ? p[2] : null;
                        list.Add(new FixRule { Wrong = wrong, Right = right, OnlyWhenSourceHas = cond });
                    }
                }
                // Swap the whole array so the worker threads never see a half-cleared list.
                Glossary = list.ToArray();
                MelonLogger.Msg("[InGameTranslate] glossary rules: " + Glossary.Length);
            }
            catch { }
        }

        /// <summary>Applies inbound corrections to a translation; <paramref name="source"/> is the
        /// original text (needed by rules that only fire in a given context).</summary>
        private static string ApplyGlossary(string s, string source)
        {
            var rules = Glossary;
            for (int i = 0; i < rules.Length; i++)
            {
                var r = rules[i];
                if (string.IsNullOrEmpty(r.Wrong)) continue;
                if (r.OnlyWhenSourceHas != null
                    && (source == null || source.IndexOf(r.OnlyWhenSourceHas, StringComparison.Ordinal) < 0)) continue;
                if (s.IndexOf(r.Wrong, StringComparison.Ordinal) >= 0) s = s.Replace(r.Wrong, r.Right ?? "");
            }
            return s;
        }

        // ---------- outbound fix table (Chinese -> JA/EN/KO) ----------

        /// <summary>
        /// Loads the embedded whole-sentence table (out_fixed.tsv: Chinese&lt;TAB&gt;lang&lt;TAB&gt;text).
        /// A hit returns that text unchanged, bypassing the online engine, so a sentence the engine
        /// keeps mistranslating (wrong subject, wrong direction of 来/去, missing 私のところ, ...)
        /// stays correct. The trailing punctuation of the key is optional when looking up.
        /// </summary>
        private static void LoadOutFixed()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string res = null;
                foreach (var n in asm.GetManifestResourceNames())
                {
                    if (n.EndsWith("out_fixed.tsv", StringComparison.OrdinalIgnoreCase)) { res = n; break; }
                }
                if (res == null) { MelonLogger.Warning("[InGameTranslate] embedded out_fixed.tsv not found"); return; }
                using (var s = asm.GetManifestResourceStream(res))
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        string[] p = line.Split('\t');
                        if (p.Length < 3) continue;
                        string src = p[0].Trim(), lang = p[1].Trim().ToLowerInvariant(), dst = p[2];
                        if (src.Length == 0 || lang.Length == 0 || dst.Length == 0) continue;
                        string key = lang + "\u0001" + src;
                        OutFixed[key] = dst;
                        string noTail = src.TrimEnd(FixedTail);
                        if (noTail.Length != src.Length && noTail.Length > 0) OutFixed[lang + "\u0001" + noTail] = dst;
                    }
                }
                MelonLogger.Msg("[InGameTranslate] out fixed sentences: " + OutFixed.Count);
            }
            catch (Exception e)
            {
                MelonLogger.Error("[InGameTranslate] load out_fixed failed: " + e);
            }
        }

        /// <summary>Whole-sentence lookup for TranslateOut; null when the text is not pinned.</summary>
        private static string LookupOutFixed(string text, string lang)
        {
            if (OutFixed.Count == 0 || string.IsNullOrEmpty(text)) return null;
            string t = text.Trim();
            if (t.Length == 0) return null;
            string v;
            if (OutFixed.TryGetValue(lang + "\u0001" + t, out v)) return v;
            string noTail = t.TrimEnd(FixedTail);
            if (noTail.Length != t.Length && noTail.Length > 0
                && OutFixed.TryGetValue(lang + "\u0001" + noTail, out v)) return v;
            return null;
        }

        /// <summary>
        /// Loads the embedded whole-sentence inbound table (in_fixed.tsv: Japanese&lt;TAB&gt;Chinese).
        /// A hit returns that Chinese directly and bypasses the engine, so short replies the engine
        /// mangles ("です！" came back as a bare "!") stay correct. Trailing punctuation is optional.
        /// </summary>
        private static void LoadInFixed()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string res = null;
                foreach (var n in asm.GetManifestResourceNames())
                {
                    if (n.EndsWith("in_fixed.tsv", StringComparison.OrdinalIgnoreCase)) { res = n; break; }
                }
                if (res == null) { MelonLogger.Warning("[InGameTranslate] embedded in_fixed.tsv not found"); return; }
                using (var s = asm.GetManifestResourceStream(res))
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        string[] p = line.Split('\t');
                        if (p.Length < 2) continue;
                        string src = p[0].Trim(), dst = p[1];
                        if (src.Length == 0 || dst.Length == 0) continue;
                        InFixed[src] = dst;
                        string noTail = src.TrimEnd(FixedTail);
                        if (noTail.Length != src.Length && noTail.Length > 0) InFixed[noTail] = dst;
                    }
                }
                MelonLogger.Msg("[InGameTranslate] in fixed sentences: " + InFixed.Count);
            }
            catch (Exception e)
            {
                MelonLogger.Error("[InGameTranslate] load in_fixed failed: " + e);
            }
        }

        /// <summary>Whole-sentence inbound lookup; strips the game's 《》 decoration before matching.</summary>
        private static string LookupInFixed(string text)
        {
            if (InFixed.Count == 0 || string.IsNullOrEmpty(text)) return null;
            string t = text.Trim().Trim('\u300a', '\u300b', '\u300c', '\u300d', '\u300e', '\u300f');
            if (t.Length == 0) return null;
            string v;
            if (InFixed.TryGetValue(t, out v)) return v;
            string noTail = t.TrimEnd(FixedTail);
            if (noTail.Length != t.Length && noTail.Length > 0 && InFixed.TryGetValue(noTail, out v)) return v;
            return null;
        }

        /// <summary>Hot-reloads out_glossary.tsv (5s) on the main thread into an immutable array.</summary>
        private static void LoadOutGlossaryIfChanged()
        {
            try
            {
                if (Time.realtimeSinceStartup < _nextOutGlossaryCheck) return;
                _nextOutGlossaryCheck = Time.realtimeSinceStartup + 5f;
                if (_outGlossaryPath == null || !File.Exists(_outGlossaryPath)) return;
                var t = File.GetLastWriteTimeUtc(_outGlossaryPath);
                if (t == _outGlossaryTime) return;
                _outGlossaryTime = t;
                var list = new List<OutRule>();
                foreach (var line in File.ReadLines(_outGlossaryPath, Encoding.UTF8))
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] p = line.Split('\t');
                    if (p.Length < 3) continue;
                    string from = p[0], lang = p[1].Trim().ToLowerInvariant(), to = p[2];
                    if (from.Length == 0 || to.Length == 0) continue;
                    string disp = p.Length >= 4 ? p[3] : null;
                    if (!string.IsNullOrEmpty(disp)) disp = disp.Trim();
                    list.Add(new OutRule { From = from, Lang = lang, To = to, Display = disp });
                }
                OutRules = list.ToArray();
                MelonLogger.Msg("[InGameTranslate] out glossary rules: " + OutRules.Length);
            }
            catch { }
        }

        /// <summary>
        /// Rewrites the Chinese source so the target word is already in the requested language
        /// (e.g. 头像 -> アバター for ja) before it goes to the engine - this is what stops the
        /// engine from picking a wrong word like 画像/アイコン for 头像.
        /// </summary>
        private static string ApplyOutGlossary(string text, string lang)
        {
            var rules = OutRules;
            if (rules.Length == 0 || string.IsNullOrEmpty(text) || string.IsNullOrEmpty(lang)) return text;
            for (int i = 0; i < rules.Length; i++)
            {
                var r = rules[i];
                if (r.Lang != "*" && r.Lang != lang) continue;
                if (text.IndexOf(r.From, StringComparison.Ordinal) >= 0) text = text.Replace(r.From, r.To);
            }
            return text;
        }

        /// <summary>
        /// Optional 4th-column substitution applied to the FINISHED outbound translation. The source
        /// injection (ApplyOutGlossary) is what keeps the machine translation grammatical, but the
        /// engine can drop or re-script the injected word (e.g. hiragana "ことり" disappears, katakana
        /// "コトリ" survives). So a rule may inject a machine-friendly form and then declare the exact
        /// text to show (e.g. inject "コトリ", display "ことり").
        /// </summary>
        private static string ApplyOutDisplay(string result, string lang)
        {
            var rules = OutRules;
            if (rules.Length == 0 || string.IsNullOrEmpty(result) || string.IsNullOrEmpty(lang)) return result;
            for (int i = 0; i < rules.Length; i++)
            {
                var r = rules[i];
                if (string.IsNullOrEmpty(r.Display)) continue;
                if (r.Lang != "*" && r.Lang != lang) continue;
                if (r.To.Length > 0 && result.IndexOf(r.To, StringComparison.Ordinal) >= 0)
                    result = result.Replace(r.To, r.Display);
            }
            return result;
        }

        // ---------- records (text log: every translation + every player text seen) ----------

        /// <summary>
        /// Adds one row to the record panel (+ record.tsv). <paramref name="sender"/> is the chat /
        /// nameplate owner captured when the game set the text, or null for own-nameplate texts.
        /// </summary>
        private static void Record(string source, string translation, string engine, SenderInfo sender)
        {
            try
            {
                string sname = sender != null ? (sender.Name ?? "") : "";
                if (!RecordSet.Add(engine + "\u0001" + sname + "\u0001" + source)) return;
                RecordBuf.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append('\t')
                         .Append(engine).Append('\t').Append(Esc(source)).Append('\t').Append(Esc(translation))
                         .Append('\t').Append(Esc(sname)).Append('\n');
                Recs.Add(new Rec
                {
                    Time = DateTime.Now,
                    Source = source,
                    Target = translation,
                    Engine = engine,
                    SenderName = sender != null ? sender.Name : null,
                    SenderIcon = sender != null ? sender.Icon : null,
                    OwnPending = sender != null && sender.IsOwn && string.IsNullOrEmpty(sender.Name)
                });
                if (Recs.Count > MAX_RECS) Recs.RemoveAt(0);
                _dirty = true;
            }
            catch { }
        }

        // ---------- late own-profile backfill ----------
        // Your own profile (name/avatar) is only broadcast outbound ~30s after entering the room, so
        // messages you sent before that were logged with no sender (your chat bubble is blank for you,
        // and your own mission plate has no name field at all). Once the profile shows up, fill those
        // rows in so the record panel shows your name/avatar on them too.
        private static bool _ownBackfilled;

        private static void BackfillOwn()
        {
            try
            {
                string n; Sprite ic;
                ProfileCache.GetOwn(out n, out ic);
                if (string.IsNullOrEmpty(n)) return;   // profile not broadcast yet -> keep waiting
                _ownBackfilled = true;

                int filled = 0;
                for (int i = 0; i < Recs.Count; i++)
                {
                    var r = Recs[i];
                    if (r == null || !r.OwnPending) continue;
                    r.SenderName = n;
                    if (r.SenderIcon == null) r.SenderIcon = ic;
                    r.OwnPending = false;
                    filled++;
                }
                if (filled > 0)
                {
                    try { RecordPanel.RefreshIfVisible(); } catch { }
                    VMsg("[InGameTranslate] backfilled own profile on " + filled + " record(s): " + n);
                }
            }
            catch { }
        }

        private static void RecordSeen(string value)
        {
            try
            {
                if (!SeenSet.Add(value)) return;
                SeenBuf.Append(Esc(value)).Append('\n');
                _dirty = true;
            }
            catch { }
        }

        private static void FlushRecords()
        {
            if (RecordBuf.Length > 0)
            {
                File.AppendAllText(_recordPath, RecordBuf.ToString(), new UTF8Encoding(false));
                RecordBuf.Clear();
            }
            if (SeenBuf.Length > 0)
            {
                File.AppendAllText(_seenPath, SeenBuf.ToString(), new UTF8Encoding(false));
                SeenBuf.Clear();
            }
        }

        // ---------- public entry from the patch ----------

        internal static void OnTextSet(TMP_Text inst, string value)
        {
            if (!Enabled || _suppress) return;
            if (inst == null) return;
            if (string.IsNullOrEmpty(value)) return;
            if (OnlyPlayerContent && !IsPlayerContent(inst)) return;
            if (IsSenderNameText(inst))                      // sender names stay original (chat + nameplate)
            {
                if (Verbose) VMsg("[InGameTranslate] skip name: " + Trunc(value));
                return;
            }
            if (IsPlaceholder(value)) return;                // prefab sample text ("Player Name" / "Message sample ...")
            if (IsInputFieldText(inst)) return;              // never rewrite what the player is typing
            if (Verbose && LooksForeign(value)) RecordSeen(value);
            if (value.Length < 2 || value.Length > MAX_LEN) { if (Verbose) VMsg("[InGameTranslate] skip len: " + Trunc(value)); return; }
            if (Translated.Contains(value)) { if (Verbose) VMsg("[InGameTranslate] skip already: " + Trunc(value)); return; }

            SenderInfo sender = CaptureSender(inst);         // may be null (own mission plate, ...)

            // Our own message coming back from the server: we already know the Chinese the user
            // typed (the 中->外 panel translated it), so show that instead of translating it again.
            string ownSrc;
            if (TryRecoverOwn(value, out ownSrc))
            {
                if (sender == null) sender = new SenderInfo();
                FillOwn(sender);
                // No "already applied" guard here: the game resets our own bubble back to the
                // original text when you click elsewhere, and ApplyIfShowing below re-applies the
                // translation whenever the label is showing the original again.
                ApplyQueue.Enqueue(new ApplyJob { Inst = inst, Text = value, Sender = sender, Preset = ownSrc });
                return;
            }

            // Pinned inbound sentence (in_fixed.tsv). Checked before the "is this Chinese" verdict
            // too, so a pure-Han Japanese reply can still be pinned.
            string pin = LookupInFixed(value);
            if (pin != null)
            {
                AddWaiter(value, inst, sender);
                if (!InQueue.Add(value)) return;
                ApplyQueue.Enqueue(new ApplyJob { Inst = inst, Text = value, Sender = sender, Preset = pin, Engine = "fixed" });
                return;
            }

            if (!NeedsTranslation(value))
            {
                // Chinese player MESSAGE (chat text / mission text). It needs no translation but
                // the user wants it in the record panel too, so log it as an "orig" row. Only real
                // message labels count - the chat cell's time label ("07:24") is player content as
                // well and used to be logged here, which produced a second, empty-looking row per
                // message (with the sender's avatar) even when nobody spoke.
                if (IsMessageText(inst))
                {
                    // Traditional Chinese is "already Chinese" for the language test, but the game
                    // (and the user) reads Simplified, so convert it offline and show it like a
                    // translation. The conversion never touches non-Han characters.
                    string simp = ToSimplified(value);
                    if (simp != value)
                    {
                        ApplyQueue.Enqueue(new ApplyJob { Inst = inst, Text = value, Sender = sender, Preset = simp, Engine = "t2s" });
                        return;
                    }
                    // TEMPORARY: also dump the node chain for Chinese (untranslated) nameplate texts,
                    // so we can see whether their bubble is big because of us or the game.
                    if (FindNameplateView(inst) != null) NpDiagChain(inst, "CNCHAIN");
                    FitAndRefitNameplate(inst);   // keep the mission box height right when the text changes
                    Record(value, value, "orig", sender);
                }
                return;
            }
            // Register every label showing this text as a waiter BEFORE the queue dedupe: same-frame
            // duplicates (chat bubble + overhead nameplate share one message) used to be dropped by
            // InQueue and stayed untranslated until the next rescan.
            AddWaiter(value, inst, sender);
            if (!InQueue.Add(value)) return;
            ApplyQueue.Enqueue(new ApplyJob { Inst = inst, Text = value, Sender = sender });
        }

        /// <summary>
        /// True for the "name" label of a nameplate or a chat cell. Names are shown as the record's
        /// sender, never translated (user request, 2026-09-29).
        /// </summary>
        private static bool IsSenderNameText(TMP_Text inst)
        {
            try
            {
                var np = FindNameplateView(inst);
                // The nameplate's status/mission line is player text, never a name. Check it first:
                // some prefab variants name that node "NameText" too, which used to silence it.
                if (np != null && SameTmp(np._myMissionText, inst)) return false;
                if (LooksLikeNameplateName(inst)) return true;
                if (np != null && (inst.gameObject.name == "NameText" || SameTmp(np._nameText, inst))) return true;
                var cell = FindChatCell(inst);
                if (cell != null && SameTmp(cell._nameText, inst)) return true;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Finds the nameplate view by walking the transform parents. (`GetComponentInParent<T>()`
        /// returns null for this particular view type in IL2CPP, while walking parents with
        /// GetComponent works - proven by the v0.9.36 runtime diagnostic.)
        /// </summary>
        private static NpView FindNameplateView(TMP_Text inst)
        {
            try
            {
                Transform t = inst.transform;
                for (int i = 0; i < 14 && t != null; i++)
                {
                    NpView v = t.GetComponent<NpView>();
                    if (v != null) return v;
                    t = t.parent;
                }
            }
            catch { }
            return null;
        }

        private static Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatCellObject.TextChatCellObjectView FindChatCell(TMP_Text inst)
        {
            try
            {
                Transform t = inst.transform;
                for (int i = 0; i < 14 && t != null; i++)
                {
                    var v = t.GetComponent<Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatCellObject.TextChatCellObjectView>();
                    if (v != null) return v;
                    t = t.parent;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Reads the speaker of a chat message / overhead mission from the owning view. Chat cells
        /// carry the avatar sprite; nameplates only carry a name (the sprite is filled in later from
        /// ProfileCache by name).
        /// </summary>
        private static SenderInfo CaptureSender(TMP_Text inst)
        {
            try
            {
                var cell = FindChatCell(inst);
                if (cell != null)
                {
                    var s = new SenderInfo();
                    try { if (cell._nameText != null) s.Name = cell._nameText.text; } catch { }
                    try { if (cell._iconImage != null) s.Icon = cell._iconImage.sprite; } catch { }
                    // The game leaves your OWN message bubbles without name/icon - fill in your profile.
                    if (string.IsNullOrEmpty(s.Name) && s.Icon == null) FillOwn(s);
                    ProfileCache.AddName(s.Name);   // protect this name from the translation engine
                    return (s.Name != null || s.Icon != null) ? s : null;
                }

                var np = FindNameplateView(inst);
                if (np != null)
                {
                    var s = new SenderInfo();
                    try { if (np._nameText != null) s.Name = np._nameText.text; } catch { }
                    if (string.IsNullOrEmpty(s.Name)) FillOwn(s);
                    ProfileCache.AddName(s.Name);   // protect this name from the translation engine
                    return (s.Name != null || s.Icon != null) ? s : null;
                }

                // The local player's own mission plate (MyMissionPlateObjectView). Per dump.cs this
                // view has ONLY `_myMissionText` - no name / icon field at all (the game never shows
                // your own name above your own mission), so your own mission never matched a chat
                // cell or a nameplate and was logged with no sender. It is always YOU.
                if (IsOwnMissionPlate(inst))
                {
                    var s = new SenderInfo();
                    FillOwn(s);
                    return s;   // non-null even before the profile arrives, so the row can be backfilled
                }
            }
            catch { }
            return null;
        }

        /// <summary>Walks the transform parents looking for our own mission plate. Ancestor walk
        /// (not GetComponentInParent) - that call returns null for some of these IL2CPP views.</summary>
        private static bool IsOwnMissionPlate(TMP_Text inst)
        {
            try
            {
                Transform t = inst.transform;
                for (int i = 0; i < 14 && t != null; i++)
                {
                    if (t.GetComponent<Il2CppProject.HomeScene.RoomMultiScene.MyMissionPlateObject.MyMissionPlateObjectView>() != null) return true;
                    t = t.parent;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Fills a sender with the local player's own profile (name/avatar) when the game
        /// left your own message bubble blank.</summary>
        private static void FillOwn(SenderInfo s)
        {
            try
            {
                if (s == null) return;
                s.IsOwn = true;
                string n; Sprite ic;
                ProfileCache.GetOwn(out n, out ic);
                if (!_fillOwnDiag)
                {
                    _fillOwnDiag = true;
                    try
                    {
                        if (_npDiagPath != null)
                            File.AppendAllText(_npDiagPath, DateTime.Now.ToString("HH:mm:ss")
                                + "\tFILLOWN myName=" + (n ?? "null") + " hasIcon=" + (ic != null) + "\n", new UTF8Encoding(false));
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(s.Name)) s.Name = n;
                if (s.Icon == null) s.Icon = ic;
            }
            catch { }
        }

        private static bool _fillOwnDiag;

        /// <summary>
        /// True only for a real message label: a chat cell's message text, a nameplate's mission
        /// text, or the owner's own mission plate. The chat cell's time label ("07:24") and name
        /// label are player content too, but must not be logged as records on their own.
        /// </summary>
        private static bool IsMessageText(TMP_Text inst)
        {
            try
            {
                var cell = FindChatCell(inst);
                if (cell != null) return SameTmp(cell._messageText, inst);

                var np = FindNameplateView(inst);
                if (np != null) return SameTmp(np._myMissionText, inst);

                if (inst.GetComponentInParent<Il2CppProject.HomeScene.RoomMultiScene.MyMissionPlateObject.MyMissionPlateObjectView>() != null) return true;
            }
            catch { }
            return false;
        }

        private static bool SameTmp(TMP_Text a, TMP_Text b)
        {
            if (a == null || b == null) return false;
            try { return a.GetInstanceID() == b.GetInstanceID(); } catch { return false; }
        }

        // ---------- player-content filter (TMP hierarchy) ----------
        // We used to match ancestor *names* ("nameplate", "textchat", ...). That was far too loose:
        // EVERY widget under a TextChat prefab matched, so the chat option menu (kick / pin / block /
        // add task) and preview/sample texts were translated as well (found in record.tsv). Now we
        // match the real view components, and explicitly reject the chat widget's option menu and
        // settings / preview dummy nodes.

        private static readonly Dictionary<int, bool> PlayerCache = new Dictionary<int, bool>();

        private static readonly string[] BlockedNames = {
            "optionmenu", "widgetoption", "setting", "notification", "sample", "preview", "dummy", "template"
        };

        /// <summary>
        /// Structural test: the nameplate bubble is "Background/{MyMissionText, ..., NameText}", so
        /// the name node is a (direct) child of "Background" named "NameText". Works without the
        /// view component (RefitNameplate already relies on this same layout).
        /// </summary>
        private static bool LooksLikeNameplateName(TMP_Text inst)
        {
            try
            {
                Transform t = inst.transform;
                for (int i = 0; i < 3 && t != null; i++)
                {
                    Transform p = t.parent;
                    if (p != null && p.name == "Background" && t.name == "NameText") return true;
                    t = p;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Name check that also uses the view's own name-text field (authoritative).</summary>
        private static bool IsNameplateNameNode(TMP_Text inst, NpView npv)
        {
            if (LooksLikeNameplateName(inst)) return true;
            try
            {
                if (npv != null && (inst.gameObject.name == "NameText" || SameTmp(npv._nameText, inst))) return true;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// True when the TMP is player-generated text on screen: an overhead name / mission plate,
        /// a real chat message cell, or a pinned chat message. Cached per instance id.
        /// </summary>
        private static bool IsPlayerContent(TMP_Text inst)
        {
            int id = 0;
            try { id = inst.GetInstanceID(); } catch { }
            if (id != 0)
            {
                bool cached;
                if (PlayerCache.TryGetValue(id, out cached)) return cached;
            }

            // names stay untranslated by user request
            if (LooksLikeNameplateName(inst))
            {
                if (id != 0)
                {
                    if (PlayerCache.Count > 4000) PlayerCache.Clear();
                    PlayerCache[id] = false;
                }
                return false;
            }

            bool found = false, blocked = false;
            string foundOn = null, blockedOn = null;
            NpView npv = null;
            try
            {
                Transform t = inst.transform;
                for (int i = 0; i < 14 && t != null; i++)
                {
                    string n = t.name;
                    if (!string.IsNullOrEmpty(n))
                    {
                        string ln = n.ToLowerInvariant();
                        for (int k = 0; k < BlockedNames.Length; k++)
                        {
                            if (ln.IndexOf(BlockedNames[k], StringComparison.Ordinal) >= 0) { blocked = true; blockedOn = n; break; }
                        }
                    }

                    // overhead name / own mission plate / real chat message / pinned chat message
                    NpView nv = t.GetComponent<NpView>();
                    if (nv != null) { found = true; foundOn = n; if (npv == null) npv = nv; }
                    if (t.GetComponent<Il2CppProject.HomeScene.RoomMultiScene.MyMissionPlateObject.MyMissionPlateObjectView>() != null
                        || t.GetComponent<Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatCellObject.TextChatCellObjectView>() != null
                        || t.GetComponent<Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatPinnedCellObject.TextChatPinnedCellObjectView>() != null)
                    { found = true; foundOn = n; }

                    // the chat widget's option menu (kick / pin / block / add task) is NOT player content
                    if (t.GetComponent<Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatWidgetOptionObject.TextChatWidgetOptionObjectView>() != null)
                    { blocked = true; blockedOn = n; }

                    t = t.parent;
                }
            }
            catch { }

            if (npv != null)
            {
                // the nameplate's own name text is not player content (user wants names untranslated)
                if (IsNameplateNameNode(inst, npv))
                {
                    if (id != 0)
                    {
                        if (PlayerCache.Count > 4000) PlayerCache.Clear();
                        PlayerCache[id] = false;
                    }
                    return false;
                }
            }

            bool result = found && !blocked;
            if (Verbose) LogPlayerMatch(inst, result, foundOn, blockedOn);

            if (id != 0)
            {
                if (PlayerCache.Count > 4000) PlayerCache.Clear();
                PlayerCache[id] = result;
            }
            return result;
        }

        private static readonly HashSet<string> Placeholders = new HashSet<string> {
            "Player Name", "Message sample", "Message sample \nHello World!", "New Text"
        };

        /// <summary>
        /// The nameplate / mission-plate prefabs carry sample text ("Player Name",
        /// "Message sample \nHello World!") until the game fills in the real data. Those live inside
        /// real player-content nodes, so the type filter lets them through - skip them by text.
        /// </summary>
        private static bool IsPlaceholder(string value)
        {
            try
            {
                string t = value.Trim();
                if (Placeholders.Contains(t)) return true;
                if (t.StartsWith("Message sample", StringComparison.Ordinal)) return true;
                if (t.StartsWith("Player Name", StringComparison.Ordinal)) return true;
            }
            catch { }
            return false;
        }

        private static readonly HashSet<string> _loggedMatch = new HashSet<string>();

        /// <summary>F3 diagnostic: which ancestor decided the player-content verdict (deduped).</summary>
        private static void LogPlayerMatch(TMP_Text inst, bool result, string foundOn, string blockedOn)
        {
            try
            {
                string key = (result ? "Y:" : "N:") + (foundOn ?? "-") + "|" + (blockedOn ?? "-");
                if (!_loggedMatch.Add(key)) return;
                if (_loggedMatch.Count > 300) _loggedMatch.Clear();
                string txt = "";
                try { txt = inst != null ? (inst.text ?? "") : ""; } catch { }
                txt = txt.Replace("\n", "\\n");
                if (txt.Length > 30) txt = txt.Substring(0, 30) + "...";
                MelonLogger.Msg("[InGameTranslate] playercontent=" + (result ? "yes" : "no")
                    + " foundOn=" + (foundOn ?? "-") + " blockedOn=" + (blockedOn ?? "-") + " text=" + txt);
            }
            catch { }
        }

        /// <summary>
        /// True when the TMP is the text component of a TMP_InputField (the game's own chat box,
        /// room-name box, ...). Replacing text there would rewrite what the player is typing.
        /// </summary>
        private static readonly Dictionary<int, bool> InputFieldCache = new Dictionary<int, bool>();

        private static bool IsInputFieldText(TMP_Text inst)
        {
            int id = 0;
            try { id = inst.GetInstanceID(); } catch { }
            if (id != 0)
            {
                bool cached;
                if (InputFieldCache.TryGetValue(id, out cached)) return cached;
            }
            bool result = false;
            try { result = inst.GetComponentInParent<TMP_InputField>() != null; } catch { }
            if (id != 0)
            {
                if (InputFieldCache.Count > 4000) InputFieldCache.Clear();
                InputFieldCache[id] = result;
            }
            return result;
        }

        private static float _nextRescan;

        // Per-instance last value seen by the catch-up scan. OnTextSet is expensive
        // (it walks the transform parents), and a room can hold thousands of labels,
        // so re-feeding every unchanged label each scan was a periodic hitch.
        private static readonly Dictionary<int, string> RescanSeen = new Dictionary<int, string>();

        /// <summary>Push every on-screen player text through the normal translate path (dedup is inside).</summary>
        internal static void RescanPlayerText()
        {
            try
            {
                if (!Enabled) return;

                // Texts stuck "in flight" for far too long (a dead worker / timeout) would otherwise
                // block that exact text forever - release them so the scan below can retry.
                if (PendingSince.Count > 0)
                {
                    float now = Time.realtimeSinceStartup;
                    var stale = new List<string>();
                    foreach (var kv in PendingSince) if (now - kv.Value > 45f) stale.Add(kv.Key);
                    for (int i = 0; i < stale.Count; i++) { Pending.Remove(stale[i]); PendingSince.Remove(stale[i]); }
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var texts = Resources.FindObjectsOfTypeAll<TMP_Text>();
                if (texts == null) return;
                int changed = 0;
                for (int i = 0; i < texts.Length; i++)
                {
                    var t = texts[i];
                    if (t == null) continue;
                    string v;
                    try { v = t.text; } catch { continue; }
                    if (string.IsNullOrEmpty(v)) continue;

                    int id = 0;
                    try { id = t.GetInstanceID(); } catch { }
                    if (id != 0)
                    {
                        string last;
                        if (RescanSeen.TryGetValue(id, out last) && last == v) continue;
                        RescanSeen[id] = v;
                        if (RescanSeen.Count > 8000) RescanSeen.Clear();
                    }
                    changed++;
                    OnTextSet(t, v);
                }
                if (Verbose) MelonLogger.Msg("[InGameTranslate] catch-up scan: " + texts.Length + " texts, " + changed + " changed, " + sw.ElapsedMilliseconds + " ms");
            }
            catch { }
        }

        private static float _nextNameHarvest;

        /// <summary>
        /// Register the name of every player currently visible (overhead nameplates + chat cells) so
        /// that a name is protected even when we never translated a line from that player. Previously a
        /// name was only learned from a message we happened to translate, so a name mentioned by
        /// someone else could be handed to the engine. Runs on the main thread (~20s).
        /// </summary>
        internal static void HarvestNames()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var nps = Resources.FindObjectsOfTypeAll<NpView>();
                if (nps != null)
                    for (int i = 0; i < nps.Length; i++)
                    {
                        var np = nps[i];
                        if (np == null) continue;
                        try { if (np._nameText != null) ProfileCache.AddName(np._nameText.text); } catch { }
                    }
            }
            catch { }
            try
            {
                var cells = Resources.FindObjectsOfTypeAll<Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatCellObject.TextChatCellObjectView>();
                if (cells != null)
                    for (int i = 0; i < cells.Length; i++)
                    {
                        var c = cells[i];
                        if (c == null) continue;
                        try { if (c._nameText != null) ProfileCache.AddName(c._nameText.text); } catch { }
                    }
            }
            catch { }
            if (Verbose) MelonLogger.Msg("[InGameTranslate] harvest names " + sw.ElapsedMilliseconds + " ms");
        }

        private static void AddWaiter(string value, TMP_Text inst, SenderInfo sender)
        {
            if (value == null || inst == null) return;
            List<Waiter> list;
            if (!Waiters.TryGetValue(value, out list)) { list = new List<Waiter>(); Waiters[value] = list; }
            if (list.Count >= MAX_WAITERS) return;
            int iid = 0; try { iid = inst.GetInstanceID(); } catch { }
            for (int i = 0; i < list.Count; i++)
            {
                Waiter w = list[i];
                if (w == null || w.Inst == null) continue;
                if (ReferenceEquals(w.Inst, inst)) return;
                if (iid != 0)
                {
                    int j = 0; try { j = w.Inst.GetInstanceID(); } catch { }
                    if (j == iid) return;
                }
            }
            list.Add(new Waiter { Inst = inst, Sender = sender });
        }

        private static void StartWorker(string value, float now)
        {
            if (value == null || !Pending.Add(value)) return;
            PendingSince[value] = now;
            ThreadPool.QueueUserWorkItem(WorkerEntry, value);
        }

        private static void Enqueue(string value, TMP_Text inst, SenderInfo sender)
        {
            AddWaiter(value, inst, sender);
            float now = Time.realtimeSinceStartup;
            float ra;
            if (RetryAt.TryGetValue(value, out ra))
            {
                if (now < ra) return;               // a retry for this text is already scheduled
                RetryAt.Remove(value);
                FailedUntil.Remove(value);
            }
            if (Pending.Contains(value)) return;
            StartWorker(value, now);
        }

        private static void ApplyToWaiters(TMP_Text inst, string original, string translated)
        {
            ApplyIfShowing(inst, original, translated);
            List<Waiter> list;
            if (Waiters.TryGetValue(original, out list))
            {
                Waiters.Remove(original);
                if (list != null)
                    for (int i = 0; i < list.Count; i++)
                    {
                        Waiter w = list[i];
                        if (w != null) ApplyIfShowing(w.Inst, original, translated);
                    }
            }
        }

        private static void WorkerEntry(object state)
        {
            string value = (string)state;
            OnlineGate.Wait();
            try { Worker(value); }
            finally { OnlineGate.Release(); }
        }

        private static void Worker(string value)
        {
            string t = null;
            for (int attempt = 0; attempt < 2 && t == null; attempt++)
            {
                try { t = TranslateMixed(value); }
                catch (Exception e) { if (Verbose) MelonLogger.Warning("[InGameTranslate] online failed: " + e.Message); }
                if (t != null) t = ApplyGlossary(t, value);
                if (t == null && attempt == 0) Thread.Sleep(700);
            }
            Results.Enqueue(new Result { Original = value, Value = t });
        }

        // ---------- multi-language handling ----------

        private static bool IsHanLetter(char c) { return c >= '\u4e00' && c <= '\u9fff'; }

        private static bool IsLatinLetter(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'); }

        private static bool IsKana(char c) { return c >= '\u3040' && c <= '\u30ff'; }

        private static bool ContainsKana(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++) if (IsKana(s[i])) return true;
            return false;
        }

        // 0 = CJK (Han + kana, stays together), 1 = latin, 2 = other scripts, 3 = neutral/digits
        private static int ClassOf(char c)
        {
            if (IsKana(c) || IsHanLetter(c)) return 0;
            if (IsForeignLetter(c)) return 2;                 // hangul / cyrillic / thai / ...
            if (c >= '0' && c <= '9') return 3;               // digits join whatever run they sit in
            if (IsLatinLetter(c)) return 1;
            return 3;
        }

        /// <summary>
        /// Splits mixed-language text into script runs and translates the foreign ones:
        /// CJK runs containing kana are Japanese (translated whole); pure-Han runs are Chinese
        /// (kept); Hangul / Latin / other runs are translated. Prevents "only one language
        /// translated" on multi-language player text.
        /// </summary>
        private static string TranslateMixed(string text)
        {
            // Mask known player names FIRST so they neither split a script run (splitting used to
            // break the sentence grammar and duplicate the subject: "私はxingが悪意を…" came out as
            // "我xing我不认为我有恶意行为") nor get translated by the engine ("xing" alone -> 兴).
            // The engine keeps the neutral "[N]" marker verbatim, so the name is restored untouched.
            var maskMap = new List<KeyValuePair<string, string>>();
            // 2026-12-21: mask real TMP rich-text tags (<color=...>, <sprite ...>, </...>) as [n] markers
            // so engines never translate tag names/attributes. A plain "<3" is NOT a tag and stays in
            // the text (it used to make the whole message skip translation).
            string noTags = MaskTags(text, maskMap);
            string masked = MaskNames(noTags, maskMap);

            // Japanese sentences often embed a Latin name ("私はxingが…"). Sending the Latin run as
            // its own segment makes the engine translate the name ("xing" -> 兴) and duplicates the
            // subject. When kana is present, fold Latin runs into the CJK run so the WHOLE sentence
            // is translated at once (the engine keeps an embedded Latin name verbatim). Hangul/
            // Cyrillic mixes stay separate - sending a Han+Hangul mix whole was proven to garble.
            bool mergeLatin = ContainsKana(masked);

            var sb = new StringBuilder(masked.Length + 32);
            int i = 0, n = masked.Length;
            while (i < n)
            {
                int cls = ClassOf(masked[i]);
                if (mergeLatin && cls == 1) cls = 0;
                int j = i + 1;
                while (j < n)
                {
                    int cj = ClassOf(masked[j]);
                    if (mergeLatin && cj == 1) cj = 0;
                    if (cj == 3) { j++; continue; }           // neutral joins the current run
                    if (cj == cls) { j++; continue; }
                    break;
                }
                string seg = masked.Substring(i, j - i);
                bool hasKana = false;
                if (cls == 0) { for (int k = 0; k < seg.Length; k++) if (IsKana(seg[k])) { hasKana = true; break; } }
                // Pure-Han Japanese ("12時間", "大丈夫") has no kana: force the source language to ja,
                // otherwise the engine treats it as Chinese and echoes it back unchanged.
                bool jaHan = cls == 0 && !hasKana && LooksLikeJapaneseHan(seg);
                bool translate = cls == 1 || cls == 2 || hasKana || jaHan;
                if (!translate)
                {
                    sb.Append(seg);
                }
                else
                {
                    string send = seg.Trim();
                    if (cls == 2) send = TrimLeadingParticle(send);
                    string tr = null;
                    if (send.Length > 0)
                    {
                        try { tr = jaHan ? OnlineTranslate(send, "ja", "zh-CHS") : OnlineTranslate(send, "zh-CHS"); }
                        catch { }
                    }
                    sb.Append(string.IsNullOrEmpty(tr) ? seg : tr);
                }
                i = j;
            }

            string result = sb.ToString();
            if (maskMap.Count > 0)
                for (int k = 0; k < maskMap.Count; k++)
                    result = result.Replace(maskMap[k].Key, maskMap[k].Value);
            return result;
        }

        /// <summary>
        /// Replaces every known player name (longest first, case-insensitive) with a neutral "[N]"
        /// marker and records marker -&gt; original text, so the name survives the engine byte-for-byte
        /// and does not split a script run. Verified 2026-09-30: Youdao returns "[N]" unchanged and
        /// keeps a full sentence's meaning, while a name sent as its own segment gets translated.
        /// </summary>
        private static string MaskNames(string text, List<KeyValuePair<string, string>> map)
        {
            string[] names = ProfileCache.Names;
            if (names == null || names.Length == 0 || string.IsNullOrEmpty(text)) return text;

            var sb = new StringBuilder(text.Length + 16);
            int i = 0, n = text.Length;
            while (i < n)
            {
                int best = -1, bestLen = 0;
                for (int k = 0; k < names.Length; k++)
                {
                    string nm = names[k];
                    if (nm.Length == 0 || nm.Length > n - i) continue;
                    int p = text.IndexOf(nm, i, StringComparison.OrdinalIgnoreCase);
                    if (p >= 0 && (best < 0 || p < best)) { best = p; bestLen = nm.Length; }
                }
                if (best < 0) { sb.Append(text, i, n - i); break; }
                if (best > i) sb.Append(text, i, best - i);

                int idx = map.Count;
                string marker;
                do { marker = "[" + idx + "]"; idx++; }
                while (text.IndexOf(marker, StringComparison.Ordinal) >= 0 || MarkerUsed(map, marker));

                map.Add(new KeyValuePair<string, string>(marker, text.Substring(best, bestLen)));
                sb.Append(marker);
                i = best + bestLen;
            }
            return sb.ToString();
        }

        private static bool MarkerUsed(List<KeyValuePair<string, string>> map, string marker)
        {
            for (int k = 0; k < map.Count; k++) if (map[k].Key == marker) return true;
            return false;
        }

        // Korean particles. When a script run starts with one of these and the preceding run was
        // kept untranslated (e.g. the Han name in "星茫" + "은 정말 귀여워요..."), the particle is
        // orphaned at the head of the segment. Engines then hallucinate: Youdao returned
        // "《妈妈咪呀》真的很可爱。像天使一样。" for "은 정말 귀여워요. 천사 같아요." while the same
        // text without the bare particle translated correctly. Verified 2026-09-29.
        private static readonly HashSet<string> KoreanParticles = new HashSet<string>(StringComparer.Ordinal)
        {
            "\uc740", "\ub294", "\uc774", "\uac00", "\uc744", "\ub97c", "\uc758", "\uc5d0", "\uc640", "\uacfc",
            "\ub3c4", "\ub9cc", "\ub85c", "\uc73c\ub85c", "\uc5d0\uc11c", "\uc5d0\uac8c", "\uaed8", "\uaed8\uc11c",
            "\ud55c\ud14c", "\ubcf4\ub2e4", "\ucc98\ub7fc", "\ub9c8\ub2e4", "\ubc16\uc5d0", "\uc870\ucc28", "\ub9c8\uc800",
            "\ubd80\ud130", "\uae4c\uc9c0", "\uc73c\ub85c\uc11c", "\uc73c\ub85c\uc368", "\uc5d0\uc11c\ub294", "\uc5d0\uac8c\ub294"
        };

        /// <summary>Drops a leading standalone Korean particle so the engine never sees a bare particle.</summary>
        private static string TrimLeadingParticle(string s)
        {
            if (string.IsNullOrEmpty(s) || s[0] < '\uac00' || s[0] > '\ud7a3') return s;
            int sp = s.IndexOf(' ');
            if (sp <= 0) return s;                                   // no token boundary, leave it alone
            string head = s.Substring(0, sp);
            if (!KoreanParticles.Contains(head)) return s;
            string rest = s.Substring(sp + 1).TrimStart();
            return rest.Length == 0 ? s : rest;
        }

        internal static void Pump()
        {
            LoadGlossaryIfChanged();
            LoadOutGlossaryIfChanged();

            // Once our own profile (name/avatar) is broadcast, fill in the sender of records that were
            // created before it arrived (own mission plate / own chat bubble).
            if (!_ownBackfilled) BackfillOwn();

            // Texts that were set while translation was OFF (or before our hook was ready) never get
            // re-reported by the game, so they stayed untranslated forever. Re-scan the scene now and
            // then and push whatever player text is still foreign through the normal path.
            if (Enabled && Time.realtimeSinceStartup >= _nextRescan)
            {
                _nextRescan = Time.realtimeSinceStartup + 20f;
                RescanPlayerText();
            }

            // Keep the name list complete: register every visible player's name (nameplates + chat
            // cells), whether or not we ever translated a line from them.
            if (Time.realtimeSinceStartup >= _nextNameHarvest)
            {
                _nextNameHarvest = Time.realtimeSinceStartup + 20f;
                HarvestNames();
            }

            // 0) automatic retry for failed online translations (network hiccup / rate limit).
            //    The waiters are kept, so one transient failure no longer leaves that line untranslated.
            if (RetryAt.Count > 0)
            {
                float nowR = Time.realtimeSinceStartup;
                int started = 0;
                List<string> due = null;
                foreach (var kv in RetryAt)
                {
                    if (nowR >= kv.Value)
                    {
                        if (due == null) due = new List<string>();
                        due.Add(kv.Key);
                    }
                }
                if (due != null)
                {
                    for (int di = 0; di < due.Count; di++)
                    {
                        string key = due[di];
                        RetryAt.Remove(key);
                        float until;
                        if (FailedUntil.TryGetValue(key, out until) && nowR < until) { RetryAt[key] = until; continue; }
                        if (!Waiters.ContainsKey(key) || Pending.Contains(key)) continue;
                        if (started >= 2) { RetryAt[key] = nowR + 0.5f; continue; }
                        FailedUntil.Remove(key);
                        StartWorker(key, nowR);
                        started++;
                    }
                }
            }

            // 1) texts queued by the postfix: resolve and apply OUTSIDE the patched call stack.
            //    (Never set TMP text from inside the Harmony postfix - that re-enters the
            //     managed<->il2cpp trampoline and can overflow the stack.)
            while (ApplyQueue.Count > 0)
            {
                ApplyJob job = ApplyQueue.Dequeue();
                InQueue.Remove(job.Text);
                if (job.Preset != null)
                {
                    Record(job.Text, job.Preset, job.Engine ?? "own", job.Sender);
                    ApplyToWaiters(job.Inst, job.Text, job.Preset);
                    continue;
                }
                string dt;
                if (Cache.TryGetValue(job.Text, out dt) && dt != job.Text)
                {
                    dt = ApplyGlossary(dt, job.Text);
                    Record(job.Text, dt, "cache", job.Sender);
                    ApplyToWaiters(job.Inst, job.Text, dt);
                    continue;
                }
                if (UseBuiltinDict && Dict.TryGetValue(job.Text, out dt) && dt != job.Text)
                {
                    dt = ApplyGlossary(dt, job.Text);
                    Record(job.Text, dt, "dict", job.Sender);
                    ApplyToWaiters(job.Inst, job.Text, dt);
                    continue;
                }
                if (!OnlineEnabled) continue;
                float until;
                if (FailedUntil.TryGetValue(job.Text, out until) && Time.realtimeSinceStartup < until) continue;
                Enqueue(job.Text, job.Inst, job.Sender);
            }

            // 2) online results coming back from worker threads
            Result r;
            while (Results.TryDequeue(out r))
            {
                Pending.Remove(r.Original);
                List<Waiter> list;
                bool hasWaiters = Waiters.TryGetValue(r.Original, out list);
                if (hasWaiters) Waiters.Remove(r.Original);

                if (string.IsNullOrEmpty(r.Value) || r.Value == r.Original)
                {
                    Pending.Remove(r.Original);
                    PendingSince.Remove(r.Original);
                    int n;
                    FailCount.TryGetValue(r.Original, out n);
                    n++;
                    FailCount[r.Original] = n;
                    float nowF = Time.realtimeSinceStartup;
                    float delay = (n <= 1) ? 3f : ((n == 2) ? 6f : ((n == 3) ? 12f : ((n == 4) ? 24f : 60f)));
                    FailedUntil[r.Original] = nowF + delay;
                    if (hasWaiters && list != null && list.Count > 0)
                    {
                        Waiters[r.Original] = list;   // keep labels registered for the next retry
                        RetryAt[r.Original] = nowF + delay;
                    }
                    if (Verbose) MelonLogger.Msg("[InGameTranslate] failed (attempt " + n + "), retry in " + delay.ToString("0") + "s: " + Trunc(r.Original));
                    continue;
                }
                FailCount.Remove(r.Original);
                FailedUntil.Remove(r.Original);
                RetryAt.Remove(r.Original);

                Cache[r.Original] = r.Value;
                Translated.Add(r.Value);
                _dirty = true;
                if (Verbose) MelonLogger.Msg("[InGameTranslate] " + Trunc(r.Original) + " => " + Trunc(r.Value));

                if (hasWaiters && list != null)
                {
                    // One record per distinct speaker (two people can send the exact same line).
                    var recorded = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var w in list)
                    {
                        string nm = w.Sender != null ? (w.Sender.Name ?? "") : "";
                        if (recorded.Add(nm)) Record(r.Original, r.Value, "online", w.Sender);
                        ApplyIfShowing(w.Inst, r.Original, r.Value);
                    }
                }
                else
                {
                    Record(r.Original, r.Value, "online", null);
                }
            }
        }

        private static void ApplyIfShowing(TMP_Text inst, string original, string translated)
        {
            try
            {
                if (inst == null) return;
                string cur;
                try { cur = inst.text; } catch { return; }
                if (cur != original) return;
                Apply(inst, original, translated);
            }
            catch { }
        }

        private static void Apply(TMP_Text inst, string original, string translated)
        {
            if (inst == null) return;
            string display = ShowOriginal
                ? (string.IsNullOrEmpty(original) ? translated : "\u300a" + original + "\u300b\n" + translated)
                : translated;
            Translated.Add(display);
            _suppress = true;
            try { inst.text = display; }
            catch { }
            finally { _suppress = false; }
            if (ShowOriginal)
            {
                // Fit the (possibly two-line) mission box and let the game's own layout size the
                // bubble. No hand-written bubble size - that is what left pooled bubbles wide.
                FitAndRefitNameplate(inst);
            }
            RecalcChatCell(inst);
        }

        // ---------- chat cell layout ----------

        /// <summary>
        /// The chat list is a pooled/virtualized list. It sizes every cell from that cell's current
        /// height (TextChatListBehaviour.GetCellHeight / ForceRebuildContentLayout, and
        /// TextChatCellObjectView.InitView -> TextChatContentLayoutRecalculator.RecalculateLayout).
        /// All of that runs when the game sets the ORIGINAL text; our translation lands one frame
        /// later, so cells keep the old height and overlap until the list is re-rendered. Replaying
        /// the game's own recalculation fixes it in place.
        /// (Both members are public in the MelonLoader interop assemblies - verified with Cecil.)
        /// </summary>
        private static void RecalcChatCell(TMP_Text inst)
        {
            try
            {
                var cell = inst.GetComponentInParent<Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatCellObject.TextChatCellObjectView>();
                var list = inst.GetComponentInParent<Il2CppProject.HomeScene.RoomScene.TextChatObject.TextChatListBehaviour>();
                if (cell == null && list == null) return;

                try { Canvas.ForceUpdateCanvases(); } catch { }     // so the new text's preferred size is fresh

                if (cell != null)
                {
                    try
                    {
                        var recalc = cell._textChatContentLayoutRecalculator;
                        var root = cell._cellLayoutRootTransform;
                        if (recalc != null && root != null) recalc.RecalculateLayout(root);
                    }
                    catch { }
                }
                if (list != null) { try { list.ForceRebuildContentLayout(); } catch { } }
            }
            catch { }
        }

        // ---------- nameplate bubble sizing ----------

        private static string V2(Vector2 v) { return "(" + v.x.ToString("0.##") + "," + v.y.ToString("0.##") + ")"; }

        /// <summary>
        /// Let the nameplate's OWN layout re-fit the bubble (the prefab's Layout node has a
        /// HorizontalLayoutGroup + ContentSizeFitter). This is the approach the user confirmed as
        /// correct: we never hand-write the bubble size, so untranslated (pooled) bubbles are left
        /// completely alone and cannot be left wide.
        /// </summary>
        private static void RefitNameplate(TMP_Text inst)
        {
            try
            {
                if (inst == null) return;
                Transform bg = null, t = inst.transform;
                for (int i = 0; i < 3 && t != null; i++)
                {
                    if (t.name == "Background") { bg = t; break; }
                    t = t.parent;
                }
                if (bg == null) return;

                var bgRt = bg.GetComponent<RectTransform>();
                if (bgRt != null) LayoutRebuilder.ForceRebuildLayoutImmediate(bgRt);
                var par = bg.parent;
                if (par != null)
                {
                    var prt = par.GetComponent<RectTransform>();
                    if (prt != null) LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
                }
            }
            catch { }
        }

        /// <summary>Give the mission text box its real (possibly two-line) height. The prefab pins
        /// MyMissionText's LayoutElement to a single line (preferredHeight = minHeight = 20), so our
        /// "《original》\ntranslated" display would otherwise overflow onto the name text. Only this one
        /// text box is touched - never the bubble size.</summary>
        private static void FitNameplateText(TMP_Text inst)
        {
            try
            {
                if (inst == null) return;
                // Measure the WHOLE text unconstrained (huge width) so the value never depends on the
                // box we are about to size - using inst.preferredHeight fed back into itself and grew
                // the bubble a bit on every re-apply (39 -> 68, the "bubble too tall" report).
                float h = 0f;
                try { h = inst.GetPreferredValues(inst.text, 100000f, 0f).y; } catch { }
                if (h < 1f) { try { h = inst.preferredHeight; } catch { } }
                if (h < 1f) return;
                var le = inst.GetComponent<LayoutElement>();
                if (le != null) { le.preferredHeight = h + 2f; le.minHeight = h + 2f; }
            }
            catch { }
        }

        /// <summary>Fit the mission box height and re-run the nameplate's own layout. Applies to the
        /// overhead nameplates AND the local player's own mission plate (same structure). We never
        /// touch the bubble's own size - the game's layout sizes it.</summary>
        private static void FitAndRefitNameplate(TMP_Text inst)
        {
            try
            {
                if (inst == null) return;
                if (FindNameplateView(inst) == null && !IsOwnMissionPlate(inst)) return;
                NpDiagChain(inst, "NFCHAIN");   // TEMPORARY: dump the translated bubble's node sizes
                FitNameplateText(inst);
                RefitNameplate(inst);
            }
            catch { }
        }

        // TEMPORARY: nameplate bubble sizes -> file (no console spam) for the "bubble too wide" report.
        // CNCHAIN is captured periodically: the snapshot taken inside set_text runs BEFORE the layout
        // pass, so it shows stale sizes. Time-gated so we can watch the bubble settle.
        private static readonly Dictionary<int, float> _cnChainLast = new Dictionary<int, float>();
        private static int _cnChainCount;

        /// <summary>Periodic dump of the TMP's ancestor chain (names/sizes/anchors/Image) to a file,
        /// used to compare the nameplate bubble's settled size against the text width.</summary>
        private static void NpDiagChain(TMP_Text inst, string tag)
        {
            try
            {
                if (_npDiagPath == null || inst == null) return;
                int id = inst.GetInstanceID();
                float now = Time.realtimeSinceStartup;
                float last;
                if (_cnChainLast.TryGetValue(id, out last) && now - last < 4f) return;
                if (_cnChainCount >= 80) return;
                _cnChainLast[id] = now;
                _cnChainCount++;

                var sb = new StringBuilder();
                Transform t = inst.transform;
                for (int i = 0; i < 7 && t != null; i++)
                {
                    var rt = t.GetComponent<RectTransform>();
                    bool hasImg = false;
                    try { hasImg = t.GetComponent<Image>() != null; } catch { }
                    sb.Append(i == 0 ? "" : " <- ").Append(t.name);
                    if (hasImg) sb.Append("[IMG]");
                    if (rt != null)
                    {
                        sb.Append("{sd=").Append(V2(rt.sizeDelta))
                          .Append(" r=").Append(V2(rt.rect.size))
                          .Append(" a=").Append(rt.anchorMin.x.ToString("0.##")).Append("-").Append(rt.anchorMax.x.ToString("0.##"))
                          .Append("/").Append(rt.anchorMin.y.ToString("0.##")).Append("-").Append(rt.anchorMax.y.ToString("0.##"))
                          .Append("}");
                    }
                    t = t.parent;
                }
                string extra = "";
                float pw = 0f, nw = 0f;
                try { pw = inst.preferredWidth; } catch { }
                try
                {
                    Transform bt = inst.transform;
                    for (int i = 0; i < 3 && bt != null; i++) { if (bt.name == "Background") break; bt = bt.parent; }
                    if (bt != null) { var nt = bt.Find("NameText"); if (nt != null) { var ntmp = nt.GetComponent<TMP_Text>(); if (ntmp != null) nw = ntmp.preferredWidth; } }
                }
                catch { }
                extra += " missionPrefW=" + pw.ToString("0.#") + " namePrefW=" + nw.ToString("0.#");
                File.AppendAllText(_npDiagPath, DateTime.Now.ToString("HH:mm:ss") + "\t" + tag + " text=" + Esc(inst.text) + extra + "\t" + sb + "\n", new UTF8Encoding(false));
            }
            catch { }
        }

        // ---------- language detection ----------

        private static bool NeedsTranslation(string s)
        {
            // 2026-12-21: only real TMP tags are ignored. Previously ANY '<' skipped the text, so
            // English chat with a "<3" heart (e.g. "tyy <3") was never translated.
            string plain = StripTags(s);
            if (plain.IndexOf("http://", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (plain.IndexOf("https://", StringComparison.OrdinalIgnoreCase) >= 0) return false;

            bool hasHan = false, hasForeign = false;
            int latinRun = 0, maxLatinRun = 0;
            for (int i = 0; i < plain.Length; i++)
            {
                char c = plain[i];
                if (IsForeignLetter(c)) hasForeign = true;
                else if (c >= '\u4e00' && c <= '\u9fff') hasHan = true;

                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
                {
                    latinRun++;
                    if (latinRun > maxLatinRun) maxLatinRun = latinRun;
                }
                else latinRun = 0;
            }
            if (hasForeign) return true;                     // Japanese / Korean / etc.
            if (hasHan) return LooksLikeJapaneseHan(plain);  // pure-Han Japanese ("12時間", "大丈夫")
            return maxLatinRun >= 3;                         // English / other latin text
        }

        // ---------- TMP rich-text tag helpers (v0.9.89) ----------

        /// <summary>True when s[i] starts a TMP rich-text tag (&lt;color=#fff&gt;, &lt;/color&gt;,
        /// &lt;sprite name="x"&gt;, &lt;size=20&gt;, ...). A plain "&lt;3" is NOT a tag.</summary>
        private static bool IsTmpTagAt(string s, int i, out int end)
        {
            end = -1;
            int n = s.Length;
            if (i < 0 || i >= n || s[i] != '<') return false;
            int j = i + 1;
            if (j < n && s[j] == '/') j++;
            if (j >= n) return false;
            char c0 = s[j];
            if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= 'A' && c0 <= 'Z'))) return false;
            int limit = Math.Min(n, i + 96);
            for (int k = j; k < limit; k++)
            {
                char c = s[k];
                if (c == '>') { end = k; return true; }
                if (c == '<' || c == '\n' || c == '\r') return false;
            }
            return false;
        }

        private static string StripTags(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('<') < 0) return s;
            int n = s.Length, end;
            StringBuilder sb = null;
            for (int i = 0; i < n; i++)
            {
                if (s[i] == '<' && IsTmpTagAt(s, i, out end))
                {
                    if (sb == null) { sb = new StringBuilder(n); sb.Append(s, 0, i); }
                    i = end;
                    continue;
                }
                if (sb != null) sb.Append(s[i]);
            }
            return sb == null ? s : sb.ToString();
        }

        private static string MaskTags(string text, List<KeyValuePair<string, string>> map)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text;
            int n = text.Length, end;
            StringBuilder sb = null;
            for (int i = 0; i < n; i++)
            {
                if (text[i] == '<' && IsTmpTagAt(text, i, out end))
                {
                    if (sb == null) { sb = new StringBuilder(n + 16); sb.Append(text, 0, i); }
                    int idx = map.Count;
                    string marker;
                    do { marker = "[" + idx + "]"; idx++; }
                    while (text.IndexOf(marker, StringComparison.Ordinal) >= 0 || MarkerUsed(map, marker));
                    map.Add(new KeyValuePair<string, string>(marker, text.Substring(i, end - i + 1)));
                    sb.Append(marker);
                    i = end;
                    continue;
                }
                if (sb != null) sb.Append(text[i]);
            }
            return sb == null ? text : sb.ToString();
        }

        // Pure-Han Japanese never gets kana, so the old "has Han => Chinese" rule swallowed it
        // (a nameplate status of "12時間" stayed untranslated, user report 2026-10-22).
        // KEEP THIS LIST STRICT: only spellings that Simplified Chinese does not normally use.
        // The first version contained 起床/画面/背景/通知/... and translated a normal Chinese
        // sentence ("...又要很早的起床") as Japanese, which the engine then rewrote
        // ("中文字幕：...又要做的起床", user report 2026-10-23).
        private static readonly string[] JaHanWords = {
            "\u6642\u9593", "\u5206\u9593", "\u9031\u9593", "\u7121\u7406", "\u5927\u4e08\u592b", "\u672c\u5f53",
            "\u5143\u6c17", "\u4e88\u5b9a", "\u4e00\u7dd2", "\u5927\u5909", "\u52df\u96c6", "\u5f85\u6a5f",
            "\u914d\u4fe1", "\u4ed5\u4e8b", "\u4f1a\u793e", "\u53cb\u9054", "\u540d\u524d", "\u6d17\u6fef",
            "\u5c31\u5bdd", "\u5348\u524d", "\u5348\u5f8c", "\u6bce\u65e5", "\u6bce\u9031", "\u6bce\u6708",
            "\u65e2\u8aad", "\u672a\u8aad", "\u8fd4\u4fe1", "\u7d42\u4e86", "\u518d\u958b", "\u9001\u4fe1",
            "\u53d7\u4fe1", "\u90e8\u5c4b", "\u6295\u7a3f", "\u6620\u753b", "\u97f3\u697d"
        };

        private static bool LooksLikeJapaneseHan(string s)
        {
            // Only short labels/replies ("12時間", "大丈夫"). A long Han-only string is a Chinese
            // sentence far more often than a Japanese one, so never treat it as Japanese.
            if (string.IsNullOrEmpty(s) || s.Length > 12) return false;
            for (int i = 0; i < JaHanWords.Length; i++)
                if (s.IndexOf(JaHanWords[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        private static bool IsForeignLetter(char c)
        {
            return (c >= '\u3040' && c <= '\u30ff')      // Hiragana / Katakana
                || (c >= '\uac00' && c <= '\ud7a3')      // Hangul
                || (c >= '\u0400' && c <= '\u04ff')      // Cyrillic
                || (c >= '\u0e00' && c <= '\u0e7f')      // Thai
                || (c >= '\u0600' && c <= '\u06ff')      // Arabic
                || (c >= '\u0370' && c <= '\u03ff')      // Greek
                || (c >= '\u0590' && c <= '\u05ff')      // Hebrew
                || (c >= '\u0900' && c <= '\u097f');     // Devanagari
        }

        /// <summary>Light "is this foreign" check used only for the diagnostic record.</summary>
        private static bool LooksForeign(string s)
        {
            int latinRun = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (IsForeignLetter(c)) return true;
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
                {
                    if (++latinRun >= 3) return true;
                }
                else latinRun = 0;
            }
            return false;
        }

        // ---------- online engine (Youdao desktop dict) ----------

        private static string OnlineTranslate(string text, string to) { return OnlineTranslate(text, "auto", to); }

        private static string YoudaoTranslate(string text, string from, string to)
        {
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string sign = Md5Hex("client=deskdict&mysticTime=" + ms + "&product=deskdict&key=" + YOUDAO_KEY);
            var q = new StringBuilder();
            q.Append("https://dict.youdao.com/dicttranslate?");
            q.Append("keyfrom=deskdict.main&client=deskdict&from=").Append(from).Append("&to=").Append(to).Append("&keyid=deskdict");
            q.Append("&mysticTime=").Append(ms);
            q.Append("&pointParam=client,product,mysticTime");
            q.Append("&sign=").Append(sign);
            q.Append("&domain=0&useTerm=false&noCheckPrivate=false&recTerms=").Append(Uri.EscapeDataString("[]"));
            q.Append("&id=0a464aedddbc6e4b9&vendor=fanyiweb_navigation&in=YoudaoDict_fanyiweb_navigation");
            q.Append("&appVer=11.2.0.0&appZengqiang=0&abTest=0&model=LENOVO&screen=").Append(Uri.EscapeDataString("1920*1080"));
            q.Append("&OsVersion=10.0.19045&network=none&mid=windows10.0.19045&appVersion=11.2.0.0");
            q.Append("&product=deskdict&source=mine_transtab_realtime");

            using (var content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("i", text) }))
            using (var req = new HttpRequestMessage(HttpMethod.Post, q.ToString()) { Content = content })
            {
                req.Headers.TryAddWithoutValidation("User-Agent", "Youdao Desktop Dict (Windows NT 10.0)");
                req.Headers.TryAddWithoutValidation("Accept", "*/*");
                req.Headers.TryAddWithoutValidation("Cookie", "DESKDICT_VENDOR=unknown");
                using (var resp = Http.Send(req))
                {
                    if (!resp.IsSuccessStatusCode) throw new Exception("HTTP " + (int)resp.StatusCode);
                    string body;
                    using (var sr = new StreamReader(resp.Content.ReadAsStream(), Encoding.UTF8)) body = sr.ReadToEnd();
                    return ParseYoudao(body);
                }
            }
        }

        // ---------- online engine dispatcher: MyMemory (keyless) first, Youdao as fallback ----------

        private static string OnlineTranslate(string text, string from, string to)
        {
            // DeepL first (best quality); only when the user pasted a key into MelonPreferences.
            if (!string.IsNullOrEmpty(DeepLKey))
            {
                try { string d = DeepLTranslate(text, from, to); if (!string.IsNullOrEmpty(d)) return d; } catch { }
            }
            string r = null;
            try { r = MyMemoryTranslate(text, from, to); } catch { }
            if (!string.IsNullOrEmpty(r)) return r;
            try { return YoudaoTranslate(text, from, to); } catch { return null; }
        }

        /// <summary>DeepL v2 API. Free keys end with ":fx" and go to api-free.deepl.com.</summary>
        private static string DeepLTranslate(string text, string from, string to)
        {
            string key = (DeepLKey ?? "").Trim();
            if (key.Length == 0) return null;
            string target = DeepLTarget(to);
            if (target == null) return null;
            string host = key.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
                ? "https://api-free.deepl.com" : "https://api.deepl.com";
            string source = DeepLSource(from);
            var form = new List<KeyValuePair<string, string>>();
            form.Add(new KeyValuePair<string, string>("text", text));
            form.Add(new KeyValuePair<string, string>("target_lang", target));
            if (source != null) form.Add(new KeyValuePair<string, string>("source_lang", source));
            using (var content = new FormUrlEncodedContent(form))
            using (var req = new HttpRequestMessage(HttpMethod.Post, host + "/v2/translate") { Content = content })
            {
                req.Headers.TryAddWithoutValidation("Authorization", "DeepL-Auth-Key " + key);
                using (var resp = Http.Send(req))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    string body;
                    using (var sr = new StreamReader(resp.Content.ReadAsStream(), Encoding.UTF8)) body = sr.ReadToEnd();
                    return JsonStr(body, "text");
                }
            }
        }

        private static string DeepLTarget(string code)
        {
            switch ((code ?? "").Trim().ToLowerInvariant())
            {
                case "ja": case "jp": return "JA";
                case "en": case "eng": return "EN-US";
                case "ko": case "kr": return "KO";
                case "zh": case "zh-chs": case "zh-cn": case "chs": return "ZH";
                default: return null;
            }
        }

        private static string DeepLSource(string code)
        {
            switch ((code ?? "").Trim().ToLowerInvariant())
            {
                case "zh": case "zh-chs": case "zh-cn": case "chs": return "ZH";
                case "ja": case "jp": return "JA";
                case "en": case "eng": return "EN";
                case "ko": case "kr": return "KO";
                default: return null;   // auto-detect
            }
        }

        private static string MmLang(string code, bool isSource)
        {
            string c = (code ?? "").Trim().ToLowerInvariant();
            if (c == "zh-chs" || c == "zh-cn" || c == "zh" || c == "chs") return "zh-CN";
            if (c == "ja" || c == "jp") return "ja";
            if (c == "ko" || c == "kr") return "ko";
            if (c == "en" || c == "eng") return "en";
            return isSource ? "zh-CN" : "en";
        }

        private static string GuessSourceLang(string text)
        {
            if (string.IsNullOrEmpty(text)) return "zh-CN";
            int kana = 0, hangul = 0, latin = 0, han = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c >= '\u3040' && c <= '\u30FF') kana++;
                else if (c >= '\uAC00' && c <= '\uD7AF') hangul++;
                else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latin++;
                else if (c >= '\u4E00' && c <= '\u9FFF') han++;
            }
            if (kana > 0) return "ja";
            if (hangul > 0) return "ko";
            if (han == 0 && latin > 0) return "en";
            return "zh-CN";
        }

        /// <summary>Keyless MyMemory engine. Returns null on any failure so the caller can fall back.</summary>
        private static string MyMemoryTranslate(string text, string from, string to)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string src = (string.IsNullOrEmpty(from) || from == "auto") ? GuessSourceLang(text) : MmLang(from, true);
            string dst = MmLang(to, false);
            if (src == dst) return null;
            string url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(text)
                       + "&langpair=" + Uri.EscapeDataString(src + "|" + dst);
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) InGameTranslate/1.0");
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                using (var resp = Http.Send(req))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    string body;
                    using (var sr = new StreamReader(resp.Content.ReadAsStream(), Encoding.UTF8)) body = sr.ReadToEnd();
                    string t = JsonStr(body, "translatedText");
                    if (string.IsNullOrEmpty(t)) return null;
                    if (t.IndexOf("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase) >= 0) return null;
                    if (t.IndexOf("QUERY LENGTH LIMIT", StringComparison.OrdinalIgnoreCase) >= 0) return null;
                    if (t.IndexOf("INVALID", StringComparison.OrdinalIgnoreCase) >= 0 && t.Length < 40) return null;
                    try { t = System.Net.WebUtility.HtmlDecode(t); } catch { }
                    return t.Trim();
                }
            }
        }

        /// <summary>Minimal JSON string reader: first "key": "value" pair, with escape decoding.</summary>
        private static string JsonStr(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return null;
            string pat = "\"" + key + "\"";
            int k = json.IndexOf(pat, StringComparison.Ordinal);
            if (k < 0) return null;
            int colon = json.IndexOf(':', k + pat.Length);
            if (colon < 0) return null;
            int q = json.IndexOf('"', colon + 1);
            if (q < 0) return null;
            var sb = new StringBuilder();
            for (int i = q + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    char n = json[++i];
                    if (n == 'n') sb.Append('\n');
                    else if (n == 'r') sb.Append('\r');
                    else if (n == 't') sb.Append('\t');
                    else if (n == 'u' && i + 4 < json.Length)
                    {
                        int v = 0;
                        bool ok = true;
                        for (int h = 1; h <= 4; h++)
                        {
                            char hc = json[i + h];
                            int d;
                            if (hc >= '0' && hc <= '9') d = hc - '0';
                            else if (hc >= 'a' && hc <= 'f') d = hc - 'a' + 10;
                            else if (hc >= 'A' && hc <= 'F') d = hc - 'A' + 10;
                            else { ok = false; break; }
                            v = v * 16 + d;
                        }
                        if (ok) { sb.Append((char)v); i += 4; } else sb.Append(n);
                    }
                    else sb.Append(n);
                }
                else if (c == '"') break;
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // ---------- outbound translation (Chinese -> Japanese / English / Korean) ----------

        internal static readonly Dictionary<string, string> OutCache = new Dictionary<string, string>(StringComparer.Ordinal);

        // Reverse map: an outbound translation result -> the original Chinese the user typed.
        // When that exact text comes back in chat (our own message echoed), we show the original
        // Chinese instead of translating it a second time.
        private static readonly Dictionary<string, string> OutReverse = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// Translate "my" text into another language so it can be sent to other players.
        /// The outbound fix table (out_glossary.tsv) rewrites chosen Chinese words into the target
        /// language first (e.g. 头像 -> アバター), so the engine does not pick a wrong word.
        /// The inbound fix table (glossary.tsv) is deliberately NOT used here.
        /// </summary>
        internal static string TranslateOut(string text, string to)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrEmpty(to)) return null;
            string pinned = LookupOutFixed(text, to);
            if (pinned != null)
            {
                lock (OutReverse)
                {
                    if (OutReverse.Count > 500) OutReverse.Clear();
                    OutReverse[pinned.Trim()] = text;
                }
                return pinned;
            }
            string src = ApplyOutGlossary(text, to);
            string key = to + "\u0001" + src;
            lock (OutCache)
            {
                string hit;
                if (OutCache.TryGetValue(key, out hit)) return hit;
            }
            string r = null;
            // Force from=zh-CHS: the source is Chinese with a few target-language words injected by
            // the fix table. With from=auto the engine sometimes classified the mixed string as
            // Japanese (guessLanguage=ja) and returned it UNCHANGED (type ja2ja) - e.g.
            // "升级小鸟4.0!" -> gloss -> "升级コトリ4.0!" -> auto -> "升级コトリ4.0!" (升级 never translated).
            try { r = OnlineTranslate(src, "zh-CHS", to); } catch { }
            if (!string.IsNullOrEmpty(r))
            {
                r = ApplyOutDisplay(r, to);
                lock (OutCache)
                {
                    if (OutCache.Count > 500) OutCache.Clear();
                    OutCache[key] = r;
                }
                lock (OutReverse)
                {
                    if (OutReverse.Count > 500) OutReverse.Clear();
                    OutReverse[r.Trim()] = text;      // text = original Chinese (pre-glossary)
                }
            }
            return r;
        }

        /// <summary>True when <paramref name="text"/> is one of our own outbound translations;
        /// then <paramref name="source"/> is the Chinese the user originally typed.</summary>
        private static bool TryRecoverOwn(string text, out string source)
        {
            source = null;
            if (string.IsNullOrEmpty(text)) return false;
            string k = text.Trim();
            lock (OutReverse)
            {
                if (OutReverse.Count == 0) return false;
                string v;
                if (OutReverse.TryGetValue(k, out v) && !string.IsNullOrEmpty(v) && v != k) { source = v; return true; }
            }
            return false;
        }

        private static string Md5Hex(string s)
        {
            byte[] h = MD5.HashData(Encoding.UTF8.GetBytes(s));
            var sb = new StringBuilder(h.Length * 2);
            foreach (byte b in h) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>Extracts and concatenates every "tgt" string from the youdao JSON response.</summary>
        private static string ParseYoudao(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var sb = new StringBuilder();
            int i = 0;
            while (true)
            {
                int k = json.IndexOf("\"tgt\"", i, StringComparison.Ordinal);
                if (k < 0) break;
                int colon = json.IndexOf(':', k);
                if (colon < 0) break;
                int q = json.IndexOf('"', colon + 1);
                if (q < 0) break;
                int j = q + 1;
                while (j < json.Length)
                {
                    char c = json[j];
                    if (c == '\\' && j + 1 < json.Length)
                    {
                        char n = json[j + 1];
                        if (n == 'n') sb.Append('\n');
                        else if (n == 'r') sb.Append('\r');
                        else if (n == 't') sb.Append('\t');
                        else if (n == 'u' && j + 5 < json.Length)
                        {
                            int code;
                            if (int.TryParse(json.Substring(j + 2, 4), System.Globalization.NumberStyles.HexNumber, null, out code))
                            {
                                sb.Append((char)code);
                                j += 4;
                            }
                        }
                        else sb.Append(n);
                        j += 2;
                        continue;
                    }
                    if (c == '"') break;
                    sb.Append(c);
                    j++;
                }
                i = j + 1;
            }
            string outStr = sb.ToString().Trim();
            return outStr.Length == 0 ? null : outStr;
        }

        private static string Trunc(string s)
        {
            if (s == null) return "";
            s = s.Replace("\n", "\\n");
            return s.Length > 60 ? s.Substring(0, 60) + "..." : s;
        }
    }
}
