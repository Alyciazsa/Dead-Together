using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Dialogue.NpcInteraction;
using Il2CppDRS.Database.Recruitment;
using Il2CppDRS.Game.Actions;
using Il2CppDRS.Game.Dialogue;
using Il2CppDRS.Game.Dialogue.NpcInteraction;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.Game.Environment.Interactable.Response;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Utils;
using Il2CppDRS.Utils.ContextData;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RandomAction = Il2CppDRS.Game.Actions.RandomConditionallyWeightedAction;

namespace ITDCoop
{
    /// <summary>
    /// A survivor talks to somebody on a trip. The windows are on the PC of the player who talks. What the talk changes happens on both:
    /// a door opens, the person walks away, zombies come, the story goes on, somebody joins the shelter.
    /// </summary>
    static unsafe partial class Online
    {
        /// Only for the player who talks: windows, the own bag, the own moves.
        static readonly HashSet<string> TalkOwn = new HashSet<string> { "TriggerSurvivorRecruitmentAction", "TriggerSurvivorRecruitmentResponseAction", "AlterSurvivorInventory",
            "RemoveOptionalSurvivorInventory", "TriggerTraderFlow", "TriggerContextShelterCharacterFilteredInventoryFlowAction", "SetConversationPausedAction", "UnlockAchievementAction",
            "CurrentSurvivorBreakDisguiseAction", "ContextualCharacterBarkPlaybackAction", "AcquireSharedKnowledgeAction", "AcquireSurvivorSharedKnowledgeAction", "AlterSurvivorXpAction", "AlterSurvivorXpActionContextual" };

