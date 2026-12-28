using System;
using System.Linq;
using HarmonyLib;
using Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Traits.TraitDefinitions;
using Il2CppDRS.Game;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Public;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Input.Glyph.KeyboardGlyphGenerator;
using Il2CppDRS.Static;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.InputSystem;

namespace ITDShared
{
    /// The game's own sign over things you can use: a ring that fills with a picture in it. The key signs are only there while the key is held.
    internal sealed class Sign
    {
        GameObject mark; IInteractionMarker face; IntPtr on, icon; bool wide; string shownLetter; readonly System.Collections.Generic.List<GameObject> letters = new();

        internal bool Shown => mark != null;
        internal void Hide() { if (mark != null) UnityEngine.Object.Destroy(mark); mark = null; face = null; on = icon = IntPtr.Zero; wide = false; shownLetter = null; letters.Clear(); }

        internal void Show(CharacterRoot at, Sprite picture, float filled, int left = -1, int full = 0)
        {
            if (at == null || at.m_isDisposed) { Hide(); return; }
            if (mark == null)
            {
                var like = Tools.All<GamePrefabs>().FirstOrDefault()?.m_interactionMarker; if (like == null) return;
                mark = UnityEngine.Object.Instantiate(like.Cast<UnityEngine.Object>()).Cast<GameObject>(); mark.name = "Co-op Sign"; mark.SetActive(true);
                foreach (var c in mark.GetComponentsInChildren<MonoBehaviour>(true)) if (c.TryCast<IInteractionMarker>() is { } f) { face = f; break; }
                if (face == null) { Tools.Complain("The sign has nothing to show with."); return; }
                foreach (var t in mark.GetComponentsInChildren<Il2CppPikPok.UI.ASmartText>(true)) { t.horizontalOverflow = Il2CppPikPok.UI.HorizontalWrapMode.Overflow; t.verticalOverflow = VerticalWrapMode.Overflow; }
            }
            if (face == null) return;
            var letter = picture != null && picture == Pictures.cap ? Pictures.capLetter : null;
            if (on != at.Pointer || icon != (picture?.Pointer ?? IntPtr.Zero) || shownLetter != letter)
            {
                on = at.Pointer; icon = picture?.Pointer ?? IntPtr.Zero;
                var icons = new Il2CppSystem.Collections.Generic.List<Sprite>(); if (picture != null) icons.Add(picture);
                face.EnableMarker(InteractionMarkerState.Default, icons.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<Sprite>>(), at.CharacterTransform, 0f, null); shownLetter = letter; PutLetter(letter);
            }
            face.SetFill(Mathf.Clamp01(filled)); face.SetProportion(left >= 0, Mathf.Max(left, 0), full); if (left >= 0 && !wide) MakeRoom();
        }

        /// The letter on a key that the game has no picture of.
        void PutLetter(string letter)
        {
            foreach (var g in letters) if (g != null) UnityEngine.Object.Destroy(g); letters.Clear(); if (letter == null) return;
            var like = mark.GetComponentsInChildren<Il2CppDRS.Presentation.UI.World.InteractionMarker.InteractionMarkerUI>(true).Select(x => x.m_proportionNumerator).FirstOrDefault(x => x != null); if (like == null) return;
            foreach (var i in mark.GetComponentsInChildren<UnityEngine.UI.Image>(true))
            {
                if (i.sprite != Pictures.cap) continue;
                var g = UnityEngine.Object.Instantiate(like.gameObject.Cast<UnityEngine.Object>(), i.transform, false).Cast<GameObject>(); g.name = "Letter"; g.SetActive(true); letters.Add(g);
                var r = g.transform.Cast<RectTransform>(); r.anchorMin = Vector2.zero; r.anchorMax = Vector2.one; r.pivot = new Vector2(.5f, .5f); r.offsetMin = r.offsetMax = Vector2.zero; r.localScale = Vector3.one;
                var t = g.GetComponent<Il2CppPikPok.UI.ASmartText>(); t.alignment = TextAnchor.MiddleCenter; t.fontSize = Mathf.Max(8, Mathf.RoundToInt(i.rectTransform.rect.height * .55f)); t.color = new Color(.93f, .92f, .85f); t.text = letter;
            }
        }

        /// The game's sign has room for one or two numbers, not for three.
        void MakeRoom()
        {
            foreach (var ui in mark.GetComponentsInChildren<Il2CppDRS.Presentation.UI.World.InteractionMarker.InteractionMarkerUI>())
            {
                if (ui.m_proportionNumerator is not { } n || ui.m_proportionObj?.activeInHierarchy != true) continue;
                wide = true; float more = n.preferredWidth - n.rectTransform.rect.width; if (more <= 0f) continue; more += 6f;
                foreach (var t in new[] { n, ui.m_proportionDenominator }) t.rectTransform.anchoredPosition += new Vector2(more, 0f);
            }
        }
    }

    /// Pictures of keys, for the signs.
    static class Pictures
    {
        static Sprite kit; static float kitNext;

