// Packing for a trip. Player 2 uses the game's own packing screen. The shelter's store and all bags belong to the host:
// player 2's PC shows the change at once and asks the host, the host does the same and tells how much is left.
using System;
using System.Collections.Generic;
using System.IO;
using ITDCoop.Net;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Inventory.ItemUser;
using Il2CppDRS.Game.Public.PresentationCallbackHandlers;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model.Item;
using Il2CppDRS.Presentation.UI.Screens;
using Il2CppDRS.SerializableGuid;
using UnityEngine;

namespace ITDCoop
{
    static unsafe partial class Online
    {
        enum StockWork : byte { UseItem, Move, MoveAll, Open, Cancel, Again }

        static uint stockAsked;   // guest: number of the last thing asked
        static uint stockDone;    // host: number of the last thing done. guest: the host's answer to it
        static float nextStock;
        static bool stockNow;     // host: answer at once
        static readonly Dictionary<(ulong, ulong), byte[]> stockKnown = new Dictionary<(ulong, ulong), byte[]>(); // host: what player 2 was told
        static readonly Dictionary<(ulong, ulong), (SerializableGuid id, byte[] now)> stockNew = new Dictionary<(ulong, ulong), (SerializableGuid, byte[])>(); // guest: not shown yet
        static readonly List<SerializableGuid> packers = new List<SerializableGuid>(); // host: survivors player 2 may have packed something for
        static Il2CppSystem.Collections.Generic.List<Il2CppDRS.Model.ScavengingSurvivorsDesiredItemModel> guestWants; // host: what player 2 packed before going back

        static void ResetStock() { againPhase = IntPtr.Zero; againLeft = 0; stockAsked = stockDone = 0; nextStock = 0f; stockNow = false; stockKnown.Clear(); stockNew.Clear(); }

        static Inventory Store => game?.m_locationsManager?.CurrentShelterLocation?.m_inventory;

        // ---------- guest ----------

        static IntPtr againPhase; static int againLeft; static float againAt, askedAt;

        /// Player 2's game goes through the day log and the events by itself, a little later than the host's. What they change there (items found,
        /// a better mood) can come on top of what the host has told already, so after every step the host tells everything once more.
        static void AskAgain()
        {
            float now = Time.realtimeSinceStartup;
            var phase = game.m_gameCycleManager.m_currentCycle?.m_currentPhase?.Pointer ?? IntPtr.Zero;
            if (phase != againPhase) { againPhase = phase; againLeft = 2; againAt = now + 0.7f; }
            if (againLeft == 0 || now < againAt || stockDone != stockAsked && now < askedAt + 5f) return;
            againLeft--;
            againAt = now + 8f;
            AskHost(StockWork.Again, Array.Empty<byte>());
        }

        static void AskHost(StockWork what, byte[] more)
        {
            askedAt = Time.realtimeSinceStartup;
            var b = new byte[9 + more.Length];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId);
            BitConverter.TryWriteBytes(b.AsSpan(4), ++stockAsked);
            b[8] = (byte)what;
            more.CopyTo(b, 9);
            link.Send(Msg.StockAsk, b);
        }

        /// Player 2 may only move things between the store and the bag of the survivor they play.
        static bool MayMove(SerializableGuid from, SerializableGuid to)
        {
            if (!GuestPlaying || trip && !watching) return true;
            if (watching) { CoopMod.Say("You are only watching."); return false; }
            var store = Store; var mine = BagOf(guestSurvivor);
            if (store?.m_model == null || mine?.m_model == null) return false;
            var s = store.m_model.m_guid; var m = mine.m_model.m_guid;
            return Same(from, s) && Same(to, m) || Same(from, m) && Same(to, s) || HostOnly();
        }

