using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppPikPok.TreeFlowManager;
using Il2CppPikPok.UI;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace ITDShared
{
    /// <summary>
    /// The settings popup on F10, one window for both mods. Each mod brings a tab, and the mod with the newest window draws it for both.
    /// The mods know nothing of each other's types, so tabs and rows are plain arrays and functions, kept where both can reach them.
    /// </summary>
    static class Panel
    {
        const int Version = 1; const string TabsAt = "ITD.Settings.Tabs", OwnerAt = "ITD.Settings.Owner", GoesOnAt = "ITD.Settings.GoesOn", OpenAt = "ITD.Settings.Open";

        static object Shared(string at) => AppDomain.CurrentDomain.GetData(at);
        static List<object[]> Tabs => Shared(TabsAt) as List<object[]> ?? new();
        static readonly object me = new();

        /// A tab of this mod. rows is asked every time the tab is shown.
        internal static void Add(string title, int place, Func<List<object[]>> rows)
        {
            var all = Tabs; all.RemoveAll(t => (string)t[0] == title); all.Add(new object[] { title, place, (Func<List<object[]>>)(() => { Tongue.Look(); return rows(); }) }); all.Sort((a, b) => ((int)a[1]).CompareTo((int)b[1])); AppDomain.CurrentDomain.SetData(TabsAt, all);
            if (Shared(OwnerAt) is not object[] o || (int)o[0] < Version) AppDomain.CurrentDomain.SetData(OwnerAt, new object[] { Version, me });
        }

        /// Whether the game goes on behind the window. Alone it stands still, with another player it can't.
        internal static void GoesOn(Func<bool> how) => AppDomain.CurrentDomain.SetData(GoesOnAt, how);

        // ---------- the rows: what it is, its name, the help line, and what it does ----------

        internal static object[] Head(string text) => new object[] { "head", Tongue.T(text), "" };
        internal static object[] Note(Func<string> text) => new object[] { "note", "", "", (Func<string>)(() => Tongue.T(text())) };
        internal static object[] Do(string label, string help, Func<string> text, Action click) => new object[] { "do", Tongue.T(label), Tongue.T(help), (Func<string>)(() => Tongue.T(text())), click };
        internal static object[] Tick(string label, string help, Func<bool> on, Action flip) => new object[] { "tick", Tongue.T(label), Tongue.T(help), on, flip };
        internal static object[] Tick(MelonPreferences_Entry<bool> e, string label, string help, Action changed = null) => Tick(label, help, () => e.Value, () => { e.Value = !e.Value; changed?.Invoke(); });
        internal static object[] Ticks(string label, string help, string[] kinds, Func<string, string> name, Func<string, bool> on, Action<string> flip) => new object[] { "ticks", Tongue.T(label), Tongue.T(help), kinds, (Func<string, string>)(k => Tongue.T(name(k))), on, flip };
        internal static object[] Key(MelonPreferences_Entry<string> e, string label, string help) => new object[] { "key", Tongue.T(label), Tongue.T(help), (Func<string>)(() => Tools.KeyOf(e).ToString()), (Action<string>)(k => e.Value = k) };
        internal static object[] Num(MelonPreferences_Entry<float> e, string label, string help, float least, float most, float step, Func<float, string> words, Action changed = null) =>
            new object[] { "num", Tongue.T(label), Tongue.T(help), (Func<float>)(() => e.Value), (Action<float>)(v => { e.Value = v; changed?.Invoke(); }), least, most, step, (Func<float, string>)(v => Tongue.T(words(v))) };
        /// The button at the bottom that brings every number and key of this tab back.
        internal static object[] Reset(IEnumerable<MelonPreferences_Entry> all, Action changed = null) => new object[] { "reset", "", "", (Action)(() => { foreach (var e in all) e.ResetToDefault(); changed?.Invoke(); }) };

        // ---------- the window ----------

        const float Wide = 1440f, High = 910f, Top = 104f, Room = 660f, Column = 660f, Line = 44f;
        static RectTransform sheet, body; static readonly List<Button> tabButtons = new(); static ASmartText help; static Button reset, close; static Action resetNow; static string tab = "";
        static readonly List<Action> draw = new(); static readonly List<(RectTransform Row, string Help)> helps = new(); static readonly List<object> alive = new(); // the game keeps only a weak hold on these
        static readonly List<Button> made = new(); static (Action<string> Set, string Label)? asks; static bool shown, closing, sawPointer; static CursorLockMode sawLock; static float sawSpeed = -1f, drawNext; static GameObject marked;

        /// Also when the other mod draws it.
        internal static bool Open => Shared(OpenAt) is true;

        /// Every frame, by both mods. Only the one that draws the window does something.
        internal static void Update()
        {
            Ui.LearnLetters(); Ui.KeepLanguage(); if (Shared(OwnerAt) is not object[] o || !ReferenceEquals(o[1], me)) return; var kb = Keyboard.current;
            bool toggle = kb != null && kb[UnityEngine.InputSystem.Key.F10].wasPressedThisFrame, leave = kb != null && kb[UnityEngine.InputSystem.Key.Escape].wasPressedThisFrame;
            if (closing) { if (kb == null || !kb[UnityEngine.InputSystem.Key.F10].isPressed && !kb[UnityEngine.InputSystem.Key.Escape].isPressed) { closing = false; Ui.Unmute(); } return; } // the game must not hear this Escape
            if (!shown) { if (toggle && !Tools.Typing) Show(); return; } if (sheet == null || FlowManager.Instance is { IsTransitioning: true }) { Hide(); return; } // the game goes on to another screen
            if (asks is { } a) { if (toggle || leave) Asked(null); else if (kb != null) foreach (var k in kb.allKeys) if (k != null && k.wasPressedThisFrame) { Asked(k.keyCode.ToString()); break; } Draw(false); return; }
            if (toggle || leave) { Hide(); return; }
            Cursor.visible = true; Cursor.lockState = CursorLockMode.None; Draw(false);
        }

        internal static void Show()
        {
            if (shown || Tabs.Count == 0 || !Ui.Letters() || FlowManager.Instance is { IsTransitioning: true }) return; Tongue.Look(); Build(); shown = true; AppDomain.CurrentDomain.SetData(OpenAt, true);
            marked = EventSystem.current?.currentSelectedGameObject; sawPointer = Cursor.visible; sawLock = Cursor.lockState; if (Shared(GoesOnAt) is not Func<bool> on || !on()) { sawSpeed = Time.timeScale; Time.timeScale = 0f; } else sawSpeed = -1f;
            sheet.gameObject.SetActive(true); Ui.Mute(false); if (!Tabs.Any(t => (string)t[0] == tab)) tab = (string)Tabs[0][0]; Turn(tab);
        }

        internal static void Hide()
        {
            if (!shown) return; shown = false; AppDomain.CurrentDomain.SetData(OpenAt, false); closing = true; asks = null; if (EventSystem.current is { } es && marked != null) es.SetSelectedGameObject(marked); marked = null; if (sheet != null) UnityEngine.Object.Destroy(sheet.root.gameObject); sheet = null; Cursor.visible = sawPointer; Cursor.lockState = sawLock; if (sawSpeed >= 0f && Time.timeScale == 0f) Time.timeScale = sawSpeed; MelonPreferences.Save();
        }

        static void Build()
        {
            foreach (var b in tabButtons.Concat(made)) Ui.Forget(b); tabButtons.Clear(); made.Clear(); var root = new GameObject("ITD settings"); UnityEngine.Object.DontDestroyOnLoad(root); var c = root.AddComponent(Il2CppType.Of<Canvas>()).Cast<Canvas>(); c.renderMode = RenderMode.ScreenSpaceOverlay; c.sortingOrder = 29800;
            var scale = root.AddComponent(Il2CppType.Of<CanvasScaler>()).Cast<CanvasScaler>(); scale.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize; scale.referenceResolution = new Vector2(1920f, 1080f); scale.matchWidthOrHeight = 1f; root.AddComponent(Il2CppType.Of<GraphicRaycaster>());
            var w = Ui.Window(root.transform, "Settings", Wide, High, out sheet); Ui.Words(w, Wide - 340f, 26f, 300f, 50f, 27, TextAnchor.MiddleRight, Ui.Faint, "F10 or Esc: close");
            float x = 40f; foreach (var t in Tabs) { string name = (string)t[0]; tabButtons.Add(Ui.Press(w, "Tab " + name, x, 26f, 230f, 54f, name, () => Turn(name), 32)); x += 246f; }
            body = Ui.Place(w, "Rows", 40f, Top, Wide - 80f, Room); help = Ui.Words(w, 40f, High - 136f, Wide - 80f, 50f, 26, TextAnchor.MiddleLeft, Ui.Faint);
            reset = Ui.Press(w, "Defaults", 40f, High - 78f, 280f, 54f, "Default values", () => { resetNow?.Invoke(); Draw(true); }, 28); close = Ui.Press(w, "Close", Wide - 260f, High - 78f, 220f, 54f, "Close", Hide, 28);
        }

        static List<object[]> RowsOf(string title) { try { return Tabs.First(t => (string)t[0] == title)[2] is Func<List<object[]>> f ? f() : new(); } catch (Exception e) { Tools.Complain("Settings: " + e); return new(); } }

        /// Shows a tab. Groups stay together: when the next one has no room on the left it goes to the right.
        static void Turn(string title)
        {
            tab = title; asks = null; draw.Clear(); helps.Clear(); alive.Clear(); resetNow = null; foreach (var b in made) Ui.Forget(b); made.Clear(); for (int i = body.childCount - 1; i >= 0; i--) UnityEngine.Object.DestroyImmediate(body.GetChild(i).gameObject);
            var rows = RowsOf(title); var groups = new List<List<object[]>>();
            foreach (var r in rows) { if ((string)r[0] == "reset") { resetNow = (Action)r[3]; continue; } if (groups.Count == 0 || (string)r[0] == "head") groups.Add(new()); groups[^1].Add(r); }
            float all = groups.Sum(g => g.Sum(Units)), most = Room / Line, line = Line; int left = 0; float used = 0f; // how many groups stay on the left
            for (; ; line -= 1f) { most = Room / line; left = 0; used = 0f; while (left < groups.Count && used + groups[left].Sum(Units) <= most) used += groups[left++].Sum(Units); if (all - used <= most || line <= 26f) break; }
            for (int n = 0; n < groups.Count; n++) { if (n == 0 || n == left) used = 0f; float x = n < left ? 0f : Wide - 80f - Column; foreach (var r in groups[n]) { try { One(r, x, used * line, line); } catch (Exception e) { Tools.Complain($"Settings, {r[1]}: {e}"); } used += Units(r); } }
            reset.gameObject.SetActive(resetNow != null); Draw(true); if (tabButtons.Count > 0) tabButtons[Math.Max(0, Tabs.FindIndex(t => (string)t[0] == title))].Select();
        }

        static float Units(object[] r) => (string)r[0] switch { "ticks" => 1f + (((string[])r[3]).Length + 2) / 3 * .9f, "head" => 1.1f, _ => 1f };

        static void Act(Action what) { try { what(); } catch (Exception e) { Tools.Complain("Settings: " + e); } Draw(true); }
        static Button Make(Transform at, string name, float x, float y, float wide, float high, Action click, int size) { var b = Ui.Press(at, name, x, y, wide, high, "", () => Act(click), size); made.Add(b); return b; }

        static void One(object[] r, float x, float y, float line)
        {
            string kind = (string)r[0], label = (string)r[1]; var row = Ui.Place(body, label.Length > 0 ? label : kind, x, y, Column, Units(r) * line); float high = line - 8f; int size = line >= 40f ? 27 : 24; const float Names = 372f;
            if (kind == "head") { Ui.Words(row, 0f, 4f, Column, line, size + 4, TextAnchor.LowerLeft, Ui.Gold, label); return; }
            if (kind == "note") { var t = Ui.Words(row, 0f, 0f, Column, line, size - 1, TextAnchor.MiddleLeft, Ui.Faint); var f = (Func<string>)r[3]; draw.Add(() => Ui.Fit(t, f(), size - 1)); return; }
            var name = Ui.Words(row, 0f, 0f, Names - 10f, line, size, TextAnchor.MiddleLeft, Ui.Paper); Ui.Fit(name, label, size); helps.Add((row, (string)r[2]));
            if (kind == "num")
            {
                float least = (float)r[5], most = (float)r[6], step = (float)r[7]; var get = (Func<float>)r[3]; var set = (Action<float>)r[4]; var words = (Func<float, string>)r[8]; bool own = false;
                var bar = Bar(row, Names, (line - 24f) / 2f, 190f, 24f); bar.minValue = 0f; bar.maxValue = Mathf.Round((most - least) / step); bar.wholeNumbers = true; var value = Ui.Words(row, Names + 204f, 0f, Column - Names - 204f, line, size, TextAnchor.MiddleLeft, Ui.Paper);
                Action<float> moved = v => { if (own) return; try { set(least + v * step); } catch (Exception e) { Tools.Complain("Settings: " + e); } drawNext = 0f; }; alive.Add(moved); bar.onValueChanged.AddListener(moved);
                draw.Add(() => { own = true; bar.value = Mathf.Round((get() - least) / step); own = false; Ui.Fit(value, words(get()), size); }); return;
            }
            if (kind == "ticks")
            {
                var kinds = (string[])r[3]; var named = (Func<string, string>)r[4]; var on = (Func<string, bool>)r[5]; var flip = (Action<string>)r[6]; float wide = Column / 3f, low = line * .9f;
                for (int i = 0; i < kinds.Length; i++) { string k = kinds[i]; Box(row, k, i % 3 * wide, line + i / 3 * low, wide - 10f, low - 5f, 21, named(k), () => on(k), () => flip(k)); } return;
            }
            if (kind == "tick") { var on = (Func<bool>)r[3]; var b = Box(row, label, Names, 4f, 130f, high, size, null, on, (Action)r[4]); return; }
            if (kind == "key")
            {
                var get = (Func<string>)r[3]; var set = (Action<string>)r[4]; var b = Make(row, label, Names, 4f, 190f, high, () => { asks = (set, label); Ui.Mute(true); }, size);
                draw.Add(() => Ui.Say(b, asks is { } a && a.Label == label ? "Press a key" : get().Replace("Digit", ""))); return;
            }
            if (kind == "do") { var text = (Func<string>)r[3]; var b = Make(row, label, Names, 4f, Column - Names, high, (Action)r[4], size); draw.Add(() => Ui.Say(b, text())); }
        }

        /// A box to tick with its name in it. Without a name it says On or Off.
        static Button Box(Transform at, string id, float x, float y, float wide, float high, int size, string name, Func<bool> on, Action flip)
        {
            var b = Make(at, id, x, y, wide, high, flip, size); var t = Ui.TextOf(b); t.alignment = TextAnchor.MiddleLeft; var place = t.transform.Cast<RectTransform>(); place.anchoredPosition = new Vector2(high + 6f, 0f); place.sizeDelta = new Vector2(wide - high - 12f, high);
            float s = high - 14f; var frame = Ui.Fill(Ui.Place(b.transform, "Frame", 9f, 7f, s, s), Ui.Faint, Ui.Round(true)); var full = Ui.Fill(Ui.Place(b.transform, "Full", 13f, 11f, s - 8f, s - 8f), Ui.Gold, Ui.Round(false));
            draw.Add(() => { bool now = on(); if (full.gameObject.activeSelf != now) full.gameObject.SetActive(now); Ui.Fit(t, name ?? (now ? "On" : "Off"), size, wide - high - 12f); var c = now ? Ui.Paper : Ui.Faint; if (t.color != c) t.color = c; }); return b;
        }

        /// A line with a knob to pull.
        static Slider Bar(Transform at, float x, float y, float wide, float high)
        {
            var r = Ui.Place(at, "Bar", x, y, wide, high); Ui.Fill(r, new Color(0f, 0f, 0f, .01f), null, true); Ui.Fill(Ui.Place(r, "Back", 0f, high / 2f - 3f, wide, 6f), new Color(.3f, .28f, .28f));
            var part = Ui.Place(Ui.Place(r, "Part", 0f, high / 2f - 3f, wide, 6f), "Fill", 0f, 0f, 0f, 0f); Ui.Fill(part, Ui.Gold); var knob = Ui.Place(Ui.Place(r, "Way", 9f, high / 2f - 10f, wide - 18f, 20f), "Knob", 0f, 0f, 18f, 0f); var face = Ui.Fill(knob, Color.white, Ui.Round(false), true);
            var s = r.gameObject.AddComponent(Il2CppType.Of<Slider>()).Cast<Slider>(); s.fillRect = part; s.handleRect = knob; s.targetGraphic = face; Ui.Tint(s, Ui.Paper, Ui.Gold);
            part.offsetMin = part.offsetMax = Vector2.zero; knob.pivot = new Vector2(.5f, .5f); knob.sizeDelta = new Vector2(18f, 0f); knob.anchoredPosition = Vector2.zero; return s;
        }

        // ---------- a new key ----------

        /// The pressed key, or none. Two rows of a tab can't have the same one.
        static void Asked(string key)
        {
            if (asks is not { } a) return; asks = null; Ui.Mute(false); drawNext = 0f; if (key == null || key is "None" or "F10") return;
            var other = RowsOf(tab).FirstOrDefault(r => (string)r[0] == "key" && (string)r[1] != a.Label && ((Func<string>)r[3])() == key); if (other != null) { word = $"{key.Replace("Digit", "")} is already used for: {other[1]}"; wordUntil = Time.realtimeSinceStartup + 4f; return; }
            a.Set(key); if (GameUses(key) is { } what) { word = $"The game uses {key.Replace("Digit", "")} too ({what})."; wordUntil = Time.realtimeSinceStartup + 6f; }
        }
        static string word = ""; static float wordUntil;

        static string GameUses(string key)
        {
            string path = "<Keyboard>/" + (key.StartsWith("Digit") ? key[5..] : char.ToLowerInvariant(key[0]) + key[1..]);
            foreach (var set in Resources.FindObjectsOfTypeAll(Il2CppType.Of<InputActionAsset>())) foreach (var map in set.Cast<InputActionAsset>().m_ActionMaps ?? new(0))
                if (map?.name is { } n && !n.Contains("UI") && !n.Contains("Debug")) foreach (var b in map.m_Bindings ?? new(0)) if (string.Equals(b.path, path, StringComparison.OrdinalIgnoreCase)) return b.action;
            return null;
        }

        static void Draw(bool now)
        {
            float t = Time.realtimeSinceStartup; if (!now && t < drawNext) return; drawNext = t + .1f; foreach (var d in draw) try { d(); } catch (Exception e) { Tools.Complain("Settings: " + e); }
            for (int i = 0; i < tabButtons.Count; i++) { var c = i < Tabs.Count && (string)Tabs[i][0] == tab ? Ui.Gold : Ui.Paper; var text = Ui.TextOf(tabButtons[i]); if (text.color != c) text.color = c; }
            string says = t < wordUntil ? word : asks != null ? "Press the new key. Esc keeps the old one." : ""; if (says.Length == 0) { var at = Mouse.current?.position.ReadValue() ?? default; var marked = EventSystem.current?.currentSelectedGameObject;
                foreach (var (row, text) in helps) if (RectTransformUtility.RectangleContainsScreenPoint(row, at, null)) { says = text; break; } if (says.Length == 0 && marked != null) foreach (var (row, text) in helps) if (marked.transform.IsChildOf(row)) says = text; }
            Ui.Fit(help, says, 26);
        }

    }
}
