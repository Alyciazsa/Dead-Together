using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// Two players with their hands in the same box. The PC that leads decides who was first: the other PC asks before it moves something
    /// in or out of a box or a body, and does it when the answer comes. Until the result is told, the PC that leads leaves that box alone.
    /// </summary>
    static unsafe partial class Online
    {
        const float LootWait = 1.5f;

        sealed class LootTake
        {
            public SerializableGuid Box, Item; // Item empty: everything
            public int Index;
            public Action Do;
            public int Tries;
        }

        static readonly List<LootTake> takes = new List<LootTake>(); // clicks that wait
        static uint lootAsked;
        static float lootAskedAt;     // guest side: 0 = nothing asked
        static bool lootMoving;       // doing it now
        static (ulong, ulong) lootLock; // the box the other player moves something in or out of
        static float lootLockUntil;
        static Inventory bagNow;      // just changed here: tell it in the next frame

        static void ResetLoot() { takes.Clear(); lootAskedAt = lootLockUntil = 0f; lootMoving = false; bagNow = null; }

        static bool Locked(SerializableGuid box) => Time.realtimeSinceStartup < lootLockUntil && Id2(box) == lootLock;

        static SerializableGuid BoxId(Inventory inv) => bodyOf.TryGetValue(inv.Pointer, out var who) ? who : inv.m_model.m_guid;

        static Inventory BoxBy(SerializableGuid id) =>
            bodies.TryGetValue(Id2(id), out var inv) || game.m_inventoryManager.m_allInventories.TryGetValue(id, out inv) ? inv : null;

        static SerializableGuid ItemAt(Inventory inv, int index)
        {
            var all = inv?.m_model?.m_contents;
            if (all == null || index < 0 || index >= all.Count) return default;
            var s = all[index];
            return s?.m_itemModel == null || s.Count <= 0 ? default : s.m_itemModel.m_itemDefinitionId;
        }

        /// True: the game goes on by itself. False: it is done later or not at all. index below 0: everything.
        static bool LootNow(SerializableGuid from, SerializableGuid to, int index, Action again)
        {
            if (lootMoving || !PlayingTrip || !together || link == null || partnerOut) return true;
            var all = game.m_inventoryManager.m_allInventories;
            if (!all.TryGetValue(from, out var a) || !all.TryGetValue(to, out var b) || a?.m_model == null || b?.m_model == null) return true;
            var mine = BagOf(tripOwn);
            var box = SameBag(a, mine) ? b : a;
            if (IsOffer(box)) box = SameBag(box, a) ? b : a; // what lies in a trade is on this PC only
            if (SameBag(box, mine)) return true;
            var g = new LootTake { Box = BoxId(box), Index = index, Item = index < 0 ? default : ItemAt(a, index), Do = again };
            if (index >= 0 && g.Item.IsEmpty()) return false;
            if (!SameBag(a, box)) g.Index = -1; // putting something in: the own bag does not change meanwhile
            if (leads && !Locked(g.Box) && takes.Count == 0) { bagNow = box; return true; }
            if (takes.Count < 20) takes.Add(g);
            return false;
        }

        /// Every frame during a trip.
        static void UpdateLoot()
        {
            if (bagNow is { } box0) { bagNow = null; WatchBag(box0); }
            if (takes.Count == 0) return;
            if (!PlayingTrip || !together || link == null) { ResetLoot(); ResetBoxes(); return; }
            var g = takes[0];
            if (leads) { if (!Locked(g.Box)) { takes.RemoveAt(0); DoTake(g); } return; }
            float now = Time.realtimeSinceStartup;
            if (lootAskedAt != 0f) { if (now - lootAskedAt > LootWait * 2f) { takes.Clear(); lootAskedAt = 0f; } return; }
            var box = BoxBy(g.Box);
            if (box?.m_model == null) { takes.RemoveAt(0); return; }
            lootAskedAt = now;
            var has = Pack(box.m_model);
            var b = new byte[24 + has.Length];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId); BitConverter.TryWriteBytes(b.AsSpan(4), ++lootAsked);
            Bytes(g.Box).CopyTo(b, 8);
            has.CopyTo(b, 24);
            link.Send(Msg.LootAsk, b);
        }

        /// The item can be gone by now, then nothing happens.
        static bool DoTake(LootTake g)
        {
            var box = BoxBy(g.Box);
            if (box?.m_model == null) return false;
            if (g.Index >= 0 && !Same(ItemAt(box, g.Index), g.Item)) { CoopMod.Say("The other player took that first."); RefreshPacking(); return false; }
            lootMoving = true;
            try { g.Do(); }
            catch (Exception e) { CoopMod.LogLimited("Moving loot: " + e); }
            finally { lootMoving = false; }
            if (leads) WatchBag(box);
            RefreshPacking();
            return true;
        }

        static void HearLootAsk(byte[] b)
        {
            if (b.Length < 28) throw new InvalidDataException("bad loot question");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var id = FromBytes(b[8..24]);
            var box = BoxBy(id);
            var now = box?.m_model == null ? null : Pack(box.m_model);
            bool same = now == null || now.AsSpan().SequenceEqual(b.AsSpan(24)); // a box this PC does not have is nobody else's
            var answer = new byte[25 + (same ? 0 : now.Length)];
            b.AsSpan(0, 24).CopyTo(answer);
            answer[24] = (byte)(same ? 1 : 0);
            if (same) { lootLock = Id2(id); lootLockUntil = Time.realtimeSinceStartup + LootWait; }
            else now.CopyTo(answer, 25);
            link.Send(Msg.LootAnswer, answer);
        }

        static void HearLootAnswer(byte[] b)
        {
            if (b.Length < 25) throw new InvalidDataException("bad loot answer");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId || BitConverter.ToUInt32(b, 4) != lootAsked || lootAskedAt == 0f || takes.Count == 0) return;
            lootAskedAt = 0f;
            var g = takes[0];
            var id = FromBytes(b[8..24]);
            if (!Same(id, g.Box)) return;
            if (b[24] == 1)
            {
                takes.RemoveAt(0);
                DoTake(g);
                if (BoxBy(id) is { m_model: { } } box) { var now = Pack(box.m_model); bagKnown[Id2(id)] = now; TellBag(id, now); } // also when nothing changed: it frees the box
                return;
            }
            if (BoxBy(id) is { m_model: { } } old) { Unpack(old, b[25..]); bagKnown[Id2(id)] = Pack(old.m_model); RefreshPacking(); }
            if (++g.Tries >= 5) takes.RemoveAt(0);
            else if (g.Index >= 0 && !Same(ItemAt(BoxBy(id), g.Index), g.Item)) { takes.RemoveAt(0); CoopMod.Say("The other player took that first."); }
        }
    }
}