        static bool MovePrefix(InventoryManager __instance, InventoryTransferItemCallbackContext __0)
        {
            try
            {
                if (TradeMove(__0.FromInventoryId, __0.ToInventoryId) is { } traded) return traded;
                if (!MayMove(__0.FromInventoryId, __0.ToInventoryId)) return false;
                var c = __0;
                SerializableGuid f = c.FromInventoryId, t = c.ToInventoryId, who = c.ToSurvivorId; int at = c.StackIndex; bool whole = c.WholeStack, full = c.StopAtFullStack;
                if (trip && !LootNow(f, t, at, () => game.m_inventoryManager.OnItemTransferred(new InventoryTransferItemCallbackContext(f, t, at, who, whole, full)))) return false;
                if (!GuestPlaying || trip) return true;
                if (!__instance.TryGetItemInstanceAtIndex(__0.FromInventoryId, __0.StackIndex, out var item) || item == null) return false;
                var b = new byte[54];
                Bytes(__0.FromInventoryId).CopyTo(b, 0); Bytes(__0.ToInventoryId).CopyTo(b, 16); Bytes(item.Definition.Guid).CopyTo(b, 32);
                BitConverter.TryWriteBytes(b.AsSpan(48), __0.StackIndex);
                b[52] = (byte)(__0.WholeStack ? 1 : 0); b[53] = (byte)(__0.StopAtFullStack ? 1 : 0);
                AskHost(StockWork.Move, b);
                return true;
            }
            catch (Exception e) { CoopMod.LogLimited("Moving an item: " + e); return !GuestPlaying; }
        }

        static bool MoveAllPrefix(InventoryTransferAllCallbackContext __0)
        {
            try
            {
                if (TradeMove(__0.FromInventoryId, __0.ToInventoryId) is { } traded) return traded;
                if (!MayMove(__0.FromInventoryId, __0.ToInventoryId)) return false;
                SerializableGuid f = __0.FromInventoryId, t = __0.ToInventoryId;
                if (trip && !LootNow(f, t, -1, () => game.m_inventoryManager.OnTransferAll(new InventoryTransferAllCallbackContext(f, t)))) return false;
                if (!GuestPlaying || trip) return true;
                var b = new byte[32];
                Bytes(__0.FromInventoryId).CopyTo(b, 0); Bytes(__0.ToInventoryId).CopyTo(b, 16);
                AskHost(StockWork.MoveAll, b);
                return true;
            }
            catch (Exception e) { CoopMod.LogLimited("Moving items: " + e); return !GuestPlaying; }
        }

        /// "Back" in the packing screen. The host puts everything back into the store.
        static bool CancelPackingPrefix()
        {
            if (!GuestPlaying) return true;
            if (!watching) AskHost(StockWork.Cancel, Array.Empty<byte>());
            return false;
        }

