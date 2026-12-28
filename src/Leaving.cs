using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Dependent;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model.Survivor;
using Il2CppDRS.SerializableGuid;
using Handler = Il2CppDRS.Game.GamePlansCharactersInventoryScreenCallbackHandler;

namespace ITDCoop
{
    /// <summary>
    /// At home: somebody has to leave, or learns something. The host's game decides, player 2's copy of the day follows at once.
    /// </summary>
    static unsafe partial class Online
    {
        const string PlansCall = "DRS_Game_Public_PresentationCallbackHandlers_IPlansCharactersInventoryScreenCallbackHandler_";

        static readonly Dictionary<(ulong, ulong), byte[]> shapeSent = new Dictionary<(ulong, ulong), byte[]>(); // how each survivor was when player 2 last heard
        static float nextShape;

        static void PatchLeaving(HarmonyLib.Harmony h)
        {
            Patch(h, typeof(SurvivorManager), nameof(SurvivorManager.RemoveCharacter), nameof(LeftPrefix));
            Patch(h, typeof(DependentManager), nameof(DependentManager.RemoveCharacter), nameof(DogLeftPrefix));
            Patch(h, typeof(Handler), PlansCall + "UnlockSkill", nameof(SkillPrefix));
        }

        /// Player 2 picks skills for the own survivor. It shows at once, but the host's game has the word: when it says no, how it is there comes back.
        static bool SkillPrefix(SerializableGuid __0, SerializableGuid __1)
        {
            if (link == null || !worldLive || forced || trip) return true;
            try
            {
                if (!CanLearn(__0, __1)) { if (role == Role.Host) CoopMod.Say("That skill point is spent already."); return false; } // the other player was faster
                if (role != Role.Guest) return true;
                if (watching || !Same(__0, guestSurvivor)) { CoopMod.Say("You can only choose skills for the survivor you play."); return false; }
                var b = new byte[36];
                BitConverter.TryWriteBytes(b, worldId);
                Bytes(__0).CopyTo(b, 4);
                Bytes(__1).CopyTo(b, 20);
                link.Send(Msg.Skill, b);
            }
            catch (Exception e) { CoopMod.LogLimited("Choosing a skill: " + e); return role == Role.Host; }
            return true;
        }

        /// A point to spend, and the skill is one of the two that come next.
        static bool CanLearn(SerializableGuid who, SerializableGuid skill)
        {
            var up = game.m_survivorManager.GetSurvivorById(who)?.m_survivorProgressionSystem;
            if (up?.m_skillTreeData?.m_skillTreeLevels is not { } levels || !up.DRS_Game_Survivor_Progression_IProgressionHandler_HasChoiceToMake()) return false;
            int next = 0; // the first level without a skill
            while (next < levels.Length && (Knows(up, levels[next].m_firstChoice) || Knows(up, levels[next].m_secondChoice))) next++;
            return next < levels.Length && levels[next].HasSkill(skill);
        }

        static bool Knows(Il2CppDRS.Game.Survivor.Progression.SurvivorProgressionSystem up, SerializableGuid skill) => !skill.IsEmpty() && up.m_characterTraitSystem.m_traitsDict.ContainsKey(skill);

        static void HearSkill(byte[] b)
        {
            if (b.Length != 36) throw new InvalidDataException("bad skill");
            if (role != Role.Host || !worldLive || trip || BitConverter.ToInt32(b, 0) != worldId) return;
            SerializableGuid who = FromBytes(b[4..20]), skill = FromBytes(b[20..36]);
            bool ok = Same(who, guestSurvivor) && CanLearn(who, skill);
            if (ok) game.m_plansCharactersInventoryScreenCallbackHandler.DRS_Game_Public_PresentationCallbackHandlers_IPlansCharactersInventoryScreenCallbackHandler_UnlockSkill(who, skill);
            CoopMod.Log.Msg("Player 2 chose a skill: " + (ok ? "done here too." : "not possible here."));
            shapeSent.Remove(Id2(who)); nextShape = 0f; // how it is now, also after a no
        }

        static bool TellingHome => role == Role.Host && link != null && worldLive && greeted && !trip;

        static void LeftPrefix(SerializableGuid __0, SerializableGuid __1)
        {
            try
            {
                if (TellingHome && game.m_survivorManager.GetSurvivorById(__0) != null) TellLeft(__0, __1);
            }
            catch (Exception e) { CoopMod.LogLimited("Telling who left: " + e); }
        }

        static bool heardLeft; // the host said so

        static bool DogLeftPrefix(SerializableGuid __0, SerializableGuid __1)
        {
            try
            {
                if (GuestPlaying && !trip && !heardLeft && DogOf(__0) != null) return HostOnly();
                if (TellingHome && DogOf(__0) != null) TellLeft(__0, __1);
            }
            catch (Exception e) { CoopMod.LogLimited("Telling that the dog left: " + e); }
            return true;
        }

        static void TellLeft(SerializableGuid who, SerializableGuid why)
        {
            var b = new byte[36];
            BitConverter.TryWriteBytes(b, worldId);
            Bytes(who).CopyTo(b, 4);
            Bytes(why).CopyTo(b, 20);
            link.Send(Msg.Left, b);
        }

