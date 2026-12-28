using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Damage;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.Game.Environment.Interactable.Module.DamageReceiverModule;
using Il2CppDRS.Game.Environment.Interactable.Response;
using Il2CppDRS.Game.Environment.Interactable.Module.PeekingModule;
using Il2CppDRS.Model.Environment.Interactables;
using Il2CppDRS.SerializableGuid;
using Receivers = Il2CppSystem.Collections.Generic.IReadOnlyList<Il2CppDRS.Game.Damage.IDamageReceiver>;

using AnimatedThing = Il2CppDRS.Game.Environment.Interactable.Module.SyncedAnimationModule.InteractableSyncedAnimationModule;
namespace ITDCoop
{
    /// <summary>
    /// Doors, ladders, switches and everything else that can be used in a location. The PC that moves a character lets it use things
    /// and tells the other PC, which plays the same use with its copy of that character: movement, sound, noise, the way for zombies.
    /// The host's word counts: it sends the state of each door, and player 2's PC corrects a door that stays different.
    /// </summary>
    static unsafe partial class Online
    {
        const byte UnlockUse = 255, StartUse = 254, StopUse = 253;

        sealed class Thing
        {
            public Interactable It;
            public SerializableGuid Id;
            public ClampedHealth Health;
            public UnlockModuleModel Lock;
            public byte[] Sent;
            public float Wrong;     // guest: different from the host since then
            public byte[] Real;     // guest: how it is on the host's PC
        }

        /// The part of a door that takes damage.
        sealed class ClampedHealth { public HealthModuleModel Model; public float Value => Model.m_health.Value; }

        static readonly Dictionary<(ulong, ulong), Thing> things = new Dictionary<(ulong, ulong), Thing>();
        static readonly Dictionary<IntPtr, SerializableGuid> thingOfState = new Dictionary<IntPtr, SerializableGuid>();
        static int thingCount;
        static float nextThings;
        static bool replaying;      // playing a use from the other PC
        static bool inUse;          // this PC's own character uses something right now

        static void ResetThings() { ResetTaking(); ResetTalk(); ResetScene(); things.Clear(); thingOfState.Clear(); thingCount = 0; nextThings = 0f; replaying = inUse = false; }

