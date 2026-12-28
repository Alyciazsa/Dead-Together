using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using Il2CppDRS.Database.Dialogue.NpcInteraction;
using Il2CppDRS.Game.Actions.Character;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.States;
using Il2CppDRS.Game.Input;
using Il2CppDRS.Game;
using Il2CppDRS.Game.AI;
using Il2CppDRS.Game.Dialogue;
using Il2CppDRS.Game.Dialogue.NpcInteraction;
using Il2CppDRS.Presentation.UI.Screens.NpcInteraction;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Utils;
using Il2CppDRS.Utils.ContextData;
using ITDCoop.Net;
using HarmonyLib;
using UnityEngine.Events;
using Il2CppDRS.Game.Environment;
using Il2CppDRS.Game.Environment.CharacterTrigger;
using Il2CppDRS.Game.Environment.PlayerTrigger;
using Il2CppDRS.Game.NpcSpawning;
using Il2CppDRS.Game.Public.CharacterTriggerVolumeEvents;
using Il2CppDRS.Model.Location.NpcSpawning;
using Il2CppDRS.Model.NPC;
using Stance = Il2CppDRS.Game.Character.States.MotorControls.CharacterStance;

namespace ITDCoop
{
    /// <summary>
    /// A scene of a survivor's quest: somebody has to be talked to. Whoever plays the quest's survivor talks and decides. The other
    /// player, when near, sees the same window with the same lines, can't move for as long, and stands one character's width behind.
    /// </summary>
    static unsafe partial class Online
    {
        const float SceneBehind = 0.9f;

        sealed class Scene
        {
            public SerializableGuid Talk; public readonly Queue<(SerializableGuid At, SerializableGuid Next, SerializableGuid Option)> Steps = new Queue<(SerializableGuid, SerializableGuid, SerializableGuid)>();
            public float Began, NextClick, OverAt; public bool Over; public SerializableGuid Passed; // a line that went on by itself, before the message about it came
        }

        static Scene scene;                  // what the other player's survivor goes through, and mine with them
        static float sceneStays, sceneNextStop; static bool sceneShared, sceneStarts, sceneClicks, placesMe; static SerializableGuid sceneTalk; static NpcInteractionScreen sceneScreen;
        static AiCharacterInputProvider heldProvider; static CharacterInputsRef heldInputs; static CharacterRoot heldRoot; static readonly Walk heldWalk = new Walk { Quiet = true, Patience = 20f };

        static void PatchScenes(HarmonyLib.Harmony h)
        {
            Patch(h, typeof(NpcInteractionScreen), nameof(NpcInteractionScreen.ContinueClicked), nameof(OnlyTalker));
            Patch(h, typeof(NpcInteractionScreen), nameof(NpcInteractionScreen.SkipClicked), nameof(OnlyTalker));
            Patch(h, typeof(NpcInteractionScreen), nameof(NpcInteractionScreen.PickDialogueOption), nameof(OnlyTalker));
            Patch(h, typeof(NpcInteractionScreen), nameof(NpcInteractionScreen.GetActorPresentation), nameof(WhoTalksPrefix));
            Patch(h, typeof(NpcInteractionScreen), nameof(NpcInteractionScreen.GetPortraitType), nameof(WhoTalksPrefix));
            h.Patch(Target(typeof(DialogueStep), nameof(DialogueStep.SetNextElement)), postfix: Hook(nameof(SceneLinePostfix)));
            Patch(h, typeof(DialogueStep), "DRS_Graph_GraphRunners_IGraphStepResult_DRS_Database_Dialogue_NpcInteraction_DialogueNode__PostSelectionProcess", nameof(SceneActsPrefix));
            h.Patch(Target(typeof(DialogueStep), "DRS_Graph_GraphRunners_IGraphStepResult_DRS_Database_Dialogue_NpcInteraction_DialogueNode__GetNextElement"), postfix: Hook(nameof(SceneNextPostfix)));
            h.Patch(Target(typeof(TeleportPlayerToPositionAction), nameof(TeleportPlayerToPositionAction.RunInternal)), Hook(nameof(PlacesPrefix)), Hook(nameof(PlacesPostfix)));
            Patch(h, typeof(MotorControls), nameof(MotorControls.RequestTeleport), nameof(PlacePrefix));
            h.Patch(HarmonyLib.AccessTools.DeclaredMethod(typeof(Il2CppPikPok.TreeFlowManager.FlowManager), "Trigger", new[] { typeof(string), typeof(bool), typeof(string) }) ?? throw new MissingMethodException("FlowManager.Trigger"), Hook(nameof(TalkPausePrefix)));
        }

