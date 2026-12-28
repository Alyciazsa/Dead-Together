using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Traits.EventEffectListenerDefinitions;
using Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Traits.TraitDefinitions;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.States;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model;
using UnityEngine;

namespace ITDShared
{
    /// <summary>
    /// Going down instead of dying at once. The body lies there the way a zombie lies there that was knocked down, only for as long as we want.
    /// </summary>
    static class Falling
    {
        const float ForEver = 1e6f;
        /// The game shows its Dead screen in the moment the health is gone. So this last bit stays as long as somebody can help.
        internal const float Low = .01f;
        static readonly List<ClampedObservableFloat> kept = new();

        internal static void Keep(ClampedObservableFloat life)
        {
            if (life == null || life.m_minValue >= Low || life.Value <= 0f) return;
            life.m_minValue = Low; if (!kept.Exists(x => x.Pointer == life.Pointer)) kept.Add(life);
        }
        internal static void LetGo(ClampedObservableFloat life) { if (life == null) return; life.m_minValue = 0f; kept.RemoveAll(x => x.Pointer == life.Pointer); }
        internal static void LetGoAll() { foreach (var x in kept) x.m_minValue = 0f; kept.Clear(); }
        /// Nothing is left but the last bit that we keep.
        internal static bool AtTheEnd(ClampedObservableFloat life) => life != null && life.m_minValue >= Low && life.Value <= Low * 1.5f;

        internal static void Knock(CharacterRoot r) => Tools.Controls(r)?.SetKnockedDown(ForEver);

        /// Every frame. True once the body lies still.
        internal static bool StayDown(CharacterRoot r)
        {
            var m = Tools.Controls(r); if (m == null) return false; string now = Tools.Moves(r);
            if (!now.Contains("Downed") && !m.m_downed) m.SetKnockedDown(ForEver); // got up, or fell from something
            if (!m._ExecuteInteractable_k__BackingField.IsEmpty()) m.RemoveExecuteInteractable(r); // nobody finishes them off like a zombie
            return now.Contains("DownedIdle");
        }

        /// The game's own way to get up starts when the time on the ground is over. It was set when the body fell.
        internal static void GetUp(CharacterRoot r)
        {
            if (Tools.Controls(r) is { } m) m.m_downedDuration = 0f; var x = r.m_stateMachine?.m_topLevelContainer?.TryCast<ACharacterState>();
            for (int i = 0; x != null && i < 8; i++, x = x.m_currentChildState?.TryCast<ACharacterState>())
                if (Tools.Kind(x) == "DownedIdleState" && x.TryCast<Il2CppDRS.Game.Character.States.ConcreteStates.EmptyTimedState>() is { } t) t.Duration = .01f;
        }

        /// What a hit takes from somebody who is down, with the game's difficulty.
        internal static float Amount(Survivor s, float amount) => s.m_settingsController?.TryGetSettingValue<float>("drs.difficulty.player_damage_taken", out var part) == true ? amount * part : amount;

        // ---------- the injury ----------

        static readonly string[][] Injuries = { new[] { "State_BruisedRibs", "State_FleshWound" }, new[] { "State_WristFracture", "State_ShinFracture" }, new[] { "State_Bleeding", "State_DeepWound" } };

        internal static bool Has(Survivor s, CharacterTraitDefinition t) => s.m_characterTraitSystem.DRS_Game_ShelterCharacter_Traits_ITraitRegister_HasTrait(t);

        /// The things that cure it, as the game has it: use one of them on the survivor at home.
        internal static IEnumerable<Il2CppDRS.SerializableGuid.SerializableGuid> Cures(CharacterTraitDefinition t)
        {
            foreach (var l in t.m_listenerAndEffects ?? new(0)) if (l?.m_eventEffectListenerDefinition?.TryCast<ItemUseEventEffectListenerDefinition>() is { m_itemGuids: { } items }) foreach (var g in items) yield return g;
        }

        /// Help fast and it is a light one. All of them are the game's own and can be cured with an item at home.
        internal static string Injure(Survivor s, float share)
        {
            int step = share > 2f / 3f ? 0 : share > 1f / 3f ? 1 : 2; var kinds = Tools.All<CharacterTraitDefinition>();
            foreach (int i in new[] { step, step == 0 ? 1 : step - 1, 2 - step })
                foreach (var name in Injuries[i].OrderBy(_ => UnityEngine.Random.value))
                    if (kinds.FirstOrDefault(x => x.name == name) is { } t && !Has(s, t) && Cures(t).Any()) { s.m_characterTraitSystem.TryAddTrait(t); return Has(s, t) ? name : name + " (not taken)"; }
            return "none";
        }
    }
}
