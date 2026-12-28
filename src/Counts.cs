using System;
using System.Collections.Generic;
using System.Text;
using Il2CppDRS.Database.Statistics;
using Il2CppDRS.Game.Actions.Platform;
using Il2CppDRS.Game.PlayerProgression;
using Il2CppDRS.Presentation.UI.Plans;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Utils.ContextData;
using ITDCoop.Net;
using UnityEngine;

namespace ITDCoop
{
    // Achievements of a game that two play. The game notices many things only on the PC where they happen (a new survivor, the end of a quest),
    // so each PC tells the other what it unlocked and what it added to its long-term counts (places, survivors, endings, quests).
    // Both are the game's own calls on the other side: it decides about Steam, an achievement one already has stays as it is.
    static partial class Online
    {
        static readonly HashSet<(ulong, ulong, ulong, ulong)> counted = new HashSet<(ulong, ulong, ulong, ulong)>();
        static readonly HashSet<string> unlockedTold = new HashSet<string>();
        static readonly List<byte[]> countsWait = new List<byte[]>();
        static readonly List<byte[]> gained = new List<byte[]>(); static IntPtr countedIn; // all that was added while playing together: the game reads the counts from the disk again with every world
        static bool otherAccount; // the two PCs play with different Steam accounts, so player 2's cloud is player 2's own
        static bool countedStart, hearingCounts; static float countsAt;

