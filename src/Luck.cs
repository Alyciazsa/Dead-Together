using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Environment;
using Il2CppDRS.Utils.Random;
using Il2CppDRS.Game.Shelter;

namespace ITDCoop
{
    /// <summary>
    /// What a map does by chance. Which of several objects stands there, and which of several events happens, is picked with the same dice on
    /// both PCs. Things that happen again and again after a pause of chance, like the steam of broken pipes, start on the PC that leads.
    /// </summary>
    static unsafe partial class Online
    {
        static readonly Stack<UnityEngine.Random.State?> diceBefore = new Stack<UnityEngine.Random.State?>();
        static readonly Dictionary<IntPtr, int> diceThrown = new Dictionary<IntPtr, int>();
        static Dictionary<uint, ARandomDelayedUnityEvent> chances;
        static bool playingChance;

        static void PatchLuck(HarmonyLib.Harmony h)
        {
            void Same(Type t, string name) => h.Patch(Target(t, name), Hook(nameof(SameDicePrefix)), finalizer: Hook(nameof(DiceBack)));
            Same(typeof(RandomSelectOneOf), "Awake");
            Same(typeof(ConditionalRandomSelectOneOf), "Awake");
            Same(typeof(RandAnimStartTime), "Start"); // where in its loop an animation starts
            Same(typeof(WeightedRandomUnityEvent), nameof(WeightedRandomUnityEvent.TriggerRandomEvent));
            Same(typeof(SetGameObjectConditionallyActive), nameof(SetGameObjectConditionallyActive.SetEnabledStates));
            h.Patch(Target(typeof(ARandomDelayedUnityEvent), "Trigger"), Hook(nameof(ChancePrefix)));
            h.Patch(Target(typeof(ShelterThreatManager), nameof(ShelterThreatManager.ShuffleAttackTargets)), Hook(nameof(AttackOrderPrefix)), finalizer: Hook(nameof(DiceBack)));
            h.Patch(Target(typeof(Il2CppDRS.Game.Survivor.SurvivorManager), "TryAddSurvivor"), Hook(nameof(NewcomerPrefix)), finalizer: Hook(nameof(DiceBack)));
            h.Patch(Target(typeof(ShelterThreatManager), nameof(ShelterThreatManager.TryClearThreats)), Hook(nameof(DefencePrefix)), finalizer: Hook(nameof(DiceBack)));
        }

        static void ResetLuck() { diceThrown.Clear(); chances = null; playingChance = false; rhythms = null; notInStep.Clear(); }

        /// The dice depend on the day, on the object and on how often it was asked already.
        static void SameDicePrefix(MonoBehaviour __instance)
        {
            if (role == Role.None) { diceBefore.Push(null); return; }
            diceBefore.Push(UnityEngine.Random.state);
            try
            {
                diceThrown.TryGetValue(__instance.Pointer, out int before);
                diceThrown[__instance.Pointer] = before + 1;
                uint seed = 2166136261;
                void Add(int n) { seed = (seed ^ (uint)n) * 16777619; }
                Add(Pcm?.m_gameModel?.m_gameCycle?.CyclesPassed ?? 0); Add(before);
                var at = __instance.transform.position;
                Add(Mathf.RoundToInt(at.x * 10f)); Add(Mathf.RoundToInt(at.y * 10f)); Add(Mathf.RoundToInt(at.z * 10f));
                for (var t = __instance.transform; t != null; t = t.parent) foreach (char c in t.name) Add(c);
                UnityEngine.Random.InitState((int)seed);
            }
            catch (Exception e) { CoopMod.LogLimited("The same dice on both PCs: " + e); }
        }

