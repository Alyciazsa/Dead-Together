using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Il2CppDRS.Database.Items;
using Il2CppDRS.Database.Items.ComponentData;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model.Location.NpcSpawning;
using UnityEngine;

namespace ITDShared
{
    /// <summary>
    /// Health that comes back slowly on a trip. Food heals too, the more the more hunger it takes away, spread over time.
    /// And everybody heals a little all the time, which costs hunger, but never so much that somebody comes home starving:
    /// a survivor with an empty hunger bar is gone the moment they come home, before they can eat.
    /// </summary>
    static class Regen
    {
        internal sealed class Numbers
        {
            public float FoodMost = 40f;     // health from the most filling food of the game
            public float FoodPerSecond = 1f;
            public float Seconds = 3f;       // for one health, 0 = no slow healing
            public float PerFood = 30f;      // health for one point of the hunger bar
            public float Keep = 4f;          // slow healing stops at this much hunger
        }

        sealed class Body { public float Food, Time; }
        static readonly Dictionary<string, Body> bodies = new();
        static float mostFilling;
        static Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Needs.CharacterNeedType hungerType; // the game's own
        static Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Needs.CharacterNeedType Hunger => hungerType != null ? hungerType : hungerType = Tools.All<Il2CppDRS.Database.Configs.DrsConfigsData>().Select(x => x.m_shelterCharacterConfig?.m_hunger).FirstOrDefault(x => x != null);

        static Body Of(Survivor s) { string k = s.m_guid.ToString(); if (!bodies.TryGetValue(k, out var b)) bodies[k] = b = new Body(); return b; }
        internal static void Reset() => bodies.Clear();
        internal static float FoodLeft(Survivor s) => bodies.TryGetValue(s.m_guid.ToString(), out var b) ? b.Food : 0f;

        /// How much hunger a food takes away. 0: it is no food.
        internal static float Filling(InventoryItemDefinition d)
        {
            float all = 0f; if (d?.m_category?.name != "ItemCategory_Food") return 0f;
            if (Hunger is not { } hunger) return 0f;
            foreach (var c in d.m_components ?? new(0)) if (c?.TryCast<AlterCharacterNeedComponentData>() is { } n && n.m_needType is { } what && what.Pointer == hunger.Pointer) all += n.m_amount;
            return Mathf.Max(0f, all);
        }

        /// Somebody ate on a trip, from the bag, the third box or the other player's hand: all of these end in the survivor's hunger going up by an item.
        internal static void PatchEating(HarmonyLib.Harmony h, Func<Survivor, Numbers> numbers)
        {
            numbersFor = numbers;
            h.Patch(AccessTools.Method(typeof(Survivor), "DRS_Game_Inventory_ItemUser_IItemUserAlterNeed_AlterNeed"), null, new HarmonyMethod(AccessTools.Method(typeof(Regen), nameof(AtePostfix))));
        }
        static Func<Survivor, Numbers> numbersFor;

        static void AtePostfix(Survivor __instance, Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Needs.CharacterNeedType __0, float __1)
        {
            try { if (__1 > 0f && __0 != null && Hunger is { } h && h.Pointer == __0.Pointer && numbersFor(__instance) is { } n) Ate(__instance, __1, n); }
            catch (Exception e) { Tools.Complain("Eating: " + e); }
        }

        static void Ate(Survivor s, float fills, Numbers n)
        {
            if (mostFilling <= 0f) mostFilling = Tools.All<InventoryItemDefinition>().Select(Filling).DefaultIfEmpty(0f).Max();
            float heals = n.FoodMost * fills / Mathf.Max(fills, mostFilling); Of(s).Food += heals;
            Tools.Log($"{Tools.NameOf(s)} ate: {fills:0.##} of {mostFilling:0.##} hunger, heals {heals:0.#} health over time.");
        }

        // ---------- coming home hungry ----------

        /// The game takes everybody with an empty hunger bar away the moment a trip ends. Whoever was out keeps this much until they had the time to eat at home.
        const float Rest = 1f;
        static readonly Dictionary<string, Survivor> out_ = new(), home = new();

        internal static void Patch(HarmonyLib.Harmony h) => h.Patch(AccessTools.Method(typeof(NpcSpawnLayoutModel), "ProcessAfterScavenge"), new HarmonyMethod(AccessTools.Method(typeof(Regen), nameof(LeavingPrefix))));

        /// The first thing the game does when a trip is over.
        static void LeavingPrefix()
        {
            if (Tools.OnlyMap) return;
            try { foreach (var kv in out_) { Finish(kv.Value); Kits.Rest(kv.Value); home[kv.Key] = kv.Value; } out_.Clear(); Feed(); } catch (Exception e) { Tools.Complain("Coming home: " + e); }
        }

        static void Feed()
        {
            foreach (var s in home.Values) if (s?.m_model?.m_hunger is { } h && h.Value < Rest && s.m_model.m_health.Value > Falling.Low * 1.5f) { Tools.Log($"{Tools.NameOf(s)} comes home with hunger {h.Value:0.##}, now {Rest}."); h.Value = Rest; }
        }

        /// Every frame. canEat: the time of the day when jobs are given out and people eat.
        internal static void AtHome(bool canEat) { if (canEat) out_.Clear(); if (home.Count == 0) return; Feed(); if (canEat) home.Clear(); }

        /// Every frame on a trip, for somebody who is out there. up: stands on their feet.
        internal static void Tick(Survivor s, bool up, float dt, Numbers n)
        {
            if (s?.m_model == null) return; out_[s.m_guid.ToString()] = s; if (!up) return;
            var life = s.m_model.m_health; if (life == null || dt <= 0f || life.Value <= Falling.Low * 1.5f) return;
            var b = Of(s); float missing = life.MaxValue - life.Value; if (missing <= 0f) { b.Food = b.Time = 0f; return; }
            if (b.Food > 0f) { float part = Mathf.Min(b.Food, dt * n.FoodPerSecond, missing); b.Food -= part; life.Value += part; missing -= part; }
            if (n.Seconds <= 0f) { b.Time = 0f; return; }
            var hunger = s.m_model.m_hunger; float cost = n.PerFood > 0f ? 1f / n.PerFood : 0f;
            if (hunger == null || cost > 0f && hunger.Value - cost < n.Keep) { b.Time = 0f; return; }
            b.Time += dt; if (b.Time < n.Seconds) return; b.Time -= n.Seconds;
            life.Value = Mathf.Min(life.MaxValue, life.Value + 1f); if (cost > 0f) hunger.Value -= cost;
        }

        /// The trip is over for them: what the food still had to give comes at once.
        internal static void Finish(Survivor s)
        {
            if (s?.m_model?.m_health is not { } life || !bodies.TryGetValue(s.m_guid.ToString(), out var b)) return;
            if (b.Food > 0f && life.Value > Falling.Low * 1.5f) life.Value = Mathf.Min(life.MaxValue, life.Value + b.Food); bodies.Remove(s.m_guid.ToString());
        }
    }
}
