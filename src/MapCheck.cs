using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using ITDCoop.Net;

namespace ITDCoop
{
    /// <summary>
    /// A mod can put things into a map. Once per trip the PC that leads tells which things its map has, and the other one compares:
    /// a thing that only one PC has can't be the same on both, and the log says so.
    /// </summary>
    static unsafe partial class Online
    {
        static int mapTold;
        static byte[] mapHeard;
        static List<(string Name, Vector3 At)> mapMine; // since this PC arrived: some things are made a moment later, others are taken soon
        static readonly HashSet<IntPtr> mapSeen = new HashSet<IntPtr>();
        static float nextMapLook;

        static void ResetMapCheck() { mapTold = 0; mapHeard = null; mapMine = null; mapSeen.Clear(); nextMapLook = 0f; }

        const int MapThing = 16;

        /// Things that are made while a map loads have a number at the end of their name, another one on every PC.
        static string ThingName(Il2CppDRS.Game.Environment.Interactable.Interactable x) => System.Text.RegularExpressions.Regex.Replace(x.m_interactableObject?.name ?? "?", "1000[0-9A-F]{4,}$", "");

        static uint Short(string name) { uint h = 2166136261; foreach (char c in name) h = (h ^ c) * 16777619; return h; }

        /// Every zombie carries a thing to use on it: the finishing move.
        static bool OfZombie(Il2CppDRS.Game.Environment.Interactable.Interactable x)
        {
            if (x.m_modules != null) foreach (var m in x.m_modules) if (m.Value != null && ClassName(m.Value.Pointer) is { } c && c.Contains("AiEntityProvider") && !c.Contains("Stub")) return true;
            return false;
        }

        static void LookAtMap()
        {
            var all = game.m_interactableManager.m_allInteractables;
            for (int i = 0; i < all.Count && mapMine.Count < 5000; i++) if (all[i]?.m_model != null && all[i].m_interactableObject != null && mapSeen.Add(all[i].Pointer) && !OfZombie(all[i])) mapMine.Add((ThingName(all[i]), PlaceOf(all[i])));
        }

        static void WatchMap()
        {
            if (!PlayingTrip || !together || mapMine == null) return;
            float now = Time.realtimeSinceStartup;
            if (now < arrivedAt + 3f) { if (now >= nextMapLook) { nextMapLook = now + 0.3f; LookAtMap(); } return; }
            if (leads)
            {
                if (mapTold == worldId) return;
                mapTold = worldId;
                var o = new MemoryStream(); o.Write(BitConverter.GetBytes(worldId));
                foreach (var (name, at) in mapMine) { o.Write(BitConverter.GetBytes(Short(name))); for (int i = 0; i < 3; i++) o.Write(BitConverter.GetBytes(at[i])); }
                link.Send(Msg.Map, o.ToArray());
            }
            else if (mapHeard is { } b)
            {
                mapHeard = null;
                if (BitConverter.ToInt32(b, 0) != worldId) return;
                var there = new List<(uint Name, Vector3 At)>();
                for (int i = 4; i < b.Length; i += MapThing) there.Add((BitConverter.ToUInt32(b, i), new Vector3(BitConverter.ToSingle(b, i + 4), BitConverter.ToSingle(b, i + 8), BitConverter.ToSingle(b, i + 12))));
                var mine = new List<string>();
                foreach (var (name, at) in mapMine)
                {
                    uint k = Short(name); int found = there.FindIndex(x => x.Name == k && (x.At - at).sqrMagnitude < 0.25f);
                    if (found >= 0) there.RemoveAt(found); else mine.Add($"{name} at {at.x:0.0} {at.y:0.0}");
                }
                if (mine.Count + there.Count == 0) CoopMod.Log.Msg($"This map has the same {mapMine.Count} things on both PCs.");
                else CoopMod.Log.Warning($"This map is not the same on both PCs: {there.Count} things are only on the other PC, {mine.Count} only here{(mine.Count > 0 ? ": " + Names(mine, 8) : "")}. Do both use the same mods?");
            }
        }

        static void HearMap(byte[] b)
        {
            if (b.Length < 4 || (b.Length - 4) % MapThing != 0 || b.Length > 4 + 5000 * MapThing) throw new InvalidDataException("bad map");
            mapHeard = b;
        }
    }
}