        /// Whom the zombies attack in the shelter: the same survivors in the same order on both PCs, so the card after it shows the same faces.
        static void AttackOrderPrefix(ShelterThreatManager __instance, int __0, int __1)
        {
            if (!DayDice(__0 + 1)) return;
            try
            {
                var all = __instance.m_attackTargets; var part = new List<Il2CppDRS.Game.Survivor.Survivor>();
                int end = Mathf.Min(__1, all.Count);
                for (int i = __0; i < end; i++) part.Add(all[i]);
                part.Sort((a, b) => string.CompareOrdinal(Convert.ToHexString(Bytes(a.Guid)), Convert.ToHexString(Bytes(b.Guid))));
                for (int i = 0; i < part.Count; i++) all[__0 + i] = part[i];
                CoopMod.Log.Msg($"Zombies in the shelter: {part.Count} survivors in the same order on both PCs: {string.Join(" ", part.ConvertAll(x => Hex(x.Guid)))}");
            }
            catch (Exception e) { CoopMod.LogLimited("The same attack order on both PCs: " + e); }
        }

        /// Somebody at the door or met on the way: health, needs and traits are thrown when they are added. The same on both PCs.
        static void NewcomerPrefix(Il2CppDRS.SerializableGuid.SerializableGuid __0) => DayDice(BitConverter.ToInt32(Bytes(__0), 0));

        static void DefencePrefix() => DayDice(777);

        static bool DayDice(int what)
        {
            if (role == Role.None) { diceBefore.Push(null); return false; }
            diceBefore.Push(UnityEngine.Random.state);
            UnityEngine.Random.InitState((Pcm?.m_gameModel?.m_gameCycle?.CyclesPassed ?? 0) * 7919 + what);
            return true;
        }

        static void DiceBack() { if (diceBefore.TryPop(out var was) && was is { } state) UnityEngine.Random.state = state; }

        static bool ChancePrefix(ARandomDelayedUnityEvent __instance)
        {
            if (playingChance || !PlayingTrip || !together || link == null) return true;
            try
            {
                if (__instance.TryCast<ARandomDelayedUnityEvent>() is not { } it || !Matters(it.m_event)) return true;
                if (!leads) return false; // the other PC says when
                SendInfo(Msg.Chance, WayTo(it.transform), Array.Empty<byte>());
            }
            catch (Exception e) { CoopMod.LogLimited("Telling what happened by chance: " + e); }
            return true;
        }

