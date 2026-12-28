using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Character.CharacterAttributeData.Stairs;
using Il2CppDRS.Database.Noise;
using Il2CppDRS.Game.Character;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// Noises that another mod makes, a whistle for example. The copy of a survivor makes the game's own noises by itself, with the moves it does.
    /// A noise that was made while the game runs is a changed copy of one of the game's noises: it is told, and the other PC makes the same one at the copy,
    /// so that the zombies of the leading PC hear it.
    /// </summary>
    static unsafe partial class Online
    {
        static bool noising; // one of those is being made here
        static readonly Dictionary<int, bool> copiedNoises = new Dictionary<int, bool>();
        static StairsAccessDataAsset pushData;
        static readonly Dictionary<string, GenericNoiseData> theirNoises = new Dictionary<string, GenericNoiseData>();

        static void PatchNoises(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(ACharacterNoise), nameof(ACharacterNoise.DRS_Game_Noise_INoiseRegister_TryRegisterNoise)), Hook(nameof(NoisePrefix)));
            h.Patch(Target(typeof(CharacterRoot), nameof(CharacterRoot.DRS_Game_Collision_ICollisionReceiver_OnCharacterCollision)), Hook(nameof(PushPrefix)));
        }

        static void NoisePrefix(ACharacterNoise __instance, ANoiseData __0)
        {
            if (!Sharing || noising || __0 == null) return;
            try
            {
                var me = Mine;
                if (me == null || me.NoiseRegister is not { } mine || mine.Pointer != __instance.Pointer) return;
                if (__0.TryCast<GenericNoiseData>() is not { } d || !IsCopied(d)) return;
                var o = new MemoryStream(); var w = new BinaryWriter(o);
                w.Write(worldId); w.Write(Bytes(Selected())); w.Write(Bytes(d.Guid)); w.Write(d.m_maxRange); w.Write(d.m_duration);
                link.Send(Msg.Noise, o.ToArray());
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing a noise of another mod: " + e); }
        }

        /// The game's file has the smallest number of all with the same id, what a mod made from it came later.
        static bool IsCopied(GenericNoiseData d)
        {
            int id = d.GetInstanceID();
            if (copiedNoises.TryGetValue(id, out bool copied)) return copied;
            foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<GenericNoiseData>()))
                if (x.GetInstanceID() < id && x.TryCast<GenericNoiseData>() is { } o && Same(o.Guid, d.Guid)) { copied = true; break; }
            return copiedNoises[id] = copied;
        }

        // ---------- pushes ----------

        static readonly Dictionary<uint, float> pushedAt = new Dictionary<uint, float>();
        static readonly List<(float At, uint Who, float X)> pushes = new List<(float, uint, float)>();

        /// A mod can push zombies past the game's fights, with a kicked door for example. The copy on the leading PC does the game's own pushes by itself
        /// (on stairs), so a told one counts only when that zombie was not pushed there around the same time.
        static void PushPrefix(CharacterRoot __instance, Vector3 __2)
        {
            if (!Sharing || __instance == null) return;
            try
            {
                FindNpcs();
                foreach (var n in npcs.Values)
                {
                    if (!Is(n.Root, __instance)) continue;
                    pushedAt[n.Id] = Time.realtimeSinceStartup;
                    if (leads) return;
                    var o = new MemoryStream(); var w = new BinaryWriter(o);
                    w.Write(worldId); w.Write(n.Id); w.Write(__2.x);
                    link.Send(Msg.Push, o.ToArray());
                    return;
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing a push: " + e); }
        }

        static void HearPush(byte[] b)
        {
            if (b.Length != 12) throw new InvalidDataException("bad push");
            if (!leads || !PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            float x = BitConverter.ToSingle(b, 8);
            if (!float.IsFinite(x)) throw new InvalidDataException("bad push");
            if (pushes.Count < 40) pushes.Add((Time.realtimeSinceStartup + 0.25f, BitConverter.ToUInt32(b, 4), Math.Sign(x)));
        }

        static void WatchPushes()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = pushes.Count - 1; i >= 0; i--)
            {
                var p = pushes[i];
                if (now < p.At) continue;
                pushes.RemoveAt(i);
                if (!leads || pushedAt.TryGetValue(p.Who, out float had) && now - had < 1f) continue;
                FindNpcs();
                if (!npcs.TryGetValue(p.Who, out var n) || n.Root.m_isDisposed || n.Status.m_model.m_health.Value <= 0f) continue;
                if (pushData == null)
                    foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<StairsAccessDataAsset>()))
                        if (o.name == "StandingStairsAccessLocomotion") pushData = o.TryCast<StairsAccessDataAsset>();
                if (pushData == null) continue;
                n.Root.DRS_Game_Collision_ICollisionReceiver_OnCharacterCollision(pushData.KnockbackDuration, pushData.KnockbackMotion, new Vector3(p.X, 0f, 0f), pushData.HitReactCause);
                CoopMod.Log.Msg($"{p.Who:X8} was pushed by the other player.");
            }
        }

        static void HearNoise(byte[] b)
        {
            if (b.Length != 44) throw new InvalidDataException("bad noise");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            float range = BitConverter.ToSingle(b, 36), secs = BitConverter.ToSingle(b, 40);
            if (!float.IsFinite(range) || !float.IsFinite(secs)) throw new InvalidDataException("bad noise");
            range = Mathf.Clamp(range, 0f, 60f); secs = Mathf.Clamp(secs, 0f, 10f);
            var r = puppet;
            if (r == null || r.m_isDisposed || !Same(FromBytes(b[4..20]), puppetId) || r.NoiseRegister is not { } at) return;
            string key = Convert.ToHexString(b, 20, 24);
            if (!theirNoises.TryGetValue(key, out var d) || d == null)
            {
                var from = ByGuid(FromBytes(b[20..36]))?.TryCast<GenericNoiseData>();
                if (from == null) return;
                if (theirNoises.Count > 50) theirNoises.Clear();
                d = UnityEngine.Object.Instantiate(from); d.hideFlags = HideFlags.HideAndDontSave; d.name = "Dead Together noise";
                d.m_maxRange = range; d.m_duration = secs; theirNoises[key] = d;
            }
            noising = true;
            try { bool ok = at.TryRegisterNoise(d, true, out _, false, default); CoopMod.Log.Msg($"A noise of another mod from the other PC, {range:0.#} m: {(ok ? "made" : "not made")} here."); }
            finally { noising = false; }
        }
    }
}
