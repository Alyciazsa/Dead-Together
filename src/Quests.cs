using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ITDCoop.Net;
using Il2CppDRS.Game.Conditions.ShelterCharacter;
using Il2CppDRS.Game.Conditions.Survivor;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Environment;
using Il2CppDRS.Game.Environment.CharacterTrigger;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Utils.ContextData;
using UnityEngine;

namespace ITDCoop
{
    /// <summary>
    /// The quests of the survivors. A map shows the things of a quest only when the survivor it is about goes there: the game
    /// asks "is this Penny?" about the survivor that is played. With two players each PC asked that about its own survivor,
    /// so only one of them had the quest on the map. Now both ask about both survivors.
    /// </summary>
    static unsafe partial class Online
    {
        static void PatchQuests(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(SetGameObjectConditionallyActive), nameof(SetGameObjectConditionallyActive.SetEnabledStates)), Hook(nameof(QuestThingsPrefix)), finalizer: Hook(nameof(QuestThingsDone)));
            h.Patch(Target(typeof(Il2CppDRS.Game.SceneInitialization.SceneInitializer), "PostInitializeScene"), postfix: Hook(nameof(QuestPeoplePostfix)));
            h.Patch(Target(typeof(IsCurrentSurvivorOneOf), nameof(IsCurrentSurvivorOneOf.EvaluateInternal)), postfix: Hook(nameof(PlayedPostfix)));
            h.Patch(Target(typeof(IsContextualShelterCharacterOneOf), nameof(IsContextualShelterCharacterOneOf.EvaluateInternal)), postfix: Hook(nameof(AboutPostfix)));
            h.Patch(Target(typeof(Interactable), nameof(Interactable.CanGiveFocus)), postfix: Hook(nameof(NotMineFocus)));
            Patch(h, typeof(AUsableCharacterTriggerVolume), "DRS_Game_Environment_CharacterTrigger_IUsableCharacterTriggerVolume_TryStartUsingVolume", nameof(EmotePrefix));
        }

        /// A thing of the other survivor's quest can't be used by this player, the game doesn't even offer it.
        static void NotMineFocus(Interactable __instance, CharacterRoot __0, ref bool __result)
        {
            if (!__result || role == Role.None) return;
            try
            {
                if (!Is(__0, Mine)) return;
                if (IsTheirQuest(__instance.m_interactableObject?.transform)) { __result = false; return; }
                if (!QuestBoxOf(__instance, out var who)) return;
                __result = false;
                if (Time.realtimeSinceStartup > questSaid) { questSaid = Time.realtimeSinceStartup + 30f; CoopMod.Say($"Only {NameOf(who)} can search here, it belongs to the quest."); }
            }
            catch (Exception e) { CoopMod.LogLimited("Whose thing it is: " + e); }
        }

        // What has to be brought home for a quest that runs, and whose quest it is. The box it lies in is for that survivor.
        static readonly List<(SerializableGuid Item, SerializableGuid Who)> questItems = new List<(SerializableGuid, SerializableGuid)>();
        static float questItemsAt, questSaid;

        static void FindQuestItems()
        {
            if (Time.realtimeSinceStartup < questItemsAt) return;
            questItemsAt = Time.realtimeSinceStartup + 5f; questItems.Clear();
            foreach (var x in game.m_plansManager.m_plansList)
            {
                if (x.TryCast<Il2CppDRS.Game.Plans.SurvivorMission>() is not { } e || !e.m_model.StartedPlan || e.m_model.SuccededPlan || e.m_model.FailedPlan) continue;
                foreach (var step in e.m_definition.m_objectives) foreach (var kv in step.m_objectiveStateFunctions) foreach (var way in kv.Value) foreach (var c in way.m_conditions)
                {
                    if (c?.Cast<Il2CppSystem.Object>().TryCast<Il2CppDRS.Game.Conditions.Character.HasItemInInventory>() is not { } has) continue;
                    var id = has.m_itemDefinitionId; if (!questItems.Exists(q => Same(q.Item, id))) questItems.Add((id, e.m_definition.m_survivorGuid));
                }
            }
        }

        /// The box holds what a quest of another survivor is looking for.
        static bool QuestBoxOf(Interactable it, out SerializableGuid who)
        {
            who = default;
            if (role == Role.None || !PlayingTrip) return false;
            FindQuestItems(); if (questItems.Count == 0) return false;
            var bag = boxes.Find(x => x.It != null && x.It.Pointer == it.Pointer)?.Bag?.m_model?.m_contents; if (bag == null) return false;
            var me = Selected();
            foreach (var stack in bag)
            {
                if (stack == null || stack.IsEmpty()) continue;
                foreach (var q in questItems) if (Same(q.Item, stack.ItemId) && !Same(q.Who, me)) { who = q.Who; return true; }
            }
            return false;
        }

        static int wholeMap; // 1: the game asks for the map, not for one survivor. 2: it asks as if only the other player's survivor were here
        static bool BothCount => wholeMap > 0 && role != Role.None && together && !partner.IsEmpty();

        /// "Is one of these survivors played?"
        static void PlayedPostfix(IsCurrentSurvivorOneOf __instance, ref bool __result)
        {
            if (!BothCount) return; if (wholeMap == 2) __result = false; if (__result) return;
            try { var who = __instance.m_survivorGuids; for (int i = 0; who != null && i < who.Length; i++) if (Same(who[i], partner)) { __result = true; return; } }
            catch (Exception e) { CoopMod.LogLimited("Who is played: " + e); }
        }

        /// "Is it about one of these survivors?"
        static void AboutPostfix(IsContextualShelterCharacterOneOf __instance, ref bool __result)
        {
            if (!BothCount || __instance.m_useContextOtherCharacter) return; if (wholeMap == 2) __result = false; if (__result) return;
            try { var who = __instance.m_shelterCharacters; for (int i = 0; who != null && i < who.Length; i++) if (who[i] != null && Same(who[i].Guid, partner)) { __result = true; return; } }
            catch (Exception e) { CoopMod.LogLimited("Who it is about: " + e); }
        }

        static void QuestThingsDone() => wholeMap = 0;

        /// Somebody a quest brings when the map is loaded, like Joe's father. Only the PC that leads brings people, and it asks whether its own survivor
        /// has that quest: when it is the other player's, nobody came at all. It is looked at when the map is open and both survivors are known.
        static Il2CppDRS.Game.SceneInitialization.SceneInitializer mapStart;
        static int questPeopleWorld;

        // The game runs these actions inside this one, their own method isn't called.
        static void QuestPeoplePostfix(Il2CppDRS.Game.SceneInitialization.SceneInitializer __instance) => mapStart = __instance;

        static void BringQuestPeople()
        {
            if (mapStart?.m_currentLocation == null || questPeopleWorld == worldId || !PlayingTrip || !together || partner.IsEmpty() || MapOpens) return;
            questPeopleWorld = worldId; var all = new List<(Il2CppDRS.Game.SceneInitialization.ActionsOnSceneInitialize It, ContextData About)>();
            try
            {
                foreach (var x in UnityEngine.Object.FindObjectsOfType<Il2CppDRS.Game.SceneInitialization.ActionsOnSceneInitialize>(true))
                {
                    if (x == null || x.m_conditionalActions is not { } had) continue;
                    var about = new ContextData(); about.Data ??= new Il2CppSystem.Collections.Generic.Dictionary<int, Il2CppSystem.Object>(); mapStart.PopulateContext(about);
                    // With nothing to do it only notes which things of the map its actions mean.
                    try { x.m_conditionalActions = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Il2CppDRS.Utils.ConditionalActions>(0); x.OnSceneInitialize(about); }
                    finally { x.m_conditionalActions = had; }
                    all.Add((x, about));
                }
            }
            catch (Exception e) { CoopMod.LogLimited("People of the other survivor's quest: " + e); }
            foreach (var q in all)
            {
                if (q.It == null || q.It.m_conditionalActions == null) continue;
                try
                {
                    foreach (var one in q.It.m_conditionalActions)
                    {
                        if (one?.m_actions == null || one.m_conditions == null) continue;
                        bool Yes() { foreach (var x in one.m_conditions) if (x != null && !x.Evaluate(q.About)) return false; return true; }
                        wholeMap = 0; bool alone = Yes(); wholeMap = 1; bool both = Yes(); wholeMap = 0;
                        if (alone || !both) continue;
                        foreach (var x in one.m_actions)
                            if (x?.TryCast<Il2CppDRS.Game.Actions.Spawning.ToggleLootPointGroupAction>() is { } boxes) boxes.Run(q.About); // each PC shows its own boxes
                            else if (leads && x?.TryCast<Il2CppDRS.Game.Actions.Spawning.TriggerNpcSpawnGroupAction>() is { } bring) { bring.Run(q.About); CoopMod.Log.Msg($"{q.It.name}: somebody is on this map for the other player's survivor."); }
                    }
                }
                catch (Exception e) { CoopMod.LogLimited("People of the other survivor's quest: " + e); }
                finally { wholeMap = 0; }
            }
        }

        // Things that are here for the other survivor only: this player sees what happens, but the steps are not theirs.
        static readonly List<(Transform At, SerializableGuid Who)> theirQuest = new List<(Transform, SerializableGuid)>();
        static readonly List<(Transform At, SerializableGuid Who)> myQuest = new List<(Transform, SerializableGuid)>(); // and the same for this PC's survivor: the other one sets nothing off there

        /// Somebody a quest puts on the map who is one of the group: the game shows a figure of them, whoever really is here.
        sealed class Figure { public SerializableGuid Who; public Transform At; public Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase<Renderer> Looks; public bool Hidden;
            public Vector3 Place { get { Looks ??= At.GetComponentsInChildren<Renderer>(true); foreach (var r in Looks) if (r != null && r.TryCast<SkinnedMeshRenderer>() != null) { var c = r.bounds.center; return new Vector3(c.x, r.bounds.min.y, c.z); } return At.position; } } }
        static readonly List<Figure> figures = new List<Figure>();
        static float figuresAt;

        /// A door or a wall can depend on who is in the group too, that is nobody.
        static bool LooksAlive(GameObject g) => g.GetComponentInChildren<SkinnedMeshRenderer>(true) != null && g.GetComponentInChildren<Animator>(true) != null;

        /// The survivor's own body, "DaphneVisual", standing in a quest. Who is only in the quest of that survivor, like Brooks in the one of Sebastian, is somebody else.
        static void FindFigures(GameObject g, SerializableGuid who)
        {
            if (who.IsEmpty() || !game.m_balancingData.SurvivorBalancing.m_guidToDefinition.TryGetValue(who, out var d) || d == null) return;
            string body = d.name.Replace("Survivor_", "") + "Visual";
            foreach (var a in g.GetComponentsInChildren<Animator>(true))
                if (a.name.StartsWith(body) && !a.name.EndsWith("(Clone)") && LooksAlive(a.gameObject) && !figures.Exists(f => f.At != null && f.At.Pointer == a.transform.Pointer)) figures.Add(new Figure { Who = who, At = a.transform });
        }

        static bool QuestThingsPrefix(SetGameObjectConditionallyActive __instance, ContextData __0)
        {
            wholeMap = 0; if (role != Role.None && PlayingTrip && !againNow) { questThings.RemoveAll(q => q.It == null || q.It.Pointer == __instance.Pointer); questThings.Add((__instance, __0)); }
            theirQuest.RemoveAll(q => q.At == null); myQuest.RemoveAll(q => q.At == null);
            try
            {
                if (role != Role.None && together && !partner.IsEmpty())
                {
                    var all = Conditions(__instance); bool Yes() { foreach (var x in all) if (!x.Evaluate(__0)) return false; return true; }
                    bool alone = Yes(); wholeMap = 2; bool their = Yes(); wholeMap = 1; bool both = Yes();
                    if (alone && !their) foreach (var g in __instance.m_gameObjectsToEnableIfTrue) if (g != null) myQuest.Add((g.transform, Selected()));
                    if (both) foreach (var g in __instance.m_gameObjectsToEnableIfTrue) if (g != null) { FindFigures(g, Selected()); FindFigures(g, partner); }
                    if (alone != both)
                    {
                        foreach (var g in both ? __instance.m_gameObjectsToEnableIfTrue : __instance.m_gameObjectsToEnableIfFalse) if (g != null) theirQuest.Add((g.transform, partner));
                        CoopMod.Log.Msg($"{__instance.name} is on this map for the other player's survivor.");
                    }
                }
            }
            catch (Exception e) { CoopMod.LogLimited("The things of a quest: " + e); }
            return true;
        }

        /// It stays theirs when that survivor has gone home or died: this PC's one doesn't go on with it alone.
        static bool IsTheirQuest(Transform t) => PartOf(theirQuest, t, Selected());
        static bool IsMyQuest(Transform t) => PartOf(myQuest, t, partner);

        static bool PartOf(List<(Transform At, SerializableGuid Who)> quest, Transform t, SerializableGuid other)
        {
            if (quest.Count == 0 || t == null || role == Role.None || !PlayingTrip) return false;
            foreach (var q in quest) if (q.At != null && !Same(q.Who, other) && t.IsChildOf(q.At)) return true;
            return false;
        }

        /// A place where the game takes a survivor over for a moment: in a quest only the quest's own survivor.
        static bool EmotePrefix(AUsableCharacterTriggerVolume __instance, CharacterRoot __0, ref bool __result)
        {
            if (!PlayingTrip || role == Role.None) return true;
            try
            {
                if (__instance.TryCast<EmotingVolume>() == null || !(Is(__0, Mine) ? IsTheirQuest(__instance.transform) : Is(__0, puppet) && IsMyQuest(__instance.transform))) return true;
                __result = false; return false;
            }
            catch (Exception e) { CoopMod.LogLimited("Whose scene it is: " + e); return true; }
        }

        /// Is this one of the two survivors who are played on this map right now?
        static bool IsHere(SerializableGuid who) => role != Role.None && PlayingTrip && (!watching && !iAmDead && !iAmOut && Same(who, Selected()) || together && puppet != null && !partner.IsEmpty() && Same(who, partner));

        static readonly List<(SetGameObjectConditionallyActive It, ContextData About)> questThings = new List<(SetGameObjectConditionallyActive, ContextData)>();
        static SerializableGuid questFor; static bool againNow;

        /// The other player comes to this map later, or with another survivor: their quest is here from then on.
        static void UpdateQuestThings()
        {
            BringQuestPeople();
            if (!PlayingTrip || !together || partner.IsEmpty()) { questFor = default; return; }
            if (Same(questFor, partner) || puppet == null) return;
            questFor = partner; questThings.RemoveAll(q => q.It == null); againNow = true;
            try
            {
                foreach (var q in questThings.ToArray())
                {
                    var all = Conditions(q.It); bool Yes() { foreach (var x in all) if (!x.Evaluate(q.About)) return false; return true; }
                    bool both = false; try { wholeMap = 1; both = Yes(); } finally { wholeMap = 0; }
                    if (!both || theirQuest.Exists(t => t.At != null && Same(t.Who, partner) && q.It.m_gameObjectsToEnableIfTrue.Any(g => g != null && g.transform.Pointer == t.At.Pointer)) || Yes()) continue;
                    CoopMod.Log.Msg($"{q.It.name}: the quest of the other player's survivor comes to this map now."); q.It.SetEnabledStates(q.About);
                }
            }
            finally { againNow = false; }
        }

        /// Nobody is there twice: the quest's figure can't be seen while that survivor is on this map.
        static void UpdateFigures()
        {
            if (figures.Count == 0 || Time.realtimeSinceStartup < figuresAt) return;
            figuresAt = Time.realtimeSinceStartup + .25f; figures.RemoveAll(f => f.At == null);
            foreach (var f in figures)
            {
                bool hide = IsHere(f.Who) && RealIsNear(f) && !FigureTalks(f); if (hide == f.Hidden) continue;
                f.Looks ??= f.At.GetComponentsInChildren<Renderer>(true);
                foreach (var r in f.Looks) if (r != null) r.forceRenderingOff = hide;
                f.Hidden = hide; CoopMod.Log.Msg($"{f.At.name} of the quest is {(hide ? "hidden, the real one is here" : "shown")}.");
            }
        }

        /// Far away from it nobody sees both, and the other player finds somebody to talk to.
        static bool RealIsNear(Figure f)
        {
            var it = Same(f.Who, partner) ? puppet : Mine; if (it == null || it.m_isDisposed) return false;
            return Mathf.Abs(it.CharacterTransform.position.x - f.Place.x) < (f.Hidden ? 18f : 16f);
        }

        /// The real one can't come to the talk, in a fight or so: then the figure is there for it.
        static bool FigureTalks(Figure f)
        {
            if (scene == null && !sceneShared) { figureTalkSince = 0f; return false; }
            if (figureTalkSince == 0f) figureTalkSince = Time.realtimeSinceStartup;
            var it = Same(f.Who, partner) ? puppet : Mine; var by = Same(f.Who, partner) ? Mine : puppet;
            return Time.realtimeSinceStartup > figureTalkSince + 3f && it != null && by != null && Vector3.Distance(by.CharacterTransform.position, f.Place) < 4f && Vector3.Distance(it.CharacterTransform.position, f.Place) > 2.5f;
        }
        static float figureTalkSince;

        // ---------- the steps ----------

        /// A step can be done by the quest's survivor only, so the PC that plays them says how far it is. With nobody playing them it's the host's.
        static bool StepsAreMine(SerializableGuid who) => !trip ? Time.realtimeSinceStartup < homeTalkUntil && Same(who, Selected()) : role == Role.Guest ? trip && !watching && !iAmOut && Same(who, Selected()) : !(trip && Same(who, guestSurvivor));

        static readonly Dictionary<(ulong, ulong), byte[]> stepsTold = new Dictionary<(ulong, ulong), byte[]>(), stepsHeard = new Dictionary<(ulong, ulong), byte[]>();
        static float stepsAt; static int stepsWorld = -1;
        static float homeTalkUntil; // a quest talk in the shelter, by this PC's player: until then this PC says how far that quest is

        static void UpdateSteps()
        {
            if (link == null || !worldLive || !trip && !AtHomeTogether || Time.realtimeSinceStartup < stepsAt) return;
            stepsAt = Time.realtimeSinceStartup + .4f;
            if (stepsWorld != worldId) { stepsWorld = worldId; stepsTold.Clear(); stepsHeard.Clear(); planKnown.Clear(); planPast.Clear(); }
            UpdatePlans(); var all = game.m_plansManager.m_plansList;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].TryCast<Il2CppDRS.Game.Plans.SurvivorMission>() is not { } e || !e.m_model.StartedPlan) continue;
                var steps = e.m_model.m_objectiveModels.Value; var key = Id2(e.m_definition.Guid); if (steps == null || steps.Count is 0 or > 40) continue;
                if (StepsAreMine(e.m_definition.m_survivorGuid))
                {
                    var now = new byte[21 + steps.Count * 16]; BitConverter.TryWriteBytes(now, worldId); Bytes(e.m_definition.Guid).CopyTo(now, 4); now[20] = (byte)((e.m_model.SuccededPlan ? 1 : 0) | (e.m_model.FailedPlan ? 2 : 0));
                    for (int k = 0; k < steps.Count; k++) Bytes(steps[k].ObjectiveState).CopyTo(now, 21 + k * 16);
                    if (stepsTold.TryGetValue(key, out var was) && was.AsSpan().SequenceEqual(now)) continue;
                    stepsTold[key] = now; stepsHeard.Remove(key); link.Send(Msg.Steps, now); continue;
                }
                if (!stepsHeard.TryGetValue(key, out var heard) || heard.Length != 21 + steps.Count * 16) continue;
                for (int k = 0; k < steps.Count; k++)
                {
                    var to = FromBytes(heard[(21 + k * 16)..(37 + k * 16)]); if (Same(steps[k].ObjectiveState, to)) continue;
                    storyLast = Time.realtimeSinceStartup; CoopMod.Log.Msg($"Step {k + 1} of the other survivor's quest goes on here too."); steps[k].m_objectiveState.Value = to; StepBegins(e.m_definition, e.m_model, steps[k], to, heard[20]);
                }
                if (!trip) stepsHeard.Remove(key); // at home the host's days go on with the quest as well: told once, not held
                if (((heard[20] & 1) != 0) != e.m_model.SuccededPlan || ((heard[20] & 2) != 0) != e.m_model.FailedPlan) CoopMod.LogLimited($"The end of a quest differs: there {heard[20]}, here {e.m_model.SuccededPlan} {e.m_model.FailedPlan}");
            }
        }

        /// What the game does when a step gets this far. Only setting how far it is doesn't do it: a new place on the host's map stayed closed.
        /// What was found out and the numbers have their own way over, music and windows are for the one who plays the quest.
        static void StepBegins(Il2CppDRS.Database.Plans.APlanDefinition d, Il2CppDRS.Model.Plans.APlanModel plan, Il2CppDRS.Model.Plans.Objectives.ObjectiveModel step, SerializableGuid to, byte ended)
        {
            foreach (var ob in d.m_objectives)
            {
                if (ob == null || !plan.TryGetObjectiveModel(ob.Guid, out var m) || m.Pointer != step.Pointer) continue;
                // the plan's end hangs on the way into the last step, not on the step itself: without it this PC never gets the ending
                if (ended != 0 && ob.m_objectiveStateFunctions != null)
                    foreach (var kv in ob.m_objectiveStateFunctions)
                    {
                        if (kv.Value == null) continue;
                        foreach (var way in kv.Value)
                        {
                            if (way?.m_actions == null || !Same(way.m_destinationState, to)) continue;
                            foreach (var x in way.m_actions) if (x != null && TypeName(x) is "CompletePlan" or "FailPlan") Do(x);
                        }
                    }
                if (ob.m_stateEntryActions == null) continue;
                foreach (var kv in ob.m_stateEntryActions)
                {
                    if (!Same(kv.Key, to) || kv.Value == null) continue;
                    foreach (var x in kv.Value) if (x != null) Do(x);
                }
            }
            void Do(Il2CppDRS.Utils.SerializableActions.ASerializableAction x)
            {
                string kind = TypeName(x);
                if (!(kind is "UnlockLocationAction" or "ToggleLootPointGroupAction" || kind == "TryTriggerPlansEpilogue" && (role == Role.Host || trip) || kind == "CompletePlan" && (ended & 1) != 0 && !plan.SuccededPlan || kind == "FailPlan" && (ended & 2) != 0 && !plan.FailedPlan)) return;
                var was = replaying; replaying = true;
                try
                {
                    var ctx = new ContextData(); ctx.Data ??= new Il2CppSystem.Collections.Generic.Dictionary<int, Il2CppSystem.Object>();
                    var all = game.m_plansManager.m_plansList; // "finish the plan" has to be told which one
                    for (int i = 0; i < all.Count; i++) if (all[i].Model.Pointer == plan.Pointer) ctx.Data[ContextDataKeys.Plan] = all[i].Cast<Il2CppSystem.Object>();
                    x.Run(ctx); CoopMod.Log.Msg($"The step also does: {x.name}.");
                }
                catch (Exception ex) { CoopMod.LogLimited($"What a step does ({kind}): " + ex); }
                finally { replaying = was; }
            }
        }

        // ---------- the steps of an escape plan ----------

        // Both players can bring a plan further, so there is no one PC that says how far it is. Each one tells its own steps, "from here to there". When both did something else, the host's counts.
        static readonly Dictionary<(ulong, ulong), SerializableGuid[]> planKnown = new Dictionary<(ulong, ulong), SerializableGuid[]>();
        static readonly Dictionary<(ulong, ulong, int), List<(SerializableGuid State, float At)>> planPast = new Dictionary<(ulong, ulong, int), List<(SerializableGuid State, float At)>>();

        static void UpdatePlans()
        {
            var all = game.m_plansManager.m_plansList;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].TryCast<Il2CppDRS.Game.Plans.EscapePlan>() is not { } e || !e.m_model.StartedPlan) continue;
                var steps = e.m_model.m_objectiveModels.Value; var key = Id2(e.m_definition.Guid); if (steps == null || steps.Count is 0 or > 200) continue;
                if (!planKnown.TryGetValue(key, out var known) || known.Length != steps.Count) { planKnown[key] = known = new SerializableGuid[steps.Count]; for (int k = 0; k < known.Length; k++) known[k] = steps[k].ObjectiveState; continue; }
                for (int k = 0; k < known.Length; k++)
                {
                    var now = steps[k].ObjectiveState; if (Same(now, known[k])) continue;
                    if (role == Role.Host || trip && !watching && !iAmOut || Time.realtimeSinceStartup < homeTalkUntil) TellPlan(e, k, known[k], now); // at home the days are the host's
                    if (!planPast.TryGetValue((key.Item1, key.Item2, k), out var past)) planPast[(key.Item1, key.Item2, k)] = past = new List<(SerializableGuid State, float At)>();
                    past.Add((known[k], Time.realtimeSinceStartup)); known[k] = now;
                }
            }
        }

        static void TellPlan(Il2CppDRS.Game.Plans.EscapePlan e, int k, SerializableGuid from, SerializableGuid to)
        {
            var b = new byte[54]; BitConverter.TryWriteBytes(b, worldId); Bytes(e.m_definition.Guid).CopyTo(b, 4); b[20] = (byte)k; Bytes(from).CopyTo(b, 21); Bytes(to).CopyTo(b, 37);
            b[53] = (byte)((e.m_model.SuccededPlan ? 1 : 0) | (e.m_model.FailedPlan ? 2 : 0)); link.Send(Msg.PlanStep, b);
        }

        static void HearPlan(byte[] b)
        {
            if (b.Length != 54) throw new InvalidDataException("bad plan step");
            if (!worldLive || BitConverter.ToInt32(b, 0) != worldId) return;
            var plan = FromBytes(b[4..20]); int k = b[20]; var from = FromBytes(b[21..37]); var to = FromBytes(b[37..53]); var all = game.m_plansManager.m_plansList;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].TryCast<Il2CppDRS.Game.Plans.EscapePlan>() is not { } e || !Same(e.m_definition.Guid, plan)) continue;
                if (!e.m_model.StartedPlan) { game.m_plansManager.DRS_Game_Plans_IPlanStarter_StartPlan(plan, false); CoopMod.Log.Msg($"{e.m_definition.name} begins here too."); }
                var steps = e.m_model.m_objectiveModels.Value; if (steps == null || k >= steps.Count) return;
                var key = Id2(plan); var now = steps[k].ObjectiveState; if (Same(now, to)) return;
                if (!Same(now, from))
                {
                    if (role == Role.Host) { TellPlan(e, k, to, now); return; }
                    if (planPast.TryGetValue((key.Item1, key.Item2, k), out var past) && past.Exists(q => Same(q.State, to) && Time.realtimeSinceStartup - q.At < 3f)) return; // this PC is further already
                }
                storyLast = Time.realtimeSinceStartup; try { steps[k].m_objectiveState.Value = to; } catch (Exception x) { CoopMod.LogLimited("A listener of the plan's step: " + x.Message); } if (planKnown.TryGetValue(key, out var known) && k < known.Length) known[k] = to;
                CoopMod.Log.Msg($"Step {k + 1} of {e.m_definition.name} goes on here too."); StepBegins(e.m_definition, e.m_model, steps[k], to, b[53]); return;
            }
        }

        static void HearSteps(byte[] b)
        {
            if (b.Length < 37 || b.Length > 21 + 40 * 16 || (b.Length - 21) % 16 != 0) throw new InvalidDataException("bad steps");
            if (!worldLive || !trip && !AtHomeTogether || BitConverter.ToInt32(b, 0) != worldId) return;
            if (stepsWorld != worldId) { stepsWorld = worldId; stepsTold.Clear(); stepsHeard.Clear(); planKnown.Clear(); planPast.Clear(); }
            stepsHeard[Id2(FromBytes(b[4..20]))] = b; stepsAt = 0f;
        }

        static List<Il2CppDRS.Utils.SerializableConditions.ASerializableCondition> Conditions(SetGameObjectConditionallyActive v)
        {
            var o = new List<Il2CppDRS.Utils.SerializableConditions.ASerializableCondition>();
            for (int i = 0; v.m_enableConditions != null && i < v.m_enableConditions.Count; i++) if (v.m_enableConditions[i] != null) o.Add(v.m_enableConditions[i]);
            return o;
        }

        static string KeysOf(ContextData c)
        {
            if (c?.Data == null) return "none";
            var o = new List<string>(); foreach (var k in c.Data) o.Add(ContextDataKeys.GetKeyName(k.Key) + ":" + (k.Value == null ? "-" : k.Value.GetIl2CppType().Name)); return string.Join(",", o);
        }
    }
}