        static void HearLeft(byte[] b)
        {
            if (b.Length != 36) throw new InvalidDataException("bad news from home");
            if (role != Role.Guest || !worldLive || trip || BitConverter.ToInt32(b, 0) != worldId) return;
            var who = FromBytes(b[4..20]);
            if (game.m_survivorManager.GetSurvivorById(who) == null)
            {
                if (DogOf(who) == null) return;
                heardLeft = true;
                try { game.m_dependentManager.RemoveCharacter(who, FromBytes(b[20..36])); }
                finally { heardLeft = false; }
                game.m_dependentManager.CheckForDeaths();
                return;
            }
            bool mine = !watching && Same(who, guestSurvivor);
            if (mine || Same(who, looking)) TakeOrWatch(default);
            roster.RemoveAll(x => Same(x, who)); asleep.RemoveAll(x => Same(x, who));
            game.m_survivorManager.RemoveCharacter(who, FromBytes(b[20..36]));
            game.m_survivorManager.CheckForDeaths();
            if (mine) CoopMod.Say("Your survivor had to leave the shelter. You are watching now.");
        }

        /// Health, needs, level and traits. What an event, a meal or a new skill changes in the host's game shows on player 2's PC the same day.
        static byte[] ShapeOf(SurvivorModel m)
        {
            var o = new MemoryStream(); var w = new BinaryWriter(o);
            foreach (var x in new[] { m.m_health, m.m_hunger, m.m_sleep, m.m_morale }) w.Write(x == null ? 0 : Mathf.RoundToInt(x.Value * 10f));
            w.Write(Mathf.RoundToInt(m.m_xp)); w.Write(m.m_level);
            for (int i = 0; m.m_characterTraits != null && i < m.m_characterTraits.Count; i++) w.Write(Bytes(m.m_characterTraits[i].m_guid));
            return o.ToArray();
        }

        /// Host, once per second at home.
        static void WatchShapes()
        {
            if (!TellingHome) { if (shapeSent.Count > 0) shapeSent.Clear(); return; }
            float now = Time.realtimeSinceStartup;
            if (now < nextShape) return;
            nextShape = now + 1f;
            try
            {
                var ids = Pcm.m_gameModel.m_survivorIds;
                for (int i = 0; i < ids.Count; i++)
                {
                    var id = ids[i];
                    if (game.m_survivorManager.GetSurvivorById(id)?.m_model is not { } m || m.IsDead) continue;
                    var shape = ShapeOf(m);
                    if (shapeSent.TryGetValue(Id2(id), out var old) && shape.AsSpan().SequenceEqual(old)) continue;
                    shapeSent[Id2(id)] = shape;
                    var body = Write(m); var b = new byte[20 + body.Length];
                    BitConverter.TryWriteBytes(b, worldId);
                    Bytes(id).CopyTo(b, 4);
                    body.CopyTo(b, 20);
                    link.Send(Msg.Shape, b);
                }
            }
            catch (Exception e) { nextShape = now + 10f; CoopMod.LogLimited("Telling how the survivors are: " + e); }
            try
            {
                var dogs = game.m_dependentManager?.m_characters;
                for (int i = 0; dogs != null && i < dogs.Count; i++)
                {
                    if (dogs[i]?.m_model is not { } m || m.IsDead) continue;
                    var b = new byte[28];
                    BitConverter.TryWriteBytes(b, worldId);
                    Bytes(m.m_guid).CopyTo(b, 4);
                    BitConverter.TryWriteBytes(b.AsSpan(20), m.m_health?.Value ?? 0f);
                    BitConverter.TryWriteBytes(b.AsSpan(24), m.m_hunger?.Value ?? 0f);
                    if (shapeSent.TryGetValue(Id2(m.m_guid), out var old) && b.AsSpan().SequenceEqual(old)) continue;
                    shapeSent[Id2(m.m_guid)] = b;
                    link.Send(Msg.Dog, b);
                }
            }
            catch (Exception e) { nextShape = now + 10f; CoopMod.LogLimited("Telling how the dog is: " + e); }
        }

        static Dependent DogOf(SerializableGuid id)
        {
            var dogs = game.m_dependentManager?.m_characters;
            for (int i = 0; dogs != null && i < dogs.Count; i++) if (dogs[i]?.m_model is { } m && Same(m.m_guid, id)) return dogs[i];
            return null;
        }

        static void HearDog(byte[] b)
        {
            if (b.Length != 28) throw new InvalidDataException("bad dog");
            if (role != Role.Guest || !worldLive || trip || BitConverter.ToInt32(b, 0) != worldId || DogOf(FromBytes(b[4..20]))?.m_model is not { } m) return;
            float health = BitConverter.ToSingle(b, 20), hunger = BitConverter.ToSingle(b, 24);
            if (!float.IsFinite(health) || !float.IsFinite(hunger)) return;
            if (m.m_health != null && m.m_health.Value != health) m.m_health.Value = health;
            if (m.m_hunger != null && m.m_hunger.Value != hunger) m.m_hunger.Value = hunger;
        }

        static void HearShape(byte[] b)
        {
            if (b.Length < 24 || b.Length > 2000000) throw new InvalidDataException("bad survivor");
            if (role != Role.Guest || !worldLive || trip || BitConverter.ToInt32(b, 0) != worldId) return;
            var s = game.m_survivorManager.GetSurvivorById(FromBytes(b[4..20]));
            if (s?.m_model == null) return;
            var from = Read<SurvivorModel>(b[20..]);
            if (from == null || ShapeOf(from).AsSpan().SequenceEqual(ShapeOf(s.m_model))) return;
            from.m_inventory = null; // the bags are told separately
            TakeOver(s, from);
        }
    }
}