        static void PatchCounts(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(UnlockAchievementAction), "RunInternal"), null, Hook(nameof(UnlockedPostfix)));
            h.Patch(Target(typeof(AUnlockAchievementOnStatisticComparisonAction), "RunInternal"), null, Hook(nameof(ReachedPostfix)));
            // Player 2 keeps the counts, but not the characters and shelters of the host's world.
            foreach (var m in new[] { "RecordCharacterUnlocked", "RecordShelterMovedInto", "MarkTutorialCompleted", "RecordAutoSelectedStartingShelter" })
                Patch(h, typeof(PlayerProgressionManager), m, nameof(NoSave));
        }

        static void ResetCounts() { counted.Clear(); unlockedTold.Clear(); countsWait.Clear(); gained.Clear(); countedIn = default; countedStart = false; HideMainPlan(); }

        static void UnlockedPostfix(UnlockAchievementAction __instance) { try { TellUnlocked(__instance.m_commonId); } catch (Exception e) { CoopMod.LogLimited("Telling an achievement: " + e); } }

        static void ReachedPostfix(AUnlockAchievementOnStatisticComparisonAction __instance, ContextData __0)
        {
            if (link == null || hearingCounts) return;
            try { if (__instance.TryResolveComparison(__0, out var id, out var what) && what != null && __instance.m_statisticsHandler.CompareCount(what, __instance.m_compareLogic, __instance.m_value)) TellUnlocked(id); }
            catch (Exception e) { CoopMod.LogLimited("Telling an achievement: " + e); }
        }

        static void TellUnlocked(string id)
        {
            if (link == null || hearingCounts || string.IsNullOrEmpty(id) || !unlockedTold.Add(id)) return;
            var b = new byte[1 + Encoding.UTF8.GetByteCount(id)]; b[0] = 1; Encoding.UTF8.GetBytes(id, 0, id.Length, b, 1); link.Send(Msg.Counted, b);
        }

        static void UpdateCounts()
        {
            if (link == null || !worldLive && !countedStart || Time.realtimeSinceStartup < countsAt || game?.PlayerProgressionManager?.Statistics?.m_uniqueEntries is not { } all) return;
            countsAt = Time.realtimeSinceStartup + 1f;
            bool save = false;
            if (!countedStart) { otherAccount = false; var salt = new byte[8]; System.Security.Cryptography.RandomNumberGenerator.Fill(salt); var me = AccountMark(salt); if (me != null) { var b = new byte[25]; b[0] = 3; salt.CopyTo(b, 1); me.CopyTo(b, 9); link.Send(Msg.Counted, b); } }
            if (countedIn != all.Pointer && gained.Count > 0)
            {
                if (Counting() is not { } a) return;
                foreach (var b in gained) foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<StatisticId>())) if (x.Cast<StatisticId>() is { } id && Same(id.Guid, FromBytes(b[1..17])) && a.m_statisticsHandler.TryRecordUniqueEntry(id, FromBytes(b[17..33]))) save = true;
            }
            countedIn = all.Pointer; int had = gained.Count;
            foreach (var b in countsWait.ToArray()) { countsWait.Remove(b); TakeCount(b); }
            foreach (var kv in all)
            {
                if (kv.Value == null) continue; var stat = Id2(kv.Key);
                foreach (var one in kv.Value)
                {
                    var e = Id2(one); if (!counted.Add((stat.Item1, stat.Item2, e.Item1, e.Item2)) || !countedStart) continue; // what was there before is each player's own
                    var b = new byte[33]; b[0] = 2; Bytes(kv.Key).CopyTo(b, 1); Bytes(one).CopyTo(b, 17); gained.Add(b); link.Send(Msg.Counted, b);
                }
            }
            countedStart = true; if (save || gained.Count > had) game.PlayerProgressionManager.RecordStatisticsChanged(true);
        }

        /// Shows only whether two PCs use the same Steam account, not which one.
        static byte[] AccountMark(byte[] salt)
        {
            ulong me = 0; try { if (SteamApi.Find()) me = SteamApi.Me; } catch (Exception e) { CoopMod.LogLimited("Steam account: " + e.Message); }
            if (me == 0) return null; var all = new byte[16]; salt.CopyTo(all, 0); BitConverter.TryWriteBytes(all.AsSpan(8), me);
            return System.Security.Cryptography.SHA256.HashData(all)[..16];
        }

        /// Something of the game that can count and unlock, once it is ready.
        static AAchievementAction Counting() { foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<UpdateContextualAchievementProgressionAction>())) if (x.Cast<AAchievementAction>() is { m_statisticsHandler: not null } a) return a; return null; }

        static void HearCounted(byte[] b)
        {
            if (b.Length < 2 || b.Length > 200 || b[0] is not (1 or 2 or 3) || b[0] == 2 && b.Length != 33 || b[0] == 3 && b.Length != 25) throw new System.IO.InvalidDataException("bad count");
            if (countsWait.Count < 500) countsWait.Add(b);
        }

        static void TakeCount(byte[] b)
        {
            if (b[0] == 3) { var same = AccountMark(b[1..9]); otherAccount = same != null && !b.AsSpan(9).SequenceEqual(same); if (otherAccount && role == Role.Guest) game.PlayerProgressionManager.RecordStatisticsChanged(true); return; }
            var any = Counting(); StatisticTriggersDatabase list = null;
            if (any == null) { countsWait.Add(b); return; }
            hearingCounts = true;
            try
            {
                var ctx = new ContextData(); ctx.Data ??= new Il2CppSystem.Collections.Generic.Dictionary<int, Il2CppSystem.Object>();
                if (b[0] == 1)
                {
                    string id = Encoding.UTF8.GetString(b, 1, b.Length - 1); if (!unlockedTold.Add(id)) return;
                    if (any.TryGetAchievement(id, ctx, out var service, out var one)) { any.UnlockAchievement(service, one, ctx); CoopMod.Log.Msg($"The achievement {id} counts here too."); }
                    return;
                }
                var stat = FromBytes(b[1..17]); var entry = FromBytes(b[17..33]); var k = Id2(stat); var e = Id2(entry);
                if (!counted.Add((k.Item1, k.Item2, e.Item1, e.Item2))) return; gained.Add(b);
                foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<StatisticTriggersDatabase>())) list = x.Cast<StatisticTriggersDatabase>();
                foreach (var t in list.m_triggers)
                {
                    if (t?.m_statisticId == null || t.m_statisticId.Scope != StatisticScope.Persistent || !Same(t.m_statisticId.Guid, stat)) continue;
                    if (!any.m_statisticsHandler.TryRecordUniqueEntry(t.m_statisticId, entry)) return;
                    CoopMod.Log.Msg($"{t.m_statisticId.name} counts here too, now {any.m_statisticsHandler.GetCount(t.m_statisticId)}.");
                    ctx.Data[ContextDataKeys.StatisticId] = t.m_statisticId;
                    if (t.m_actions != null) foreach (var x in t.m_actions) x?.Run(ctx);
                    return;
                }
            }
            finally { hearingCounts = false; }
        }

        // ---------- the main quest on the screen ----------

        // The game shows one quest: a survivor's own one hides the plan to escape. With two players the plan is everybody's, so it stays, and the own quest comes below it.
        static ObjectivesContainer questText; static ObjectivesListContainer planText; static float planTextAt; static IntPtr planShown;

        static void UpdateMainPlan()
        {
            if (planText is not null && planText == null) // gone with its map: it must not go on listening to the plan, or the game stumbles over it at the next step
            { var gone = planText; planText = null; planShown = default; try { gone.StopListeningForObjectiveStateChange(); } catch (Exception e) { CoopMod.LogLimited("Main quest text: " + e.Message); } }
            if (Time.realtimeSinceStartup < planTextAt) return; planTextAt = Time.realtimeSinceStartup + .5f;
            if (questText == null)
            {
                planText = null; planShown = default;
                foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<ObjectivesContainer>())) if (x.Cast<ObjectivesContainer>() is { m_pinnedObjectivesListContainer: not null, m_allPlans: not null } o && o.gameObject.scene.IsValid()) questText = o;
                if (questText == null) return;
            }
            Il2CppDRS.Model.Plans.APlanModel plan = null;
            bool both = link != null && worldLive && questText.m_currentDisplayingPlan?.TryCast<Il2CppDRS.Model.Plans.SurvivorMissionModel>() != null
                && questText.GetPlanModelToListenFor(default, questText.m_plansDatabase, out plan) && plan?.TryCast<Il2CppDRS.Model.Plans.EscapePlanModel>() != null;
            if (!both) { HideMainPlan(); return; }
            var own = questText.m_pinnedObjectivesListContainer;
            if (planText == null)
            {
                planText = UnityEngine.Object.Instantiate(own.gameObject, own.transform.parent).GetComponent<ObjectivesListContainer>(); planText.name = "Dead Together main quest"; planShown = default;
                planText.m_planModel = null; planText.m_items = new Il2CppSystem.Collections.Generic.List<PlanObjectiveItem>();
                for (int i = planText.m_itemContainer.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(planText.m_itemContainer.GetChild(i).gameObject); // the copied lines of the own quest
                planText.transform.SetSiblingIndex(own.transform.GetSiblingIndex());
            }
            if (planShown != plan.Pointer)
            {
                Il2CppDRS.Database.Visuals.Plans.APlanPresentation look = null; SerializableGuid which = default; var all = game.m_plansManager.m_plansList;
                for (int i = 0; i < all.Count; i++) if (all[i].TryCast<Il2CppDRS.Game.Plans.EscapePlan>() is { } e && e.m_model.Pointer == plan.Pointer) which = e.m_definition.Guid;
                foreach (var kv in questText.m_plansPresentationDatabase.m_planPresentationDatas) if (Same(kv.Key, which)) look = kv.Value;
                if (look == null) { HideMainPlan(); return; }
                planText.gameObject.SetActive(true); planText.SetPlan(look, plan, questText.m_plansPresentationDatabase, questText.m_objectivesDatabase, questText.m_gameCycleModel); planShown = plan.Pointer;
            }
            if (planText.gameObject.activeSelf != own.gameObject.activeSelf) planText.gameObject.SetActive(own.gameObject.activeSelf);
        }

        static void HideMainPlan() { if (planText == null || planShown == default) return; planText.Cleanup(); planText.gameObject.SetActive(false); planShown = default; }
    }
}
