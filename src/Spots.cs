using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Environment;
using Il2CppDRS.Game.Environment.CharacterTrigger;
using Il2CppDRS.Game.Environment.PlayerTrigger;
using Il2CppDRS.Game.NpcSpawning;
using Il2CppDRS.Game.Public.CharacterTriggerVolumeEvents;
using Il2CppDRS.Model.Location.NpcSpawning;
using Il2CppDRS.Model.NPC;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Utils.ContextData;

namespace ITDCoop
{
    /// <summary>
    /// Places that start something when a survivor walks in: an explosion on a roof, zombies that come out of a door, a runner in the background.
    /// The game only looks at the survivor of the player at this PC, so the PC where it starts tells the other one, which starts the same.
    /// Cameras, room sounds and hints stay with the player who walked in. Zombies that appear are made by the PC that leads, the other one asks for them.
    /// </summary>
    static unsafe partial class Online
    {
        static readonly Dictionary<uint, ACharacterTriggerVolume> spots = new Dictionary<uint, ACharacterTriggerVolume>();
        static readonly Dictionary<IntPtr, uint> spotIds = new Dictionary<IntPtr, uint>(); // only the ones that matter to both players
        static readonly Dictionary<uint, float> spotStarted = new Dictionary<uint, float>();
        static int spotWorld = -1;
        static bool startingSpot;

        static void PatchSpots(HarmonyLib.Harmony h)
        {
            const string at = "DRS_Game_Environment_CharacterTrigger_ICharacterTriggerVolume_OnCharacter";
            foreach (var t in new[] { typeof(ACharacterTriggerVolume), typeof(SpawnNpcPlayerTriggerVolume) })
                h.Patch(Target(t, at + "EnterTrigger"), Hook(nameof(SpotPrefix)), Hook(nameof(SpotInPostfix)), finalizer: Hook(nameof(SpotDone)));
            h.Patch(Target(typeof(ACharacterTriggerVolume), at + "ExitTrigger"), Hook(nameof(SpotPrefix)), Hook(nameof(SpotOutPostfix)), finalizer: Hook(nameof(SpotDone)));
            Patch(h, typeof(CharacterTriggerConditionalEvent), "OnTriggerEntered", nameof(IfEnteredPrefix));
            Patch(h, typeof(CharacterTriggerConditionalEvent), "OnTriggerExited", nameof(IfLeftPrefix));
            Patch(h, typeof(NpcTriggerableSpawnGroupController), "TriggerSpawns", nameof(SpawnGroupPrefix));
            h.Patch(Target(typeof(Il2CppDRS.Game.Recruitment.RecruitmentManager), "SelectRecruitmentEncounter"), Hook(nameof(EncounterPrefix)), Hook(nameof(EncounterPostfix)));
        }

        static void ResetSpots() { spots.Clear(); spotIds.Clear(); spotStarted.Clear(); spotWorld = -1; startingSpot = false; }

        /// All places of this map. Their objects are the same on both PCs, so the way to them in the scene is their number.
        static void FindSpots()
        {
            if (spotWorld == worldId) return;
            ResetSpots();
            spotWorld = worldId;
            foreach (var o in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<ACharacterTriggerVolume>(), FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var v = o.Cast<ACharacterTriggerVolume>();
                if (!Matters(v)) continue;
                uint id = WayTo(v.transform);
                while (spots.ContainsKey(id)) id++;
                spots[id] = v; spotIds[v.Pointer] = id;
            }
        }

        static uint WayTo(Transform at)
        {
            uint id = 2166136261;
            void Add(int n) { id = (id ^ (uint)n) * 16777619; }
            for (var t = at; t != null; t = t.parent) { foreach (char c in t.name) Add(c); Add(t.GetSiblingIndex()); }
            return id;
        }

        static bool Matters(ACharacterTriggerVolume v)
        {
            if (v.TryCast<SpawnNpcPlayerTriggerVolume>() != null) return true;
            if (v.TryCast<APlayerTriggerVolume>() == null || v.m_triggerEvents == null) return false;
            for (int i = 0; i < v.m_triggerEvents.Count; i++) if (Matters(v.m_triggerEvents[i]?.Cast<Il2CppSystem.Object>())) return true;
            return false;
        }

        static bool Matters(Il2CppSystem.Object e)
        {
            if (e == null) return false;
            if (e.TryCast<CharacterTriggerVolumeUnityEvent>() is { } u) return Matters(u.OnVolumeEntered) || Matters(u.OnVolumeExited);
            if (e.TryCast<TriggerVolumeAction>() is { } a) return Matters(a.m_entryAction) || Matters(a.m_exitAction);
            if (e.TryCast<CharacterTriggerConditionalEvent>() is { } c) return Matters(c.m_entryEvents) || Matters(c.m_exitEvents);
            return false;
        }

