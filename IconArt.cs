using System;
using System.IO;
using System.Reflection;
using MelonLoader;
using UnityEngine;

namespace InGameTranslate
{
    /// <summary>
    /// The two toolbar icons (a magnifier for the translation record, a lying book for the
    /// Chinese-&gt;foreign panel). Stored as raw top-down RGBA in the DLL and turned into sprites at
    /// runtime - no extra Unity module needed, and it keeps the buttons the same white solid style
    /// as the game's own header icons.
    /// </summary>
    internal static class IconArt
    {
        private const int W = 64, H = 64;

        private static Sprite _magnifier, _book, _bookOpen;

        internal static Sprite Magnifier
        {
            get { if (_magnifier == null) _magnifier = Load("icon_magnifier"); return _magnifier; }
        }

        internal static Sprite Book
        {
            get { if (_book == null) _book = Load("icon_book"); return _book; }
        }

        internal static Sprite BookOpen
        {
            get { if (_bookOpen == null) _bookOpen = Load("icon_book_open"); return _bookOpen; }
        }

        private static Sprite Load(string name)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var s = asm.GetManifestResourceStream("InGameTranslate.resources." + name + ".bytes"))
                {
                    if (s == null)
                    {
                        MelonLogger.Warning("[InGameTranslate] icon resource missing: " + name);
                        return null;
                    }
                    var data = new byte[s.Length];
                    int off = 0;
                    while (off < data.Length)
                    {
                        int n = s.Read(data, off, data.Length - off);
                        if (n <= 0) break;
                        off += n;
                    }
                    if (data.Length < W * H * 4)
                    {
                        MelonLogger.Warning("[InGameTranslate] icon resource too small: " + name);
                        return null;
                    }

                    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
                    var px = new Color32[W * H];
                    for (int i = 0; i < px.Length; i++)
                        px[i] = new Color32(data[i * 4], data[i * 4 + 1], data[i * 4 + 2], data[i * 4 + 3]);
                    tex.SetPixels32(px);
                    tex.Apply(false);
                    return Sprite.Create(tex, new Rect(0, 0, W, H), new Vector2(0.5f, 0.5f), 100f);
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[InGameTranslate] icon load failed (" + name + "): " + e.Message);
                return null;
            }
        }
    }
}