        /// The game's own pause menu does not lead back to a talk: its window is gone while the talk goes on unseen, and the other player keeps looking at it.
        static float newcomerAt = -9f; // when the card of a newcomer closed

        static bool TalkPausePrefix(string __0, ref bool __result)
        {
            if (FlowState() == "RecruitmentProfile") newcomerAt = Time.unscaledTime;
            if (__0 != "Pause" || link == null || FlowState() != "NPCInteraction") return true;
            CoopMod.Log.Msg("No pause menu in the middle of a talk."); __result = false; return false;
        }

        static void ResetScene() { EndScene("co-op or the trip ended"); PlayAgain(); ResetCams(); sceneShared = storyOn = false; questUntil = 0f; storyLasts.Clear(); camerasWere.Clear(); }

        static bool OnlyTalker() => scene == null || sceneClicks;

        // ---------- the one who talks ----------

        /// A quest of the survivor who talks is open, and it isn't a trader or somebody who wants to join.
        static bool IsQuestTalk(SerializableGuid talk)
        {
            var me = Selected(); bool quest = false;
            foreach (var x in game.m_plansManager.m_plansList)
                if (x.TryCast<Il2CppDRS.Game.Plans.SurvivorMission>() is { } e && Same(e.m_definition.m_survivorGuid, me) && e.m_model.StartedPlan && !e.m_model.SuccededPlan && !e.m_model.FailedPlan) quest = true;
            if (!game.m_conversationManager.m_conversationDatabase.TryGetDefinitionForId(talk, out var graph) || graph == null) return false;
            if (!quest && !IsPlanTalk(graph.name)) return false;
            foreach (var node in graph.m_allElements)
                if (node?.m_actions != null) foreach (var a in node.m_actions) if (a != null && TypeName(a) is "TriggerTraderFlow" or "TriggerSurvivorRecruitmentAction") return false;
            return true;
        }

        /// The talk is named like the steps of an escape plan that runs (Objective_HoD_05_Route_03 and HoD_05_Route_03...). Anybody can lead such a plan, so it doesn't matter who talks.
        static bool IsPlanTalk(string talk)
        {
            if (string.IsNullOrEmpty(talk)) return false;
            foreach (var x in game.m_plansManager.m_plansList)
            {
                if (x.TryCast<Il2CppDRS.Game.Plans.EscapePlan>() is not { } e || !e.m_model.StartedPlan || e.m_model.SuccededPlan || e.m_model.FailedPlan || e.m_definition.m_objectives.Count == 0) continue;
                var word = e.m_definition.m_objectives[0].name.Split('_'); if (word.Length > 1 && Array.IndexOf(talk.Split('_'), word[1]) >= 0) return true;
            }
            return false;
        }

        static void SceneBegins(SerializableGuid talk)
        {
            sceneShared = false;
            if (!trip || !together || link == null || partnerOut || !IsQuestTalk(talk)) return;
            sceneShared = true; sceneTalk = talk; TellScene(1, talk, default, default, default);
            CoopMod.Log.Msg("A scene of the own quest or the plan begins, the other player sees it too.");
        }

        static void TellScene(byte kind, SerializableGuid talk, SerializableGuid at, SerializableGuid next, SerializableGuid option)
        {
            var b = new byte[69]; BitConverter.TryWriteBytes(b, worldId); b[4] = kind;
            Bytes(talk).CopyTo(b, 5); Bytes(at).CopyTo(b, 21); Bytes(next).CopyTo(b, 37); Bytes(option).CopyTo(b, 53);
            link.Send(Msg.Watched, b);
        }

        static DialogueNode sceneAt; static bool sceneAtNew, sceneMayEnd; static SerializableGuid sceneLast;

        static void SceneLinePostfix(DialogueNode __0)
        {
            if (scene == null && !sceneShared) return;
            sceneAt = __0; sceneAtNew = true; sceneMayEnd = false;
            Note("line", __0, null);
        }