        static void HearChance(byte[] b)
        {
            if (b.Length != 8) throw new InvalidDataException("bad chance");
            if (leads || !PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            if (chances == null)
            {
                chances = new Dictionary<uint, ARandomDelayedUnityEvent>();
                foreach (var x in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<ARandomDelayedUnityEvent>(), FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if (x.TryCast<ARandomDelayedUnityEvent>() is { } c) chances[WayTo(c.transform)] = c;
            }
            if (!chances.TryGetValue(BitConverter.ToUInt32(b, 4), out var it) || it == null) return;
            playingChance = true;
            try { it.m_event?.Invoke(); }
            finally { playingChance = false; }
        }

        // ---------- dangers with a rhythm ----------

        /// One loop: an Animator, or the older Animation.
        sealed class Rhythm
        {
            public Component On; public Animator New; public Animation Old;

            /// Which loop it is, where in it (0 to 1) and how long it takes. False: nothing that goes round.
            public bool Read(out int which, out float at, out float length)
            {
                which = 0; at = length = 0f;
                if (On == null) return false;
                if (New != null)
                {
                    if (!New.isActiveAndEnabled || New.runtimeAnimatorController == null) return false;
                    var s = New.GetCurrentAnimatorStateInfo(0);
                    which = s.fullPathHash; at = Mathf.Repeat(s.normalizedTime, 1f); length = s.length;
                    return s.loop;
                }
                if (!Old.isActiveAndEnabled || !Old.isPlaying || Old.clip == null || State() is not { } state) return false;
                at = Mathf.Repeat(state.normalizedTime, 1f); length = state.length;
                return Old.clip.wrapMode == WrapMode.Loop || state.wrapMode == WrapMode.Loop || Old.wrapMode == WrapMode.Loop;
            }

            public void Set(int which, float at)
            {
                if (New != null) New.Play(which, 0, at);
                else if (State() is { } state) state.normalizedTime = at;
            }

            /// By number: asking with the name of the clip does not work in this version of Unity.
            AnimationState State()
            {
                for (int i = 0, n = Old.GetStateCount(); i < n; i++)
                    if (Old.GetStateAtIndex(i) is { } s && s.enabled && s.clip == Old.clip) return s;
                return null;
            }
        }

        static Dictionary<uint, Rhythm> rhythms;
        static readonly Dictionary<uint, float> notInStep = new Dictionary<uint, float>();
        static float nextRhythm;
        internal static int rhythmsPutRight; // for the tests

        /// Animated objects of the map that carry a place which does something to a character: steam that comes and goes, a swinging load.
        static Dictionary<uint, Rhythm> FindRhythms()
        {
            if (rhythms != null) return rhythms;
            rhythms = new Dictionary<uint, Rhythm>();
            foreach (var x in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppDRS.Game.Environment.CharacterTrigger.CharacterTriggerVolume>(), FindObjectsInactive.Include, FindObjectsSortMode.None))
                for (var t = x.Cast<Component>().transform; t != null; t = t.parent)
                {
                    var a = t.GetComponent<Animator>(); var b = t.GetComponent<Animation>();
                    if (a == null && b == null) continue;
                    if (OfCharacter(t)) break;
                    rhythms[WayTo(t)] = new Rhythm { On = t, New = a, Old = b };
                    if (a != null) a.cullingMode = AnimatorCullingMode.AlwaysAnimate; // or it stands still while this PC does not see it
                    else b.cullingType = AnimationCullingType.AlwaysAnimate;
                    break;
                }
            return rhythms;
        }

        static bool OfCharacter(Transform t)
        {
            bool In(Il2CppDRS.Game.Character.CharacterRoot r) => r != null && !r.m_isDisposed && t.IsChildOf(r.CharacterTransform);
            if (In(Pcm?.m_selectedCharacterRootCache) || In(puppet)) return true;
            FindNpcs();
            foreach (var n in npcs.Values) if (In(n.Root)) return true;
            return false;
        }

        /// Every PC started them when it had loaded the map. The PC that leads says every two seconds where they are.
        static void TellRhythms()
        {
            float now = Time.realtimeSinceStartup;
            if (!leads || !PlayingTrip || !together || link == null || now < nextRhythm) return;
            nextRhythm = now + 2f;
            try
            {
                var m = new MemoryStream(); var w = new BinaryWriter(m);
                w.Write(worldId);
                foreach (var kv in FindRhythms())
                {
                    if (kv.Value.Read(out int which, out float at, out _)) { w.Write(kv.Key); w.Write(which); w.Write(at); }
                }
                if (m.Length > 4) link.Send(Msg.Rhythm, m.ToArray());
            }
            catch (Exception e) { CoopMod.LogLimited("Telling the rhythm of a danger: " + e); }
        }

        static void HearRhythms(byte[] b)
        {
            if (b.Length < 4 || (b.Length - 4) % 12 != 0) throw new InvalidDataException("bad rhythm");
            if (leads || !PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var all = FindRhythms(); float now = Time.realtimeSinceStartup;
            for (int i = 4; i < b.Length; i += 12)
            {
                uint id = BitConverter.ToUInt32(b, i); int state = BitConverter.ToInt32(b, i + 4); float at = BitConverter.ToSingle(b, i + 8);
                if (!float.IsFinite(at) || !all.TryGetValue(id, out var a)) continue;
                bool goes = a.Read(out int mine, out float where, out float length);
                if (!goes && (a.New == null || mine == 0)) continue;
                if (mine == state)
                {
                    notInStep.Remove(id);
                    float off = Mathf.Abs(Mathf.Repeat(where - at + 0.5f, 1f) - 0.5f) * length;
                    if (off < 0.12f) continue;
                }
                else if (!notInStep.TryGetValue(id, out float since)) { notInStep[id] = now; continue; } // it may just be changing here
                else if (now < since + 3f) continue;
                a.Set(state, at); rhythmsPutRight++;
            }
        }
    }
}
