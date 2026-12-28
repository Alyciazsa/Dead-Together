using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Il2CppDRS.Game.AI.AnchorPointSystem;
using Il2CppDRS.Game.AiTasks.ActionAiTasks.Util;
using Il2CppDRS.Game.AiTasks.WaitTime;
using Il2CppDRS.Game.AnchorPoints;
using Il2CppDRS.Game.Character;
using Il2CppDRS.SerializableGuid;
using ITDCoop.Net;

namespace ITDCoop
{
    /// <summary>
    /// The survivors nobody plays walk around in the shelter: each picks a place at random, goes there, does something for a
    /// while and picks the next one. The host's PC picks for both. On player 2's PC they get the same places at the same time and
    /// walk there by themselves, so all their animations are the game's own.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Stroll { public SerializableGuid Who, To; public int Times; public Vector3 At; public int Done = -1; public int Turned = -1; public bool Come; public float OffSince, Again; public string Last; }
        static readonly Dictionary<Guid, Stroll> strolls = new Dictionary<Guid, Stroll>();
        static readonly Dictionary<Guid, CharacterRoot> strollers = new Dictionary<Guid, CharacterRoot>(); // whose AI has picked a place on this PC
        static AnchorPointManager places; static bool sentThere; static float nextStroll;

        static void PatchShelter(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(AnchorPointManager), nameof(AnchorPointManager.TryReserveRandomAnchorPointForCharacter)), Hook(nameof(PickPlacePrefix)), Hook(nameof(PickPlacePostfix)));
            h.Patch(Target(typeof(AnchorPointManager), nameof(AnchorPointManager.TryReserveSpecificAnchorPointForCharacter)), Hook(nameof(PickPlacePrefix)), Hook(nameof(PickPlacePostfix)));
            h.Patch(Target(typeof(AnchorPointWaitTimeProvider), "DRS_Game_AiTasks_WaitTime_IDynamicWaitTimeProvider_get_Duration"), postfix: Hook(nameof(StayPostfix)));
            h.Patch(Target(typeof(WaitTask), nameof(WaitTask.OnStartInternal)), postfix: Hook(nameof(FirstWaitPostfix)));
        }

        /// Before their first walk they stand around for up to ten seconds. On player 2's PC only the host's one decides when to go.
        static void FirstWaitPostfix(WaitTask __instance)
        {
            if (role == Role.Guest && AtHomeTogether && __instance.m_duration > .3f && __instance.m_durationProvider?.TryCast<RandomWaitTimeProvider>() != null) __instance.m_duration = .3f;
        }

        static void ResetShelter() { strolls.Clear(); strollers.Clear(); places = null; }

        static bool AtHomeTogether => link != null && worldLive && role != Role.None && !trip && game != null && InShelter();

        static bool PickPlacePrefix(AnchorPointManager __instance, CharacterRoot __0, ref bool __result)
        {
            if (sentThere || !AtHomeTogether || __0 == null) return true;
            try
            {
                places = __instance;
                var id = ToSystem(__0.m_model.m_guid); strollers[id] = __0;
                if (role == Role.Host || !strolls.TryGetValue(id, out var s)) return true;
                __result = s.Times != s.Done && SendTo(__0, s);
                Note(s, __result ? "goes" : "asks, nothing new or full");
                return false;
            }
            catch (Exception e) { CoopMod.LogLimited("Where a survivor goes in the shelter: " + e); return true; }
        }

        static bool SendTo(CharacterRoot r, Stroll s)
        {
            if (s.To.IsEmpty()) return false;
            sentThere = true;
            try
            {
                if (!places.TryReserveSpecificAnchorPointForCharacter(r, s.To))
                {
                    // Somebody else has it here who has already left it on the host's PC.
                    foreach (var x in strolls.Values)
                        if (x != s && !Same(x.To, s.To) && places.TryGetAnchorPointForCharacter(x.Who, out var at) && at != null && Same(at.Guid, s.To) && RootOf(x.Who) is { } holder) { x.Done = -1; x.Again = .01f; places.RemoveCharacterFromAnchorPoint(holder); }
                    if (!places.TryReserveSpecificAnchorPointForCharacter(r, s.To)) { s.Again = Time.realtimeSinceStartup + 1.5f; return false; }
                }
                s.Done = s.Times; s.Again = 0f; return true;
            }
            finally { sentThere = false; }
        }

        static void PickPlacePostfix(CharacterRoot __0, bool __result)
        {
            if (!__result || role != Role.Host || !AtHomeTogether || __0 == null) return;
            try
            {
                var id = ToSystem(__0.m_model.m_guid); if (!strolls.TryGetValue(id, out var s)) strolls[id] = s = new Stroll { Who = __0.m_model.m_guid };
                s.Times++; nextStroll = 0f; Note(s, "picked");
            }
            catch (Exception e) { CoopMod.LogLimited("Where a survivor went in the shelter: " + e); }
        }

        /// How long they stay at a place. On player 2's PC: until the host's one leaves.
        static void StayPostfix(AnchorPointWaitTimeProvider __instance, ref float __result)
        {
            if (role != Role.Guest || !AtHomeTogether) return;
            try
            {
                var r = __instance.m_anchorPointSystem?.TryCast<AnchorPointSystem>()?.m_aiEntity?.m_root; if (r == null) return;
                if (strolls.TryGetValue(ToSystem(r.m_model.m_guid), out var s)) { __result = s.Times == s.Done ? 9999f : 0f; Note(s, "stays " + __result); }
            }
            catch (Exception e) { CoopMod.LogLimited("How long a survivor stays: " + e); }
        }

        [System.Diagnostics.Conditional("TESTMODE")]
        static void Note(Stroll s, string what) { if (s.Last == what) return; s.Last = what; CoopMod.Log.Msg($"STROLL {Hex(s.Who)[..4]} {what} times={s.Times} done={s.Done}"); }

        /// Forgets where it was going; its AI begins anew and asks for a place.
        static void ThinkAgain(CharacterRoot r)
        {
            places?.RemoveCharacterFromAnchorPoint(r);
            if (game.m_aiEntityManager.m_characterRootToAiEntity.TryGetValue(r, out var ai) && ai != null) { ai.Stop(); ai.Start(); }
        }

        static bool Works(CharacterRoot r) => r.m_stateMachine?.m_activeLeafState is { } leaf && leaf.TryCast<Il2CppDRS.Game.Character.States.ConcreteStates.OperatingState>() != null;

        static bool InSight(Vector3 at)
        {
            var cam = Camera.main; if (cam == null) return true;
            var p = cam.WorldToViewportPoint(at + Vector3.up); return p.z > 0f && p.x > -.05f && p.x < 1.05f && p.y > -.1f && p.y < 1.1f;
        }

        /// Is this survivor at the host's place on this PC?
        static bool Has(Stroll s) => places != null && places.TryGetAnchorPointForCharacter(s.Who, out var at) && at != null && Same(at.Guid, s.To);

        static bool WalksAlone(CharacterRoot r) => r != null && !r.m_isDisposed && r.CharacterTransform != null && !IsPuppet(r) && r.Pointer != (watching ? IntPtr.Zero : Pcm.m_selectedCharacterRootCache?.Pointer ?? IntPtr.Zero);

        static void WatchStrolls()
        {
            if (!AtHomeTogether) { if (strolls.Count > 0) ResetShelter(); return; }
            float now = Time.realtimeSinceStartup;
            if (role == Role.Host)
            {
                if (now < nextStroll) return; nextStroll = now + .5f;
                var m = new MemoryStream(); var w = new BinaryWriter(m); w.Write(worldId);
                places ??= game.m_anchorPointManager;
                foreach (var one in Pcm.m_survivorIdToCharacterRoots)
                {
                    var r = one.Value; if (!WalksAlone(r)) continue; var id = ToSystem(one.Key);
                    if (!strolls.TryGetValue(id, out var s)) strolls[id] = s = new Stroll { Who = one.Key };
                    s.To = places != null && places.TryGetAnchorPointForCharacter(s.Who, out var at) && at != null ? at.Guid : default;
                    Vector3 p = r.CharacterTransform.position; w.Write(Bytes(s.Who)); w.Write(Bytes(s.To)); w.Write(s.Times); w.Write(p.x); w.Write(p.y); w.Write(p.z);
                }
                if (m.Length > 4) link.Send(Msg.Stroll, m.ToArray());
                return;
            }
            foreach (var (id, s) in strolls)
            {
                if (!strollers.TryGetValue(id, out var r)) { r = RootOf(s.Who); if (r == null) continue; }
                if (!WalksAlone(r)) { s.OffSince = 0f; continue; }
                bool busy = Works(r);
                // The host's one has already left for somewhere else while this one is still on the way: go there directly.
                if (s.Times != s.Done && s.Done != -1 && !busy && s.Turned != s.Times && !s.To.IsEmpty()) { s.Turned = s.Times; Note(s, "turns"); s.Done = -1; ThinkAgain(r); }
                if (s.Again > 0f && now > s.Again && !busy) { s.Again = 0f; if (s.Done != s.Times) ThinkAgain(r); }
                float off = Vector3.Distance(r.CharacterTransform.position, s.At);
                // Player 2 has just come in, or something was in the way here.
                if (off < 3f) { s.OffSince = 0f; s.Come = true; continue; }
                if (s.OffSince == 0f) s.OffSince = now;
                if (busy) { if (s.Done == s.Times && !s.To.IsEmpty() && !Has(s)) s.Done = -1; continue; } // sits or works: stands up first
                if (IsTraversing(r) || now - s.OffSince < (!s.Come ? .1f : InSight(r.CharacterTransform.position) || InSight(s.At) ? 8f : 1f)) continue;
                CoopMod.Log.Msg($"A survivor in the shelter was {off:0.0} m off and is put where the host sees them.");
                s.OffSince = 0f; s.Come = true; s.Done = -1;
                r.Motor.SetPosition(s.At, true); ThinkAgain(r);
            }
        }

        static void HearStroll(byte[] b)
        {
            const int one = 48;
            if (b.Length < 4 || (b.Length - 4) % one != 0 || b.Length > 4 + one * 60) throw new InvalidDataException("bad stroll");
            if (role != Role.Guest || BitConverter.ToInt32(b, 0) != worldId) return;
            for (int i = 4; i < b.Length; i += one)
            {
                var who = FromBytes(b[i..(i + 16)]); var id = ToSystem(who);
                if (!strolls.TryGetValue(id, out var s)) strolls[id] = s = new Stroll { Who = who };
                if (s.Times != BitConverter.ToInt32(b, i + 32)) Note(s, "told " + BitConverter.ToInt32(b, i + 32));
                s.To = FromBytes(b[(i + 16)..(i + 32)]); s.Times = BitConverter.ToInt32(b, i + 32);
                s.At = new Vector3(BitConverter.ToSingle(b, i + 36), BitConverter.ToSingle(b, i + 40), BitConverter.ToSingle(b, i + 44));
            }
        }

        static Guid ToSystem(SerializableGuid g) => new Guid(Bytes(g));
    }
}
