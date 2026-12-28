using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MelonLoader;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;

namespace ITDCoop
{
    /// <summary>
    /// A mod can bend a survivor's body by itself after the game's animation, as in a peek of its own. No move of the game says so, only the bones do.
    /// The bones are compared before and after the other mods had their turn in the frame. What a mod does to the copy as well (hair, longer arms) is no pose:
    /// each PC tells which bones of the copy its own mods bend too, and those alone never start one.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Body
        {
            public CharacterRoot Of;
            public GameObject Visual;
            public Transform[] Bones;
            public ulong[] Names;           // the way to each bone, the same on both PCs
            public Quaternion[] Before;
            public Vector3[] Places;
            public (Quaternion Was, Vector3 At, Quaternion Now)?[] Written;  // what we wrote in the last frame
            public bool Read;
        }

        const int MaxBones = 250;
        const float Bent = 5f, PoseEvery = 1f / 20f, PoseBlend = 0.12f;
        static bool bodiesOn, poseTold;
        static Body myBody, theirBody;
        static float nextPose, nextPoseMask, nextBody, theirPoseAt = -9f, poseShare;
        static readonly HashSet<ulong> bentThere = new HashSet<ulong>(); // bones of my copy on the other PC that its mods bend too
        static HashSet<ulong> toldMask = new HashSet<ulong>();
        static readonly Dictionary<uint, (Quaternion Turn, Vector3? Place)> theirPose = new Dictionary<uint, (Quaternion, Vector3?)>();
        static readonly Dictionary<uint, (Quaternion Turn, Vector3? Place)> shownPose = new Dictionary<uint, (Quaternion, Vector3?)>();
        static int posesSent, poseBytes, posesHeard;

        /// Only with a mod that turns bones: without one nothing here costs time.
        static void WatchBodies()
        {
            if (bodiesOn || !scans.Any(s => s.Bones)) return;
            bodiesOn = true;
            MelonEvents.OnLateUpdate.Subscribe(BeforeMods, -10000);
            MelonEvents.OnLateUpdate.Subscribe(AfterMods, 10000);
        }

        static void ResetPoses()
        {
            myBody = theirBody = null; poseTold = false; nextPose = nextPoseMask = nextBody = 0f; theirPoseAt = -9f; poseShare = 0f;
            bentThere.Clear(); toldMask = new HashSet<ulong>(); theirPose.Clear(); shownPose.Clear();
        }

        static bool Poses => link != null && puppet != null && !PosePart.Off;

