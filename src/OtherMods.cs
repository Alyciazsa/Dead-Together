using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using ITDCoop.Net;

namespace ITDCoop
{
    /// <summary>
    /// Other mods. Each PC draws and calculates with its own files, so a survivor, an item or a trait that only one PC knows can not be shown on the other.
    /// Both PCs tell which mods they have, the host also which survivors, items and traits its game knows, and what differs is said and logged.
    /// </summary>
    static unsafe partial class Online
    {
        const int MaxMods = 200;

        static List<(string Name, string Version)> theirMods;
        static string modNote;         // shown once the shelter is there, other lines would hide it before
        static float modNoteAt;

        static void ResetMods() { theirMods = null; theirModsFill = false; theirContent = null; contentSaid = false; standInsFor = IntPtr.Zero; modNote = null; modNoteAt = 0f; }

        static string OneLine(string s, int max)
        {
            s = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            return s.Length > max ? s[..max] : s;
        }

        static List<(string Name, string Version)> MyMods()
        {
            var all = new List<(string, string)>();
            foreach (var m in MelonLoader.MelonBase.RegisteredMelons)
                if (m?.Info != null && m is not CoopMod && m is not MelonLoader.MelonPlugin && // plugins help the loader, such as the fix that only MelonLoader 0.7.3 needs
                     all.Count < MaxMods) all.Add((OneLine(m.Info.Name, 60), OneLine(m.Info.Version, 30)));
            all.Sort();
            return all;
        }

        static void TellMods()
        {
            var o = new MemoryStream(); var w = new BinaryWriter(o, Encoding.UTF8);
            var mods = MyMods();
            w.Write((ushort)mods.Count);
            foreach (var (name, version) in mods) { w.Write(name); w.Write(version); }
            try { scanning?.Wait(5000); } catch (AggregateException) { } // it runs from the start of the game and is long done
            w.Write(ModsFillBoxes);
            WriteContent(w);
            w.Flush();
            link.Send(Msg.Mods, o.ToArray());
        }

        static void HearMods(byte[] b)
        {
            var mods = new List<(string, string)>(); List<Known> content; bool fill;
            try
            {
                var r = new BinaryReader(new MemoryStream(b), Encoding.UTF8);
                int n = r.ReadUInt16();
                if (n > MaxMods) throw new InvalidDataException("bad list of mods");
                for (int i = 0; i < n; i++) mods.Add((OneLine(r.ReadString(), 60), OneLine(r.ReadString(), 30)));
                fill = r.ReadBoolean();
                content = ReadContent(r, b.Length);
            }
            catch (EndOfStreamException) { throw new InvalidDataException("bad list of mods"); }
            theirMods = mods; theirModsFill = fill; theirContent = content.Count > 0 ? content : null;
            CompareMods();
        }

        static string Names(List<string> all, int most) => string.Join(", ", all.Take(most)) + (all.Count > most ? $" and {all.Count - most} more" : "");

        static void CompareMods()
        {
            var mine = MyMods();
            var onlyMe = new List<string>(); var onlyThey = new List<string>(); var other = new List<string>();
            foreach (var (name, version) in mine)
            {
                int at = theirMods.FindIndex(x => x.Name == name);
                if (at < 0) onlyMe.Add(name);
                else if (theirMods[at].Version != version) other.Add($"{name} (you {version}, they {theirMods[at].Version})");
            }
            foreach (var x in theirMods) if (!mine.Any(y => y.Name == x.Name)) onlyThey.Add(x.Name);
            CoopMod.Log.Msg("Other mods here: " + (mine.Count == 0 ? "none" : string.Join(", ", mine.Select(x => $"{x.Name} {x.Version}"))));
            if (onlyMe.Count + onlyThey.Count + other.Count == 0) { CoopMod.Log.Msg("The other player has the same mods."); return; }
            if (onlyMe.Count > 0) CoopMod.Log.Warning("Only this PC has: " + Names(onlyMe, 99));
            if (onlyThey.Count > 0) CoopMod.Log.Warning("Only the other PC has: " + Names(onlyThey, 99));
            if (other.Count > 0) CoopMod.Log.Warning("Another version on the other PC: " + Names(other, 99));
            CoopMod.Log.Msg("Mods that only change the looks, the menus or the sound may differ. Mods with new survivors, items or rules have to be the same on both PCs.");
            var says = new List<string>();
            if (onlyThey.Count > 0) says.Add("you don't have " + Names(onlyThey, 2));
            if (onlyMe.Count > 0) says.Add($"{Them} doesn't have " + Names(onlyMe, 2));
            if (other.Count > 0) says.Add("another version of " + Names(other, 1));
            modNote = "Different mods: " + string.Join("; ", says) + ".";
        }

        /// Every frame while the other player is there.
        static void WatchMods()
        {
            if (!worldLive || trip) { modNoteAt = 0f; return; }
            if (modNote == null) return;
            float now = Time.realtimeSinceStartup;
            if (modNoteAt == 0f) modNoteAt = now + 4f; // after "Player 2 is in the shelter"
            if (now < modNoteAt) return;
            CoopMod.Say(modNote); modNote = null;
        }
    }
}
