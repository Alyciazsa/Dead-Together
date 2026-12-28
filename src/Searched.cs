using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ITDCoop.Net;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.Game.Environment.Interactable.Module.InventoryProviderModule;
using Il2CppDRS.SerializableGuid;
using UnityEngine;

namespace ITDCoop
{
    /// The icon over a box says: not searched, searched or empty. Both players see the same one, whoever searched it.
    static partial class Online
    {
        sealed class SearchBox { public Interactable It; public Il2CppDRS.Game.Inventory.Inventory Bag; public bool Told; }

        static readonly List<SearchBox> boxes = new List<SearchBox>();
        static readonly HashSet<(ulong, ulong)> searchedLate = new HashSet<(ulong, ulong)>(); // boxes this PC does not have yet, like a new body
        static int boxCount;
        static float nextBoxes;

        static void ResetBoxes() { boxes.Clear(); searchedLate.Clear(); boxNames.Clear(); boxPlaces.Clear(); boxFull.Clear(); boxCount = boxesTold = boxesNamed = 0; }

        // A thing that is not in the saved game, like a single item to pick up, gets a bag with a new id on each PC. The PC that leads tells its ids.
        static readonly Dictionary<(ulong, ulong), SerializableGuid> boxNames = new Dictionary<(ulong, ulong), SerializableGuid>();
        static readonly List<(SerializableGuid Bag, Vector3 At)> boxPlaces = new List<(SerializableGuid, Vector3)>(); // some have no id at all that both PCs know, but the same place
        static readonly HashSet<(ulong, ulong)> boxFull = new HashSet<(ulong, ulong)>();
        static int boxesTold, boxesNamed;

        const int BoxName = 44;

        /// Mods fill boxes by their own dice, so each PC would have something else in them.
        static bool ModsFillBoxes => scans.Any(s => s.Calls.Count > 0);
        static bool theirModsFill;
        static bool AnyModFillsBoxes => ModsFillBoxes || theirModsFill; // both PCs have to say the same here, one waits for the other

        static Vector3 PlaceOf(Interactable it) => it.m_interactableObject == null ? default : it.m_interactableObject.transform.position;

        static void ShareBoxNames()
        {
            if (leads)
            {
                if (boxesTold == boxCount) return;
                boxesTold = boxCount;
                var named = boxes.FindAll(x => x.Bag.m_model != null && !bodyOf.ContainsKey(x.Bag.Pointer));
                for (int from = 0; from < named.Count; from += 1000)
                {
                    int n = Math.Min(1000, named.Count - from);
                    var b = new byte[4 + n * BoxName];
                    BitConverter.TryWriteBytes(b, worldId);
                    for (int i = 0; i < n; i++)
                    {
                        int at = 4 + i * BoxName; var p = PlaceOf(named[from + i].It);
                        Bytes(named[from + i].It.Guid).CopyTo(b, at);
                        Bytes(named[from + i].Bag.m_model.m_guid).CopyTo(b, at + 16);
                        BitConverter.TryWriteBytes(b.AsSpan(at + 32), p.x); BitConverter.TryWriteBytes(b.AsSpan(at + 36), p.y); BitConverter.TryWriteBytes(b.AsSpan(at + 40), p.z);
                    }
                    link.Send(Msg.BoxNames, b);
                }
                if (AnyModFillsBoxes) foreach (var x in named) if (boxFull.Add(Id2(x.Bag.m_model.m_guid))) TellBag(x.Bag.m_model.m_guid, Pack(x.Bag.m_model));
                return;
            }
            if (boxNames.Count == 0 || boxesNamed == boxCount) return;
            boxesNamed = boxCount;
            var all = game.m_inventoryManager.m_allInventories;
            foreach (var x in boxes)
            {
                if (x.Bag.m_model == null || bodyOf.ContainsKey(x.Bag.Pointer) ) continue;
                var old = x.Bag.m_model.m_guid;
                if (!boxNames.TryGetValue(Id2(x.It.Guid), out var id))
                {
                    var p = PlaceOf(x.It);
                    int at = boxPlaces.FindIndex(y => (y.At - p).sqrMagnitude < 0.01f && !all.ContainsKey(y.Bag));
                    if (p == default || at < 0 || boxPlaces.Any(y => Same(y.Bag, old))) continue;
                    id = boxPlaces[at].Bag;
                }
                if (Same(old, id) || all.ContainsKey(id)) continue;
                all.Remove(old);
                x.Bag.m_model.m_guid = id;
                all[id] = x.Bag;
                CoopMod.Log.Msg($"{x.It.m_interactableObject?.name} is the same thing as on the other PC.");
            }
        }

