using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppPikPok.Core.KVS;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Game.Scavenge;
using Il2CppDRS.Model;
using Il2CppDRS.Model.Inventory;
using Il2CppDRS.Model.Survivor;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// Coming home. The PC that played a survivor knows best how that survivor is and what is in the bag, so it writes
    /// both down the way the game writes its saves, and the host's game takes them over.
    /// </summary>
    static unsafe partial class Online
    {
        static byte[] Write<T>(T model) where T : Il2CppSystem.Object => KVSSerializer.Instance.Serialize<T>(model);

        static T Read<T>(byte[] b) where T : Il2CppSystem.Object => KVSSerializer.Instance.Deserialize<T>(b);

        /// Host: a survivor is home and the trip is over. Takes over how the survivor is, then puts the bag into the shelter's store.
        static void GuestIsHome(SerializableGuid who, SerializableGuid where, byte[] report)
        {
            var s = who.IsEmpty() ? null : game.m_survivorManager.GetSurvivorById(who);
            if (s == null || s.m_model.IsDead) return;
            if (report != null) TakeOver(s, Read<SurvivorModel>(report));
            var found = new Il2CppSystem.Collections.Generic.List<InventoryStackModel>();
            s.m_model.m_scavengingResults.ProcessFoundItems(s.m_inventory.m_model, found);
            int had = 0;
            for (int i = 0; i < s.m_inventory.m_model.m_contents.Count; i++) if (s.m_inventory.m_model.m_contents[i] is { } x && !x.IsEmpty()) had++;
            bool all = s.m_inventory.TransferAllToOther(game.m_locationsManager.CurrentShelterLocation.m_inventory, false);
            LetGoOfWeapons(s);
            CoopMod.Log.Msg($"A survivor is home: {had} stacks in the bag, {found.Count} found{(all ? "" : ", not everything fit")}, health {s.m_model.m_health.Value:0}.");
            game.m_shelterEventManager?.TryCast<IScavengeCompleteListener>()?.SurvivorCompletedScavenge(s, found.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<InventoryStackModel>>());

            // The results screen shows everyone on this list. Before the current run, so the game does not start another one.
            var runs = game.m_scavengingSurvivorsManager.m_model;
            for (int i = 0; i < runs.m_scavengingSurvivorIds.Count; i++)
                if (Same(runs.m_scavengingSurvivorIds[i], who) && (ownRun || i != runs.m_currentScavengingIndex)) return;
            runs.m_scavengingSurvivorIds.Insert(0, who);
            runs.m_scavengingLocationIds.Insert(0, where);
            runs.m_currentScavengingIndex++;
            if (dropEntry >= 0) dropEntry++;
        }

        /// A weapon's parts hear of every change in the bag, and only let go when the bag is emptied while the survivor stands
        /// in a level. Otherwise they would answer later, when they are long gone.
        static void LetGoOfWeapons(Survivor s)
        {
            if (RootOf(s.Guid) is { m_isDisposed: false }) return;
            if (s.m_model.m_equipmentSlotsModel is { } slots) slots.OnEquipmentChanged = null;
        }

        static void Take(ClampedObservableFloat to, ClampedObservableFloat from) { if (to != null && from != null) to.Value = from.Value; } // some are not in saves

        static void TakeOver(Survivor s, SurvivorModel from)
        {
            if (s == null || from == null) return;
            var m = s.m_model;
            Take(m.m_health, from.m_health);
            Take(m.m_hunger, from.m_hunger);
            Take(m.m_sleep, from.m_sleep);
            Take(m.m_morale, from.m_morale);
            Take(m.m_stamina, from.m_stamina);
            m.m_xp = from.m_xp;
            m.m_level = from.m_level;
            if (from.m_stateHistory != null) m.m_stateHistory = from.m_stateHistory;
            if (from.m_scavengingResults != null) m.m_scavengingResults = from.m_scavengingResults;
            if (from.m_inventory != null) { Unpack(s.m_inventory, Pack(from.m_inventory)); LetGoOfWeapons(s); }

            var traits = s.m_characterTraitSystem;
            if (traits == null || m.m_characterTraits == null || from.m_characterTraits == null) return;
            var has = new List<SerializableGuid>(); var want = new List<SerializableGuid>();
            for (int i = 0; i < m.m_characterTraits.Count; i++) has.Add(m.m_characterTraits[i].m_guid);
            for (int i = 0; i < from.m_characterTraits.Count; i++) want.Add(from.m_characterTraits[i].m_guid);
            foreach (var t in has) if (!want.Exists(x => Same(x, t))) { CoopMod.Log.Msg("A survivor lost a trait."); traits.RemoveTrait(t, null); }
            ITDShared.Kits.Silent(() => { foreach (var t in want) if (!has.Exists(x => Same(x, t))) { CoopMod.Log.Msg("A survivor got a new trait."); traits.DRS_Game_ShelterCharacter_Traits_ITraitRegister_RegisterTrait(t); } });
        }
    }
}
