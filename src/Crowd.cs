using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MelonLoader;
using Il2CppDRS.Model.Location.NpcSpawning;
using Il2CppDRS.Model.NPC;
using Il2CppDRS.SerializableGuid;
using UnityEngine;
using Il2CppDRS.Database.Visuals.Npcs;

namespace ITDCoop
{
    /// <summary>
    /// More zombies when two play, as many times as the host has set. The host's PC adds them to the maps of a trip just before player 2 gets the world, so both PCs know them
    /// like any other zombie. When the trip is over they are taken out again: the host's saved game never keeps them.
    /// </summary>
    static unsafe partial class Online
    {
        const ulong ExtraMark = 0x6D6F722D7A6F6D62; const int ExtraMost = 40;
        static MelonPreferences_Entry<float> cfgZombies;
        static readonly System.Random dice = new();

        static bool IsExtra(SerializableGuid g) => ((ulong*)&g)[1] == ExtraMark;
        static SerializableGuid NewExtra() { SerializableGuid g; ((ulong*)&g)[0] = (ulong)dice.NextInt64(1, long.MaxValue); ((ulong*)&g)[1] = ExtraMark; return g; }

        static void PatchCrowd(HarmonyLib.Harmony h) => h.Patch(Target(typeof(NpcSpawnLayoutModel), "ProcessAfterScavenge"), Hook(nameof(CrowdLeavesPrefix)));

        /// The game counts who died on the map the host just left.
        static void CrowdLeavesPrefix(NpcSpawnLayoutModel __instance)
        {
            try { if (!ITDShared.Tools.OnlyMap) TakeExtras(__instance); } catch (Exception e) { CoopMod.LogLimited("Extra zombies: " + e); }
        }

        /// Host, before the world of a trip is sent.
        static void MoreZombies()
        {
            foreach (var where in myRuns.Concat(theirRunList).Select(x => x.Where).Append(here).Append(theirMap).Where(x => !x.IsEmpty()).GroupBy(Id2).Select(x => x.First()).ToList())
            {
                var layout = ModelOf(where).m_npcSpawnLayoutModel; if (layout == null) continue; TakeExtras(layout); if (cfgZombies.Value <= 1f || layout.m_npcsToSpawn == null) continue;
                var all = new List<(NpcSpawnModel Spot, NpcModel Who)>();
                foreach (var s in layout.m_npcsToSpawn) // only the plain ones: no people, nobody with a part in a story
                    if (s != null && !s.m_isGlobalNpc && !s.m_enableConversation && !s.m_evaluateAlertnessChangesForPlans && layout.TryGetNpcForGuid(s.m_npcGuid, out var who) && who is { m_isHuman: false } && who.m_health.Value > 0f) all.Add((s, who));
                int add = Mathf.Min(ExtraMost, Mathf.RoundToInt(all.Count * (Mathf.Min(cfgZombies.Value, 3f) - 1f))); var order = all.OrderBy(_ => dice.Next()).ToList();
                var worn = new Dictionary<string, int>(); void Wear(SerializableGuid look) { var k = Id2(look).ToString(); worn[k] = worn.GetValueOrDefault(k) + 1; } foreach (var x in all) Wear(x.Spot.m_visualGuid);
                int other = 0; for (int i = 0; i < add; i++)
                {
                    var (s, who) = order[i % order.Count]; var id = NewExtra(); var at = Between(s.m_spawnPosition, all.Where(x => x.Spot.Pointer != s.Pointer).Select(x => x.Spot.m_spawnPosition).ToList());
                    // no twins side by side: of all looks that fit, the one that is here the least
                    var look = LooksLike(s.m_visualGuid).Append(s.m_visualGuid).OrderBy(x => worn.GetValueOrDefault(Id2(x).ToString())).ThenBy(_ => dice.Next()).First(); Wear(look);
                    if (!Same(look, s.m_visualGuid)) other++;
                    layout.AddNpc(who.Clone(id));
                    layout.AddNpcSpawn(new NpcSpawnModel(at, dice.Next(2) == 0 ? s.m_spawnRotation : s.m_spawnRotation * Quaternion.Euler(0f, 180f, 0f), false, id, s.m_npcTypeConfigGuid, look, s.m_aiVisualGuid, s.m_alertnessAnimGuid, s.m_hfsmWrapperGuid, s.m_barksGuid,
                        s.m_useFacingAsInitialPatrolDirection, false, false, s.m_finishNavigationDefaultFacing, s.m_territoryGuid));
                }
                CoopMod.Log.Msg($"{PlaceName(where)}: {all.Count} zombies and {add} more for two players, {other} of them with another look.");
            }
        }