        static void HearBoxNames(byte[] b)
        {
            if (b.Length < 4 || (b.Length - 4) % BoxName != 0) throw new InvalidDataException("bad names of boxes");
            if (!PlayingTrip || leads || BitConverter.ToInt32(b, 0) != worldId) return;
            for (int i = 4; i < b.Length; i += BoxName)
            {
                var bag = FromBytes(b[(i + 16)..(i + 32)]);
                boxNames[Id2(FromBytes(b[i..(i + 16)]))] = bag;
                boxPlaces.RemoveAll(x => Same(x.Bag, bag));
                boxPlaces.Add((bag, new Vector3(BitConverter.ToSingle(b, i + 32), BitConverter.ToSingle(b, i + 36), BitConverter.ToSingle(b, i + 40))));
            }
            boxesNamed = 0;
        }

        static void FindBoxes()
        {
            var all = game.m_interactableManager.m_allInteractables;
            if (all.Count == boxCount) return;
            boxCount = all.Count;
            var told = new HashSet<IntPtr>();
            foreach (var x in boxes) if (x.Told) told.Add(x.It.Pointer);
            boxes.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                var it = all[i];
                if (it?.m_model == null || it.m_modules == null) continue;
                foreach (var m in it.m_modules)
                    if (m.Value?.TryCast<InteractableInventoryModule>()?.m_inventory is { m_model: not null } bag)
                    {
                        boxes.Add(new SearchBox { It = it, Bag = bag, Told = told.Contains(it.Pointer) });
                        break;
                    }
            }
        }

        /// Four times per second during a trip together.
        static void WatchBoxes()
        {
            float now = Time.realtimeSinceStartup;
            if (!PlayingTrip || !together || link == null || now < nextBoxes) return;
            nextBoxes = now + 0.25f;
            try
            {
                FindBoxes();
                ShareBoxNames();
                foreach (var x in boxes)
                {
                    if (x.Told || x.It.m_model == null || x.Bag.m_model == null) continue;
                    var id = BoxId(x.Bag);
                    if (searchedLate.Remove(Id2(id))) { MarkSearched(x); continue; }
                    if (!x.It.m_model.m_hasBeenInteractedWith) continue;
                    x.Told = true;
                    var b = new byte[20];
                    BitConverter.TryWriteBytes(b, worldId);
                    Bytes(id).CopyTo(b, 4);
                    link.Send(Msg.Searched, b);
                }
            }
            catch (Exception e) { boxCount = 0; CoopMod.LogLimited("Watching the searched boxes: " + e); }
        }

        static void HearSearched(byte[] b)
        {
            if (b.Length != 20) throw new InvalidDataException("bad searched box");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var id = FromBytes(b[4..20]);
            FindBoxes();
            foreach (var x in boxes) if (x.Bag.m_model != null && Same(BoxId(x.Bag), id)) { MarkSearched(x); return; }
            if (searchedLate.Count < 500) searchedLate.Add(Id2(id));
        }

        static void MarkSearched(SearchBox x)
        {
            x.Told = true;
            x.It.m_model.m_hasBeenInteractedWith = true;
            RefreshIcon();
        }

        /// The own survivor may stand right at the thing: the game only looks for the right icon when somebody walks up to it.
        static void RefreshIcon()
        {
            try
            {
                var me = Mine;
                var it = me?.m_stateMachine?.m_motorControls?.CurrentInteractable;
                if (it == null || (byte)it.m_inputState != 0) return; // busy with it: its icon comes back afterwards
                it.CharacterRefreshFocus(me);
            }
            catch (Exception e) { CoopMod.LogLimited("The icon of a box: " + e); }
        }
    }
}
