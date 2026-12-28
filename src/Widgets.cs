using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppPikPok.UI;
using ITDShared;
using static ITDShared.Ui;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;
using K = UnityEngine.InputSystem.Key;

namespace ITDCoop
{
    /// <summary>
    /// More parts for the windows of this mod: a line to type in and four digits. The plain ones are in ITD-Shared/Ui.cs.
    /// Places are counted from the top left corner of the part they lie in, on a screen of 1920 x 1080.
    /// </summary>
    static unsafe partial class Online
    {
        /// The windows are made while the main menu is there, because their texts are copies of its texts.
        static void BuildWindows()
        {
            if (roomSheet != null) return; if (!Letters()) return; BuildBrowser(); BuildOpen(); roomSheet.gameObject.SetActive(false); openSheet.gameObject.SetActive(false);
        }

        // ---------- small pictures, drawn here ----------

        static Sprite lockShape, arrowShape;

        static Sprite Lock => lockShape != null ? lockShape : lockShape = Shape(24, 30, 0f, (x, y) =>
        {
            float body = Mathf.Min(Mathf.Min(x - 2f, 22f - x), Mathf.Min(y - 1f, 17f - y)) + .5f, hole = 2.6f - Vector2.Distance(new Vector2(x, y), new Vector2(12f, 9f));
            float far = y > 19f ? Vector2.Distance(new Vector2(x, y), new Vector2(12f, 19f)) : Mathf.Abs(x - 12f), bow = y < 16f ? 0f : Mathf.Min(8f - far, far - 4.6f) + .5f; return Mathf.Max(Mathf.Min(body, .5f - hole), bow);
        });

        static Sprite Arrow => arrowShape != null ? arrowShape : arrowShape = Shape(18, 12, 0f, (x, y) => 8.5f - Mathf.Abs(x - 9f) - y * .75f + .5f);

        // ---------- typing ----------

        /// A line to type in. It takes the letters while it is marked.
        sealed class Field
        {
            public Button Box; public string Text = "", Empty; public int Longest; public Action Changed;
            public void Draw(bool on) { string t = Text.Length == 0 ? ITDShared.Tongue.T(Empty) : Text.Replace('<', '‹').Replace('>', '›') + (on && Time.realtimeSinceStartup % 1f < .5f ? "|" : ""); var s = TextOf(Box); if (s.text != t) s.text = t; var c = Text.Length == 0 ? Faint : Paper; if (s.color != c) s.color = c; }
        }

        static Field FieldAt(Transform parent, string name, float x, float y, float wide, float high, string empty, int longest)
        {
            var f = new Field { Empty = empty, Longest = longest }; f.Box = Press(parent, name, x, y, wide, high, empty, () => { }, 26); var t = TextOf(f.Box); t.alignment = TextAnchor.MiddleLeft; t.transform.Cast<RectTransform>().anchoredPosition = new Vector2(20f, 0f); return f;
        }

        static Field typingIn; static Il2CppSystem.Action<char> onLetter; static Keyboard lettersFrom; static float eraseNext;

        /// Every frame of a window: which field is marked, and what was typed into it.
        static void TypeInto(params Field[] fields)
        {
            var kb = Keyboard.current; var f = kb == null ? null : fields.FirstOrDefault(x => x != null && x.Box.gameObject.activeInHierarchy && Marked(x.Box));
            if (f != typingIn)
            {
                typingIn = f; if (f != null && lettersFrom == null) { onLetter ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<char>>((Action<char>)Letter); lettersFrom = kb; kb.add_onTextInput(onLetter); }
                if (f == null) NoLetters(); Mute(f != null);
            }
            foreach (var x in fields) x?.Draw(x == f); if (f == null) return; float now = Time.realtimeSinceStartup;
            if ((kb[K.LeftCtrl].isPressed || kb[K.RightCtrl].isPressed) && kb[K.V].wasPressedThisFrame) foreach (char c in GUIUtility.systemCopyBuffer ?? "") Letter(c is '\n' or '\r' or '\t' ? ' ' : c);
            bool first = Down(kb, K.Backspace); if (f.Text.Length > 0 && (first || kb[K.Backspace].isPressed && now >= eraseNext)) { eraseNext = now + (first ? .4f : .05f); f.Text = f.Text[..^(f.Text.Length > 1 && char.IsLowSurrogate(f.Text[^1]) ? 2 : 1)]; f.Changed?.Invoke(); }
            if (Down(kb, K.UpArrow) && f.Box.navigation.selectOnUp is { } up && up != null) up.Select(); else if ((Down(kb, K.DownArrow) || Down(kb, K.Tab) || Down(kb, K.Enter) || Down(kb, K.NumpadEnter)) && f.Box.navigation.selectOnDown is { } down && down != null) down.Select();
        }
        static void Letter(char c) { if (typingIn is { } f && !char.IsControl(c) && f.Text.Length < f.Longest) { f.Text += c; f.Changed?.Invoke(); } }
        static void NoLetters() { typingIn = null; try { lettersFrom?.remove_onTextInput(onLetter); } catch (Exception e) { CoopMod.LogLimited("Letters: " + e.Message); } lettersFrom = null; }

        static void CloseWindow() { NoLetters(); Unmute(); }

        // ---------- four digits ----------

        /// Four boxes for a number. Type it, or count a box up by pressing it.
        sealed class Digits
        {
            public readonly Button[] Box = new Button[4]; readonly char[] at = { ' ', ' ', ' ', ' ' }; public Action Changed;
            public string Text { get => new string(at).Replace(" ", ""); set { for (int i = 0; i < 4; i++) at[i] = i < value.Length ? value[i] : ' '; Draw(); } }
            public bool Full => Text.Length == 4;
            public void Count(int i) { at[i] = at[i] is >= '0' and < '9' ? (char)(at[i] + 1) : '0'; Draw(); Changed?.Invoke(); }
            void Draw() { for (int i = 0; i < 4; i++) if (Box[i] != null) Ui.Say(Box[i], at[i] == ' ' ? "_" : at[i].ToString()); }
            public void Type(Keyboard kb)
            {
                if (kb == null) return;
                for (int n = 0; n <= 9; n++) if (Down(kb, n == 0 ? K.Digit0 : K.Digit1 + (n - 1)) || Down(kb, K.Numpad0 + n)) { int free = Array.IndexOf(at, ' '); if (free < 0) { Text = ""; free = 0; } at[free] = (char)('0' + n); Draw(); Changed?.Invoke(); }
                if (Down(kb, K.Backspace)) { int last = Array.FindLastIndex(at, c => c != ' '); if (last >= 0) { at[last] = ' '; Draw(); Changed?.Invoke(); } }
            }
        }

        static Digits DigitsAt(Transform parent, float x, float y)
        {
            var d = new Digits(); for (int i = 0; i < 4; i++) { int n = i; d.Box[i] = Press(parent, "Digit " + (i + 1), x + i * 84f, y, 72f, 84f, "_", () => d.Count(n), 44); } return d;
        }
    }
}
