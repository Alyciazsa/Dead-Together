using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character.Equipment.Weaponry.Components;
using Il2CppDRS.Game.Projectile;

namespace ITDCoop
{
    /// <summary>
    /// Thrown things. The copy of the other player throws by itself, but each PC rolls its own spread and spin, so a grenade could
    /// bounce back on one screen and fly on on the other. The thrower's PC tells where its thing flies, the copy follows that.
    /// </summary>
    static unsafe partial class Online
    {
        const float FlySend = 0.1f, FlyMax = 12f, FlyMatch = 1.5f;

        struct FlyState { public float Age; public Vector3 At, Speed, Spin; public Quaternion Turn; }

        sealed class Thrown
        {
            public int Number;             // counts up on the PC of the thrower
            public Projectile What;        // null: not thrown here yet
            public float Since, Next;      // when it was thrown, when to tell again
            public int Still;              // told how often while lying still
            public float Heard;            // when the other PC first told of it
            public readonly List<FlyState> Told = new List<FlyState>();   // not used yet
            public readonly List<FlyState> Path = new List<FlyState>();   // where the copy was
        }

        static readonly List<Thrown> myThrown = new List<Thrown>(), theirThrown = new List<Thrown>();
        static int thrownCount, flyingBefore;

        static void PatchFlying(HarmonyLib.Harmony h)
        {
            var target = Target(typeof(ProjectileSpawnerComponent), "OnTrigger");
            h.Patch(target, Hook(nameof(ThrowPrefix)), Hook(nameof(ThrowPostfix)));
        }

        static void ResetFlying() { myThrown.Clear(); theirThrown.Clear(); }

        static void ThrowPrefix() { try { flyingBefore = Sharing ? game.m_projectileManager.m_projectiles.Count : -1; } catch { flyingBefore = -1; } }

        static void ThrowPostfix(ProjectileSpawnerComponent __instance)
        {
            if (flyingBefore < 0) return;
            try
            {
                var all = game.m_projectileManager.m_projectiles;
                var by = __instance.m_parentWeapon?.m_damageStimulusProvider;
                if (all.Count <= flyingBefore || by == null) return;
                float t = Time.time;
                var who = by.OwnerModelGuid; var what = all[all.Count - 1];
                if (IsMe(who) || IsPartner(who)) NoteBomb(what, !IsMe(who));
                if (IsMe(who)) myThrown.Add(new Thrown { Number = ++thrownCount, What = what, Since = t });
                else if (IsPartner(who))
                {
                    theirThrown.RemoveAll(x => x.What == null && Time.realtimeSinceStartup - x.Heard > FlyMatch);
                    var told = theirThrown.Find(x => x.What == null);
                    if (told == null) theirThrown.Add(told = new Thrown { Number = -1 });
                    told.What = what; told.Since = t;
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Following a throw: " + e); }
        }

        static bool Gone(Projectile p)
        {
            if (p == null || p.m_rigidbody == null || !p.gameObject.activeInHierarchy) return true;
            var all = game.m_projectileManager.m_projectiles;
            for (int i = 0; i < all.Count; i++) if (all[i] != null && all[i].Pointer == p.Pointer) return false;
            return true;
        }

        static FlyState StateOf(Projectile p, float age)
        {
            var b = p.m_rigidbody;
            return new FlyState { Age = age, At = b.position, Speed = b.linearVelocity, Spin = b.angularVelocity, Turn = b.rotation };
        }

        /// Every frame.
        static void WatchFlying()
        {
            if (myThrown.Count == 0 && theirThrown.Count == 0) return;
            if (!Sharing) { ResetFlying(); return; }
            try
            {
                float t = Time.time;
                for (int i = myThrown.Count - 1; i >= 0; i--)
                {
                    var x = myThrown[i]; float age = t - x.Since;
                    if (age > FlyMax || Gone(x.What)) { myThrown.RemoveAt(i); continue; }
                    if (age < x.Next) continue;
                    var s = StateOf(x.What, age);
                    if (x.Next == 0f && s.Speed.sqrMagnitude < 0.01f) continue; // the push comes with the next physics step
                    x.Next = age + FlySend;
                    x.Still = s.Speed.sqrMagnitude < 0.0025f ? x.Still + 1 : 0;
                    if (x.Still > 2) { x.Next = age + 0.5f; if (x.Still > 6) { myThrown.RemoveAt(i); continue; } }
                    TellThrown(x.Number, s);
                }
                for (int i = theirThrown.Count - 1; i >= 0; i--)
                {
                    var x = theirThrown[i];
                    if (x.What == null) { if (Time.realtimeSinceStartup - x.Heard > FlyMatch) theirThrown.RemoveAt(i); continue; }
                    float age = t - x.Since;
                    if (age > FlyMax + 1f || Gone(x.What)) { theirThrown.RemoveAt(i); continue; }
                    Follow(x, age);
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Following thrown things: " + e); }
        }

        static void Follow(Thrown x, float age)
        {
            var now = StateOf(x.What, age);
            while (x.Told.Count > 0 && x.Told[0].Age <= age)
            {
                var s = x.Told[0]; x.Told.RemoveAt(0);
                var was = now; // where the copy was at that age
                for (int k = x.Path.Count - 1; k >= 0; k--) if (x.Path[k].Age <= s.Age) { was = x.Path[k]; break; }
                Vector3 off = s.At - was.At, faster = s.Speed - was.Speed;
                float late = age - s.Age;
                if (off.magnitude < 0.06f && faster.magnitude < 0.4f) continue;
                var b = x.What.m_rigidbody;
                b.position = now.At = now.At + off + faster * late;
                b.linearVelocity = now.Speed = now.Speed + faster;
                b.angularVelocity = s.Spin; b.rotation = s.Turn;
                x.Path.Clear();
            }
            x.Path.Add(now);
            if (x.Path.Count > 200) x.Path.RemoveRange(0, 100);
        }


        static void TellThrown(int number, FlyState s)
        {
            var m = new MemoryStream(72); var w = new BinaryWriter(m);
            void Vec(Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
            w.Write(worldId); w.Write(number); w.Write(s.Age);
            Vec(s.At); Vec(s.Speed); Vec(s.Spin);
            w.Write(s.Turn.x); w.Write(s.Turn.y); w.Write(s.Turn.z); w.Write(s.Turn.w);
            link.Send(Msg.Thrown, m.ToArray());
        }

        static void HearThrown(byte[] b)
        {
            if (b.Length != 64) throw new InvalidDataException("bad throw");
            if (!Sharing || BitConverter.ToInt32(b, 0) != worldId) return;
            float F(int at) { float f = BitConverter.ToSingle(b, at); return float.IsFinite(f) && Math.Abs(f) < 1e5f ? f : throw new InvalidDataException("bad number"); }
            Vector3 Vec(int at) => new Vector3(F(at), F(at + 4), F(at + 8));
            int number = BitConverter.ToInt32(b, 4);
            var s = new FlyState { Age = F(8), At = Vec(12), Speed = Vec(24), Spin = Vec(36), Turn = new Quaternion(F(48), F(52), F(56), F(60)) };
            var x = theirThrown.Find(q => q.Number == number);
            if (x == null)
            {
                if (s.Age > 0.5f) return; // the copy never threw it, or it is gone here already
                x = theirThrown.Find(q => q.Number < 0);
                if (x == null) theirThrown.Add(x = new Thrown());
                x.Number = number; x.Heard = Time.realtimeSinceStartup;
            }
            if (x.Told.Count < 200) x.Told.Add(s);
        }
    }
}