        static void HearStock(byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b));
            if (r.ReadInt32() != worldId) return;
            stockDone = r.ReadUInt32();
            while (r.BaseStream.Position < b.Length)
            {
                var id = FromBytes(r.ReadBytes(16));
                int n = r.ReadInt32();
                if (n < 4 || n > b.Length - r.BaseStream.Position) throw new InvalidDataException("bad store");
                stockNew[Id2(id)] = (id, r.ReadBytes(n));
            }
        }

        /// Guest, every frame in the shelter. Waits until the host has done everything this PC asked for, so nothing jumps back and forth.
        static void ApplyStock()
        {
            if (stockNew.Count == 0 || stockDone != stockAsked && Time.realtimeSinceStartup < askedAt + 5f) return;
            var all = new List<(SerializableGuid id, byte[] now)>(stockNew.Values);
            stockNew.Clear();
            bool changed = false;
            foreach (var (id, now) in all)
                try { if (game.m_inventoryManager.m_allInventories.TryGetValue(id, out var inv) && inv?.m_model != null) changed |= TakeStock(inv, now); }
                catch (Exception e) { CoopMod.LogLimited("The host's store: " + e); }
            if (changed) RefreshPacking();
        }

        static bool TakeStock(Inventory inv, byte[] now)
        {
            var r = new BinaryReader(new MemoryStream(now));
            var who = FromBytes(r.ReadBytes(16));
            int slots = r.ReadByte();
            var worn = new List<(SerializableGuid type, SerializableGuid what)>();
            for (int i = 0; i < slots; i++) worn.Add((FromBytes(r.ReadBytes(16)), FromBytes(r.ReadBytes(16))));
            var contents = r.ReadBytes(now.Length);
            bool changed = false;
            if (!Pack(inv.m_model).AsSpan().SequenceEqual(contents)) { Unpack(inv, contents); changed = true; }
            if (who.IsEmpty()) return changed;

            var s = game.m_survivorManager.GetSurvivorById(who);
            var hands = RootOf(who)?.m_equipment;
            var model = s?.m_model.m_equipmentSlotsModel;
            if (hands == null || model == null) return changed;
            foreach (var (type, what) in worn)
            {
                if (Same(Worn(model, type), what)) continue;
                changed = true;
                if (what.IsEmpty()) { hands.Unequip(type); continue; }
                int at = IndexOf(inv, what);
                if (at >= 0) inv.UseItemAtIndex(at, s.Cast<IItemUser>());
            }
            return changed;
        }

        static int IndexOf(Inventory inv, SerializableGuid part)
        {
            var all = inv.m_model.m_contents;
            for (int i = 0; i < all.Count; i++)
            {
                var parts = all[i]?.m_itemModel?.m_componentModels;
                for (int k = 0; parts != null && k < parts.Count; k++)
                    if (parts[k].TryCast<EquippableItemComponentModel>() != null && Same(parts[k].m_guid, part)) return i;
            }
            return -1;
        }

        /// What a survivor holds or wears in this slot, empty for bare hands.
        static SerializableGuid Worn(Il2CppDRS.Model.Character.Equipment.EquipmentSlotModel m, SerializableGuid type) =>
            m.SlotInnateOrEmpty(type) ? default : m.GetEquipmentInstanceIdForSlot(type);

        /// The open packing screen shows the new numbers.
        static void RefreshPacking()
        {
            try { if (Find<InventoryTransferScreen>() is { } screen && screen.isActiveAndEnabled) screen.Refresh(); }
            catch (Exception e) { CoopMod.LogLimited("Showing the store: " + e); }
        }

        // ---------- host ----------

        static void HearStockAsk(byte[] b)
        {
            if (b.Length < 9) throw new InvalidDataException("bad item message");
            if (!worldLive || BitConverter.ToInt32(b, 0) != worldId) return;
            stockDone = BitConverter.ToUInt32(b, 4);
            stockNow = true;
            if (b[8] == (byte)StockWork.Again) { stockKnown.Clear(); shapeSent.Clear(); nextShape = 0f; return; }
            var bag = BagOf(guestSurvivor); var store = Store;
            if (guestSurvivor.IsEmpty() || !InShelter() || bag?.m_model == null || store?.m_model == null) return;
            // Player 2's copy already shows a guess, so tell the result even when nothing changed here.
            stockKnown.Remove(Id2(bag.m_model.m_guid)); stockKnown.Remove(Id2(store.m_model.m_guid));
            var more = b[9..];
            switch ((StockWork)b[8])
            {
                case StockWork.UseItem: GuestUsedItem(more); break;
                case StockWork.Move:
                {
                    if (more.Length != 54) throw new InvalidDataException("bad item message");
                    SerializableGuid from = FromBytes(more[..16]), to = FromBytes(more[16..32]);
                    if (!BagAndStore(from, to, bag, store)) return;
                    int at = FindStack(from, FromBytes(more[32..48]), BitConverter.ToInt32(more, 48));
                    if (at < 0) { CoopMod.Log.Msg("Player 2 wanted an item that is gone."); break; }
                    Packs(guestSurvivor);
                    game.m_inventoryManager.OnItemTransferred(new InventoryTransferItemCallbackContext(from, to, at, guestSurvivor, more[52] != 0, more[53] != 0));
                    break;
                }
                case StockWork.MoveAll:
                {
                    if (more.Length != 32) throw new InvalidDataException("bad item message");
                    SerializableGuid from = FromBytes(more[..16]), to = FromBytes(more[16..32]);
                    if (!BagAndStore(from, to, bag, store)) return;
                    Packs(guestSurvivor);
                    game.m_inventoryManager.OnTransferAll(new InventoryTransferAllCallbackContext(from, to));
                    break;
                }
                case StockWork.Open: // the game packs again what was packed before going back
                    Packs(guestSurvivor);
                    if (!IsPicked(guestSurvivor)) WithGuestWants(m => m.GetDesiredItems(guestSurvivor));
                    break;
                case StockWork.Cancel:
                    WithGuestWants(m => m.SetDesiredItems(guestSurvivor));
                    if (IsPicked(guestSurvivor)) GuestPicked(guestSurvivor, default);
                    ReturnBag(guestSurvivor);
                    break;
                default: throw new InvalidDataException("bad item message");
            }
            RefreshPacking();
        }

        static bool BagAndStore(SerializableGuid from, SerializableGuid to, Inventory bag, Inventory store)
        {
            var s = store.m_model.m_guid; var m = bag.m_model.m_guid;
            return Same(from, s) && Same(to, m) || Same(from, m) && Same(to, s);
        }

        /// The same item, at the same place if possible.
        static int FindStack(SerializableGuid inventory, SerializableGuid what, int index)
        {
            var m = game.m_inventoryManager;
            if (!m.m_allInventories.ContainsKey(inventory)) return -1;
            bool At(int n) => m.TryGetItemInstanceAtIndex(inventory, n, out var item) && item != null && Same(item.Definition.Guid, what);
            int count = m.m_allInventories[inventory].m_contents.Count;
            if (index >= 0 && index < count && At(index)) return index;
            for (index = count - 1; index >= 0 && !At(index); index--) { }
            return index;
        }

        static void Packs(SerializableGuid who) { if (!packers.Exists(x => Same(x, who))) packers.Add(who); }

        /// The game remembers one packed bag. The host's and player 2's are kept apart.
        static void WithGuestWants(Action<Il2CppDRS.Game.Scavenge.ScavengingSurvivorsManager> what)
        {
            var m = game.m_scavengingSurvivorsManager;
            var own = m.m_model.m_desiredItemModels;
            m.m_model.m_desiredItemModels = guestWants ??= new Il2CppSystem.Collections.Generic.List<Il2CppDRS.Model.ScavengingSurvivorsDesiredItemModel>();
            try { what(m); }
            finally { guestWants = m.m_model.m_desiredItemModels; m.m_model.m_desiredItemModels = own; }
        }

        static void ReturnBag(SerializableGuid who)
        {
            if (packers.RemoveAll(x => Same(x, who)) == 0) return;
            var s = game?.m_survivorManager?.GetSurvivorById(who);
            var store = Store;
            if (s?.m_inventory?.m_model == null || store == null || s.m_model.IsDead || s.m_model.Left) return;
            for (int i = 0; i < RunWho.Count; i++) if (Same(RunWho[i], who)) return; // the host sends them now
            if (s.m_inventory.IsEmpty()) return;
            s.m_inventory.TransferAllToOther(store, false);
            stockNow = true;
            CoopMod.Log.Msg($"What player 2 packed for {NameOf(who)} is back in the store.");
            RefreshPacking();
        }

        /// Puts back what player 2 packed for survivors who don't go. Everything when player 2 is gone.
        static void SettleBags(bool all, bool keepOpen = false)
        {
            foreach (var who in packers.ToArray())
                try { if (all || !IsPicked(who) && !(keepOpen && Same(who, guestSurvivor))) ReturnBag(who); }
                catch (Exception e) { CoopMod.LogLimited("Unpacking: " + e); }
        }

        /// Host, in the shelter: tells player 2 what is in the store and in everybody's bag.
        static void SendStock()
        {
            SettleBags(false, true);
            if (!stockNow && Time.realtimeSinceStartup < nextStock) return;
            nextStock = Time.realtimeSinceStartup + 0.5f;
            var s = new MemoryStream();
            var w = new BinaryWriter(s);
            w.Write(worldId); w.Write(stockDone);
            bool news = stockNow;
            stockNow = false;
            void Add(Inventory inv, SerializableGuid who)
            {
                if (inv?.m_model == null) return;
                var id = inv.m_model.m_guid;
                var b = StockOf(inv, who);
                if (stockKnown.TryGetValue(Id2(id), out var old) && b.AsSpan().SequenceEqual(old)) return;
                stockKnown[Id2(id)] = b;
                w.Write(Bytes(id)); w.Write(b.Length); w.Write(b);
                news = true;
            }
            Add(Store, default);
            var ids = Pcm.m_gameModel.m_survivorIds;
            for (int i = 0; i < ids.Count; i++) Add(BagOf(ids[i]), ids[i]);
            if (news) link.Send(Msg.Stock, s.ToArray());
        }

        static byte[] StockOf(Inventory inv, SerializableGuid who)
        {
            var s = new MemoryStream();
            var w = new BinaryWriter(s);
            w.Write(Bytes(who));
            var m = who.IsEmpty() ? null : game.m_survivorManager.GetSurvivorById(who)?.m_model.m_equipmentSlotsModel;
            var types = new List<SerializableGuid>();
            if (m?.m_slots != null) foreach (var kv in m.m_slots) types.Add(kv.Key);
            w.Write((byte)types.Count);
            foreach (var t in types) { w.Write(Bytes(t)); w.Write(Bytes(Worn(m, t))); }
            w.Write(Pack(inv.m_model));
            return s.ToArray();
        }
    }
}
