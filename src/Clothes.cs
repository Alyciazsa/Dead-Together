using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Model.Character.Equipment;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// Clothes of other mods, experimental. The game itself has a few places on a body for equipment. A mod that adds places of its own for clothes, and draws what is in
    /// them, needs both PCs to have the same in them. On a trip that travels with what the survivors hold (Hands.cs), here it is for the shelter.
    /// </summary>
    static unsafe partial class Online
    {
        static readonly HashSet<(ulong, ulong)> gamePlaces = new HashSet<(ulong, ulong)>(); // the game's own places on a body
        static readonly Dictionary<(ulong, ulong), byte[]> clothesSent = new Dictionary<(ulong, ulong), byte[]>();
        static float nextClothes, clothesSaid, clothesAgain;

        static void ResetClothes() { clothesSent.Clear(); nextClothes = clothesAgain = 0f; }

        static bool Has(EquipmentSlotModel m, SerializableGuid type) => m.m_slots.ContainsKey(type);

        /// A place on the body that is not from the game.
        static bool IsClothes(EquipmentSlotModel m, SerializableGuid type)
        {
            if (gamePlaces.Count == 0) // each kind of equipment of the game belongs to one of its places; other mods copy those kinds under names of their own
                foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppDRS.Database.Character.Equipment.EquipmentType>()))
                    if (o?.TryCast<ScriptableObjectGuidProvider>() is { } t && o.GetInstanceID() > 0) gamePlaces.Add(Id2(t.Guid)); // what is made while the game runs has a number below zero
            return gamePlaces.Count > 0 && !gamePlaces.Contains(Id2(type));
        }

        /// The mod that made the place draws the clothes, as it does on the other PC.
        static void Dress(CharacterRoot root, EquipmentSlotModel m, SerializableGuid type, SerializableGuid what, SerializableGuid kind)
        {
            if (!Has(m, type)) return; // this PC does not have that mod, or not that part of it
            var had = Worn(m, type); var hadKind = had.IsEmpty() ? default : m.GetEquipmentDefIdForSlot(type);
            if (Same(hadKind, kind)) return; // each PC may have a number of its own for the same thing
            m.SetEquipment(type, hadKind, had, kind, what, false, root.m_equipment.Cast<IEquipmentModelProvider>());
            if (Time.realtimeSinceStartup < clothesSaid) return;
            clothesSaid = Time.realtimeSinceStartup + 5f;
            CoopMod.Log.Msg("Clothes changed like on the other PC.");
        }

        /// At home. Each player tells the own survivor's, the host those of everybody nobody plays.
        static void WatchClothes()
        {
            if (!worldLive || trip || !InShelter()) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextClothes) return;
            nextClothes = now + 0.5f;
            foreach (var h in handsTold.Values.ToArray())
            {
                var m = game.m_survivorManager.GetSurvivorById(h.Who)?.m_model.m_equipmentSlotsModel;
                var r = RootOf(h.Who);
                if (m?.m_slots == null || r == null || r.m_isDisposed || r.m_equipment == null) continue;
                bool later = false; // the mod may make its places on the body a moment after the survivor is there
                foreach (var (type, what, kind) in h.Worn) if (IsClothes(m, type)) { if (Has(m, type)) Dress(r, m, type, what, kind); else if (!what.IsEmpty()) later = true; }
                if (later) continue;
                handsTold.Remove(Id2(h.Who));
                if (HandsOf(h.Who, out _) is { } same) clothesSent[Id2(h.Who)] = same; // not told back
            }
            // Said again now and then: the mod on the other PC may have dressed somebody by itself after a trip.
            bool again = now >= clothesAgain; if (again) clothesAgain = now + 5f;
            var ids = Pcm.m_gameModel.m_survivorIds;
            for (int i = 0; i < ids.Count; i++)
            {
                bool mine = !watching && Same(ids[i], Selected());
                if (role == Role.Host ? !mine && Same(ids[i], guestSurvivor) : !mine) continue;
                var m = game.m_survivorManager.GetSurvivorById(ids[i])?.m_model.m_equipmentSlotsModel;
                if (m?.m_slots == null) continue;
                bool clothes = false;
                foreach (var kv in m.m_slots) if (IsClothes(m, kv.Key)) { clothes = true; break; }
                if (!clothes || HandsOf(ids[i], out _) is not { } worn) continue;
                if (!again && clothesSent.TryGetValue(Id2(ids[i]), out var last) && last.AsSpan().SequenceEqual(worn)) continue;
                clothesSent[Id2(ids[i])] = worn;
                TellHands(worn);
            }
        }
    }
}
