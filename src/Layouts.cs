using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ITDCoop.Net;
using Il2CppDRS.Model.Inventory;
using Il2CppDRS.Model.Location;
using Il2CppDRS.Model.Loot;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// What lies on a map is rolled by the game the same way on both PCs, because the dice are in the saved game. A mod that puts things there throws its own dice.
    /// The things appear from a list. Right before that the PC that leads sends its list, with everything the mods did to it, and the other PC waits for it and
    /// takes it over its own. Without a mod that fills boxes nothing is sent and nobody waits.
    /// </summary>
    static unsafe partial class Online
    {
        const int LayoutWait = 30000; // ms. The loading screen is up. A slow disk on the other PC can take that long

        static byte[] layoutHeard;

        static void ResetLayouts() => layoutHeard = null;

        static void PatchLayouts(HarmonyLib.Harmony h) => h.Patch(Target(typeof(Il2CppDRS.Game.Loot.LootPopulator), "SpawnLootPoints"), Late(nameof(LayoutPrefix)));

        static void LayoutPrefix(LocationModel __1)
        {
            try
            {
                if (!trip || !together || joining || joined || link == null || __1 == null || !AnyModFillsBoxes) return;
                if (leads) { link.Send(Msg.Layout, PackLayout(__1)); return; }
                var clock = Stopwatch.StartNew();
                byte[] b = layoutHeard;
                while (b == null && link is { Open: true } l && clock.ElapsedMilliseconds < LayoutWait)
                {
                    b = l.Waiting(Msg.Layout, x => x.Length > 20 && BitConverter.ToInt32(x, 0) == worldId);
                    if (b == null) Thread.Sleep(5);
                }
                layoutHeard = null;
                if (b == null) { CoopMod.Log.Warning("The other PC did not tell what lies on this map. Things that other mods put there can be different."); return; }
                int changed = TakeLayout(__1, b);
                CoopMod.Log.Msg($"What lies on this map is as on the other PC, {changed} places changed, waited {clock.ElapsedMilliseconds} ms.");
            }
            catch (Exception e) when (!IsGone(e)) { CoopMod.LogLimited("What lies on this map: " + e); }
        }

        static void HearLayout(byte[] b)
        {
            if (b.Length < 21) throw new InvalidDataException("bad list of things on a map");
            if (trip && !leads && BitConverter.ToInt32(b, 0) == worldId) layoutHeard = b;
        }

        static List<LootLayoutModel> LayoutsOf(LocationModel m)
        {
            var o = new List<LootLayoutModel>();
            if (m.m_lootLayoutModel != null) o.Add(m.m_lootLayoutModel);
            for (int i = 0; m.m_additiveLootLayoutModels != null && i < m.m_additiveLootLayoutModels.Count; i++) if (m.m_additiveLootLayoutModels[i] is { } x) o.Add(x);
            return o;
        }

        static byte[] PackLayout(LocationModel m)
        {
            var s = new MemoryStream(); var w = new BinaryWriter(s);
            w.Write(worldId); w.Write(Bytes(m.m_guid));
            var events = new List<SerializableGuid>(); // a mod notes here that it was at this place
            if (m.m_persistedEvents != null) foreach (var x in m.m_persistedEvents) events.Add(x);
            w.Write((ushort)events.Count); foreach (var x in events) w.Write(Bytes(x));
            var layouts = LayoutsOf(m);
            w.Write((byte)layouts.Count);
            foreach (var l in layouts)
            {
                w.Write(Bytes(l.m_lootLayoutId));
                w.Write((ushort)(l.m_lootPointModels?.Count ?? 0));
                if (l.m_lootPointModels != null) foreach (var kv in l.m_lootPointModels)
                {
                    var p = kv.Value; var bag = p?.m_inventoryModel == null ? Array.Empty<byte>() : Pack(p.m_inventoryModel);
                    w.Write(Bytes(kv.Key));
                    w.Write((byte)(p == null ? 0 : (p.m_hasBeenInteractedWith ? 1 : 0) | (p.m_locked ? 2 : 0) | (p.m_disabled ? 4 : 0) | (p.m_hasBeenDiscovered ? 8 : 0)));
                    w.Write(Bytes(p == null ? default : p.m_unlockItemGuid)); w.Write(Bytes(p?.m_inventoryModel == null ? default : p.m_inventoryModel.m_guid));
                    w.Write(bag.Length); w.Write(bag);
                }
            }
            w.Flush();
            return s.ToArray();
        }

        static int TakeLayout(LocationModel m, byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b)); r.ReadInt32();
            if (!Same(FromBytes(r.ReadBytes(16)), m.m_guid)) throw new InvalidDataException("the list is about another map");
            int changed = 0;
            for (int n = r.ReadUInt16(); n > 0; n--) { var x = FromBytes(r.ReadBytes(16)); if (m.m_persistedEvents != null) m.m_persistedEvents.Add(x); }
            var mine = LayoutsOf(m); int layouts = r.ReadByte();
            for (int i = 0; i < layouts; i++)
            {
                var id = FromBytes(r.ReadBytes(16)); int points = r.ReadUInt16();
                var l = mine.Find(x => Same(x.m_lootLayoutId, id)); var told = new HashSet<(ulong, ulong)>();
                for (int k = 0; k < points; k++)
                {
                    var key = FromBytes(r.ReadBytes(16)); int bits = r.ReadByte(); var unlock = FromBytes(r.ReadBytes(16)); var bagId = FromBytes(r.ReadBytes(16));
                    int size = r.ReadInt32(); if (size < 0 || size > b.Length) throw new InvalidDataException("bad bag in the list");
                    var bag = r.ReadBytes(size);
                    told.Add(Id2(key));
                    if (l?.m_lootPointModels == null || !l.m_lootPointModels.TryGetValue(key, out var p) || p == null) { if (l != null) CoopMod.LogLimited("A place for things that only the other PC has."); continue; }
                    bool other = p.m_disabled != ((bits & 4) != 0) || p.m_locked != ((bits & 2) != 0);
                    p.m_hasBeenInteractedWith = (bits & 1) != 0; p.m_locked = (bits & 2) != 0; p.m_disabled = (bits & 4) != 0; p.m_hasBeenDiscovered = (bits & 8) != 0; p.m_unlockItemGuid = unlock;
                    if (size > 0 && p.m_inventoryModel is { } bagModel)
                    {
                        if (!Pack(bagModel).AsSpan().SequenceEqual(bag)) { Unpack(bagModel, bag); other = true; }
                        bagModel.m_guid = bagId;
                    }
                    if (other) changed++;
                }
                if (l?.m_lootPointModels == null) { CoopMod.Log.Warning("Only the other PC has a list of things " + Hex(id) + " for this map."); continue; }
                var extra = new List<SerializableGuid>();
                foreach (var kv in l.m_lootPointModels) if (!told.Contains(Id2(kv.Key))) extra.Add(kv.Key);
                foreach (var x in extra) { l.m_lootPointModels.Remove(x); changed++; }
            }
            return changed;
        }
    }
}
