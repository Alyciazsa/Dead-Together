using System;
using System.Collections.Generic;
using HarmonyLib;
using Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Traits.TraitDefinitions;
using Il2CppDRS.Game.Actions.ShelterCharacter;
using Il2CppDRS.Game.ShelterCharacter.Traits;
using Il2CppDRS.Game.Survivor;
using UnityEngine;

namespace ITDShared
{
    /// Healing kits: half of the health comes at once, the other half with the next phase.
    static class Kits
    {
        const string Flag = "ITD.HalfKits"; // both mods can be there, only the first one does it
        static bool mine;
        static readonly Dictionary<string, float> halves = new(); // the state that heals later, and the half that comes at once
        static float next;

        /// Somebody's states are only copied: nobody heals from that. It counts for the other mod too.
        internal static void Silent(Action copy) { AppDomain.CurrentDomain.SetData(Flag + ".Quiet", true); try { copy(); } finally { AppDomain.CurrentDomain.SetData(Flag + ".Quiet", null); } }

        internal static bool IsState(string name) => name is "State_Healing" or "State_ImprovedHealing";

        internal static void Patch(HarmonyLib.Harmony h)
        {
            if (AppDomain.CurrentDomain.GetData(Flag) != null) return; AppDomain.CurrentDomain.SetData(Flag, mine = true);
            h.Patch(AccessTools.Method(typeof(CharacterTraitSystem), nameof(CharacterTraitSystem.TryAddTrait)), new HarmonyMethod(AccessTools.Method(typeof(Kits), nameof(NewStatePrefix))), new HarmonyMethod(AccessTools.Method(typeof(Kits), nameof(NewStatePostfix))));
        }

        /// The game's kits give a state that heals with the next phase. Its amount is cut in half here, in memory only; the first half is given when the state comes.
        /// The game reads its data anew when a saved game or a map is loaded, so this looks at who has such a state again and again.
        internal static void Halve(Il2CppDRS.Game.Survivor.SurvivorManager people)
        {
            if (!mine || people?.m_idToCharacter == null || Time.unscaledTime < next) return; next = Time.unscaledTime + 1f;
            foreach (var kv in people.m_idToCharacter) if (kv.Value?.m_characterTraitSystem?.m_traits is { } all) foreach (var t in all) if (IsState(NameOf(t))) Halve(t.m_characterTraitDefinition);
        }

        static void Halve(CharacterTraitDefinition t)
        {
            foreach (var l in t.m_listenerAndEffects ?? new(0))
            {
                if (l?.m_eventEffectDefinitions is not { } then) continue;
                for (int i = 0; i < then.Count; i++)
                {
                    if (then[i]?.TryCast<AAlterHealthAction>() is not { m_amount: > 0f } heal || heal.Cast<UnityEngine.Object>() is not { } o || o.name.EndsWith("_Half")) continue;
                    var half = UnityEngine.Object.Instantiate(o).Cast<AAlterHealthAction>(); // a copy: other things in the game may use the same action
                    half.name = o.name + "_Half"; half.hideFlags = HideFlags.DontUnloadUnusedAsset; half.m_amount = heal.m_amount * .5f; then[i] = half;
                    halves[t.Guid.ToString()] = half.m_amount; Tools.Log($"{t.name}: {half.m_amount} health at once and {half.m_amount} with the next phase.");
                }
            }
        }

        static void NewStatePrefix(CharacterTraitDefinition __0) { try { if (__0 != null && IsState(__0.name)) Halve(__0); } catch (Exception e) { Tools.Complain("Healing: " + e); } }

        static void NewStatePostfix(CharacterTraitSystem __instance, CharacterTraitDefinition __0)
        {
            try
            {
                if (AppDomain.CurrentDomain.GetData(Flag + ".Quiet") != null) return;
                if (__0 == null || !IsState(__0.name) || !halves.TryGetValue(__0.Guid.ToString(), out var half) || __instance.m_owner?.TryCast<Survivor>() is not { } s) return;
                float had = s.m_model.m_health.Value; s.AlterHealth(half, null); Tools.Log($"{Tools.NameOf(s)} heals at once: {had:0.#} -> {s.m_model.m_health.Value:0.#}");
            }
            catch (Exception e) { Tools.Complain("Healing: " + e); }
        }

        /// Somebody goes home, or to another map: that counts as the next phase, the second half comes now.
        internal static void Rest(Survivor s)
        {
            if (s?.m_model?.m_health is not { } life || life.Value <= Falling.Low * 1.5f) return; CharacterTraitDefinition state = null;
            foreach (var t in s.m_characterTraitSystem.m_traits) if (IsState(NameOf(t))) state = t.m_characterTraitDefinition; if (state == null) return;
            Halve(state); float all = 0f; foreach (var l in state.m_listenerAndEffects ?? new(0)) if (l?.m_eventEffectDefinitions is { } then) for (int i = 0; i < then.Count; i++) all += then[i]?.TryCast<AAlterHealthAction>() is { m_amount: > 0f } heal ? heal.m_amount : 0f;
            s.m_characterTraitSystem.RemoveTrait(state.Guid, null); float had = life.Value; s.AlterHealth(all, null); Tools.Log($"{Tools.NameOf(s)} goes on, the second half of the kit: {had:0.#} -> {life.Value:0.#}");
        }

        /// While the game unloads a world the survivors are still there, but what their states point to is not.
        static string NameOf(CharacterTrait t) => t?.m_characterTraitDefinition is { } d && d != null ? d.name : null;
        internal static bool Healing(Survivor s) { foreach (var t in s.m_characterTraitSystem.m_traits) if (IsState(NameOf(t))) return true; return false; }

        /// The kit in your bag that fits somebody: the improved one only when a lot of health is missing or there is no other. Otherwise why not.
        internal static string For(Survivor who, Survivor you, out int at, out string no)
        {
            at = -1; no = null; string best = null; float missing = who.m_model.m_health.MaxValue - who.m_model.m_health.Value;
            if (missing < 1f) { no = Tools.NameOf(who) + HealBox.FullHealth; return null; }
            if (Healing(who)) { no = Tools.NameOf(who) + " is healing already."; return null; }
            var stacks = you.m_inventory.m_contents;
            for (int i = 0; i < stacks.Count; i++)
                if (stacks[i]?.m_itemDefinition?.name is "HealingKit" or "ImprovedHealingKit" && (best == null || stacks[i].m_itemDefinition.name == (missing > 40f ? "ImprovedHealingKit" : "HealingKit"))) { best = stacks[i].m_itemDefinition.name; at = i; }
            if (best == null) no = "You have no healing kit."; return best;
        }
    }
}