        /// The person of the map the other survivor stands in front of, as the game knows them: a thing to use.
        static Interactable TalkedTo(Il2CppDRS.Game.Character.CharacterRoot who)
        {
            try
            {
                var all = game.m_interactableManager.m_allInteractables; Interactable best = null; float far = 3.5f; var at = who.CharacterTransform.position;
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i]?.m_interactableObject == null || all[i].m_modules == null) continue;
                    foreach (var m in all[i].m_modules)
                    {
                        if (m.Value?.TryCast<Il2CppDRS.Game.Environment.Interactable.Module.AiEntityProviderModule.InteractableAiEntityProviderModule>()?.m_aiEntity?.m_root is not { } r || r.m_isDisposed) continue;
                        if (r.m_model?.TryCast<Il2CppDRS.Model.NPC.NpcModel>() is not { m_isHuman: true } model || model.IsDead) break;
                        float d = Vector3.Distance(r.CharacterTransform.position, at); if (d < far) { far = d; best = all[i]; }
                        break;
                    }
                }
                return best;
            }
            catch (Exception e) { CoopMod.LogLimited("Who the other player talks to: " + e); return null; }
        }

        /// Not about this map: also when the other player is on another one.
        static readonly HashSet<string> TalkWorld = new HashSet<string> { "DoRecruitmentAskedAction", "AlterSharedKnowledgeVariable", "TriggerObjectiveEvaluationEvent", "UnlockLocationAction",
            "MakeTraderAvailable", "RecruitDependentAction", "TryTriggerPlansEpilogue", "StartPlanAction", "CompletePlan", "FailPlan", "QueueCharacterRecruitmentAction",
            "AddTraitToIdealShelterCharacterAction", "AddTraitToAllShelterCharactersAction", "AddNewTraitToSpecifiedShelterCharacterAction", "TreatStateForShelterCharacterAction" };

        static SerializableGuid talkIs;                 // the conversation this PC's player has
        static (ulong, ulong) talkThing, theirTalk;     // with whom, as the thing one uses to start it
        static float theirTalkAt;
        static bool recruiting;                         // this PC adds somebody the other player met
        static readonly Dictionary<(ulong, ulong), Il2CppReferenceArray<ExposedReferencesContext>> talkScene = new Dictionary<(ulong, ulong), Il2CppReferenceArray<ExposedReferencesContext>>();

        static void ResetTalk() { camerasOff.Clear(); talkIs = default; talkThing = theirTalk = default; talkScene.Clear(); }

        static void PatchTalk(HarmonyLib.Harmony h)
        {
            Patch(h, typeof(ConversationManager), "DRS_Game_Dialogue_NpcInteraction_IConversationPlayer_StartConversation", nameof(TalkPrefix));
            Patch(h, typeof(DialogueStep), nameof(DialogueStep.SetNextElement), nameof(TalkStepPrefix));
            Patch(h, typeof(RandomAction), nameof(RandomAction.RunInternal), nameof(DicePrefix));
            Patch(h, typeof(UnityEventWrapper), nameof(UnityEventWrapper.Invoke), nameof(EventPrefix));
            h.Patch(Target(typeof(SurvivorManager), nameof(SurvivorManager.TryAddSurvivor)), postfix: Hook(nameof(RecruitPostfix)));
            h.Patch(Target(typeof(StartStaticConversationResponse), nameof(StartStaticConversationResponse.DoResponseInternal)), Hook(nameof(TalkScenePrefix)) );
        }

        /// Events of a level also turn on cameras: close to a talk, or to something that happens far away. That is only for the player who
        /// set it off. The other one would lose sight of the own survivor.
        static void EventPrefix(UnityEventWrapper __instance)
        {
            if (!replaying && camerasOff.Count == 0) return;
            try
            {
                var e = __instance.m_event;
                if (replaying && guided) { for (int i = 0; e != null && i < e.GetPersistentEventCount(); i++) if (IsCamera(e.GetPersistentTarget(i))) CameraForWatcher(e.GetPersistentTarget(i)); if (camerasOff.Count == 0) return; }
                bool off = replaying && !guided;
                for (int i = 0; e != null && i < e.GetPersistentEventCount(); i++)
                    if (off ? IsCamera(e.GetPersistentTarget(i)) && camerasOff.Add((e.Pointer, i)) : camerasOff.Remove((e.Pointer, i)))
                        e.SetPersistentListenerState(i, off ? UnityEngine.Events.UnityEventCallState.Off : UnityEngine.Events.UnityEventCallState.RuntimeOnly);
            }
            catch (Exception e) { CoopMod.LogLimited("The cameras of an event: " + e); }
        }

        static readonly HashSet<(IntPtr, int)> camerasOff = new HashSet<(IntPtr, int)>();

        static bool IsCamera(UnityEngine.Object o)
        {
            if (o == null) return false;
            var g = o.TryCast<GameObject>() ?? o.TryCast<Component>()?.gameObject;
            return g != null && (g.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<Unity.Cinemachine.CinemachineVirtualCameraBase>()) != null || g.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<Camera>()) != null);
        }

        static bool Talks(Il2CppReferenceArray<IInteractionResponseBehaviour> all)
        {
            if (all != null)
                foreach (var r in all)
                {
                    if (r?.TryCast<StartStaticConversationResponse>() != null || r?.TryCast<StartNpcConversationResponse>() != null || r?.TryCast<StartDelayedConversationResponse>() != null || r?.TryCast<RecruitSurvivorResponse>() != null) return true;
                    if (r?.TryCast<ConditionalResponse>() is { } c && (Talks(c.m_responsesOnSuccess) || Talks(c.m_responsesOnFail))) return true;
                }
            return false;
        }

        /// The things in the level this conversation moves.
        static void TalkScenePrefix(StartStaticConversationResponse __instance)
        {
            if (replaying && __instance.m_exposedReferencesContexts is { } all) talkScene[Id2(__instance.m_conversationGuid)] = all;
        }

        static bool TalkPrefix(SerializableGuid __0, ref bool __result)
        {
            if (link == null || sceneStarts || !PlayingTrip && !(AtHomeTogether && (replaying || IsQuestTalk(__0)))) return true;
            if (replaying || startingSpot) { __result = false; return false; } // the other player's talk: this PC only shows it
            talkIs = __0; talkSeen = false; talkSince = Time.realtimeSinceStartup; if (!trip) homeTalkUntil = talkSince + 4f;
            try { SceneBegins(__0); } catch (Exception e) { CoopMod.LogLimited("Telling about a scene: " + e); }
            return true;
        }

        static void TalkStepPrefix(DialogueNode __0)
        {
            if (link == null || !PlayingTrip && !AtHomeTogether || talkIs.IsEmpty() || replaying || __0?.m_actions is not { Count: > 0 } all) return;
            try
            {
                bool any = false;
                for (int i = 0; i < all.Count; i++) any |= all[i] != null && !TalkOwn.Contains(TypeName(all[i]));
                if (!any) return;
                SendTalk(__0.Guid);
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing a talk: " + e); }
        }

        static void SendTalk(SerializableGuid node) // empty: the talk is over
        {
            var b = new byte[36];
            BitConverter.TryWriteBytes(b, worldId);
            Bytes(talkIs).CopyTo(b, 4);
            Bytes(node).CopyTo(b, 20);
            link.Send(Msg.Talk, b);
        }

        static bool talkSeen; static float talkSince;

        /// A talk that was just started is not yet running in the same picture.
        static bool StillTalking()
        {
            if (game.m_conversationManager?.Cast<IConversationPlayer>().IsConversationInProgress == true) { talkSeen = true; return true; }
            return !talkSeen && Time.realtimeSinceStartup < talkSince + 3f;
        }

        /// Every frame of a trip.
        static void UpdateTalk()
        {
            if (talkIs.IsEmpty() || link == null) return;
            if (!trip) homeTalkUntil = Time.realtimeSinceStartup + 4f;
            if (StillTalking()) return;
            SendTalk(default);
            talkIs = default;
        }

        static bool TalkedTo(SerializableGuid thing) => theirTalk != default && theirTalk == Id2(thing) && Time.realtimeSinceStartup < theirTalkAt + 180f;

        static void HearTalk(byte[] b)
        {
            if (b.Length != 36) throw new InvalidDataException("bad talk");
            if (!worldLive || BitConverter.ToInt32(b, 0) != worldId) return;
            SerializableGuid conv = FromBytes(b[4..20]), at = FromBytes(b[20..36]);
            if (at.IsEmpty()) { theirTalk = default; return; }
            theirTalkAt = Time.realtimeSinceStartup;
            if (!game.m_conversationManager.m_conversationDatabase.TryGetDefinitionForId(conv, out var graph) || graph == null || !graph.TryGetElementForGuid(at, out var node) || node == null)
            {
                CoopMod.Log.Warning("The other player talks about something this PC does not know.");
                return;
            }
            if (node.m_actions == null) return; // a line that changes nothing
            var ctx = new ContextData();
            ctx.Data ??= new Il2CppSystem.Collections.Generic.Dictionary<int, Il2CppSystem.Object>();
            bool home = !trip, near = together || home; var them = home ? RootOf(partner) : puppet; // a quest also has talks in the shelter (Tracy's mother)
            if (near)
            {
                if (!talkScene.TryGetValue(Id2(conv), out var scene) || scene == null || scene.Length == 0) scene = AllOfScene();
                ctx.Data[ContextDataKeys.ExposedReferencesContexts] = scene.Cast<Il2CppSystem.Object>();
                if (them != null) { ctx.Data[ContextDataKeys.CharacterRoot] = them; if (TalkedTo(them) is { } person) ctx.Data[ContextDataKeys.Interactable] = person; }
            }
            var done = new List<string>();
            replaying = true;
            try
            {
                for (int i = 0; i < node.m_actions.Count; i++)
                {
                    var a = node.m_actions[i];
                    string kind = a == null ? "" : TypeName(a);
                    if (a == null || TalkOwn.Contains(kind) || !near && !TalkWorld.Contains(kind)) continue;
                    try
                    {
                        a.Run(ctx); done.Add(a.name);
                        // Somebody who trusts the other survivor now trusts this one too: their AI runs on one PC and asks whether it trusts "the player" there.
                        if (kind.StartsWith("ApplyTrustId") && !home && together && puppet != null && Mine is { } me)
                            try { ctx.Data[ContextDataKeys.CharacterRoot] = me; a.Run(ctx); } finally { ctx.Data[ContextDataKeys.CharacterRoot] = puppet; }
                    }
                    catch (Exception e) { CoopMod.LogLimited($"What a talk does ({kind}): " + e); }
                }
            }
            finally { replaying = false; }
            if (done.Count > 0) CoopMod.Log.Msg("The other player's talk: " + string.Join(", ", done));
        }

        static Il2CppReferenceArray<ExposedReferencesContext> AllOfScene()
        {
            var l = new List<ExposedReferencesContext>();
            foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<ExposedReferencesContext>(), true)) l.Add(o.Cast<ExposedReferencesContext>());
            return new Il2CppReferenceArray<ExposedReferencesContext>(l.ToArray());
        }

        /// Which way a talk goes by chance is the same on both PCs.
        static void DicePrefix(RandomAction __instance)
        {
            if (link == null || !PlayingTrip) return;
            int seed = worldId * 7919;
            foreach (char x in __instance.name) seed = seed * 31 + x;
            UnityEngine.Random.InitState(seed);
        }

        // ---------- somebody joins ----------

        static void RecruitPostfix(SerializableGuid __0, RecruitmentData __1, bool __result)
        {
            if (!__result || role != Role.Guest || link == null || !PlayingTrip || recruiting) return;
            try
            {
                var b = new byte[36];
                BitConverter.TryWriteBytes(b, worldId);
                Bytes(__0).CopyTo(b, 4);
                Bytes(__1 == null ? default : __1.Guid).CopyTo(b, 20);
                link.Send(Msg.Recruit, b);
                CoopMod.Log.Msg("Somebody joins the shelter, telling the host.");
            }
            catch (Exception e) { CoopMod.LogLimited("Telling who joins: " + e); }
        }

        /// Host: player 2 took somebody in. The host's game keeps the shelter, so this is where that person has to be.
        static void HearRecruit(byte[] b)
        {
            if (b.Length != 36) throw new InvalidDataException("bad recruit");
            if (role != Role.Host || !worldLive || BitConverter.ToInt32(b, 0) != worldId) return;
            SerializableGuid who = FromBytes(b[4..20]), how = FromBytes(b[20..36]);
            RecruitmentData data = null;
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<RecruitmentData>()))
                if (o?.TryCast<RecruitmentData>() is { } d && Same(d.Guid, how)) { data = d; break; }
            recruiting = true;
            bool ok;
            try { ok = game.m_survivorManager.TryAddSurvivor(who, data); }
            finally { recruiting = false; }
            CoopMod.Log.Msg(ok ? "Player 2 met somebody who joins the shelter." : "Player 2 met somebody, but that person can't join here.");
            if (ok) CoopMod.Say($"{Them} found a new survivor for the shelter.");
        }
    }
}