        static void BeforeMods()
        {
            if (!Poses) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now >= nextBody)
                {
                    nextBody = now + 0.5f;
                    myBody = BodyOf(myBody, Mine); theirBody = BodyOf(theirBody, puppet);
                }
                Look(myBody, now >= nextPose || poseTold);
                if (theirBody != null && poseShare > 0f) Undo(theirBody);
                Look(theirBody, now >= nextPoseMask);
            }
            catch (Exception e) { CoopMod.LogLimited("Reading a body: " + e); myBody = theirBody = null; }
        }

        static Body BodyOf(Body old, CharacterRoot r)
        {
            if (r == null || r.m_isDisposed || !game.m_characterManager.TryGetVisual(r, out var v) || v == null) return null;
            var visual = v.gameObject;
            if (old != null && old.Of.Pointer == r.Pointer && old.Visual == visual && old.Bones.All(b => b != null)) return old;
            var body = new Body { Of = r, Visual = visual };
            var bones = new List<Transform>(); var names = new List<ulong>();
            var top = visual.transform;
            foreach (var skin in visual.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var list = skin.bones;
                for (int i = 0; i < list.Length && bones.Count < MaxBones; i++)
                {
                    var b = list[i];
                    if (b == null || bones.Any(x => x.Pointer == b.Pointer)) continue;
                    ulong name = 14695981039346656037;
                    for (var t = b; t != null && t.Pointer != top.Pointer; t = t.parent) foreach (char ch in t.name) name = (name ^ ch) * 1099511628211;
                    if (names.Any(x => (uint)x >> 1 == (uint)name >> 1)) continue;
                    bones.Add(b); names.Add(name);
                }
            }
            if (bones.Count == 0) return null;
            body.Bones = bones.ToArray(); body.Names = names.ToArray(); body.Before = new Quaternion[bones.Count]; body.Places = new Vector3[bones.Count]; body.Written = new (Quaternion, Vector3, Quaternion)?[bones.Count];
            return body;
        }

        /// A bone that the game's animation does not move keeps what we wrote. It goes back first.
        static void Undo(Body b)
        {
            for (int i = 0; i < b.Bones.Length; i++)
            {
                if (b.Written[i] is not { } w) continue;
                b.Written[i] = null;
                if (Quaternion.Angle(b.Bones[i].localRotation, w.Now) < 0.01f) { b.Bones[i].localRotation = w.Was; b.Bones[i].localPosition = w.At; }
            }
        }

        static void Look(Body b, bool now)
        {
            if (b == null) return;
            b.Read = now;
            if (now) for (int i = 0; i < b.Bones.Length; i++) { b.Before[i] = b.Bones[i].localRotation; b.Places[i] = b.Bones[i].localPosition; }
        }

        static bool IsBent(Body b, int i) => Quaternion.Angle(b.Before[i], b.Bones[i].localRotation) > Bent || (b.Places[i] - b.Bones[i].localPosition).sqrMagnitude > 0.0025f;

        static void AfterMods()
        {
            if (!Poses) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                if (myBody is { Read: true } me && now >= nextPose) { nextPose = now + PoseEvery; TellPose(me); }
                if (theirBody is { Read: true } copy)
                {
                    nextPoseMask = now + 0.25f;
                    var mask = new HashSet<ulong>(toldMask);
                    for (int i = 0; i < copy.Bones.Length; i++) if (IsBent(copy, i)) mask.Add(copy.Names[i]);
                    if (mask.Count != toldMask.Count)
                    {
                        toldMask = mask;
                        var o = new MemoryStream(); foreach (var x in mask) o.Write(BitConverter.GetBytes(x));
                        link.Send(Msg.PoseMask, o.ToArray());
                    }
                }
                ShowPose(now);
            }
            catch (Exception e) { CoopMod.LogLimited("The pose of a body: " + e); myBody = theirBody = null; }
        }

        static void TellPose(Body me)
        {
            var list = new List<int>(); bool pose = false;
            for (int i = 0; i < me.Bones.Length; i++) if (IsBent(me, i)) { list.Add(i); pose |= !bentThere.Contains(me.Names[i]); }
            if (!pose) { if (poseTold) { poseTold = false; link.Send(Msg.Pose, Array.Empty<byte>()); } return; }
            poseTold = true;
            // For each bone 10 bytes: which one, its turn, and 6 more where it was also moved.
            var o = new MemoryStream(); var w = new BinaryWriter(o);
            foreach (int i in list)
            {
                var q = me.Bones[i].localRotation; var p = me.Bones[i].localPosition;
                bool moved = (p - me.Places[i]).sqrMagnitude > 1e-6f;
                float sign = q.w < 0f ? -1f : 1f;
                w.Write((uint)me.Names[i] & ~1u | (moved ? 1u : 0u));
                foreach (float x in new[] { q.x, q.y, q.z }) w.Write((short)Math.Round(Math.Clamp(x * sign, -1f, 1f) * 32767f));
                if (moved) foreach (float x in new[] { p.x, p.y, p.z }) w.Write((short)Math.Round(Math.Clamp(x, -3f, 3f) * 10000f));
            }
            var b = o.ToArray();
            posesSent++; poseBytes += b.Length;
            link.Send(Msg.Pose, b);
        }

        static void HearPose(byte[] b)
        {
            if (b.Length > MaxBones * 16) throw new InvalidDataException("bad pose");
            theirPose.Clear();
            for (int at = 0; at < b.Length;)
            {
                if (b.Length - at < 10) throw new InvalidDataException("bad pose");
                uint name = BitConverter.ToUInt32(b, at);
                bool moved = (name & 1) != 0;
                if (moved && b.Length - at < 16) throw new InvalidDataException("bad pose");
                float F(int i, float by) => BitConverter.ToInt16(b, at + i) / by;
                float x = F(4, 32767f), y = F(6, 32767f), z = F(8, 32767f);
                var q = new Quaternion(x, y, z, Mathf.Sqrt(Math.Max(0f, 1f - x * x - y * y - z * z)));
                theirPose[name & ~1u] = (q.normalized, moved ? new Vector3(F(10, 10000f), F(12, 10000f), F(14, 10000f)) : null);
                at += moved ? 16 : 10;
            }
            theirPoseAt = b.Length == 0 ? -9f : Time.realtimeSinceStartup;
            if (b.Length > 0) posesHeard++;
        }

        static void HearPoseMask(byte[] b)
        {
            if (b.Length % 8 != 0 || b.Length > MaxBones * 16) throw new InvalidDataException("bad pose mask");
            bentThere.Clear();
            for (int i = 0; i < b.Length; i += 8) bentThere.Add(BitConverter.ToUInt64(b, i));
        }

        /// The copy: eases into the pose that is told and back into the game's own animation.
        static void ShowPose(float now)
        {
            bool on = now < theirPoseAt + 0.5f && theirPose.Count > 0;
            poseShare = Mathf.MoveTowards(poseShare, on ? 1f : 0f, Time.deltaTime / PoseBlend);
            if (theirBody == null || poseShare <= 0f) { shownPose.Clear(); return; }
            float step = 1f - Mathf.Exp(-Time.deltaTime * 25f);
            if (on)
            {
                foreach (var gone in shownPose.Keys.Where(k => !theirPose.ContainsKey(k)).ToList()) shownPose.Remove(gone);
                foreach (var x in theirPose)
                    shownPose[x.Key] = shownPose.TryGetValue(x.Key, out var s) ? (Quaternion.Slerp(s.Turn, x.Value.Turn, step), x.Value.Place is { } to && s.Place is { } from ? Vector3.Lerp(from, to, step) : x.Value.Place) : x.Value;
            }
            for (int i = 0; i < theirBody.Bones.Length; i++)
            {
                if (!shownPose.TryGetValue((uint)theirBody.Names[i] & ~1u, out var s)) continue;
                var t = theirBody.Bones[i];
                var was = t.localRotation; var at = t.localPosition; var turn = Quaternion.Slerp(was, s.Turn, poseShare);
                theirBody.Written[i] = (was, at, turn);
                t.localRotation = turn;
                if (s.Place is { } to) t.localPosition = Vector3.Lerp(t.localPosition, to, poseShare);
            }
        }
    }
}