        static string[] TagsOf(NpcPresentation p) => p?.m_tagDescription?.m_tags is { } t ? t.ToArray().Where(x => x != null).Select(x => x.name).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray() : Array.Empty<string>();

        /// The game picks a zombie's look by what it is tagged with. A look fits when the tags are the same, or, for an ordinary zombie, when only the tag for the clothes differs
        /// (never man for woman, never without a way to sleep the other one has). No named people, and no naked ones: those stay the game's own choice.
        static List<SerializableGuid> LooksLike(SerializableGuid look)
        {
            var every = ITDShared.Tools.All<NpcPresentation>().Where(x => x != null && x.TryCast<IdentifiableNpcPresentation>() == null).Select(x => (x.Guid, Tags: TagsOf(x))).ToList();
            var own = every.FirstOrDefault(x => Same(x.Guid, look)).Tags; if (own == null || own.Length == 0) return new();
            static bool Body(string t) => t is "Male" or "Female" || t.StartsWith("Dormant");
            bool Fits(string[] t)
            {
                if (t.Any(x => x.Contains("Nud", StringComparison.OrdinalIgnoreCase))) return false; if (t.SequenceEqual(own)) return true;
                var less = own.Except(t).Where(x => !x.Contains("Nud", StringComparison.OrdinalIgnoreCase)).ToList(); var more = t.Except(own).ToList();
                return own.Contains("Default") && t.Contains("Default") && less.Count <= 1 && more.Count <= 1 && own.Intersect(t).Count() >= 3 && !less.Any(Body) && !more.Any(x => x is "Male" or "Female");
            }
            return every.Where(x => !Same(x.Guid, look) && Fits(x.Tags)).Select(x => x.Guid).ToList();
        }

        /// On the same floor on the way to another zombie, else right next to the first one: these spots are known to be free.
        static Vector3 Between(Vector3 at, List<Vector3> others)
        {
            var near = others.Where(o => Mathf.Abs(o.y - at.y) < .3f && Mathf.Abs(o.z - at.z) < .3f && Mathf.Abs(o.x - at.x) is > 1.5f and < 8f).ToList();
            return near.Count > 0 ? Vector3.Lerp(at, near[dice.Next(near.Count)], .25f + (float)dice.NextDouble() * .4f) : at + new Vector3(dice.Next(2) == 0 ? .5f : -.5f, 0f, 0f);
        }

        /// Host, when everybody is on the way home. The map this PC still shows is tidied up a moment later, by the game's own count.
        static void NoMoreZombies() { foreach (var kv in game.m_locationsManager.m_locationidToLocation) if (!Same(kv.Key, here) && kv.Value?.m_model?.m_npcSpawnLayoutModel is { } l) TakeExtras(l); }

        static int TakeExtras(NpcSpawnLayoutModel layout)
        {
            int n = 0;
            var known = new List<NpcModel>(); for (int i = 0; layout.m_aliveNpcs != null && i < layout.m_aliveNpcs.Count; i++) if (layout.m_aliveNpcs[i] is { } who && IsExtra(who.m_guid)) known.Add(who);
            foreach (var who in known) { layout.RemoveNpc(who); layout.m_aliveNpcs.Remove(who); n++; }
            foreach (var ids in new[] { layout.m_deadNpcs, layout.m_populationNpcs }) for (int i = (ids?.Count ?? 0) - 1; i >= 0; i--) if (IsExtra(ids[i])) { ids.RemoveAt(i); n++; }
            var spots = layout.m_npcsToSpawn; for (int i = (spots?.Count ?? 0) - 1; i >= 0; i--) if (spots[i] is { } s && IsExtra(s.m_npcGuid)) { layout.RemoveNpcSpawn(s); if (i < spots.Count && spots[i]?.Pointer == s.Pointer) spots.RemoveAt(i); }
            return n;
        }

    }
}