        /// The copy of the talk changes nothing by itself: that comes with the messages about the real one.
        static bool Closing => scene == null && sceneStays != 0f && talkIs.IsEmpty();

        static void SceneActsPrefix(DialogueStep __instance)
        {
            if (Closing) { __instance.m_actions = null; return; }
            if (scene == null && !sceneShared) return;
            Note("acts", sceneAt, __instance.m_link?.m_nextNode);
            if (scene != null) __instance.m_actions = null;
        }

        static void SceneNextPostfix(DialogueStep __instance, ref DialogueNode __result)
        {
            if (Closing) { __result = null; return; }
            if (scene == null && !sceneShared) return;
            try
            {
                Note("next", sceneAt, __result);
                if (scene != null) { FollowStep(ref __result); return; }
                if (!sceneAtNew || sceneAt == null) return;
                var window = TalkWindow(); var option = window == null ? default : window.m_pickedOption;
                // The game can ask before it knows the next line, and ask again for the same line. Only when the talk is really over this was the last one.
                if (__result == null) { sceneMayEnd = true; sceneLast = option; return; }
                sceneAtNew = sceneMayEnd = false;
                TellScene(2, sceneTalk, sceneAt.Guid, __result.Guid, option);
            }
            catch (Exception e) { CoopMod.LogLimited("A step of a scene: " + e); }
        }

        [System.Diagnostics.Conditional("TESTMODE")]
        static void Note(string what, DialogueNode at, DialogueNode next) => CoopMod.Log.Msg($"SCENESTEP {(scene != null ? "watch" : "talk")} {what} at={(at == null ? "-" : at.name)} next={(next == null ? "-" : next.name)} waiting={scene?.Steps.Count}");

        /// The name and the picture are the ones of the quest's survivor, not of the one who only watches.
        static void WhoTalksPrefix(NpcInteractionScreen __instance) { if (scene != null && !partner.IsEmpty()) __instance.m_currentSurvivorGuid = partner; }

        static NpcInteractionScreen TalkWindow()
        {
            if (sceneScreen == null) sceneScreen = Find<NpcInteractionScreen>();
            return sceneScreen;
        }

        // ---------- the one who comes along ----------

