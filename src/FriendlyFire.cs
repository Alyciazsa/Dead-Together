using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppDRS.Database.Explosion;
using Il2CppDRS.Database.Faction;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.Equipment.Weaponry.Components;
using Il2CppDRS.Game.Damage;
using Il2CppDRS.Game.Explosion;
using Il2CppDRS.Game.Projectile;
using UnityEngine;
using DrsDamage = Il2CppDRS.Game.Damage.Damage;

namespace ITDCoop
{
    /// <summary>
    /// Friendly fire. Off: nothing one player does hurts the other. On, the host decides that for both: bullets, bolts and bombs do, never a blow.
    /// The game lets no survivor hit another, so for the moment of my shot the other survivor counts as an enemy, and the game finds out by itself whether the bullet hits.
    /// My PC then tells the other one of the hit. Bombs fly and blow up on both PCs, each one only looks at its own survivor.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Bomb { public Projectile What; public bool Theirs; public float Since; }

        static readonly List<Bomb> bombs = new(); static readonly List<(Vector3 At, float Time)> theirBlasts = new();
        static Faction enemySide, realSide; static DamageableObject swapped;

        static void PatchFriendlyFire(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(DamageApplicationComponent), nameof(DamageApplicationComponent.FindAndApplyDamage)), Hook(nameof(ShotPrefix)), finalizer: Hook(nameof(ShotDone)));
            h.Patch(Target(typeof(Projectile), nameof(Projectile.OnTriggerEnter)), Hook(nameof(BoltPrefix)), finalizer: Hook(nameof(ShotDone)));
            h.Patch(Target(typeof(ExplosionManager), nameof(ExplosionManager.InitExplosion)), Hook(nameof(BlastPrefix)));
        }

        // ---------- bullets and bolts ----------

        static void ShotPrefix(DamageApplicationComponent __instance)
        {
            try
            {
                if (!rules.FriendlyFire || !Sharing || swapped != null || __instance.m_damageableFinder?.TryCast<LineDamageableFinder>() == null) return;
                if (__instance.m_parentWeapon?.m_damageStimulusProvider is { } by && IsMe(by.OwnerModelGuid)) AsEnemy();
            }
            catch (Exception e) { CoopMod.LogLimited("Friendly fire: " + e); }
        }

        static void BoltPrefix(Projectile __instance)
        {
            if (!rules.FriendlyFire || !Sharing || swapped != null) return;
            try { if (bombs.Any(b => !b.Theirs && b.What != null && b.What.Pointer == __instance.Pointer)) AsEnemy(); } catch (Exception e) { CoopMod.LogLimited("Friendly fire: " + e); }
        }

        static void AsEnemy()
        {
            if (puppet == null || puppet.m_isDisposed || theirFall != null || puppet.m_damageableObject?.TryCast<DamageableObject>() is not { m_objectFaction: not null } body) return;
            var mine = body.m_objectFaction; if (enemySide == null) enemySide = ITDShared.Tools.All<Faction>().FirstOrDefault(f => f.Pointer != mine.Pointer && mine.GetRelationshipForOtherFaction(f) is { m_canDamage: true, m_canHitWithProjectiles: true });
            if (enemySide == null) return; realSide = mine; swapped = body; body.m_objectFaction = enemySide;
        }

        static void ShotDone() { if (swapped == null) return; try { swapped.m_objectFaction = realSide; } finally { swapped = null; realSide = null; } }

        // ---------- bombs ----------

        /// Called for everything thrown or shot that flies. The game uses the same object again for a later throw, maybe of the other player.
        static void NoteBomb(Projectile what, bool theirs) { bombs.RemoveAll(b => Time.time - b.Since > 60f || Gone(b.What) || b.What.Pointer == what.Pointer); bombs.Add(new Bomb { What = what, Theirs = theirs, Since = Time.time }); }

        static void BlastPrefix(Il2CppPikPok.Core.GameObjectPool.Poolable __1)
        {
            if (!Sharing || __1 == null) return;
            try
            {
                var at = __1.transform.position; theirBlasts.RemoveAll(b => Time.time - b.Time > 10f); Bomb by = null; float least = 1.5f;
                foreach (var b in bombs) if (b.What != null) { float d = Vector3.Distance(b.What.transform.position, at); if (d < least) { least = d; by = b; } }
                if (by is { Theirs: true }) theirBlasts.Add((at, Time.time)); BlastNote(at, by);
            }
            catch (Exception e) { CoopMod.LogLimited("Whose bomb: " + e); }
        }

        [System.Diagnostics.Conditional("TESTMODE")]
        static void BlastNote(Vector3 at, Bomb by) => CoopMod.Log.Msg($"FRIEND BLAST at {at.x:0.0},{at.y:0.0} by {(by == null ? "nobody" : by.Theirs ? "the other" : "me")} of {bombs.Count}");

        static bool FromBlast(DrsDamage d)
        {
            var causes = d.m_damageCauses; for (int i = 0; causes != null && i < causes.Count; i++) if (causes[i]?.TryCast<ExplosionDefinition>() != null) return true;
            return false;
        }

        // ---------- what counts ----------

        /// My hit on the other player. True: tell their PC.
        static bool HurtsThem(DrsDamage d, bool byMe) { bool yes = byMe && rules.FriendlyFire && FromGun(d) && !FromBlast(d); FriendNote("mine", d, yes); return yes; }

        /// A hit on me. False: it comes from the other player and must not count here.
        static bool HurtsMe(DrsDamage d, bool byThem)
        {
            bool blast = FromBlast(d), theirs = byThem || blast && theirBlasts.Any(b => Vector3.Distance(b.At, d.m_damageOrigin) < 1.5f);
            bool yes = !theirs || blast && rules.FriendlyFire; if (theirs || blast) FriendNote("theirs", d, yes); return yes;
        }

        /// Their PC says that they hit me.
        static bool MayHitMe(DrsDamage d) => rules.FriendlyFire && FromGun(d);

        /// No knife and no club. The kind of damage says it: every gun and bolt has a kind of its own.
        static bool FromGun(DrsDamage d)
        {
            var causes = d.m_damageCauses; for (int i = 0; causes != null && i < causes.Count; i++) if (causes[i]?.TryCast<UnityEngine.Object>() is { } c && GunWords.Any(w => c.name.Contains(w, StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }
        static readonly string[] GunWords = { "Firearm", "Gun", "Bullet", "Ranged", "Projectile", "Pistol", "Rifle", "Crossbow", "Bolt", "Revolver" };

        [System.Diagnostics.Conditional("TESTMODE")]
        static void FriendNote(string who, DrsDamage d, bool counts)
        {
            var o = ""; var causes = d.m_damageCauses; for (int i = 0; causes != null && i < causes.Count; i++) o += ClassName(causes[i].Pointer) + ":" + causes[i]?.TryCast<UnityEngine.Object>()?.name + " ";
            CoopMod.Log.Msg($"FRIEND HIT {who} {d.m_damageAmount:0.0} counts={counts} rule={rules.FriendlyFire} by {(d.m_damageStimulusProvider == null ? "-" : Hex(d.m_damageStimulusProvider.OwnerModelGuid))} from {d.m_damageOrigin.x:0.0},{d.m_damageOrigin.y:0.0}: {o}");
        }
    }
}
