using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Environment.Interactable.Module.InventoryProviderModule;
using Il2CppDRS.Game.GamePhase;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Model.Environment.Corpse;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// A survivor who dies while the other player is still out there: the trip goes on, the dead player watches,
    /// and the body holds the bag so the other player can loot it.
    /// </summary>
    static unsafe partial class Online
    {
        const float BodyAfter = 2.5f; // the survivor falls first

        static bool partnerDead;
        static float deadAt, partnerDeadAt; // 0 = nothing to do any more
        static IntPtr deadRoot;             // this player's dead survivor. The game needs it when the trip ends

        static readonly Dictionary<IntPtr, SerializableGuid> bodyOf = new Dictionary<IntPtr, SerializableGuid>();          // bag of a body -> who it was
        static readonly Dictionary<(ulong, ulong), Inventory> bodies = new Dictionary<(ulong, ulong), Inventory>();

        static void PatchDeath(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(GamePhaseScavenge), nameof(GamePhaseScavenge.CheckSurvivorDeparted)), Hook(nameof(DepartedPrefix)));
            h.Patch(Target(typeof(ZombifiedSurvivorManager), nameof(ZombifiedSurvivorManager.TrySpawnZombifiedSurvivor)), Hook(nameof(TurnPrefix)));
            h.Patch(Target(typeof(PlayableCharacterManager), nameof(PlayableCharacterManager.DespawnSurvivorFromRoot)), Hook(nameof(DespawnPrefix)));
        }

        static bool toldDead;

        static void ResetDeath() { StandStill(false); choosing = false; partnerDeadAt = 0f; ResetBodies(); }

        /// For the next map.
        static void ResetBodies() { Do(DownPart, ResetDown); Do(HealPart, ResetHeal); iAmDead = partnerDead = toldDead = false; deadAt = 0f; deadRoot = IntPtr.Zero; bodyOf.Clear(); bodies.Clear(); }

        /// The game takes a dead survivor off the map at once, because its trip is over then.
        static bool DespawnPrefix(CharacterRoot __0) => deadRoot == IntPtr.Zero || __0 == null || __0.Pointer != deadRoot;

        /// The health of this PC's survivor changed. When it reaches 0 the game ends the trip.
        static bool DepartedPrefix(float __0, float __1)
        {
            try
            {
                if (__0 <= 0f || __1 > 0f || !PlayingTrip || link == null) return true;
                if (!watching && !iAmDead)
                {
                    CloseTrade(null, true);
                    iAmDead = deathPending = true;
                    deadAt = Time.realtimeSinceStartup;
                    var bag = BagOf(tripOwn)?.m_model;
                    link.Send(Msg.Died, With(tripId, bag == null ? new byte[4] : Pack(bag)));
                    CoopMod.Log.Msg("Your survivor died.");
                    MakeBody(tripOwn);
                }
                deadRoot = RootOf(tripOwn)?.Pointer ?? IntPtr.Zero;
                iAmOut = watching = true;
                return false; // the trip goes on, see NextStep
            }
            catch (Exception e) { CoopMod.Log.Error("A survivor died: " + e); return true; }
        }

        static byte[] With(int first, byte[] rest)
        {
            var b = new byte[4 + rest.Length];
            BitConverter.TryWriteBytes(b, first);
            rest.CopyTo(b, 4);
            return b;
        }

        static void HearDied(byte[] b)
        {
            if (b.Length < 8) throw new InvalidDataException("bad death message");
            if (!trip || BitConverter.ToInt32(b, 0) != tripId || !theirLive) return;
            CloseTrade(null, true);
            theirLive = false;
            awaitOut = deathPending = true;
            partnerDeadAt = Time.realtimeSinceStartup;
            CoopMod.Log.Msg("The other player's survivor died.");
            string who = role == Role.Host ? "Player 2's survivor died" : "The host's survivor died";
            if (!PlayingTrip || !together)
            {
                if (role == Role.Host && game.m_survivorManager.GetSurvivorById(theirWho) is { } s) s.m_model.m_health.Value = 0f;
                CoopMod.Say(who + " on another map.");
                return;
            }
            var bag = BagOf(partner);
            if (bag != null) Unpack(bag, b[4..]);
            partnerDead = true;
            var root = puppet ?? RootOf(partner);
            puppet = null; // the body stays as it is
            if (puppetInputs != null) for (byte* p = (byte*)puppetInputs.Pointer + 0x10, end = p + InputSize; p < end; p++) *p = 0;
            puppetInputs = null; puppetProvider = null;
            partnerOut = true;
            if (root != null && !root.m_isDisposed) root.m_model.m_health.Value = 0f;
            CoopMod.Say(watching ? who + "." : who + ". You can loot the body.");
        }

        /// Every frame while this PC is on a map.
        static void Deaths()
        {
            float now = Time.realtimeSinceStartup;
            if (deadAt > 0f && now > deadAt + BodyAfter)
            {
                deadAt = 0f;
                if (together && puppet != null && !partnerDead) { Follow(puppet); CoopMod.Say(role == Role.Host ? "Your survivor died. Now watching player 2." : "Your survivor died. Now watching the host."); }
                if (role == Role.Host) AskHost(true);
            }
            if (partnerDeadAt > 0f && now > partnerDeadAt + BodyAfter)
            {
                partnerDeadAt = 0f;
                if (partnerDead && !partner.IsEmpty()) MakeBody(partner);
                if (role == Role.Host) AskHost(false);
            }
        }

        /// The game does this itself when a trip ends with a dead survivor. It moves the bag into the body.
        static void MakeBody(SerializableGuid who)
        {
            var root = RootOf(who);
            if (root == null || root.m_isDisposed) { CoopMod.Log.Warning("No body: that survivor is not here any more."); return; }
            if (HasBody(who)) return;
            game.m_corpseManager.AddCorpseForSurvivor(root, who);
            FindBodies();
            CoopMod.Log.Msg(bodies.ContainsKey(Id2(who)) ? "The body can be looted." : "The body has nothing to loot.");
        }

        static bool HasBody(SerializableGuid who) => game.m_corpseManager.GetCurrentLocationModel()?.m_survivorCorpses?.ContainsKey(who) == true;

        /// The trip is over for a survivor who already lies there as a body, so that one does not come back as a zombie too.
        static bool TurnPrefix(Il2CppDRS.Game.Survivor.Survivor __1, ref bool __result)
        {
            if (role == Role.None || __1 == null || !HasBody(__1.Guid)) return true;
            __result = false;
            return false;
        }

        /// The game gives the bag of a body a new id on each PC, so bodies go by the id of the character.
        static void FindBodies()
        {
            bodyOf.Clear(); bodies.Clear();
            var place = game.m_corpseManager.GetCurrentLocationModel();
            if (place == null) return;
            void Add(SerializableGuid who, CorpseModel c)
            {
                if (c?.m_interactableModel == null || !game.m_interactableManager.m_interactables.TryGetValue(c.m_interactableModel.m_guid, out var i) || i?.m_modules == null) return;
                foreach (var m in i.m_modules)
                    if (m.Value?.TryCast<InteractableInventoryModule>()?.m_inventory is { } inv) { bodyOf[inv.Pointer] = who; bodies[Id2(who)] = inv; return; }
            }
            if (place.m_survivorCorpses != null) foreach (var kv in place.m_survivorCorpses) Add(kv.Key, kv.Value);
            if (place.m_npcCorpses != null) foreach (var kv in place.m_npcCorpses) Add(kv.Key, kv.Value);
        }
    }
}
