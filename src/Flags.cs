using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace ITDCoop
{
    /// The flags for the list of games. The pictures are from flagcdn.com (free to use), packed into this file by hand:
    /// two letters, the height, then 40 x height colours from the bottom row up.
    static class Flags
    {
        const int Wide = 40;
        static byte[] all; static readonly Dictionary<string, (int At, int High)> where = new(); static readonly Dictionary<string, Sprite> made = new();

        /// Null: there is no flag for these letters.
        internal static Sprite Of(string land)
        {
            if (land.Length != 2) return null; if (made.TryGetValue(land, out var known) && known != null) return known; if (all == null) Unpack(); if (!where.TryGetValue(land, out var f)) return null;
            var px = new Il2CppStructArray<Color32>(Wide * f.High); for (int i = 0; i < Wide * f.High; i++) { int at = f.At + i * 4; px[i] = new Color32(all[at], all[at + 1], all[at + 2], all[at + 3]); }
            var t = new Texture2D(Wide, f.High, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear }; t.SetPixels32(px); t.Apply(false, false);
            var s = Sprite.Create(t, new Rect(0f, 0f, Wide, f.High), new Vector2(.5f, .5f)); s.hideFlags = HideFlags.HideAndDontSave; return made[land] = s;
        }

        static void Unpack()
        {
            using var packed = typeof(Flags).Assembly.GetManifestResourceStream("flags.bin"); using var open = new ZLibStream(packed, CompressionMode.Decompress); var o = new MemoryStream(); open.CopyTo(o); all = o.ToArray();
            for (int at = 0; at + 3 <= all.Length;) { string land = $"{(char)all[at]}{(char)all[at + 1]}"; int high = all[at + 2]; where[land] = (at + 3, high); at += 3 + Wide * high * 4; }
        }
    }
}
