// A shake of the screen (and of the controller) belongs to the player it happens to. What the world itself does, like an
// explosion, still shakes both screens.
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Il2CppDRS.Game.Character.Visual;
using Il2CppDRS.Game.Character.Visual.WeaponPresentationComponents;
using Il2CppDRS.Game.ScreenShake;
using Il2CppDRS.SerializableGuid;
using DrsDamage = Il2CppDRS.Game.Damage.Damage;

namespace ITDCoop
{
    static unsafe partial class Online
    {
        static int quiet;                   // inside something that only concerns the other player
        internal static int shakes, shakesQuiet; // for the tests

        static void PatchShake(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(ScreenShakeManager), nameof(ScreenShakeManager.DRS_Game_Public_IScreenShakeRegister_GenerateImpulseAt)), Hook(nameof(ShakePrefix)));
            h.Patch(Target(typeof(CharacterPresentationDamageHandler), nameof(CharacterPresentationDamageHandler.DRS_Game_Damage_IDamageReceiver_Damage)), Hook(nameof(ShownHitPrefix)), finalizer: Hook(nameof(ShownHitDone)));
            h.Patch(Target(typeof(CharacterScreenShaker), nameof(CharacterScreenShaker.GenerateImpulseForCauses)), Hook(nameof(HitShakePrefix)), finalizer: Hook(nameof(ShakeDone)));
            foreach (var name in new[] { nameof(CharacterScreenShaker.OnCharacterStateEntered), nameof(CharacterScreenShaker.OnCharacterExecutionHit), nameof(CharacterScreenShaker.OnCharacterStruggleLostHit), nameof(CharacterScreenShaker.OnBargeImpact) })
                h.Patch(Target(typeof(CharacterScreenShaker), name), Hook(nameof(OwnShakePrefix)), finalizer: Hook(nameof(ShakeDone)));
            // Its Stopped and Failed do nothing, and the game shares one piece of code between all methods that do nothing: never patch those.
            h.Patch(Target(typeof(WeaponScreenShakeComponent), nameof(WeaponScreenShakeComponent.OnWeaponActionPerformedInternal)), Hook(nameof(WeaponShakePrefix)), finalizer: Hook(nameof(ShakeDone)));
        }

        /// A player who only watches looks through the other one's eyes and feels everything.
        static bool Theirs(bool theirs) => theirs && PlayingTrip && together && !watching; // also hits that the other PC told us about

        static bool ShakePrefix()
        {
            if (quiet > 0) { shakesQuiet++; return false; }
            shakes++;
            return true;
        }

        static readonly Dictionary<IntPtr, float> struck = new Dictionary<IntPtr, float>(); // zombies the other player hit, and when: how they fall shakes that player's screen only
        static SerializableGuid hitBy; // who dealt the hit that is being shown right now

        static void ShownHitPrefix(DrsDamage __0)
        {
            try { hitBy = __0?.m_damageStimulusProvider is { } by ? by.OwnerModelGuid : default; }
            catch (Exception e) { hitBy = default; CoopMod.LogLimited("Who dealt a hit: " + e); }
        }

        static void ShownHitDone() => hitBy = default;

        /// My survivor gets hit, or hits somebody: mine. The other survivor does: theirs.
        static void HitShakePrefix(CharacterScreenShaker __instance, out bool __state)
        {
            __state = false;
            if (game?.m_survivorManager == null || __instance.m_root == null) return; // on the way to another place
            try
            {
                var who = __instance.m_root;
                bool me = Mine is { } m && who != null && m.Pointer == who.Pointer;
                bool survivor = who?.m_model != null && game.m_survivorManager.GetSurvivorById(who.m_model.Guid) != null; // the copy of a survivor who just died is no puppet any more
                if (__state = Theirs(!me && !IsMe(hitBy) && (survivor || IsPartner(hitBy)))) quiet++;
            }
            catch (Exception e) { CoopMod.LogLimited("A shake from a hit: " + e); }
        }

        static void OwnShakePrefix(CharacterScreenShaker __instance, out bool __state)
        {
            __state = false;
            try { if (__state = Theirs(IsPuppet(__instance.m_root) || __instance.m_root != null && struck.TryGetValue(__instance.m_root.Pointer, out float at) && Time.realtimeSinceStartup < at + 2f)) quiet++; }
            catch (Exception e) { CoopMod.LogLimited("A shake: " + e); }
        }

        static void WeaponShakePrefix(WeaponScreenShakeComponent __instance, out bool __state)
        {
            __state = false;
            try
            {
                var body = puppet?.m_characterTransform;
                if (__state = Theirs(body != null && __instance.m_transform != null && __instance.m_transform.IsChildOf(body))) quiet++;
            }
            catch (Exception e) { CoopMod.LogLimited("A shake from a weapon: " + e); }
        }

        static void ShakeDone(bool __state) { if (__state) quiet--; }
    }
}
