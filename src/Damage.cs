using Il2CppDRS.Game.Environment.Interactable;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Damage;
using Il2CppDRS.Game.AI.StimulusProvider;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Damage;
using Il2CppDRS.Game.Damage.Components;
using Il2CppDRS.SerializableGuid;
using DrsDamage = Il2CppDRS.Game.Damage.Damage;
using Receivers = Il2CppSystem.Collections.Generic.IReadOnlyList<Il2CppDRS.Game.Damage.IDamageReceiver>;

namespace ITDCoop
{
    /// <summary>
    /// Every hit in the game goes through one place. Zombies are hurt only by the host's PC, which holds the one real health
    /// value: player 2's hits are sent there first. Each survivor is hurt only by the PC of the player who walks them.
    /// The PC that decides tells the other one, which plays the same hit and takes over the health.
    /// </summary>
    static unsafe partial class Online
    {
        static bool applying;        // a hit that was already decided
        static readonly Dictionary<string, ScriptableObjectGuidProvider> byGuid = new Dictionary<string, ScriptableObjectGuidProvider>();
        static float nextGuidLook;

        static void PatchDamage(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(DamageManager), nameof(DamageManager.DRS_Game_Damage_IDamageRegister_RegisterDamage)), Hook(nameof(HitPrefix)));
            h.Patch(Target(typeof(DamageManager), nameof(DamageManager.EvaluateDamage)), null, Hook(nameof(HitsDone)));
        }

        static CharacterRoot Mine
        {
            get { var r = Pcm?.m_selectedCharacterRootCache; return r == null || r.m_isDisposed || IsPuppet(r) ? null : r; }
        }

        static bool IsMe(SerializableGuid id) => !watching && !id.IsEmpty() && Same(id, Selected());

        static bool IsPartner(SerializableGuid id) => !partner.IsEmpty() && Same(id, partner);

        static string Hex(SerializableGuid g) => Convert.ToHexString(Bytes(g)).Substring(0, 8); // short, for the log

        [System.Diagnostics.Conditional("TESTMODE")]
        static void DoorNote(Interactable door, float amount, string what) { try { CoopMod.Log.Msg($"DOOR {door.m_interactableObject?.name} {Convert.ToHexString(Bytes(door.Guid))[..8]} {amount:0.0} {what}"); } catch { } }

        static bool HitPrefix(DamageManager __instance, Receivers __0, DrsDamage __1)
        {
            if (!Sharing) return true;
            try
            {
                var victim = VictimOf(__0, out bool all, out var npc);
                var by = __1.m_damageStimulusProvider;
                var attacker = by == null ? default : by.OwnerModelGuid;
                if (victim == null)
                {
                    if (DamagedThing(__0)?.m_parent is not { } door)
                    {
                        if (Fragile(FirstOf(__0.Pointer)) is not { } lamp) { HitNote(__0, __1, attacker); return true; }
                        if (!IsMe(attacker) && (!leads || IsPartner(attacker))) return false;
                        TellHit(Msg.Damage, FragileId(lamp), attacker, true, __1);
                        return true;
                    }
                    DoorNote(door, __1.m_damageAmount, IsMe(attacker) ? "by me" : IsPartner(attacker) ? "by the other" : "by a zombie");
                    if (!IsMe(attacker) && (!leads || IsPartner(attacker))) return false;
                    TellHit(Msg.Damage, door.Guid, attacker, true, __1);
                    return true;
                }
                var other = puppet == null ? null : puppet;
                bool mine = Mine is { } me && me.Pointer == victim.Pointer;
                if (other != null && victim.Pointer == other.Pointer)
                {
                    if (HurtsThem(__1, IsMe(attacker))) TellHit(Msg.Hit, partner, attacker, true, __1); // the other PC decides about everything else
                    return false;
                }

                if (mine && other != null && !HurtsMe(__1, IsPartner(attacker))) return false;
                if (mine) { TellHit(Msg.Damage, Selected(), attacker, all, __1); return true; }
                if (npc == null) return true;

                bool byMe = IsMe(attacker);
                if (!leads)
                {
                    // An execution or a won struggle is already playing here. Its hit counts on both PCs.
                    if (byMe) TellHit(Msg.Hit, npc.Full, attacker, all, __1);
                    return byMe && !all;
                }
                if (IsPartner(attacker) && other != null) return false; // their PC sends it
                TellHit(Msg.Damage, npc.Full, attacker, all, __1);
                return true;
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing a hit: " + e); return true; }
        }

        /// Who gets hurt. all: every part of the character hears of it, not only the health.
        static CharacterRoot VictimOf(Receivers list, out bool all, out Npc npc)
        {
            all = true; npc = null;
            if (list == null) return null;
            IntPtr first = FirstOf(list.Pointer);
            bool Is(CharacterRoot r, out bool whole)
            {
                var full = r?.m_damageableObject?.m_damageReceivers;
                whole = full != null && full.Pointer == list.Pointer;
                return whole || first != IntPtr.Zero && r?.m_characterStatus != null && r.m_characterStatus.Pointer == first;
            }
            var me = Pcm?.m_selectedCharacterRootCache;
            if (me != null && !me.m_isDisposed && Is(me, out all)) return me;
            if (puppet != null && !puppet.m_isDisposed && Is(puppet, out all)) return puppet;
            FindNpcs();
            foreach (var n in npcs.Values) if (!n.Root.m_isDisposed && Is(n.Root, out all)) { npc = n; return n.Root; }
            return null;
        }

        /// Things that are no doors and still fall or break when they are hit, such as the chandelier in Old Ballard.
        static DamageableUnityEventObject Fragile(IntPtr part) => part != IntPtr.Zero && ClassName(part) == nameof(DamageableUnityEventObject) ? new DamageableUnityEventObject(part) : null;

        /// They have no id that both PCs know, only their place in the scene.
        static SerializableGuid FragileId(DamageableUnityEventObject x)
        {
            var b = new byte[16]; BitConverter.TryWriteBytes(b, 0x4C49414Eu); BitConverter.TryWriteBytes(b.AsSpan(4), WayTo(x.transform)); return FromBytes(b);
        }

        static DamageableUnityEventObject FragileBy(SerializableGuid id)
        {
            if (BitConverter.ToUInt32(Bytes(id), 0) != 0x4C49414Eu) return null;
            foreach (var x in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<DamageableUnityEventObject>(), FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (x.Cast<DamageableUnityEventObject>() is { } y && Same(FragileId(y), id)) return y;
            return null;
        }

        [System.Diagnostics.Conditional("TESTMODE")]
        static void HitNote(Receivers list, DrsDamage d, SerializableGuid by)
        {
            var first = FirstOf(list.Pointer);
            CoopMod.Log.Msg($"HIT on nobody known: {ClassName(list.Pointer)} {(first == IntPtr.Zero ? "empty" : ClassName(first))} {d.m_damageAmount:0.0} by {Hex(by)}");
        }

        static string TypeName(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase o) => o == null ? "null" : ClassName(o.Pointer);

        static string ClassName(IntPtr x) => System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name(Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(x)));

        /// First object in a game list or array.
        static IntPtr FirstOf(IntPtr list)
        {
            byte* p = (byte*)list;
            string name = ClassName(list);
            if (name == "List`1") return *(int*)(p + 0x18) > 0 ? *(IntPtr*)(*(byte**)(p + 0x10) + 0x20) : IntPtr.Zero;
            return name != null && name.EndsWith("[]") && *(long*)(p + 0x18) > 0 ? *(IntPtr*)(p + 0x20) : IntPtr.Zero;
        }

        // ---------- on the way ----------

        static void TellHit(Msg type, SerializableGuid victim, SerializableGuid attacker, bool all, DrsDamage d)
        {
            var m = new MemoryStream();
            var w = new BinaryWriter(m);
            void Vec(Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
            w.Write(worldId);
            w.Write(Bytes(victim)); w.Write(Bytes(attacker));
            w.Write(all);
            w.Write(d.m_damageAmount);
            Vec(d.m_damageOrigin); Vec(d.m_damageForwardDirection); Vec(d.m_damagePosition);
            w.Write(Bytes(d.m_damageableColliderType));

            var causes = d.m_damageCauses;
            var ids = new List<byte[]>();
            for (int i = 0; causes != null && i < causes.Count && ids.Count < 20; i++)
                if (causes[i]?.TryCast<ScriptableObjectGuidProvider>() is { } g) ids.Add(Bytes(g.Guid));
            w.Write((byte)ids.Count);
            foreach (var id in ids) w.Write(id);

            var parts = d.m_damageComponents;
            for (int i = 0; parts != null && i < parts.Count; i++)
            {
                var c = parts[i];
                if (c == null) continue;
                if (c.TryCast<KnockbackDamageComponent>() is { } back)
                {
                    var curve = back.m_knockbackMotionOverTime;
                    int keys = curve?.m_curve == null ? 0 : Math.Min(curve.m_curve.length, 50);
                    w.Write((byte)1); w.Write(back.m_knockbackDuration); w.Write(curve == null ? 0f : curve.m_value); w.Write((byte)keys);
                    for (int k = 0; k < keys; k++)
                    {
                        var f = curve.m_curve[k];
                        w.Write(f.time); w.Write(f.value); w.Write(f.inTangent); w.Write(f.outTangent);
                    }
                }
                else if (c.TryCast<KnockdownDamageComponent>() is { } down)
                {
                    w.Write((byte)2); w.Write(down.m_knockdownAmount); w.Write(down.m_knockdownBaseDuration); w.Write(down.m_subsequentKnockdownDurationIncrease);
                }
                else if (c.TryCast<PositionSnapDamageComponent>() is { } snap)
                {
                    w.Write((byte)3); w.Write(snap.m_snapOnXAxis); w.Write(snap.m_snapOnYAxis); w.Write(snap.m_snapOnZAxis); Vec(snap.m_distanceFromOriginToSnap);
                }
                else if (type == Msg.Hit && c.TryCast<CriticalExecuteChanceDamageComponent>() is { } crit) { w.Write((byte)4); w.Write(crit.m_criticalExecutionChance); }
            }
            w.Write((byte)0);
            link.Send(type, m.ToArray());
        }

        /// A hit the other PC decided on (player 2's hits on a zombie arrive here on the host, which has the last word).
        static void HearHit(Msg type, byte[] b)
        {
            if (b.Length < 95 || b.Length > 8000) throw new InvalidDataException("bad hit");
            var r = new BinaryReader(new MemoryStream(b));
            float F() { float f = r.ReadSingle(); return float.IsFinite(f) ? f : throw new InvalidDataException("bad number"); }
            Vector3 Vec() => new Vector3(F(), F(), F());
            if (r.ReadInt32() != worldId || !PlayingTrip) return;
            var hits = game.m_damageManager; // a new one on every map
            if (hits == null) return;
            var victimId = FromBytes(r.ReadBytes(16)); var attackerId = FromBytes(r.ReadBytes(16));
            bool all = r.ReadBoolean();
            float amount = F();
            Vector3 origin = Vec(), forward = Vec(), position = Vec();
            var collider = FromBytes(r.ReadBytes(16));

            var causes = new Il2CppSystem.Collections.Generic.List<IDamageCause>();
            for (int i = r.ReadByte(); i > 0; i--)
                if (ByGuid(FromBytes(r.ReadBytes(16)))?.TryCast<IDamageCause>() is { } cause) causes.Add(cause);

            var parts = new Il2CppSystem.Collections.Generic.List<ADamageComponent>();
            for (byte kind; (kind = r.ReadByte()) != 0;)
            {
                if (kind == 1)
                {
                    var c = new KnockbackDamageComponent { m_knockbackDuration = F() };
                    var motion = new Il2CppDRS.Utils.ScaledAnimationCurve { m_value = F() };
                    var curve = new AnimationCurve();
                    for (int k = r.ReadByte(); k > 0; k--) curve.AddKey(new Keyframe(F(), F(), r.ReadSingle(), r.ReadSingle()));
                    motion.m_curve = curve;
                    c.m_knockbackMotionOverTime = motion;
                    parts.Add(c);
                }
                else if (kind == 2) parts.Add(new KnockdownDamageComponent { m_knockdownAmount = F(), m_knockdownBaseDuration = F(), m_subsequentKnockdownDurationIncrease = F() });
                else if (kind == 3) parts.Add(new PositionSnapDamageComponent { m_snapOnXAxis = r.ReadBoolean(), m_snapOnYAxis = r.ReadBoolean(), m_snapOnZAxis = r.ReadBoolean(), m_distanceFromOriginToSnap = Vec() });
                else if (kind == 4) parts.Add(new CriticalExecuteChanceDamageComponent { m_criticalExecutionChance = F() });
                else throw new InvalidDataException("bad hit part");
            }

            FindNpcs();
            var npc = npcs.TryGetValue(Key(victimId), out var n) ? n : null;
            CharacterRoot victim = npc?.Root;
            var lamp = npc == null && type == Msg.Damage ? FragileBy(victimId) : null;
            Interactable door = null;
            if (lamp != null || npc == null && type == Msg.Damage && game.m_interactableManager.m_interactables.TryGetValue(victimId, out door) && door != null)
            {
                IDamageReceiver part = lamp != null ? lamp.Cast<IDamageReceiver>() : DamagePartOf(door)?.Cast<IDamageReceiver>();
                if (part == null) return;
                var one = new Il2CppSystem.Collections.Generic.List<IDamageReceiver>();
                one.Add(part);
                if (lamp == null) DoorNote(door, amount, "told, " + causes.Count + " causes");
                var who1 = CharacterBy(attackerId) ?? puppet;
                applying = true;
                try
                {
                    hits.DRS_Game_Damage_IDamageRegister_RegisterDamage(one.Cast<Receivers>(), DamageFactory.GenerateDamage(amount,
                        causes.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<IDamageCause>>(), origin, forward, who1?.m_sightStimulusProvider?.TryCast<IStimulusProvider>(), parts, position, collider));
                }
                finally { applying = false; }
                return;
            }
            if (type == Msg.Hit)
            {
                if (!IsPartner(attackerId)) return;
                if (npc == null && IsMe(victimId)) { if ((victim = Mine) == null) return; } // their bullet hit me
                else if (!leads || npc == null) return;
            }
            else if (npc != null ? leads : (victim = puppet) == null || !Same(victimId, puppetId)) return;
            if (victim == null || victim.m_isDisposed) return;

            var attacker = npcs.TryGetValue(Key(attackerId), out var a) ? a.Root : RootOf(attackerId);
            if (attacker == null || attacker.m_isDisposed) attacker = victim; // the game does the same for a fall
            var by = attacker.m_sightStimulusProvider?.TryCast<IStimulusProvider>();

            Receivers who;
            if (all && (npc != null || type == Msg.Hit)) who = victim.m_damageableObject.m_damageReceivers.Cast<Receivers>();
            else if (all)
            {
                // The other survivor's health comes from their own PC. Here they only show the hit.
                var full = victim.m_damageableObject.m_damageReceivers;
                var some = new Il2CppSystem.Collections.Generic.List<IDamageReceiver>();
                for (int i = 0; i < full.Count; i++) if (full[i].Pointer != victim.m_characterStatus.Pointer) some.Add(full[i]);
                who = some.Cast<Receivers>();
            }
            else
            {
                if (npc == null) return;
                var one = new Il2CppSystem.Collections.Generic.List<IDamageReceiver>();
                one.Add(victim.m_characterStatus.Cast<IDamageReceiver>());
                who = one.Cast<Receivers>();
            }
            var d = DamageFactory.GenerateDamage(amount, causes.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<IDamageCause>>(), origin, forward, by, parts, position, collider);
            if (npc == null && type == Msg.Hit && !MayHitMe(d)) return;
            if (npc != null) npc.Hit = true;
            if (npc != null && IsPartner(attackerId)) struck[victim.Pointer] = Time.realtimeSinceStartup;
            if (type == Msg.Hit) TellHit(Msg.Damage, victimId, attackerId, all, d);
            applying = true;
            try { hits.DRS_Game_Damage_IDamageRegister_RegisterDamage(who, d); }
            finally { applying = false; }
            if (npc != null && (IsPartner(attackerId) || Same(attackerId, puppetId))) HelpFrom(victim);
        }

        /// The game's data objects have the same id on both PCs.
        static ScriptableObjectGuidProvider ByGuid(SerializableGuid id)
        {
            string key = Convert.ToHexString(Bytes(id));
            if (byGuid.TryGetValue(key, out var o) && o != null) return o;
            if (Time.realtimeSinceStartup < nextGuidLook) return null;
            nextGuidLook = Time.realtimeSinceStartup + 5f;
            byGuid.Clear();
            var took = System.Diagnostics.Stopwatch.StartNew();
            foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<ScriptableObjectGuidProvider>()))
                if (x?.TryCast<ScriptableObjectGuidProvider>() is { } g) byGuid[Convert.ToHexString(Bytes(g.Guid))] = g;
            CoopMod.Log.Msg($"{byGuid.Count} data objects found in {took.ElapsedMilliseconds} ms.");
            if (byGuid.TryGetValue(key, out o)) return o;
            CoopMod.LogLimited("Not found on this PC: data object " + key);
            return null;
        }

        // ---------- health ----------

        /// Runs right after the game applied the hits of this frame.
        static void HitsDone()
        {
            if (leads || !PlayingTrip) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                foreach (var n in npcs.Values)
                {
                    if (n.Hit) { n.Hit = false; n.HitAt = now; continue; }
                    if (n.Status == null || n.Root.m_isDisposed || !news.TryGetValue(n.Id, out var s) || !s.Known || s.Now.Health < 0f) continue;
                    var health = n.Status.m_model.m_health;
                    float mine = health.Value, real = s.Now.Health;
                    // The hit always arrives before the new health. A higher value can be an old one, so wait a moment before believing it.
                    if (mine > real || mine < real && mine > 0f && now - n.HitAt > 0.3f) health.Value = real;
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Zombie health: " + e); }
        }
    }
}