        static bool Matters(Il2CppSystem.Collections.Generic.List<Il2CppDRS.Utils.SerializableConditions.ConditionalEvent> l)
        {
            for (int i = 0; l != null && i < l.Count; i++) if (Matters(l[i].m_event)) return true;
            return false;
        }

        static bool Matters(Il2CppDRS.Utils.SerializableActions.ASerializableAction a) =>
            a != null && a.GetIl2CppType().Name is not ("BarkPlaybackAction" or "ContextualCharacterBarkPlaybackAction" // bubbles are shared by themselves
                or "TriggerScavengeExitAction" or "TriggerObjectiveEvaluationEvent" or "AcquireSharedKnowledgeAction");

        static bool Matters(UnityEventBase e)
        {
            for (int i = 0; e != null && i < e.GetPersistentEventCount(); i++)
            {
                var to = e.GetPersistentTarget(i);
                if (to == null) continue;
                string kind = to.GetIl2CppType().Name;
                if (kind is "SceneAudioEvent" or "StudioGlobalParameterTrigger" or "ScaleChanger" or "LegacyAnimationPlayer" or "CharacterCameraSetSwitcher") continue;
                if (kind == "Animator" && to.name.StartsWith("CoverPointIndicator")) continue;
                if (kind == "GameObject" && (to.name.Contains("camera", StringComparison.OrdinalIgnoreCase) || to.name.Contains("Occluder"))) continue;
                return true;
            }
            return false;
        }

        // ---------- the PC where a survivor walks in ----------

        static uint spotNow;            // the place that is starting right now, 0: none of the shared ones
        static readonly List<byte> spotChoice = new List<byte>(); // which of its events happen: that can depend on the survivor or on luck

        static bool SpotPrefix(ACharacterTriggerVolume __instance, CharacterRoot __0)
        {
            if (startingSpot) return true;
            spotNow = 0; spotChoice.Clear();
            if (!Sharing) return !(Is(__0, Mine) && IsTheirQuest(__instance.transform)); // the quest's own survivor was here and has left
            try
            {
                if (Is(__0, puppet)) { if (IsMyQuest(__instance.transform)) return false; if (IsTheirQuest(__instance.transform)) QuestMoment(__instance); theirWalkIn = true; return true; }
                if (!Is(__0, Mine)) return true;
                if (IsTheirQuest(__instance.transform)) return false; // starts when the quest's own survivor gets there
                FindSpots();
                spotIds.TryGetValue(__instance.Pointer, out spotNow);
            }
            catch (Exception e) { CoopMod.LogLimited("Looking up a place: " + e); }
            return true;
        }

        static bool theirWalkIn; // the other player's survivor walks into a place: what "the played survivor" says there is said on their PC
        static void SpotDone() => theirWalkIn = false;

        static void SpotInPostfix() => TellSpot(1);
        static void SpotOutPostfix() => TellSpot(0);

        static void TellSpot(byte enters)
        {
            if (spotNow == 0 || startingSpot) return;
            uint id = spotNow; spotNow = 0;
            try
            {
                spotStarted[id * 2 + enters] = Time.realtimeSinceStartup;
                spotChoice.Insert(0, enters);
                SendInfo(Msg.Spot, id, spotChoice.ToArray());
            }
            catch (Exception e) { CoopMod.LogLimited("Telling where a survivor walked in: " + e); }
        }

        static bool IfEnteredPrefix(CharacterTriggerConditionalEvent __instance, ContextData __0) => ChooseEvents(__instance.m_entryEvents, __0);
        static bool IfLeftPrefix(CharacterTriggerConditionalEvent __instance, ContextData __0) => ChooseEvents(__instance.m_exitEvents, __0);

