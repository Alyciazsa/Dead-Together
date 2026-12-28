// The button at the bottom middle of the screen for a player who watches: Spacebar takes a survivor. The game uses that key only
// to jump, dodge and shove, which nobody does while watching.
using System;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;
using Il2CppInterop.Runtime;
using Il2CppPikPok.UI;
using Il2CppDRS.Input.Glyph.KeyboardGlyphGenerator;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    static partial class Online
    {
        static MelonPreferences_Entry<string> cfgTakeKey;
        static RectTransform prompt;
        static ASmartText promptText;
        static SerializableGuid offer;      // the free survivor the prompt names while the camera is on the host
        static bool takeKeyDown;            // the press that took a survivor must not make it jump
        static float holdSince;             // for the button that has to be held

        const float HoldTime = 1f;

        static void BuildPrompt(Transform parent)
        {
            prompt = Box(parent, DarkBack, out _);
            prompt.anchorMin = prompt.anchorMax = new Vector2(0.5f, 0f);
            prompt.pivot = new Vector2(0.5f, 0f);
            prompt.anchoredPosition = new Vector2(0f, 92f);
            PutWords(Label(prompt));
        }

        static void PutWords(ASmartText t)
        {
            promptText = t;
            t.raycastTarget = false;
            t.alignment = TextAnchor.MiddleCenter;
            t.horizontalOverflow = Il2CppPikPok.UI.HorizontalWrapMode.Overflow;
            t.verticalOverflow = UnityEngine.VerticalWrapMode.Overflow;
            t.fontSize = 26;
            var r = t.transform.Cast<RectTransform>();
            r.anchorMin = Vector2.zero; r.anchorMax = Vector2.one; r.pivot = new Vector2(0.5f, 0.5f);
            r.sizeDelta = Vector2.zero; r.anchoredPosition = Vector2.zero;
        }

        static bool styled;

        /// The game's own letters, from the words next to the button for the next phase, and its pictures of keys.
        static void StylePrompt()
        {
            if (styled) return;
            AInlineImageSet pictures = null;
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<ASmartText>()))
                if (o.TryCast<ASmartText>() is { imageSet: { } set } x && x.text != null && x.text.StartsWith("<img=")) { pictures = set; break; }
            if (pictures == null || phaseText == null) return; // not there yet
            styled = true;
            var go = UnityEngine.Object.Instantiate(phaseText.gameObject.Cast<UnityEngine.Object>(), prompt, false).Cast<GameObject>();
            go.name = "ITDCoop Button";
            foreach (var c in go.GetComponents(Il2CppType.Of<MonoBehaviour>()))
                if (c.TryCast<ASmartText>() == null) UnityEngine.Object.DestroyImmediate(c);
            for (int i = go.transform.childCount - 1; i >= 0; i--) UnityEngine.Object.DestroyImmediate(go.transform.GetChild(i).gameObject);
            go.SetActive(true);
            UnityEngine.Object.Destroy(promptText.gameObject);
            var t = go.GetComponent(Il2CppType.Of<ASmartText>()).Cast<ASmartText>();
            t.imageSet = pictures;
            PutWords(t);
            promptShown = null;
        }

        /// The game's own picture of the key, or its name when the game has none.
        static string KeyPicture(string key)
        {
            try
            {
                var all = Glyphs();
                if (all != null && all.ContainsKey(key)) return $"<img={key}/>";
            }
            catch (Exception e) { CoopMod.LogLimited("Picture of a key: " + e); }
            return $"[{key}]";
        }

        static Il2CppSystem.Collections.Generic.Dictionary<string, KeyboardGlyphGenerator.GlyphInfo> Glyphs()
        {
            if (glyphs == null) glyphs = Find<KeyboardGlyphGenerator>();
            return glyphs?.m_keyboardGlyphCache;
        }
        static KeyboardGlyphGenerator glyphs;

        /// What the button does now. Null: there is nothing to press.
        static string PromptWords()
        {
            if (!Active || game == null) return null;
            if (role == Role.Host && held != null && tripSent && !tripReady) return "Hold: go without player 2";
            if (!worldLive || loading || moving) return null;
            if (trip) return GoBackPossible() && wentHome.Count > 0 ? "Go back in as " + NameOf(wentHome[Math.Min(pick, wentHome.Count - 1)]) : null;
            if (role != Role.Guest || !watching || Packing || !InShelter()) return null;
            var id = Offered();
            if (id.IsEmpty()) return null;
            return (asleep.Exists(x => Same(x, id)) ? "Wake up and play " : "Play ") + NameOf(id);
        }

        /// The survivor the button would take: the one the camera is on, or some free one while it is on the host.
        static SerializableGuid Offered()
        {
            if (!looking.IsEmpty()) return looking;
            if (roster.Count == 0) return asleep.Count > 0 ? asleep[^1] : default;
            if (offer.IsEmpty() || !roster.Exists(x => Same(x, offer))) offer = roster[random.Next(roster.Count)];
            return offer;
        }

        /// The button was pressed in this frame, or held long enough where that is asked for.
        static bool TakePressed() { if (!CoopMod.Pressed(cfgTakeKey)) return false; takeKeyDown = true; return true; }

        static bool TakeHeld()
        {
            float now = Time.realtimeSinceStartup;
            if (!CoopMod.Held(cfgTakeKey)) { holdSince = 0f; return false; }
            if (holdSince == 0f) holdSince = now;
            return now - holdSince >= HoldTime;
        }

        static string promptShown;

        static void ShowPrompt(bool hud)
        {
            string words = null;
            try { if (hud) words = PromptWords(); }
            catch (Exception e) { CoopMod.LogLimited("The button at the bottom: " + e); }
            if (words != null) try { StylePrompt(); } catch (Exception e) { styled = true; CoopMod.LogLimited("Style of the button: " + e); }
            Show(prompt, words != null);
            if (words == null || words == promptShown) return;
            promptShown = words;
            promptText.text = KeyPicture(cfgTakeKey.Value) + "   " + ITDShared.Tongue.T(words);
            promptText.color = Color.white;
            prompt.sizeDelta = new Vector2(promptText.preferredWidth + 48f, 52f);
        }
    }
}