        /// The game throws its picture away between two trips (a white box is left): so this is a copy that stays.
        internal static Sprite Kit
        {
            get
            {
                if (kit != null || Time.unscaledTime < kitNext) return kit == null ? null : kit;
                kitNext = Time.unscaledTime + 1f; var s = Tools.All<Sprite>().FirstOrDefault(x => x != null && x.name == "icon_healing_kit" && x.texture != null); if (s == null) return null;
                try { kit = Own(s); } catch (Exception e) { Tools.Complain("Copy of a picture: " + e); kit = s; }
                return kit;
            }
        }

        static Sprite Own(Sprite s)
        {
            var from = s.texture; var r = s.textureRect; int w = Mathf.Max(1, (int)r.width), h = Mathf.Max(1, (int)r.height);
            var all = RenderTexture.GetTemporary(from.width, from.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB); var before = RenderTexture.active;
            try
            {
                Graphics.Blit(from, all); RenderTexture.active = all;
                var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { name = "Co-op Kit", hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
                t.ReadPixels(new Rect(r.x, r.y, w, h), 0, 0, false); t.Apply(false, false);
                var mine = Sprite.Create(t, new Rect(0f, 0f, w, h), new Vector2(.5f, .5f), s.pixelsPerUnit); mine.name = "icon_healing_kit (copy)"; mine.hideFlags = HideFlags.HideAndDontSave; return mine;
            }
            finally { RenderTexture.active = before; RenderTexture.ReleaseTemporary(all); }
        }

        static KeyboardGlyphGenerator keyPictures;
        static readonly System.Collections.Generic.Dictionary<string, Sprite> keySprites = new();

        /// The game's own picture of that key.
        internal static Sprite Of(Key k)
        {
            var name = k.ToString(); if (keySprites.TryGetValue(name, out var s) && s != null) return s;
            if (keyPictures == null) keyPictures = UnityEngine.Object.FindAnyObjectByType(Il2CppInterop.Runtime.Il2CppType.Of<KeyboardGlyphGenerator>())?.TryCast<KeyboardGlyphGenerator>();
            if (keyPictures?.m_keyboardGlyphCache is not { } all) return Kit;
            foreach (var kv in all) if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase) && kv.Value?.GlyphSprite is { } g && g != null) return keySprites[name] = g;
            capLetter = name.StartsWith("Digit") ? name[5..] : name; return Cap(); // the game only draws the keys it uses itself
        }

        internal static Sprite cap; internal static string capLetter;

        /// An empty key in the look of the game's own key pictures.
        static Sprite Cap()
        {
            if (cap != null) return cap; const int n = 64; const float edge = 4f, round = 14f; var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { name = "Co-op Key", hideFlags = HideFlags.DontUnloadUnusedAsset };
            Color light = new(.93f, .92f, .85f), dark = new(.09f, .09f, .09f);
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++)
            {
                float dx = Mathf.Max(Mathf.Abs(x + .5f - n / 2f) - (n / 2f - 2f - round), 0f), dy = Mathf.Max(Mathf.Abs(y + .5f - n / 2f) - (n / 2f - 2f - round), 0f), far = round - Mathf.Sqrt(dx * dx + dy * dy);
                var c = Color.Lerp(light, dark, Mathf.Clamp01(far - edge)); c.a = Mathf.Clamp01(far); t.SetPixel(x, y, c);
            }
            t.Apply(); cap = Sprite.Create(t, new Rect(0, 0, n, n), new Vector2(.5f, .5f)); cap.name = "Co-op Key"; cap.hideFlags = HideFlags.DontUnloadUnusedAsset; return cap;
        }
    }

    /// The red look while somebody is down.
    static class RedLook
    {
        static UnityEngine.Rendering.Volume red;

        /// Every frame. The same look as the game's Dead screen: its own red and dark edges, without words and buttons. The trip goes on.
        internal static void Show(bool on)
        {
            if (red == null)
            {
                if (!on) return;
                var go = new GameObject("Co-op Down"); red = go.AddComponent(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.Rendering.Volume>()).Cast<UnityEngine.Rendering.Volume>();
                red.isGlobal = true; red.priority = 50f; red.weight = 0f; var look = ScriptableObject.CreateInstance(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.Rendering.VolumeProfile>()).Cast<UnityEngine.Rendering.VolumeProfile>();
                var edge = look.Add(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.Rendering.HighDefinition.Vignette>(), false).Cast<UnityEngine.Rendering.HighDefinition.Vignette>();
                edge.color.Override(new Color(.64f, .16f, .01f)); edge.intensity.Override(1f); edge.smoothness.Override(1f); edge.roundness.Override(1f);
                var tint = look.Add(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.Rendering.HighDefinition.ColorAdjustments>(), false).Cast<UnityEngine.Rendering.HighDefinition.ColorAdjustments>();
                tint.colorFilter.Override(new Color(1f, 0f, 0f)); tint.postExposure.Override(-.8f); red.sharedProfile = look;
            }
            red.weight = Mathf.MoveTowards(red.weight, on ? 1f : 0f, Time.deltaTime * 2f);
            if (!on && red.weight <= 0f) Off();
        }

        internal static void Off() { if (red == null) return; UnityEngine.Object.Destroy(red.sharedProfile); UnityEngine.Object.Destroy(red.gameObject); red = null; }
    }
}