        /// The same as the game does, but this PC remembers what happened.
        static bool ChooseEvents(Il2CppSystem.Collections.Generic.List<Il2CppDRS.Utils.SerializableConditions.ConditionalEvent> all, ContextData about)
        {
            if (spotNow == 0) return true;
            try
            {
                for (int i = 0; all != null && i < all.Count; i++)
                {
                    var one = all[i];
                    bool yes = one.m_condition == null || one.m_condition.Evaluate(about);
                    spotChoice.Add(yes ? (byte)1 : (byte)0);
                    if (yes) one.m_event?.Invoke();
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Choosing what happens at a place: " + e); }
            return false;
        }

        // ---------- the other PC ----------

        static void HearSpot(byte[] b)
        {
            if (b.Length < 9 || b.Length > 100) throw new InvalidDataException("bad place");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            FindSpots();
            uint id = BitConverter.ToUInt32(b, 4); byte enters = b[8];
            if (!spots.TryGetValue(id, out var v) || v == null || puppet == null) return;
            float now = Time.realtimeSinceStartup;
            if (spotStarted.TryGetValue(id * 2 + enters, out float last) && now < last + 1f) return; // both walked in together, it started here too
            spotStarted[id * 2 + enters] = now; if (enters == 1 && IsTheirQuest(v.transform)) QuestMoment(v);
            startingSpot = true;
            try
            {
                if (v.TryCast<SpawnNpcPlayerTriggerVolume>() is { } spawn)
                {
                    if (leads && enters == 1) spawn.DRS_Game_Environment_CharacterTrigger_ICharacterTriggerVolume_OnCharacterEnterTrigger(puppet);
                    return;
                }
                CoopMod.Log.Msg($"The other player started {v.name} ({enters}).");
                var about = new ContextData();
                v.GetContextData(about, puppet);
                var all = new List<ICharacterTriggerVolumeEvent>(); // an event can change the list
                for (int i = 0; i < v.m_triggerEvents.Count; i++) all.Add(v.m_triggerEvents[i]);
                int choice = 9;
                foreach (var e in all)
                {
                    if (e?.TryCast<CharacterTriggerConditionalEvent>() is { } ifs)
                    {
                        var some = enters == 1 ? ifs.m_entryEvents : ifs.m_exitEvents;
                        for (int i = 0; some != null && i < some.Count; i++)
                            if (choice < b.Length && b[choice++] == 1 && Matters(some[i].m_event)) some[i].m_event.Invoke();
                        continue;
                    }
                    if (!Matters(e?.Cast<Il2CppSystem.Object>())) continue;
                    try { if (enters == 1) e.OnTriggerEntered(about); else e.OnTriggerExited(about); }
                    catch (Exception x) { CoopMod.LogLimited("Starting something at a place: " + x); }
                }
            }
            finally { startingSpot = false; }
        }

        // ---------- one player comes later ----------

        /// The things that events switch on and off, their films and their animated figures. The saved map does not know about most of them.
        static Dictionary<uint, UnityEngine.Object> SceneParts()
        {
            var o = new Dictionary<uint, UnityEngine.Object>();
            void Part(UnityEngine.Object x, Transform at, uint kind) { if (at != null && at.gameObject.scene.IsValid()) o[WayTo(at) * 4 + kind] = x; }
            void Films(Transform t) { foreach (var d in t.GetComponentsInChildren<UnityEngine.Playables.PlayableDirector>(true)) Part(d, d.transform, 1); }
            void Look(UnityEventBase e)
            {
                for (int i = 0; e != null && i < e.GetPersistentEventCount(); i++)
                {
                    var to = e.GetPersistentTarget(i);
                    if (to == null) continue;
                    if (to.TryCast<GameObject>() is { } g)
                    {
                        if (g.name.Contains("camera", StringComparison.OrdinalIgnoreCase) || g.name.Contains("Occluder")) continue;
                        Part(g, g.transform, 0); Films(g.transform);
                    }
                    else if (to.TryCast<UnityEngine.Playables.PlayableDirector>() is { } d) Films(d.transform);
                    else if (to.TryCast<Animator>() is { } a && !a.name.StartsWith("CoverPointIndicator")) Part(a, a.transform, 2);
                }
            }
            FindSpots();
            foreach (var v in spots.Values)
            {
                if (v == null) continue;
                Part(v.gameObject, v.transform, 0);
                for (int i = 0; v.m_triggerEvents != null && i < v.m_triggerEvents.Count; i++)
                {
                    var e = v.m_triggerEvents[i]?.TryCast<Il2CppSystem.Object>();
                    if (e?.TryCast<CharacterTriggerVolumeUnityEvent>() is { } u) { Look(u.OnVolumeEntered); Look(u.OnVolumeExited); }
                    if (e?.TryCast<CharacterTriggerConditionalEvent>() is { } c)
                        foreach (var l in new[] { c.m_entryEvents, c.m_exitEvents })
                            for (int k = 0; l != null && k < l.Count; k++) Look(l[k].m_event);
                }
            }
            foreach (var x in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<PersistentEventTrigger>(), FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var p = x.Cast<PersistentEventTrigger>();
                Look(p.m_onInitialTrigger); Look(p.m_onAlreadyTriggered);
            }
            foreach (var x in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<ARandomDelayedUnityEvent>(), FindObjectsInactive.Include, FindObjectsSortMode.None)) Look(x.Cast<ARandomDelayedUnityEvent>().m_event);
            return o;
        }

        /// From the PC that leads to the player who just came.
        static void TellScene()
        {
            try
            {
                var m = new MemoryStream(); var w = new BinaryWriter(m);
                w.Write(worldId);
                foreach (var kv in SceneParts())
                {
                    w.Write(kv.Key);
                    if (kv.Value.TryCast<GameObject>() is { } g) { w.Write(g.activeSelf ? 1 : 0); w.Write(0f); }
                    else if (kv.Value.TryCast<UnityEngine.Playables.PlayableDirector>() is { } d) { w.Write(d.state == UnityEngine.Playables.PlayState.Playing ? 1 : 0); w.Write((float)d.time); }
                    else if (kv.Value.TryCast<Animator>() is { } a)
                    {
                        bool on = a.isActiveAndEnabled && a.runtimeAnimatorController != null;
                        var now = on ? a.GetCurrentAnimatorStateInfo(0) : default;
                        w.Write(on ? now.fullPathHash : 0); w.Write(on ? now.normalizedTime : 0f);
                    }
                }
                link.Send(Msg.Scene, m.ToArray());
            }
            catch (Exception e) { CoopMod.Log.Warning("Telling how the map looks now: " + e); }
        }

        static void HearScene(byte[] b)
        {
            if (b.Length < 4 || (b.Length - 4) % 12 != 0) throw new InvalidDataException("bad look of a map");
            if (leads || !PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var parts = SceneParts(); int changed = 0;
            for (int kind = 0; kind < 3; kind++) // a film starts when its object is switched on, so the films come after that
                for (int i = 4; i < b.Length; i += 12)
                {
                    uint id = BitConverter.ToUInt32(b, i);
                    if (id % 4 != kind || !parts.TryGetValue(id, out var x) || x == null) continue;
                    int state = BitConverter.ToInt32(b, i + 4); float time = BitConverter.ToSingle(b, i + 8);
                    try
                    {
                        if (x.TryCast<GameObject>() is { } g) { if (g.activeSelf != (state == 1)) { g.SetActive(state == 1); changed++; } }
                        else if (x.TryCast<UnityEngine.Playables.PlayableDirector>() is { } d)
                        {
                            bool runs = d.state == UnityEngine.Playables.PlayState.Playing;
                            if (state == 1) { if (!runs) d.Play(); d.time = time; changed++; }
                            else if (runs) { d.time = d.duration; d.Evaluate(); d.Stop(); changed++; } // it is over there
                        }
                        else if (x.TryCast<Animator>() is { } a && state != 0 && a.isActiveAndEnabled && a.GetCurrentAnimatorStateInfo(0).fullPathHash != state) { a.Play(state, 0, time); changed++; }
                    }
                    catch (Exception e) { CoopMod.LogLimited("Making the map look the same: " + e); }
                }
            CoopMod.Log.Msg($"The map looks like on the other PC now: {changed} of {(b.Length - 4) / 12} things changed.");
        }

        // ---------- who waits on the map to be recruited ----------

        static UnityEngine.Random.State luck;

        /// The game picks that person by chance when a map loads. With the same dice both PCs pick the same one, also when one player comes later.
        static void EncounterPrefix(Il2CppDRS.Game.Location.Location __0)
        {
            luck = UnityEngine.Random.state;
            if (link == null) return;
            try
            {
                var id = Bytes(__0.Guid);
                int seed = Pcm.m_gameModel.m_gameCycle.CyclesPassed * 7919;
                foreach (byte x in id) seed = seed * 31 + x;
                UnityEngine.Random.InitState(seed);
            }
            catch (Exception e) { CoopMod.LogLimited("The same person on both PCs: " + e); }
        }

        static void EncounterPostfix() => UnityEngine.Random.state = luck;

        // ---------- zombies that appear during a trip ----------

        /// They come one by one and by chance, so only the PC that leads lets them come.
        static bool SpawnGroupPrefix() => leads || !trip || link == null;

        /// The other PC speaks of somebody who is not here.
        static void AskForMissing()
        {
            float now = Time.realtimeSinceStartup;
            if (MapOpens) return; // they are still coming one by one. Whoever is brought in between leaves the game on its loading picture for good
            foreach (var kv in news)
            {
                var s = kv.Value;
                bool isHere = npcs.ContainsKey(kv.Key);
                s.WasHere |= isHere;
                if (!s.Known || isHere || s.Now.Health <= 0f || now > s.At + 1.5f) { s.MissingSince = 0f; continue; }
                if (s.MissingSince == 0f) { s.MissingSince = now; continue; }
                if (now < s.MissingSince + (s.WasHere ? 2f : 0.25f) || // it just died, and the other PC says so in a moment
                     now < s.NextAsk || s.Asks >= 5) continue;
                s.Asks++; s.NextAsk = now + 2f;
                CoopMod.Log.Msg($"{kv.Key:X8} is not here, asking for it.");
                SendInfo(Msg.NpcAsk, kv.Key, Array.Empty<byte>());
            }
        }

        static void HearNpcAsk(byte[] b)
        {
            if (b.Length != 8) throw new InvalidDataException("bad question about a zombie");
            if (!leads || !PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            FindNpcs();
            CoopMod.Log.Msg($"The other PC asks for {BitConverter.ToUInt32(b, 4):X8}.");
            if (!npcs.TryGetValue(BitConverter.ToUInt32(b, 4), out var n) || n.Root.m_isDisposed || n.Status.m_model.m_health.Value <= 0f) return;
            var layout = ModelOf(here).m_npcSpawnLayoutModel;
            if ((!layout.TryGetNpcSpawnForGuid(n.Full, out var spawn) || spawn == null) && (spawn = FromGroup(layout, n.Full, false)) == null) { CoopMod.LogLimited($"{Hex(n.Full)} is not in the list of who appears here."); return; }
            if (DataOf(layout, n.Full) is not { } model) { CoopMod.LogLimited($"{Hex(n.Full)} has no data."); return; }
            byte[] first = Write(spawn), second = Write(model);
            var all = new byte[4 + first.Length + second.Length];
            BitConverter.TryWriteBytes(all, first.Length);
            first.CopyTo(all, 4); second.CopyTo(all, 4 + first.Length);
            SendInfo(Msg.NpcNew, n.Id, all);
        }

        /// Most belong to the place, some to the whole world and can turn up anywhere.
        static NpcModel DataOf(NpcSpawnLayoutModel layout, SerializableGuid who) =>
            layout.TryGetNpcForGuid(who, out var model) && model != null ? model : Pcm.m_gameModel.m_idGlobalNpcDict.TryGetValue(who, out var known) ? known : null;

        /// Those who come out later are kept in groups.
        static NpcSpawnModel FromGroup(NpcSpawnLayoutModel layout, SerializableGuid who, bool came)
        {
            for (int i = 0; layout.m_triggeredSpawnGroups != null && i < layout.m_triggeredSpawnGroups.Count; i++)
            {
                var g = layout.m_triggeredSpawnGroups[i];
                for (int k = 0; g.m_npcSpawns != null && k < g.m_npcSpawns.Count; k++)
                {
                    if (!Same(g.m_npcSpawns[k].m_npcGuid, who)) continue;
                    if (came) { g.m_triggered = true; if (!g.m_spawnedNpcs.Contains(who)) g.AddSpawnedNpc(who); }
                    return g.m_npcSpawns[k];
                }
            }
            return null;
        }

        static void HearNpcNew(byte[] b)
        {
            if (b.Length < 12) throw new InvalidDataException("bad new zombie");
            if (leads || !PlayingTrip || MapOpens || BitConverter.ToInt32(b, 0) != worldId) return;
            uint id = BitConverter.ToUInt32(b, 4);
            FindNpcs();
            if (npcs.ContainsKey(id) || !news.TryGetValue(id, out var s)) return;
            int size = BitConverter.ToInt32(b, 8);
            if (size < 0 || size > b.Length - 12) throw new InvalidDataException("bad new zombie");
            var spawn = Read<NpcSpawnModel>(b[12..(12 + size)]);
            var model = Read<NpcModel>(b[(12 + size)..]);
            spawn.m_spawnPosition = new Vector3(s.Now.X, s.Now.Y, s.Now.Z);
            var layout = ModelOf(here).m_npcSpawnLayoutModel;
            // Somebody the world knows already stays the same one: a quest asks whether that one is dead, not a copy of them.
            if (DataOf(layout, spawn.m_npcGuid) is { } known) { if (known.m_health != null && model.m_health != null) known.m_health.Value = model.m_health.Value; model = known; }
            else layout.AddNpc(model);
            FromGroup(layout, spawn.m_npcGuid, true); // if this PC leads later, they do not come again
            game.m_nonPlayableCharacterManager.SpawnNpc(spawn, model, true);
            s.NextAsk = Time.realtimeSinceStartup + 5f; // its picture is loaded first
            npcCount = -1;
            CoopMod.Log.Msg($"{id:X8} appeared on the other PC and comes here too.");
        }
    }
}