        static void HearWatched(byte[] b)
        {
            if (b.Length != 69 || b[4] is < 1 or > 3) throw new InvalidDataException("bad scene");
            if (!worldLive || !PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var talk = FromBytes(b[5..21]);
            if (b[4] == 1) { BeginScene(talk); return; }
            if (scene == null || !Same(scene.Talk, talk)) return;
            if (b[4] == 2) scene.Steps.Enqueue((FromBytes(b[21..37]), FromBytes(b[37..53]), FromBytes(b[53..69])));
            else { scene.Over = true; scene.OverAt = Time.realtimeSinceStartup; }
        }

        /// Somebody fights with one of the two, or is about to.
        static bool InDanger(CharacterRoot me)
        {
            FindNpcs(); if (StruckNow(me) || StruckNow(puppet)) return true;
            Vector3 at = me.CharacterTransform.position, other = puppet == null ? at : puppet.CharacterTransform.position;
            foreach (var n in npcs.Values)
            {
                if (n.Ai == null || n.Root == null || n.Root.m_isDisposed || (n.Root.m_model?.IsDead ?? true)) continue;
                var its = n.Root.CharacterTransform.position; if (Vector3.Distance(its, at) > 9f && Vector3.Distance(its, other) > 9f) continue;
                if (n.Ai.m_alertnessSystem?.CurrentAlertnessType is { } type && type.name.IndexOf("Combat", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (DoesNow(n.Root) is { } does && (does.StartsWith("Melee") || does.StartsWith("Grab"))) return true;
            }
            return false;
        }

        static bool StruckNow(CharacterRoot r) => r != null && !r.m_isDisposed && DoesNow(r).StartsWith("HitReaction");
        static string DoesNow(CharacterRoot r) => r.m_stateMachine?.m_activeLeafState is { } leaf ? ClassName(leaf.Pointer) : "";

        static string WhyNoScene()
        {
            var me = Mine; if (me == null || me.m_isDisposed || puppet == null || !together) return "not on the same map";
            if (watching || iAmDead || iAmOut || myFall != null) return "not on their feet";
            if (IsHeld(me)) return "in a grab or a fight";
            if (InDanger(me)) return "in a fight";
            var talks = game.m_conversationManager.Cast<IConversationPlayer>(); if (talks.IsConversationInProgress) return "in a talk";
            string at = FlowState(); return at == "ScavengeHud" ? null : "in a window: " + at;
        }

        /// The pictures and texts of an ending: no co-op lines over them.
        internal static bool Ending => FlowState().Contains("Epilogue");

        static string FlowState() => Il2CppPikPok.TreeFlowManager.FlowManager.Instance?.ActiveState?.name ?? "";

        static void BeginScene(SerializableGuid talk)
        {
            EndScene("the next one begins");
            if (WhyNoScene() is { } why) { CoopMod.Log.Msg("The other player's scene is not shown here: " + why); if (together) CoopMod.Say($"{Them} is talking to somebody."); return; }
            var ctx = new ContextData(); ctx.Data ??= new Il2CppSystem.Collections.Generic.Dictionary<int, Il2CppSystem.Object>();
            if (!talkScene.TryGetValue(Id2(talk), out var refs) || refs == null || refs.Length == 0) refs = AllOfScene();
            ctx.Data[ContextDataKeys.ExposedReferencesContexts] = refs.Cast<Il2CppSystem.Object>(); ctx.Data[ContextDataKeys.CharacterRoot] = puppet;
            scene = new Scene { Talk = talk, Began = Time.realtimeSinceStartup }; storyOn = true; storyLast = Time.realtimeSinceStartup; sceneStarts = true;
            try { if (!game.m_conversationManager.Cast<IConversationPlayer>().StartConversation(talk, ctx, null, default, false)) { scene = null; CoopMod.Log.Warning("The scene could not be shown."); return; } }
            catch (Exception e) { scene = null; CoopMod.LogLimited("Showing a scene: " + e); return; }
            finally { sceneStarts = false; }
            guideRight = FacesRight(puppet); guideLook = 0f; if (!InDanger(Mine)) guideDanger = -99f; ComeAlong();
            CoopMod.Say($"{Them} talks and chooses, you are watching.");
            CoopMod.Log.Msg("The other player's scene begins here too.");
        }

        /// The copy of the talk goes where the real one went.
        static void FollowStep(ref DialogueNode next)
        {
            if (sceneAt == null || !sceneAtNew) return;
            while (scene.Steps.Count > 0)
            {
                var s = scene.Steps.Dequeue();
                if (!Same(s.At, sceneAt.Guid)) continue;
                sceneAtNew = false; scene.Passed = default;
                if (s.Next.IsEmpty()) next = null;
                else if (next != null && Same(next.Guid, s.Next)) { }
                else if (game.m_conversationManager.m_conversationDatabase.TryGetDefinitionForId(scene.Talk, out var graph) && graph.TryGetElementForGuid(s.Next, out var to)) next = to;
                return;
            }
            if (next != null) scene.Passed = sceneAt.Guid;
        }

        static void UpdateScene()
        {
            if (sceneShared && (link == null || !StillTalking())) { sceneShared = false; if (link != null) { if (sceneMayEnd && sceneAtNew && sceneAt != null) TellScene(2, sceneTalk, sceneAt.Guid, default, sceneLast); TellScene(3, sceneTalk, default, default, default); } sceneMayEnd = false; }
            if (scene == null)
            {
                if (sceneStays == 0f) return; // the window of a scene that ended early may still open
                if (!talkIs.IsEmpty()) { sceneStays = 0f; return; }
                if (game.m_conversationManager.Cast<IConversationPlayer>() is not { IsConversationInProgress: true } left) { if (Time.realtimeSinceStartup > sceneStays) sceneStays = 0f; return; }
                sceneStays = Mathf.Max(sceneStays, Time.realtimeSinceStartup + 1f);
                if (Time.realtimeSinceStartup < sceneNextStop) return; sceneNextStop = Time.realtimeSinceStartup + .3f;
                if (TalkWindow() is { } w && w != null && w.gameObject.activeInHierarchy) { sceneClicks = true; try { w.m_continueClicked = true; if (w.m_options != null) foreach (var o in w.m_options) if (o != null && o.gameObject.activeInHierarchy && o.GetComponentInChildren(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.UI.Button>())?.TryCast<UnityEngine.UI.Button>() is { } b) { b.onClick.Invoke(); break; } } finally { sceneClicks = false; } }
                else left.StopConversation(true);
                return;
            }
            float now = Time.realtimeSinceStartup; var talks = game.m_conversationManager.Cast<IConversationPlayer>(); var window = TalkWindow();
            if (link == null || !together || puppet == null || !PlayingTrip) { EndScene("the other player is gone"); return; }
            if (!talks.IsConversationInProgress && now - scene.Began > 1f && (scene.Over || now - scene.Began > 3f)) { EndScene(null); return; }
            if (scene.Over && (scene.Steps.Count == 0 || now - scene.OverAt > 3f)) { EndScene("it is over there"); return; }
            if (window != null)
            {
                if (window.m_pressToContinueButton is { } c && c != null && c.activeSelf) c.SetActive(false);
                if (window.m_pressToSkipButton is { } k && k != null && k.activeSelf) k.SetActive(false);
                // The message about a line that is over here already: left in front, the answer behind it never came to its turn.
                while (scene.Steps.Count > 0 && !scene.Passed.IsEmpty() && sceneAt != null && Same(scene.Steps.Peek().At, scene.Passed) && !Same(sceneAt.Guid, scene.Passed)) { scene.Steps.Dequeue(); scene.Passed = default; }
                if (scene.Steps.Count > 0 && now > scene.NextClick) // more than 2 wait: the other one skips the whole talk
                {
                    scene.NextClick = scene.Steps.Count > 2 ? 0f : now + .1f; var s = scene.Steps.Peek(); sceneClicks = true;
                    try { window.m_continueClicked = true; if (!s.Option.IsEmpty() && AnyOption(window)) window.PickDialogueOption(s.Option); } finally { sceneClicks = false; }
                }
            }
            if (heldRoot == null || heldRoot.m_isDisposed || IsHeld(heldRoot) || iAmDead || iAmOut || myFall != null || InDanger(heldRoot)) { guideDanger = now; EndScene("something attacks"); return; }
        }

        static bool AnyOption(NpcInteractionScreen w)
        {
            if (w.m_options != null) foreach (var o in w.m_options) if (o != null && o.gameObject.activeInHierarchy) return true;
            return false;
        }

        static void EndScene(string why)
        {
            if (scene == null) return; scene = null;
            try { var talks = game?.m_conversationManager?.Cast<IConversationPlayer>(); if (why != null && talks != null && talks.IsConversationInProgress) { talks.StopConversation(false); sceneStays = Time.realtimeSinceStartup + 6f; sceneNextStop = Time.realtimeSinceStartup + .4f; } }
            catch (Exception e) { CoopMod.LogLimited("Ending a scene: " + e); }
            storyLast = Time.realtimeSinceStartup;
            CoopMod.Log.Msg("The other player's scene is over here" + (why == null ? "." : ": " + why));
        }

        // ---------- coming along ----------
        // While the quest's survivor goes through their story, the other player's one follows them by itself and that player watches.
        // It begins with the first scene on a map. They play again at once with a fight or an enemy near them, until the next scene begins,
        // and when the quest has nothing more to do on this map, or doesn't go on for a while.

        const float GuideCalm = 4f, GuideEnemy = 8f;
        static float questUntil, guideDanger = -99f, guideLook, guideAsk, guideSince; static bool guideRight, guided; static Vector3 guidePlace, guideWas, guideStop; static float guideMoved; static bool guideStays;

        /// Something of the quest starts at a place where its survivor is.
        static void QuestMoment(ACharacterTriggerVolume v)
        {
            float lasts = StoryLasts(v); storyLast = Time.realtimeSinceStartup; if (lasts <= 0f || !QuestIsHere() && Time.realtimeSinceStartup > questHereLast + 3f) return; storyOn = true; // when the quest is done here, what is left is only for show
            questUntil = Mathf.Max(questUntil, Time.realtimeSinceStartup + lasts); CoopMod.Log.Msg($"A moment of the other survivor's story: {v.name}, {lasts:0.0} s.");
        }

        static readonly Dictionary<IntPtr, float> storyLasts = new Dictionary<IntPtr, float>();

        /// How long there is something to see at this place, 0 when only a line is said or something is opened there: nobody has to watch that.
        static float StoryLasts(ACharacterTriggerVolume v)
        {
            if (storyLasts.TryGetValue(v.Pointer, out float known)) return known;
            float most = 0f; var seen = new List<string>();
            if (v.TryCast<EmotingVolume>() != null) most = 9f;
            void Event(UnityEventBase e)
            {
                for (int i = 0; e != null && i < e.GetPersistentEventCount(); i++)
                {
                    var to = e.GetPersistentTarget(i); if (to == null) continue; string kind = to.GetIl2CppType().Name; seen.Add($"{kind}.{e.GetPersistentMethodName(i)}:{to.name}");
                    var film = to.TryCast<UnityEngine.Playables.PlayableDirector>() ?? (to.TryCast<GameObject>() ?? to.TryCast<Component>()?.gameObject)?.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.Playables.PlayableDirector>())?.TryCast<UnityEngine.Playables.PlayableDirector>();
                    if (film != null) most = Mathf.Max(most, Mathf.Clamp((float)film.duration + 1f, 4f, 30f));
                    else if (System.Text.RegularExpressions.Regex.IsMatch(kind + to.name, "flashback|distortion|timeline|cutscene", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) most = Mathf.Max(most, 8f);
                }
            }
            void Act(Il2CppDRS.Utils.SerializableActions.ASerializableAction a)
            {
                if (a == null) return; string kind = TypeName(a); seen.Add(kind);
                if (System.Text.RegularExpressions.Regex.IsMatch(kind, "timeline|emote|teleport|conversation|cutscene", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) most = Mathf.Max(most, 8f);
            }
            void Any(Il2CppSystem.Object e)
            {
                if (e == null) return;
                if (e.TryCast<CharacterTriggerVolumeUnityEvent>() is { } u) Event(u.OnVolumeEntered);
                else if (e.TryCast<TriggerVolumeAction>() is { } a) Act(a.m_entryAction);
                else if (e.TryCast<CharacterTriggerConditionalEvent>() is { } c) { for (int i = 0; c.m_entryEvents != null && i < c.m_entryEvents.Count; i++) Event(c.m_entryEvents[i].m_event); }
                else seen.Add(e.GetIl2CppType().Name);
            }
            for (int i = 0; v.m_triggerEvents != null && i < v.m_triggerEvents.Count; i++) Any(v.m_triggerEvents[i]?.Cast<Il2CppSystem.Object>());
            return storyLasts[v.Pointer] = most;
        }

        // The cameras of a talk or a scene are for who watches it too. They are put back as they were when that player plays again.
        static readonly Dictionary<IntPtr, (GameObject It, bool Was)> camerasWere = new Dictionary<IntPtr, (GameObject, bool)>();

        static void CameraForWatcher(UnityEngine.Object o)
        {
            var g = o.TryCast<GameObject>() ?? o.TryCast<Component>()?.gameObject;
            if (g != null && !camerasWere.ContainsKey(g.Pointer)) camerasWere[g.Pointer] = (g, g.activeSelf);
        }

        static void CamerasBack()
        {
            foreach (var c in camerasWere.Values) if (c.It != null && c.It.activeSelf != c.Was) c.It.SetActive(c.Was);
            camerasWere.Clear();
        }

        static bool storyOn; static float storyLast;
        static bool StoryGoesOn => scene != null || Time.realtimeSinceStartup < questUntil || storyOn && Time.realtimeSinceStartup < storyLast + 60f && QuestIsHere();

        static bool questHere; static float questHereAt, questHereLast = -99f;

        /// The quest of the other player's survivor has a step on this map that isn't done.
        static bool QuestIsHere()
        {
            if (Time.realtimeSinceStartup < questHereAt) return questHere;
            questHereAt = Time.realtimeSinceStartup + .5f; questHere = false;
            foreach (var x in game.m_plansManager.m_plansList)
            {
                if (x.TryCast<Il2CppDRS.Game.Plans.SurvivorMission>() is not { } e || !Same(e.m_definition.m_survivorGuid, partner) || !e.m_model.StartedPlan || e.m_model.SuccededPlan || e.m_model.FailedPlan) continue;
                foreach (var step in e.m_definition.m_objectives)
                    if (Same(step.m_objectiveLocation, here) && e.m_model.TryGetObjectiveModel(step.Guid, out var m) && Hex(m.ObjectiveState) is "C8EBAD71" or "771E9A9E") questHere = true; // not begun, begun
            }
            if (questHere) questHereLast = Time.realtimeSinceStartup;
            return questHere;
        }

        static readonly HashSet<(ulong, ulong)> storyPeople = new HashSet<(ulong, ulong)>(); static int storyWorld = -1; static float storyAt;

        /// Who can be talked to or has a part in the game's story is no danger as long as they don't fight.
        static void FindStoryPeople()
        {
            if (storyWorld == worldId && Time.realtimeSinceStartup < storyAt) return;
            storyWorld = worldId; storyAt = Time.realtimeSinceStartup + 5f; storyPeople.Clear();
            var all = here.IsEmpty() ? null : ModelOf(here)?.m_npcSpawnLayoutModel; if (all == null) return;
            void Add(Il2CppDRS.Model.Location.NpcSpawning.NpcSpawnModel x) { if (x != null && (x.m_enableConversation || x.m_isGlobalNpc)) storyPeople.Add(Id2(x.m_npcGuid)); }
            if (all.m_npcsToSpawn != null) foreach (var x in all.m_npcsToSpawn) Add(x);
            if (all.m_triggeredSpawnGroups != null) foreach (var g in all.m_triggeredSpawnGroups) if (g?.m_npcSpawns != null) foreach (var x in g.m_npcSpawns) Add(x);
        }

        static bool EnemyNear(CharacterRoot me)
        {
            if (InDanger(me)) return true; if (scene != null) return false; // who is talked to is not a danger
            Vector3 at = me.CharacterTransform.position + Vector3.up, other = puppet.CharacterTransform.position + Vector3.up;
            FindStoryPeople();
            foreach (var n in npcs.Values)
            {
                if (storyPeople.Contains(Id2(n.Full))) continue;
                if (n.Root == null || n.Root.m_isDisposed || n.Root.m_model?.TryCast<Il2CppDRS.Model.NPC.NpcModel>() is not { m_isHuman: false } it || it.IsDead) continue;
                var its = n.Root.CharacterTransform.position + Vector3.up;
                foreach (var from in new[] { at, other }) if (Mathf.Abs(its.y - from.y) < 1.5f && Vector3.Distance(its, from) < GuideEnemy && !Physics.Linecast(from, its, 1 << 0, QueryTriggerInteraction.Ignore)) return true;
            }
            return false;
        }

        static void UpdateGuide()
        {
            float now = Time.realtimeSinceStartup; var me = Mine;
            bool can = link != null && PlayingTrip && together && !watching && !iAmDead && !iAmOut && myFall == null && me != null && !me.m_isDisposed && puppet != null && !puppet.m_isDisposed && theirFall == null;
            if (guided && heldRoot != null && (me == null || heldRoot.Pointer != me.Pointer)) can = false;
            if (can && StoryGoesOn && now > guideAsk) { guideAsk = now + .2f; if (IsHeld(me) || EnemyNear(me)) { guideDanger = now; storyOn = false; questUntil = 0f; } }
            if (!can) { storyOn = false; questUntil = 0f; }
            bool danger = now - guideDanger < GuideCalm;
            bool want = can && StoryGoesOn && !danger;
            if (want && !guided) { if (scene == null && FlowState() != "ScavengeHud") return; ComeAlong(); if (scene == null) CoopMod.Say($"This is the story of {NameOf(partner)}. {NameOf(Selected())} comes along, you are watching."); }
            else if (!want && guided) { PlayAgain(); if (can) CoopMod.Say(danger ? "Danger! You play again." : "You play again."); }
            if (guided) WalkBehind();
        }

        static void ComeAlong()
        {
            if (guided) return;
            HoldMe(); if (heldRoot == null) return;
            guided = true; guideStays = false; guideSince = guideMoved = Time.realtimeSinceStartup; guideLook = 0f; Follow(puppet); CoopMod.Log.Msg("The own survivor comes along with the other one.");
        }

        static void PlayAgain()
        {
            if (!guided) return; guided = false; var me = heldRoot; LetMeGo(); CamerasBack(); CamsOff();
            if (me != null && !me.m_isDisposed && !watching && !iAmOut) Follow(me); CoopMod.Log.Msg($"The own survivor is played again after {Time.realtimeSinceStartup - guideSince:0.0} s.");
        }


        static void HoldMe()
        {
            var me = Mine; if (me == null || heldRoot != null) return;
            heldInputs = new CharacterInputsRef(); heldProvider = new AiCharacterInputProvider(); heldProvider.Initialize(heldInputs);
            me.SetInputProvider(heldProvider.Cast<ICharacterInputProvider>()); heldRoot = me; heldWalk.Restart();
        }

        static void LetMeGo()
        {
            var me = heldRoot; heldRoot = null; if (me == null) return;
            try { if (!me.m_isDisposed && Pcm != null) Pcm.SetCharacterPlayerInputDriven(me); } catch (Exception e) { CoopMod.LogLimited("Letting the own survivor go: " + e); }
            heldInputs = null; heldProvider = null;
        }

        /// One character's width behind the other survivor, or in front of the wall that is there.
        static Vector3 Behind(Vector3 at, bool right)
        {
            float back = right ? -1f : 1f, free = SceneBehind;
            foreach (var hit in Physics.RaycastAll(at + Vector3.up, new Vector3(back, 0f, 0f), SceneBehind + .35f, ~0, QueryTriggerInteraction.Ignore))
                if (hit.collider != null && hit.collider.GetComponentInParent(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppKinematicCharacterController.KinematicCharacterMotor>()) == null) free = Mathf.Min(free, hit.distance - .35f);
            return at + new Vector3(back * Mathf.Max(free, 0f), 0f, 0f);
        }

        static void WalkBehind()
        {
            var me = heldRoot; float now = Time.realtimeSinceStartup; float axis = 0f; uint bits = 0; bool climbs = IsTraversing(puppet);
            Vector3 it = puppet.CharacterTransform.position, my = me.CharacterTransform.position;
            if (now > guideLook)
            {
                guideLook = now + .15f;
                if (scene != null && figures.Find(f => f.At != null && Same(f.Who, Selected()) && Vector3.Distance(f.Place, it) < 4f) is { } role_) // the talk is with this survivor
                { guidePlace = new Vector3(role_.Place.x, it.y, 0f); guideRight = it.x > guidePlace.x; }
                else
                {
                    if (scene == null && Mathf.Abs(it.x - my.x) > .4f) guideRight = it.x > my.x; // stays on the side where it is
                    guidePlace = climbs || Mathf.Abs(it.y - my.y) > .6f ? it : Behind(it, guideRight);
                }
                // Something is in the way of the last step to that place: stays here, or the survivor turns to the place and back without an end.
                if (Mathf.Abs(my.x - guideWas.x) > .12f || climbs || Mathf.Abs(it.y - my.y) > .6f) { guideWas = my; guideMoved = now; }
                if (guideStays && (climbs || Vector3.Distance(guideStop, guidePlace) > .3f)) { guideStays = false; guideWas = my; guideMoved = now; }
                if (!guideStays && now - guideMoved > .7f && Vector3.Distance(my, guidePlace) < 1.6f && Mathf.Abs(it.y - my.y) <= .6f) { guideStays = true; guideStop = guidePlace; }
                if (guideStays) { guidePlace = new Vector3(my.x, guidePlace.y, my.z); guideRight = it.x > my.x; }
            }
            Crouch(me, StanceOf(puppet) == Stance.Sneaking);
            heldWalk.CatchUp(me, guidePlace, climbs, guideRight, false, ref axis, ref bits);
            WriteInputs((byte*)heldInputs.Pointer + 0x10, axis, bits, 0f, 0f);
        }

        // A scene puts the player's survivor somewhere. On the other PC their player's one is put behind that place.
        static void PlacesPrefix() => placesMe = (replaying || startingSpot) && together;
        static void PlacesPostfix() => placesMe = false;

        static void PlacePrefix(ref Vector3 __0, Vector3 __1)
        {
            if (!placesMe) return;
            try { bool right = __1.x > 0f; __0 = Behind(__0, right); if (guided) { guideRight = right; guideLook = Time.realtimeSinceStartup + .6f; guidePlace = __0; } CoopMod.Log.Msg($"A scene puts both survivors somewhere else, this one behind: {__0.x:0.0} {__0.y:0.0}"); }
            catch (Exception e) { CoopMod.LogLimited("Placing a survivor for a scene: " + e); }
        }
    }
}