        static void PatchThings(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(Interactable), nameof(Interactable.DoResponse)), Hook(nameof(UsePrefix)), Hook(nameof(UsePostfix)));
            h.Patch(Target(typeof(Interactable), nameof(Interactable.CharacterPressedInteract)), Hook(nameof(PressPrefix)));
            h.Patch(Target(typeof(Interactable), nameof(Interactable.CharacterHoldingInteract)), Hook(nameof(HoldPrefix)));
            h.Patch(Target(typeof(Interactable), nameof(Interactable.CharacterReleaseInteract)), Hook(nameof(ReleasePrefix)));
            h.Patch(Target(typeof(Interactable), nameof(Interactable.DoUnlock)), Hook(nameof(UnlockPrefix)));
            h.Patch(Target(typeof(Interactable), nameof(Interactable.SetActiveState)), Hook(nameof(StatePrefix)));
            h.Patch(Target(typeof(InteractableState), nameof(InteractableState.StartWhileInteractingResponses)), Hook(nameof(StartUsePrefix)));
            h.Patch(Target(typeof(InteractableState), nameof(InteractableState.StopWhileInteractingResponses)), Hook(nameof(StopUsePrefix)));
            // Windows, talks and loot belong to the player who used the thing. What is inside a container is shared separately.
            foreach (var t in new[] { typeof(LootPointResponse), typeof(GenericPopupResponse), typeof(LeadDiscoveredPopupResponse), typeof(RecruitSurvivorResponse),
                typeof(StartNpcConversationResponse), typeof(StartStaticConversationResponse), typeof(StartDelayedConversationResponse), typeof(AddItemsToInventoryResponse),
                typeof(AutoTransferInventoryResponse), typeof(SyncedAnimationResponse), typeof(InitiateExecuteResponseBehaviour) })
                Patch(h, t, "DoResponseInternal", nameof(OnlyOwnUse));
            Patch(h, typeof(Il2CppDRS.Game.SimulationTimeManager), "EvaluateTimeContext", nameof(PausePrefix));
            Patch(h, typeof(Il2CppDRS.Game.GameMain), "PauseSimulation", nameof(PauseUnfocusedPrefix));
            const string look = "DRS_Game_Environment_Interactable_Module_PeekingModule_IInteractablePeekingModule_";
            Patch(h, typeof(InteractablePeekingModule), look + "StartPeeking", nameof(PeekDoorPrefix));
            Patch(h, typeof(InteractablePeekingModule), look + "StopPeeking", nameof(PeekDoorPrefix));
            Patch(h, typeof(Il2CppDRS.Game.Character.Systems.DoorPeekingSystem.CharacterDoorPeekingSystem), "DRS_Game_Character_Systems_ICharacterSystem_Simulate", nameof(PeekSystemPrefix));
            Patch(h, typeof(VantagePointResponse), "DoResponseInternal", nameof(LookoutPrefix));
            h.Patch(Target(typeof(AnimatedThing), "PlayAnimation"), postfix: Hook(nameof(ThingMoved)));
        }

        static bool OnlyOwnUse() => !replaying;

        // The part of the thing itself in an animation of a character: a chair that is taken away from a door, a drawer that opens.
        static bool movingThing;
        static readonly Dictionary<uint, Il2CppDRS.Database.Visuals.VisualIds.Ids.AnimationId> thingMoves = new Dictionary<uint, Il2CppDRS.Database.Visuals.VisualIds.Ids.AnimationId>();

        static uint HashOf(string s) { uint h = 2166136261; foreach (char c in s ?? "") h = (h ^ c) * 16777619; return h; }

        static AnimatedThing MovesOf(Interactable it)
        {
            if (it?.m_modules != null) foreach (var kv in it.m_modules) if (kv.Value?.TryCast<AnimatedThing>() is { } m) return m;
            return null;
        }

        static void ThingMoved(AnimatedThing __instance, Il2CppDRS.Database.Visuals.VisualIds.Ids.AnimationId __0)
        {
            if (!Sharing || replaying || movingThing || __0 == null) return;
            try
            {
                var all = game.m_interactableManager.m_allInteractables;
                for (int i = 0; i < all.Count; i++)
                {
                    if (MovesOf(all[i])?.Pointer != __instance.Pointer) continue;
                    var b = new byte[24];
                    BitConverter.TryWriteBytes(b, worldId);
                    Bytes(ThingId(all[i])).CopyTo(b, 4);
                    BitConverter.TryWriteBytes(b.AsSpan(20), HashOf(__0.name));
                    link.Send(Msg.ThingMove, b);
                    return;
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing the movement of a thing: " + e); }
        }

        static void HearThingMove(byte[] b)
        {
            if (b.Length != 24) throw new InvalidDataException("bad movement of a thing");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            uint name = BitConverter.ToUInt32(b, 20);
            if (MovesOf(ThingBy(FromBytes(b[4..20]))) is not { } it) return;
            if (!thingMoves.TryGetValue(name, out var move) || move == null)
            {
                foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppDRS.Database.Visuals.VisualIds.Ids.AnimationId>()))
                    if (HashOf(x.name) == name) { move = thingMoves[name] = x.Cast<Il2CppDRS.Database.Visuals.VisualIds.Ids.AnimationId>(); break; }
                if (move == null) return;
            }
            movingThing = true;
            try { it.PlayAnimation(move); }
            finally { movingThing = false; }
        }

        /// Player 2 looked at the city from a vantage point: the host's map gets the new places too, without the window.
        static bool LookoutPrefix(VantagePointResponse __instance)
        {
            if (!replaying) return true;
            try
            {
                if (role == Role.Host)
                    __instance.m_locationsManager.ObserveVantagePoint(__instance.m_scavengingSurvivorsModel.CurrentScavengerLocationId, __instance.m_newlyUnlockedLocations);
            }
            catch (Exception e) { CoopMod.LogLimited("Player 2's vantage point: " + e); }
            return false;
        }

        // ---------- this PC's characters ----------

        /// True: the other PC moves this character and tells what it uses.
        static bool TheirCharacter(CharacterRoot r)
        {
            if (r == null) return false;
            if (Is(r, puppet)) return true;
            if (leads) return false;
            FindNpcs();
            foreach (var n in npcs.Values) if (Is(n.Root, r)) return true;
            return false;
        }

        /// Boxes, bags and shelves get a new id on each PC when a map loads. Their contents have the same one on both, so that one is told.
        static SerializableGuid ThingId(Interactable it)
        {
            FindBoxes();
            foreach (var x in boxes) if (x.It.Pointer == it.Pointer && x.Bag.m_model != null) return BoxId(x.Bag);
            return it.Guid;
        }

        static Interactable ThingBy(SerializableGuid id)
        {
            if (game.m_interactableManager.m_interactables.TryGetValue(id, out var it) && it != null) return it;
            FindBoxes();
            foreach (var x in boxes) if (x.Bag.m_model != null && Same(BoxId(x.Bag), id)) return x.It;
            return null;
        }

        static void TellUse(Interactable it, SerializableGuid state, byte what, CharacterRoot by)
        {
            var b = new byte[53];
            BitConverter.TryWriteBytes(b, worldId);
            Bytes(ThingId(it)).CopyTo(b, 4);
            Bytes(state).CopyTo(b, 20);
            Bytes(IdOf(by)).CopyTo(b, 36);
            b[52] = what;
            link.Send(Msg.Use, b);
        }

        static bool UsePrefix(Interactable __instance, CharacterRoot __0, bool __1)
        {
            if (!Sharing || replaying) return true;
            try
            {
                var s = __instance.m_activeState;
                var mode = s?.m_modeBehaviourSetPendingResponse;
                if (mode == null) return true;
                if (TheirCharacter(__0))
                {
                    mode.m_mode?.OnResponse(); // otherwise it asks again in every frame
                    s.m_modeBehaviourSetPendingResponse = null;
                    return false;
                }
                bool talk = Talks(mode.m_responses);
                if (talk && TalkedTo(ThingId(__instance))) { Forget(s, mode); CoopMod.Say($"{Them} is talking to them."); return false; }
                if ((talk || GivesItems(mode)) && !MayTake(__instance, s, mode, __0, __1)) return false;
                if (talk) talkThing = Id2(ThingId(__instance));
                var sets = s.m_modeBehaviourSets;
                for (int i = 0; i < sets.Length; i++) if (sets[i].Pointer == mode.Pointer) { TellUse(__instance, s.Guid, (byte)i, __0); break; }
                inUse = true;
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing the use of a thing: " + e); }
            return true;
        }

        static void UsePostfix() => inUse = false;

        static bool UnlockPrefix(Interactable __instance, CharacterRoot __0)
        {
            if (!Sharing || replaying) return true;
            if (TheirCharacter(__0)) return false;
            try { TellUse(__instance, __instance.ActiveStateId, UnlockUse, __0); }
            catch (Exception e) { CoopMod.LogLimited("Sharing an unlocked thing: " + e); }
            return true;
        }

        /// Peeking through a door, a door that breaks: the state changes without a use.
        static bool StatePrefix(Interactable __instance, SerializableGuid __0, CharacterRoot __1)
        {
            if (!Sharing || replaying) return true;
            if (TheirCharacter(__1)) return false;
            try
            {
                if (__instance.m_model == null || !__instance.m_initialized || Same(__instance.ActiveStateId, __0)) return true; // the location is still being built
                var b = new byte[53];
                BitConverter.TryWriteBytes(b, worldId);
                Bytes(ThingId(__instance)).CopyTo(b, 4);
                Bytes(__0).CopyTo(b, 20);
                Bytes(IdOf(__1)).CopyTo(b, 36);
                b[52] = inUse ? (byte)1 : (byte)0;
                link.Send(Msg.ThingState, b);
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing the state of a thing: " + e); }
            return true;
        }

        /// The sounds a survivor makes while searching or opening. Zombies hear them on the host's PC.
        static void StartUsePrefix(InteractableState __instance, CharacterRoot __0) => TellNoise(__instance, __0, StartUse);
        static void StopUsePrefix(InteractableState __instance) => TellNoise(__instance, null, StopUse);

        static void TellNoise(InteractableState s, CharacterRoot by, byte what)
        {
            if (leads || !Sharing || replaying) return;
            try
            {
                if (s.m_whileInteractingResponses == null || s.m_whileInteractingResponses.Length == 0 || !thingOfState.TryGetValue(s.Pointer, out var id)) return;
                if (what == StartUse && !Is(by, Mine)) return;
                if (game.m_interactableManager.m_interactables.TryGetValue(id, out var it)) TellUse(it, s.Guid, what, Mine);
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing a noise: " + e); }
        }

        /// The copy only plays the movement. The door opens a little and closes when the other PC says so.
        static bool PeekDoorPrefix(CharacterRoot __0) => !Sharing || replaying || !TheirCharacter(__0);

        /// Moves a door the way peeking does: its picture and sound belong to the peek, not to the door's state. False: this is not about peeking.
        static bool PeekState(Interactable it, SerializableGuid state, CharacterRoot by)
        {
            if (it.m_modules == null || by == null) return false;
            foreach (var kv in it.m_modules)
                if (kv.Value?.TryCast<InteractablePeekingModule>() is { m_data: { } data } look)
                {
                    var peek = look.Cast<IInteractablePeekingModule>();
                    if (Same(state, data.m_doorPeekingGuid)) { peek.StartPeeking(by); return true; }
                    if (Same(it.ActiveStateId, data.m_doorPeekingGuid) && Same(state, data.m_doorClosedGuid)) { peek.StopPeeking(by); return true; }
                    return false;
                }
            return false;
        }

        // ---------- the other PC's characters ----------

        static void HearUse(byte[] b)
        {
            if (b.Length != 53) throw new InvalidDataException("bad use");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            if (ThingBy(FromBytes(b[4..20])) is not { } it) return; // something only the other PC has, like a zombie's body
            var stateId = FromBytes(b[20..36]);
            var by = CharacterBy(FromBytes(b[36..52])) ?? puppet;
            byte what = b[52];
            replaying = true;
            try
            {
                if (what == UnlockUse) { it.DoUnlock(by); return; }
                var state = it.GetStateById(stateId);
                if (state == null) return;
                if (what == StartUse) { state.StartWhileInteractingResponses(by); return; }
                if (what == StopUse) { state.StopWhileInteractingResponses(); return; }
                if (what >= state.m_modeBehaviourSets.Length) return;
                if (!Same(it.ActiveStateId, stateId)) ForceState(it, stateId, by);
                Taken(it, state, state.m_modeBehaviourSets[what]);
                if (Talks(state.m_modeBehaviourSets[what].m_responses)) { theirTalk = Id2(ThingId(it)); theirTalkAt = Time.realtimeSinceStartup; }
                if (it.m_model != null) it.m_model.m_hasBeenInteractedWith = true;
                if (state.m_model != null) state.m_model.m_hasBeenInteractedWith = true;
                foreach (var r in state.m_modeBehaviourSets[what].m_responses)
                {
                    try { r?.DoResponse(by); }
                    catch (Exception e) { CoopMod.LogLimited("Playing the use of a thing: " + e); }
                }
            }
            finally { replaying = false; }
        }

        static void HearThingState(byte[] b)
        {
            if (b.Length != 53 && b.Length != 41) throw new InvalidDataException("bad state of a thing");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var id = FromBytes(b[4..20]);
            if (ThingBy(id) is not { } it) return;
            if (b.Length == 41) // the host's word: state, health, locked
            {
                if (leads || !things.TryGetValue(Id2(id), out var t)) return;
                t.Real = b[20..];
                t.Wrong = 0f;
                return;
            }
            var state = FromBytes(b[20..36]);
            if (Same(it.ActiveStateId, state) || it.GetStateById(state) == null) return;
            var by = CharacterBy(FromBytes(b[36..52]));
            replaying = true;
            try { if (PeekState(it, state, by ?? puppet)) { } else if (b[52] == 1) ForceState(it, state, by); else it.SetActiveState(state, by); }
            finally { replaying = false; }
        }

        /// Puts a thing into a state at once, the way the game does when it loads a location.
        static void ForceState(Interactable it, SerializableGuid state, CharacterRoot by)
        {
            it.SetActiveState(state, by);
            it.m_activeState?.OnSetAsInitialState();
        }

        // ---------- the host's word ----------

        static void FindThings()
        {
            var all = game.m_interactableManager.m_allInteractables;
            if (all.Count == thingCount) return;
            thingCount = all.Count;
            var had = new Dictionary<(ulong, ulong), Thing>(things);
            things.Clear(); thingOfState.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                var x = all[i];
                if (x?.m_model == null || x.m_states == null) continue;
                foreach (var s in x.m_states) if (s != null) thingOfState[s.Pointer] = x.Guid;
                HealthModuleModel health = null; UnlockModuleModel locks = null;
                if (x.m_model.m_moduleModels != null)
                    foreach (var kv in x.m_model.m_moduleModels) { health ??= kv.Value?.TryCast<HealthModuleModel>(); locks ??= kv.Value?.TryCast<UnlockModuleModel>(); }
                if (x.m_states.Length < 2 && health == null && locks == null) continue;
                var id = ThingId(x);
                had.TryGetValue(Id2(id), out var old);
                things[Id2(id)] = new Thing { It = x, Id = id, Health = health == null ? null : new ClampedHealth { Model = health }, Lock = locks, Sent = old?.Sent, Real = old?.Real };
            }
        }

        static byte[] StateOf(Thing t)
        {
            var b = new byte[21];
            Bytes(t.It.ActiveStateId).CopyTo(b, 0);
            BitConverter.TryWriteBytes(b.AsSpan(16), t.Health == null ? 0f : t.Health.Value);
            b[20] = t.Lock != null && t.Lock.m_locked ? (byte)1 : (byte)0;
            return b;
        }

        static partial void HealthNote(Thing t); // only in the test build

        /// Ten times per second during a trip.
        static void WatchThings()
        {
            float now = Time.realtimeSinceStartup;
            if (!PlayingTrip || !together || link == null || now < nextThings) return;
            nextThings = now + 0.1f;
            try
            {
                FindThings();
                foreach (var t in things.Values)
                {
                    HealthNote(t);
                    if (leads)
                    {
                        var s = StateOf(t);
                        if (t.Sent != null && s.AsSpan().SequenceEqual(t.Sent)) continue;
                        t.Sent = s;
                        var b = new byte[41];
                        BitConverter.TryWriteBytes(b, worldId);
                        Bytes(t.Id).CopyTo(b, 4);
                        s.CopyTo(b, 20);
                        link.Send(Msg.ThingState, b);
                    }
                    else if (t.Real != null)
                    {
                        if (StateOf(t).AsSpan().SequenceEqual(t.Real)) { t.Wrong = 0f; continue; }
                        if (t.Wrong == 0f) { t.Wrong = now; continue; }
                        if (now < t.Wrong + 1.5f) continue; // the news about it may still be on the way
                        t.Wrong = 0f;
                        CorrectThing(t);
                    }
                }
            }
            catch (Exception e) { thingCount = 0; CoopMod.LogLimited("Watching the doors: " + e); }
        }

        static void CorrectThing(Thing t)
        {
            var state = FromBytes(t.Real[..16]);
            if (!Same(t.It.ActiveStateId, state)) // else only the health, after both saw it break
                CoopMod.LogLimited($"{(t.It.m_interactableObject == null ? "A thing" : t.It.m_interactableObject.name)} was different from the host's and got corrected ({Hex(t.It.ActiveStateId)} -> {Hex(state)}, health {BitConverter.ToSingle(StateOf(t), 16):0} -> {BitConverter.ToSingle(t.Real, 16):0}).");
            replaying = true;
            try
            {
                if (t.Health != null) t.Health.Model.m_health.Value = BitConverter.ToSingle(t.Real, 16);
                if (t.Lock != null) t.Lock.m_locked = t.Real[20] != 0;
                if (!Same(t.It.ActiveStateId, state) && t.It.GetStateById(state) != null && !PeekState(t.It, state, puppet)) ForceState(t.It, state, null);
            }
            finally { replaying = false; }
        }

        // ---------- damage ----------

        static InteractableDamageReceiverModule DamagedThing(Receivers list)
        {
            IntPtr first = list == null ? IntPtr.Zero : FirstOf(list.Pointer);
            return first == IntPtr.Zero ? null : new Il2CppSystem.Object(first).TryCast<InteractableDamageReceiverModule>();
        }

        static InteractableDamageReceiverModule DamagePartOf(Interactable it)
        {
            foreach (var kv in it.m_modules) if (kv.Value?.TryCast<InteractableDamageReceiverModule>() is { } m) return m;
            return null;
        }
    }
}
