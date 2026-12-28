// What the map says about a place (threat, supplies, whether it is open at all) comes from the host. The game works these numbers
// out on each PC when a place opens or a day starts, so player 2's copy can be without them.
using System;
using System.IO;
using ITDCoop.Net;
using Il2CppDRS.Model.Location;
using Il2CppDRS.SerializableGuid;
using UnityEngine;

namespace ITDCoop
{
    static unsafe partial class Online
    {
        static byte[] sentPlaces, hostPlaces;
        static float nextPlaces;

        static byte[] PlacesNow()
        {
            var places = game.m_locationsManager;
            var open = places.m_locationsModel.m_unlockedLocations;
            var s = new MemoryStream();
            var w = new BinaryWriter(s);
            for (int i = 0; i < open.Count; i++)
            {
                var id = open[i];
                if (!places.m_locationidToLocation.ContainsKey(id)) continue;
                var m = places.m_locationidToLocation[id]?.m_model;
                if (m == null) continue;
                w.Write(Bytes(id));
                w.Write(m.m_npcSpawnLayoutModel?.m_mapPresence ?? 0f);
                w.Write(m.m_overwhelmed);
                int at = (int)s.Position; byte n = 0;
                w.Write(n);
                var levels = m.m_lootLayoutModel?.m_lootCategoryLevels;
                if (levels == null) continue;
                foreach (var kv in levels) { if (n == 64) break; w.Write(Bytes(kv.Key)); w.Write(kv.Value); n++; }
                s.GetBuffer()[at] = n;
            }
            return s.ToArray();
        }

        /// Host, in the shelter: whenever something on the map changed.
        static void SendPlaces()
        {
            if (Time.realtimeSinceStartup < nextPlaces) return;
            nextPlaces = Time.realtimeSinceStartup + 1f;
            var b = PlacesNow();
            if (sentPlaces != null && b.AsSpan().SequenceEqual(sentPlaces)) return;
            sentPlaces = b;
            link.Send(Msg.Places, b);
        }

        static void ReadPlaces(byte[] b)
        {
            if (b.Length > 1 << 20) throw new InvalidDataException("bad map");
            for (int at = 0; at < b.Length;) // checked whole before anything is used
            {
                if (at + 22 > b.Length || b[at + 21] > 64 || !float.IsFinite(BitConverter.ToSingle(b, at + 16))) throw new InvalidDataException("bad map");
                int n = b[at + 21];
                at += 22;
                if (at + n * 20 > b.Length) throw new InvalidDataException("bad map");
                for (int i = 0; i < n; i++, at += 20) if (!float.IsFinite(BitConverter.ToSingle(b, at + 16))) throw new InvalidDataException("bad map");
            }
            hostPlaces = b;
            nextPlaces = 0f;
        }

        /// Guest, in the shelter. Looks again every second, because the game may work its own numbers out in between.
        static void ApplyPlaces()
        {
            if (hostPlaces == null || Time.realtimeSinceStartup < nextPlaces) return;
            nextPlaces = Time.realtimeSinceStartup + 1f;
            if (PlacesNow().AsSpan().SequenceEqual(hostPlaces)) return;
            var places = game.m_locationsManager;
            var open = places.m_locationsModel.m_unlockedLocations;
            var b = hostPlaces;
            for (int at = 0; at < b.Length;)
            {
                var id = FromBytes(b[at..(at + 16)]);
                float threat = BitConverter.ToSingle(b, at + 16);
                bool overwhelmed = b[at + 20] != 0;
                int n = b[at + 21], from = at + 22;
                at = from + n * 20;
                if (!places.m_locationidToLocation.ContainsKey(id)) continue;
                var m = places.m_locationidToLocation[id]?.m_model;
                if (m == null) continue;
                if (!open.Contains(id)) open.Add(id);
                m.m_overwhelmed = overwhelmed;
                m.m_npcSpawnLayoutModel ??= new Il2CppDRS.Model.Location.NpcSpawning.NpcSpawnLayoutModel();
                m.m_npcSpawnLayoutModel.m_mapPresence = threat;
                m.m_lootLayoutModel ??= new Il2CppDRS.Model.Loot.LootLayoutModel();
                var levels = m.m_lootLayoutModel.m_lootCategoryLevels ??= new Il2CppSystem.Collections.Generic.Dictionary<SerializableGuid, float>();
                levels.Clear();
                for (int i = 0; i < n; i++) levels[FromBytes(b[(from + i * 20)..(from + i * 20 + 16)])] = BitConverter.ToSingle(b, from + i * 20 + 16);
            }
        }
    }
}
