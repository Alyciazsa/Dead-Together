using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MelonLoader;
using MelonLoader.Preferences;

namespace ITDShared
{
    /// The ends and the steps of a number in the settings. Mod Menu reads them for its own sliders, and the loader keeps the number inside them.
    sealed class Steps : ValueValidator, IValueRange
    {
        readonly float least, most, step;
        internal Steps(float least, float most, float step) { this.least = least; this.most = most; this.step = step; }
        public object MinValue => least; public object MaxValue => most;
        float Near(object v) { float f = Convert.ToSingle(v); return float.IsFinite(f) ? Math.Clamp(least + MathF.Round((f - least) / step) * step, least, most) : least; }
        public override bool IsValid(object v) => v is float f && Math.Abs(f - Near(f)) < .0001f;
        public override object EnsureValid(object v) => Near(v);
    }

    /// <summary>
    /// The mod Mod Menu shows our settings too (Options, Mods), but it fills its rows only once. When a number is changed anywhere else, its rows are written again.
    /// </summary>
    static class OtherPage
    {
        static readonly HashSet<MelonPreferences_Entry> stale = new(); static bool looked, tell; static Action changed; static PropertyInfo page; static MethodInfo show; static FieldInfo waiting;

        /// All settings of this mod, and what has to know when one is changed, on whatever page.
        internal static void Watch(MelonPreferences_Category c, Action whenChanged)
        {
            changed = whenChanged; foreach (var e in c.Entries) { var it = e; e.OnEntryValueChangedUntyped.Subscribe((_, _) => { stale.Add(it); tell = true; }); }
        }

        /// Every frame. A slider that is pulled changes its number many times, so it is done once a frame.
        internal static void Update()
        {
            if (tell) { tell = false; try { changed?.Invoke(); } catch (Exception e) { Tools.Complain("Settings: " + e); } }
            if (stale.Count == 0) return; var now = stale.ToList(); stale.Clear();
            try
            {
                if (!looked)
                {
                    looked = true; var t = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "ModMenu")?.GetType("ModMenu.SettingsTab"); const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                    page = t?.GetProperty("Current", any); show = t?.GetMethod("ShowSavedValues", any, null, new[] { typeof(IEnumerable<MelonPreferences_Entry>) }, null); waiting = t?.GetField("pending", any);
                }
                if (show == null || page?.GetValue(null) is not { } p) return; // no Mod Menu, or its page is not there and will be filled fresh
                if (waiting?.GetValue(p) is IDictionary d) foreach (var e in now) d.Remove(e); // the newest change counts
                show.Invoke(p, new object[] { now });
            }
            catch (Exception e) { show = null; Tools.Log("Mod Menu's page can't be refreshed: " + (e.InnerException ?? e).Message); }
        }
    }
}
