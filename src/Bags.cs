using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.Status;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Model.Inventory;
using Il2CppDRS.Model.Item;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// Bags, containers and bodies. Every one has an id that is the same on both PCs, because both loaded the same world.
    /// Each PC watches them and tells the other one the new contents after a change. A player's own bag is only changed by that player.
    /// </summary>
    static unsafe partial class Online
    {
        const int BagsPerFrame = 6;
        const int MaxStacks = 500;

        static readonly Dictionary<(ulong, ulong), byte[]> bagKnown = new Dictionary<(ulong, ulong), byte[]>(); // contents both PCs know
        static readonly Dictionary<(ulong, ulong), int> bagPending = new Dictionary<(ulong, ulong), int>();     // guest: told, not confirmed yet
        static List<Inventory> bagList = new List<Inventory>();
        static readonly Dictionary<(ulong, ulong), byte[]> bagLate = new Dictionary<(ulong, ulong), byte[]>(); // for a body that is not here yet
        static int bagCursor;
        static float nextOwnBag;
        static byte[] theirBag;    // the other player's bag as last told
        static float theirBagOff;  // since when the copy here is different
        static float theirBagDue;  // the news waits until then: the copy here first throws or shoots what its bag has just lost
        static float theirAimAt;   // when the other player last aimed or fired
        const uint AimBits = 3u << 15;

        static (ulong, ulong) Id2(SerializableGuid id) => (((ulong*)&id)[0], ((ulong*)&id)[1]);

        static void ResetBags() { bagKnown.Clear(); bagPending.Clear(); bagLate.Clear(); bagList.Clear(); ResetLoot(); ResetBoxes(); theirBag = null; theirBagOff = theirBagDue = theirAimAt = 0f; bagCursor = 0; nextOwnBag = 0f; }

        static Inventory BagOf(SerializableGuid survivor) => survivor.IsEmpty() ? null : game.m_survivorManager.GetSurvivorById(survivor)?.m_inventory;

        static bool SameBag(Inventory a, Inventory b) => a != null && b != null && a.Pointer == b.Pointer;

        static List<Inventory> AllBags()
        {
            var all = new List<Inventory>();
            foreach (var kv in game.m_inventoryManager.m_allInventories.m_dict) if (kv.Value?.m_model != null && kv.Value.m_owner?.TryCast<NpcStatus>() == null && !IsOffer(kv.Value)) all.Add(kv.Value); // a zombie's bag counts once it is a body
            return all;
        }

        /// Every frame during a trip.
        static void WatchBags()
        {
            if (!PlayingTrip || !together || link == null) return;
            try
            {
                UpdateLoot();
                if ((remote.Held & AimBits) != 0) theirAimAt = Time.realtimeSinceStartup;
                var mine = BagOf(tripOwn); var theirs = BagOf(partner);
                if (Time.realtimeSinceStartup >= nextOwnBag)
                {
                    nextOwnBag = Time.realtimeSinceStartup + 0.2f;
                    if (mine != null && !iAmDead) WatchBag(mine);
                    KeepTheirBag(theirs);
                }
                if (bagCursor >= bagList.Count) { bagList = AllBags(); FindBodies(); bagCursor = 0; }
                for (int i = 0; i < BagsPerFrame && bagCursor < bagList.Count; i++)
                {
                    var inv = bagList[bagCursor++];
                    if (SameBag(inv, mine) || SameBag(inv, theirs)) continue;
                    WatchBag(inv);
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Watching the bags: " + e); }
        }

        /// The copy of the other player shoots, reloads and wears its weapon out by itself, now and then one time more or less.
        static void KeepTheirBag(Inventory theirs)
        {
            float t = Time.realtimeSinceStartup;
            if (theirBagDue > 0f)
            {
                if (t < theirBagDue && !partnerDead) return;
                theirBagDue = theirBagOff = 0f;
                if (theirs?.m_model == null || theirBag == null || Pack(theirs.m_model).AsSpan().SequenceEqual(theirBag)) return;
                Unpack(theirs, theirBag);
                theirBag = Pack(theirs.m_model);
                return;
            }
            if (theirBag == null || partnerDead || theirs?.m_model == null || puppet == null || puppet.m_model.m_health.Value <= 0f || Pack(theirs.m_model).AsSpan().SequenceEqual(theirBag)) { theirBagOff = 0f; return; }
            if (theirBagOff == 0f) theirBagOff = t;
            if (t - theirBagOff < 0.7f) return;
            theirBagOff = 0f;
            Unpack(theirs, theirBag);
            theirBag = Pack(theirs.m_model);
        }

        static void WatchBag(Inventory inv)
        {
            if (inv.m_model == null) return;
            bool body = bodyOf.TryGetValue(inv.Pointer, out var id);
            if (!body) id = inv.m_model.m_guid;
            if (bagLate.Remove(Id2(id), out var late)) Unpack(inv, late);
            var now = Pack(inv.m_model);
            if (!bagKnown.TryGetValue(Id2(id), out var old))
            {
                bagKnown[Id2(id)] = now;
                if (body && late == null && leads) TellBag(id, now); // what a zombie drops is rolled on each PC
                return;
            }
            if (now.AsSpan().SequenceEqual(old)) return;
            bagKnown[Id2(id)] = now;
            TellBag(id, now);
        }

        static void TellBag(SerializableGuid id, byte[] contents)
        {
            var b = new byte[20 + contents.Length];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId);
            Bytes(id).CopyTo(b, 4);
            contents.CopyTo(b, 20);
            if (!leads) { bagPending.TryGetValue(Id2(id), out int n); bagPending[Id2(id)] = n + 1; }
            link.Send(Msg.Bag, b);
        }

        static void HearBag(byte[] b)
        {
            if (b.Length < 24) throw new InvalidDataException("bad bag");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var id = FromBytes(b[4..20]);
            if (leads) link.Send(Msg.BagOk, b[..20]);
            else if (bagPending.TryGetValue(Id2(id), out int waiting) && waiting > 0) return; // the host gets this PC's newer contents
            if (!bodies.TryGetValue(Id2(id), out var inv) && !game.m_inventoryManager.m_allInventories.TryGetValue(id, out inv) || inv?.m_model == null)
            {
                if (bagLate.Count < 500) bagLate[Id2(id)] = b[20..];
                return;
            }
            if (!iAmDead && SameBag(inv, BagOf(tripOwn))) return;
            if (leads && Id2(id) == lootLock) lootLockUntil = 0f;
            if (SameBag(inv, BagOf(partner)))
            {
                float t = Time.realtimeSinceStartup;
                if (!partnerDead && theirAimAt > 0f && t - theirAimAt < 0.7f)
                {
                    theirBag = b[20..];
                    if (theirBagDue == 0f) theirBagDue = t + 0.7f;
                    return;
                }
                theirBagDue = 0f;
            }
            Unpack(inv, b.AsSpan(20).ToArray());
            bagKnown[Id2(id)] = Pack(inv.m_model);
            if (SameBag(inv, BagOf(partner))) { theirBag = bagKnown[Id2(id)]; theirBagOff = 0f; }
            if (!SameBag(inv, BagOf(partner))) { RefreshPacking(); RefreshIcon(); } // an open box shows it at once, and the icon of an empty one too
        }

        static void HearBagOk(byte[] b)
        {
            if (b.Length != 20) throw new InvalidDataException("bad bag answer");
            var id = Id2(FromBytes(b[4..20]));
            if (bagPending.TryGetValue(id, out int n)) bagPending[id] = Math.Max(0, n - 1);
        }

        // ---------- contents as bytes ----------

        static byte[] Pack(InventoryModel m)
        {
            var s = new MemoryStream();
            var w = new BinaryWriter(s);
            var all = m.m_contents;
            int n = all.Count, used = 0;
            w.Write(0);
            for (int i = 0; i < n && i < MaxStacks; i++)
            {
                var stack = all[i];
                var item = stack?.m_itemModel;
                int count = stack == null ? 0 : stack.Count;
                if (item == null || count <= 0 || item.m_itemDefinitionId.IsEmpty()) continue;
                used++;
                w.Write((ushort)i); w.Write(count); w.Write(Bytes(item.m_itemDefinitionId));
                var parts = item.m_componentModels;
                w.Write((byte)(parts == null ? 0 : parts.Count));
                for (int k = 0; parts != null && k < parts.Count; k++)
                {
                    var p = parts[k];
                    var dur = p.TryCast<DurabilityItemComponentModel>(); var ammo = p.TryCast<LoadedAmmoComponentModel>();
                    var age = p.TryCast<DegradationComponentModel>(); var gear = p.TryCast<EquippableItemComponentModel>();
                    w.Write((byte)(dur != null ? 1 : ammo != null ? 2 : age != null ? 3 : gear != null ? 4 : 0));
                    w.Write(Bytes(p.m_guid)); w.Write(Bytes(p.m_componentId));
                    if (dur != null) { w.Write(dur.CurrentDurability); w.Write(dur.MaxDurability); }
                    else if (ammo != null) w.Write(ammo.LoadedAmmo);
                    else if (age != null)
                    {
                        var c = age.m_degradeCycles;
                        int cycles = c == null ? 0 : Math.Min(c.Count, 1000);
                        w.Write((ushort)cycles);
                        for (int j = 0; j < cycles; j++) { var d = c[j]; w.Write(d.CreatedCycle); w.Write(d.DegradeCycle); w.Write(d.UsesShelterDegradation); }
                    }
                    else if (gear != null) w.Write(Bytes(gear.m_equipmentId));
                }
            }
            var b = s.ToArray();
            BitConverter.TryWriteBytes(b, used);
            return b;
        }

        static void Unpack(Inventory inv, byte[] b) { if (Unpack(inv.m_model, b)) inv.RefreshItemsFromModel(); }

        static bool Unpack(InventoryModel m, byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b));
            int used = r.ReadInt32();
            if (used < 0 || used > MaxStacks) throw new InvalidDataException("bad bag size");
            var want = new Dictionary<int, (int count, InventoryItemModel item)>();
            for (int i = 0; i < used; i++)
            {
                int at = r.ReadUInt16(), count = r.ReadInt32();
                if (at >= MaxStacks || count <= 0 || count > 100000) throw new InvalidDataException("bad stack in a bag");
                var item = new InventoryItemModel(FromBytes(r.ReadBytes(16)));
                item.m_componentModels ??= new Il2CppSystem.Collections.Generic.List<AInventoryItemComponentModel>();
                int parts = r.ReadByte();
                for (int k = 0; k < parts; k++)
                {
                    int kind = r.ReadByte();
                    var guid = FromBytes(r.ReadBytes(16)); var component = FromBytes(r.ReadBytes(16));
                    AInventoryItemComponentModel p;
                    if (kind == 1) { float now = r.ReadSingle(), max = r.ReadSingle(); p = new DurabilityItemComponentModel(guid, component, now, max); }
                    else if (kind == 2) p = new LoadedAmmoComponentModel(guid, component, r.ReadInt32());
                    else if (kind == 3)
                    {
                        var c = new Il2CppSystem.Collections.Generic.List<DegradationCycleModel>();
                        for (int j = r.ReadUInt16(); j > 0; j--) { int made = r.ReadInt32(), bad = r.ReadInt32(); c.Add(new DegradationCycleModel(made, bad, r.ReadBoolean())); }
                        p = new DegradationComponentModel(guid, component, c);
                    }
                    else if (kind == 4) { p = new EquippableItemComponentModel(component); p.m_guid = guid; p.Cast<EquippableItemComponentModel>().m_equipmentId = FromBytes(r.ReadBytes(16)); }
                    else p = new AInventoryItemComponentModel(guid, component);
                    item.m_componentModels.Add(p);
                }
                want[at] = (count, item);
            }

            bool rebuilt = false;
            int need = 0;
            foreach (int i in want.Keys) need = Math.Max(need, i + 1);
            while (m.m_contents.Count < need && m.AddStack(m.m_contents.Count, out _)) rebuilt = true;
            for (int i = 0; i < m.m_contents.Count; i++)
            {
                var stack = m.m_contents[i];
                if (stack == null) continue;
                bool full = want.TryGetValue(i, out var w);
                if (!full) { if (!stack.IsEmpty()) { stack.ClearData(); rebuilt = true; } continue; }
                if (stack.m_itemModel != null && SameItem(stack.m_itemModel, w.item)) { CopyValues(w.item, stack.m_itemModel); if (stack.Count != w.count) stack.m_count.Value = w.count; continue; }
                stack.Initialize(w.count, i, w.item);
                stack.m_itemModel = w.item; // the game made a copy with other ids
                rebuilt = true;
            }
            return rebuilt;
        }

        static bool SameItem(InventoryItemModel a, InventoryItemModel b)
        {
            if (!Same(a.m_itemDefinitionId, b.m_itemDefinitionId)) return false;
            var x = a.m_componentModels; var y = b.m_componentModels;
            int n = x == null ? 0 : x.Count;
            if (n != y.Count) return false;
            for (int i = 0; i < n; i++) if (!Same(x[i].m_guid, y[i].m_guid) || !Same(x[i].m_componentId, y[i].m_componentId)) return false;
            return true;
        }

        static void CopyValues(InventoryItemModel from, InventoryItemModel to)
        {
            for (int i = 0; i < from.m_componentModels.Count; i++)
            {
                var a = from.m_componentModels[i]; var b = to.m_componentModels[i];
                if (a.TryCast<DurabilityItemComponentModel>() is { } d && b.TryCast<DurabilityItemComponentModel>() is { } d2) { if (d2.CurrentDurability != d.CurrentDurability) d2.m_currentDurability.Value = d.CurrentDurability; }
                else if (a.TryCast<LoadedAmmoComponentModel>() is { } l && b.TryCast<LoadedAmmoComponentModel>() is { } l2) { if (l2.LoadedAmmo != l.LoadedAmmo) l2.m_loadedAmmo.Value = l.LoadedAmmo; }
                else if (a.TryCast<DegradationComponentModel>() is { } g && b.TryCast<DegradationComponentModel>() is { } g2) g2.m_degradeCycles = g.m_degradeCycles;
            }
        }
    }
}
