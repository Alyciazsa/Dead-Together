using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Character.Equipment.Weaponry.Execution;
using Il2CppDRS.Database.Character.Struggle;
using Il2CppDRS.Game.AI.HitReaction;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.Execution;
using Il2CppDRS.Game.Character.Struggle;
using Il2CppDRS.Game.QTE;
using Il2CppDRS.SerializableGuid;
using Phase = Il2CppDRS.Game.Character.Struggle.StruggleSequence.StrugglePhase;

namespace ITDCoop
{
    /// <summary>
    /// Moves that need two characters: executions and grabs. The PC of the player who takes part decides, the host decides
    /// between zombies and other people. The other PC plays the same move and waits for the result.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Grab
        {
            public StruggleSequence Seq; // null: the game here did not start it yet or broke it off, so it is tried again
            public CharacterRoot Grabber, Victim;
            public StruggleTypeId Type;
            public DirectionalStruggleParticipantData A, V;
            public float Since;
            public int Result; // 0 not known yet, 1 the grabber won, 2 the victim won
        }

        static readonly List<Grab> grabs = new List<Grab>(); // decided on the other PC
        static readonly List<(IntPtr Seq, byte[] Who)> ourGrabs = new List<(IntPtr, byte[])>(); // decided here, the other PC plays them
        const float GrabRetry = 2f; // seconds
        static IntPtr helped; // the grab of this player that the other player's hit has won
        static readonly Queue<(Msg, byte[])> fights = new Queue<(Msg, byte[])>();
        static bool quietGrab; // one of those changes: its button game belongs to the other PC
        const uint Reels = 1u << 25; // NpcState.Held: a hit staggers it right now
        const uint FightsBack = 1u << 26; // NpcState.Held: breaks out of its stagger to hit back
        const uint Immune = 1u << 27; // NpcState.Held: fights back, so hits do not stagger it or throw it down right now
        const uint Vulnerable = 1u << 28; // NpcState.Held: can be killed at once right now

        static void PatchFights(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(CharacterExecutionManager), nameof(CharacterExecutionManager.RegisterExecution)), Late(nameof(ExecutionPrefix)));
            h.Patch(Target(typeof(CharacterStruggleManager), nameof(CharacterStruggleManager.RegisterStruggle)), Hook(nameof(GrabPrefix)), Hook(nameof(GrabPostfix)));
            h.Patch(Target(typeof(CharacterStruggleManager), nameof(CharacterStruggleManager.DRS_Utils_Framework_ISimulatable_Simulate)), Hook(nameof(HoldGrabs)), Hook(nameof(StartFights)));
            h.Patch(Target(typeof(StruggleSequence), nameof(StruggleSequence.SetState)), Hook(nameof(GrabStatePrefix)), Hook(nameof(GrabStatePostfix)));
            h.Patch(Target(typeof(StruggleSequence), nameof(StruggleSequence.SimulateResolutionCheck)), Hook(nameof(GrabResultPrefix)));
            h.Patch(Target(typeof(QTEController), nameof(QTEController.PlayQTE)), Hook(nameof(ButtonGamePrefix)));
            h.Patch(Target(typeof(QTEController), nameof(QTEController.CancelQTE)), Hook(nameof(ButtonGamePrefix)));
        }

        /// The game starts these while characters move. A grab that starts at another moment is called off at once.
        static void StartFights()
        {
            while (fights.Count > 0)
            {
                var (type, b) = fights.Dequeue();
                try { if (type == Msg.Execute) HearExecution(b); else if (type == Msg.GrabEnd) HearGrabEnd(b); else HearGrab(b, type == Msg.GrabAsk); }
                catch (Exception e) { CoopMod.LogLimited("Playing a fight from the other PC: " + e); }
            }
        }

        static bool Sharing => PlayingTrip && together && link != null && !applying;

        static bool Is(CharacterRoot a, CharacterRoot b) => a != null && b != null && a.Pointer == b.Pointer;

        static bool IDecide(CharacterRoot a, CharacterRoot b)
        {
            var me = Mine;
            if (Is(a, me) || Is(b, me)) return true;
            if (Is(a, puppet) || Is(b, puppet)) return false;
            return leads;
        }

        static SerializableGuid IdOf(CharacterRoot r)
        {
            if (Is(r, puppet)) return puppetId;
            if (Is(r, Mine)) return Selected();
            FindNpcs();
            foreach (var n in npcs.Values) if (Is(n.Root, r)) return n.Full;
            return default;
        }

        static CharacterRoot CharacterBy(SerializableGuid id)
        {
            FindNpcs();
            var r = npcs.TryGetValue(Key(id), out var n) ? n.Root : RootOf(id);
            return r == null || r.m_isDisposed ? null : r;
        }

        // ---------- executions ----------

        static AExecutionData theirMove; // the finishing move the other PC picked, while it starts here

        /// After the hooks of other mods: some pick a finishing move of their own here, by chance.
        static HarmonyLib.HarmonyMethod Late(string name) { var h = Hook(name); h.priority = HarmonyLib.Priority.Last; return h; }

        static bool ExecutionPrefix(CharacterRoot __0, CharacterRoot __1, ref AExecutionData __2, ExecutionType __3)
        {
            if (theirMove != null) __2 = theirMove;
            if (!Sharing) return true;
            try
            {
                if (!IDecide(__0, __1)) return false;
                if (__2 == null || __3 == null) return true;
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                w.Write(worldId);
                w.Write(Bytes(IdOf(__0))); w.Write(Bytes(IdOf(__1)));
                w.Write(Bytes(__2.Guid)); w.Write(Bytes(__3.Guid));
                link.Send(Msg.Execute, m.ToArray());
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing an execution: " + e); }
            return true;
        }

        static void HearExecution(byte[] b)
        {
            if (b.Length != 68) throw new InvalidDataException("bad execution");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var by = CharacterBy(FromBytes(b[4..20])); var victim = CharacterBy(FromBytes(b[20..36]));
            var data = ByGuid(FromBytes(b[36..52]))?.TryCast<AExecutionData>();
            var type = ByGuid(FromBytes(b[52..68]))?.TryCast<ExecutionType>();
            if (by == null || victim == null || data == null || type == null) { CoopMod.Log.Warning("An execution could not be played here."); return; }
            CoopMod.Log.Msg("Playing an execution from the other PC.");
            applying = true; theirMove = data;
            try { game.m_executionManager.RegisterExecution(by, victim, data, type); }
            finally { applying = false; theirMove = null; }
        }

        /// A short moment after a hit in which a zombie can be killed at once. The host's AI decides on it.
        static AiHitReactionSystem Reactions(Npc n)
        {
            if (n.ReactionsKnown) return n.Reactions;
            var list = n.Root.m_damageableObject?.m_damageReceivers;
            if (list == null) return null;
            n.ReactionsKnown = true;
            for (int i = 0; i < list.Count; i++) if (list[i]?.TryCast<AiHitReactionSystem>() is { } r) n.Reactions = r;
            return n.Reactions;
        }

        /// The host's AI decides when a zombie fights back. Without this, player 2 sees it stagger or fall while it stands on the host's PC.
        static void SetFightsBack(Npc n, bool back, bool immune)
        {
            var r = Reactions(n);
            if (r == null) return;
            if (r.m_retaliationActive != back) r.m_retaliationActive = back;
            if (r.m_knockdownAndKnockbackImmune != immune) r.m_knockdownAndKnockbackImmune = immune;
        }

        /// The host's zombie stands again, so this one stops to stagger. A hit arrives before the news that the zombie shrugged it off.
        static void EndReeling(Npc n, bool theirs, bool strikes)
        {
            if (theirs && !strikes || !IsReeling(n.Root)) { n.ReelsAlone = 0f; return; }
            float now = Time.realtimeSinceStartup;
            if (n.ReelsAlone == 0f) n.ReelsAlone = now;
            if (now - n.ReelsAlone < 0.12f && !strikes) return;
            var leaf = n.Root.m_stateMachine.m_activeLeafState.TryCast<Il2CppDRS.Game.Character.States.ConcreteStates.EmptyTimedState>();
            if (leaf != null) leaf.m_startTime -= leaf.m_duration; // its time is over
            n.ReelsAlone = 0f;
        }

        static void SetVulnerable(Npc n, bool on)
        {
            var r = Reactions(n);
            if (r == null || r.m_critVulnerabilityActive == on) return;
            r.Cast<IAiHitReactionSystem>().CriticalVulnerabilityActive = on;
        }

        // ---------- grabs ----------

        static float nextGrabAsk;

        static bool GrabPrefix(StruggleTypeId __0, CharacterRoot __1, CharacterRoot __2, DirectionalStruggleParticipantData __3, DirectionalStruggleParticipantData __4, ref bool __result)
        {
            if (!Sharing || IDecide(__1, __2)) return true;
            __result = false; // the other PC starts it
            if (leads && Is(__2, puppet) && Time.realtimeSinceStartup >= nextGrabAsk)
            {
                nextGrabAsk = Time.realtimeSinceStartup + 0.5f;
                TellGrabStart(Msg.GrabAsk, __0, __1, __2, __3, __4);
            }
            return false;
        }

        static void GrabPostfix(StruggleTypeId __0, CharacterRoot __1, CharacterRoot __2, DirectionalStruggleParticipantData __3, DirectionalStruggleParticipantData __4, bool __result)
        {
            if (__result && trade != null && (Is(__1, Mine) || Is(__2, Mine))) CloseTrade("You were attacked, the trade is off.");
            if (!__result || !Sharing || !IDecide(__1, __2)) return;
            TellGrabStart(Msg.Grab, __0, __1, __2, __3, __4);
            helped = IntPtr.Zero;
            if (game.m_characterStruggleManager.m_characterToActiveStruggle.TryGetValue(__2, out var seq)) ourGrabs.Add((seq.Pointer, Bytes(IdOf(__1)).Concat(Bytes(IdOf(__2))).ToArray()));
        }

        static void TellGrabStart(Msg what, StruggleTypeId type, CharacterRoot grabber, CharacterRoot victim, DirectionalStruggleParticipantData a, DirectionalStruggleParticipantData v)
        {
            try
            {
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                w.Write(worldId);
                w.Write(Bytes(IdOf(grabber))); w.Write(Bytes(IdOf(victim)));
                w.Write(Bytes(type.Guid));
                foreach (var d in new[] { a, v }) { w.Write(d?.m_grabFromFrontData?.name ?? ""); w.Write(d?.m_grabFromBehindData?.name ?? ""); }
                link.Send(what, m.ToArray());
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing a grab: " + e); }
        }

        /// asked: the host's zombie wants to grab the survivor of this PC. It starts here, and the host gets it back as a normal grab.
        static void HearGrab(byte[] b, bool asked)
        {
            if (b.Length < 56 || b.Length > 1000) throw new InvalidDataException("bad grab");
            var r = new BinaryReader(new MemoryStream(b));
            if (r.ReadInt32() != worldId || !PlayingTrip) return;
            var grabber = CharacterBy(FromBytes(r.ReadBytes(16))); var victim = CharacterBy(FromBytes(r.ReadBytes(16)));
            var type = ByGuid(FromBytes(r.ReadBytes(16)))?.TryCast<StruggleTypeId>();
            DirectionalStruggleParticipantData Side()
            {
                StruggleParticipantData Part() { string name = r.ReadString(); return name.Length == 0 ? null : Asset<StruggleParticipantData>(name); }
                return new DirectionalStruggleParticipantData { m_grabFromFrontData = Part(), m_grabFromBehindData = Part() };
            }
            var a = Side(); var v = Side();
            if (grabber == null || victim == null || type == null) { CoopMod.Log.Warning("A grab could not be played here."); return; }
            var manager = game.m_characterStruggleManager;
            bool ok;
            if (asked) { if (Is(victim, Mine)) manager.RegisterStruggle(type, grabber, victim, a, v); return; }
            grabs.RemoveAll(x => Is(x.Victim, victim) && x.Seq == null);
            var g = new Grab { Grabber = grabber, Victim = victim, Type = type, A = a, V = v, Since = Time.realtimeSinceStartup };
            ok = PlayGrab(g);
            CoopMod.Log.Msg("Playing a grab from the other PC: " + (ok ? "ok." : "not possible now, trying again."));
            grabs.Add(g);
        }

        static bool PlayGrab(Grab g)
        {
            var manager = game.m_characterStruggleManager;
            applying = true;
            try { if (!manager.RegisterStruggle(g.Type, g.Grabber, g.Victim, g.A, g.V)) return false; }
            finally { applying = false; }
            if (!manager.m_characterToActiveStruggle.TryGetValue(g.Victim, out var seq)) return false;
            g.Seq = seq;
            return true;
        }

        /// The other PC plays a grab of this one that does not run here yet. It must do nothing else, or it can not start.
        static bool WaitsForGrab(CharacterRoot r)
        {
            foreach (var g in grabs) if (g.Seq == null && Is(g.Grabber, r)) return true;
            return false;
        }

        /// Who holds this survivor in a grab that the other PC decides.
        static CharacterRoot GrabberOf(CharacterRoot victim)
        {
            foreach (var g in grabs) if (g.Seq != null && Is(g.Victim, victim) && !g.Grabber.m_isDisposed) return g.Grabber;
            return null;
        }

        static Grab TheirGrab(StruggleSequence s) => grabs.Find(g => g.Seq != null && g.Seq.Pointer == s.Pointer && Is(g.Victim, s.m_victimRoot));

        static void TellGrabEnd(byte[] who, byte result)
        {
            var b = new byte[37];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId);
            who.CopyTo(b, 4);
            b[36] = result;
            link.Send(Msg.GrabEnd, b);
        }

        static void GrabStatePrefix(StruggleSequence __instance, Phase __0)
        {
            if (!PlayingTrip) return;
            try
            {
                quietGrab = TheirGrab(__instance) != null;
                if (quietGrab || !Sharing || __0 != Phase.Finishing && __0 != Phase.Canceled || !IDecide(__instance.m_grabberRoot, __instance.m_victimRoot)) return;
                TellGrabEnd(Bytes(IdOf(__instance.m_grabberRoot)).Concat(Bytes(IdOf(__instance.m_victimRoot))).ToArray(),
                    (byte)(__0 == Phase.Canceled ? 0 : __instance.m_grabberParticipant.m_succeeded ? 1 : 2));
                var at = __instance.Pointer;
                ourGrabs.RemoveAll(x => x.Seq == at);
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing the end of a grab: " + e); }
        }

        static void GrabStatePostfix() => quietGrab = false;

        static void HearGrabEnd(byte[] b)
        {
            if (b.Length != 37) throw new InvalidDataException("bad grab result");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var grabber = CharacterBy(FromBytes(b[4..20])); var victim = CharacterBy(FromBytes(b[20..36]));
            var g = grabs.Find(x => Is(x.Grabber, grabber) && Is(x.Victim, victim));
            if (g == null) return;
            if (g.Seq == null) grabs.Remove(g); // over before it could be shown
            else if (b[36] == 0) { g.Result = 3; g.Seq.SetState(Phase.Canceled); }
            else g.Result = b[36];
        }

        /// The other player hit this character. When it holds this player, that wins the button game.
        static void HelpFrom(CharacterRoot grabber)
        {
            var me = Mine;
            if (me == null || !game.m_characterStruggleManager.m_characterToActiveStruggle.TryGetValue(me, out var seq)) return;
            if (!Is(seq.m_grabberRoot, grabber) || helped == seq.Pointer || seq.m_state.Value > Phase.InProgress) return;
            helped = seq.Pointer;
            CoopMod.Log.Msg("The other player hit the one who holds you: you are free.");
        }

        /// The game asks every frame who won. For a grab decided on the other PC the answer is "nobody yet" until its result
        /// arrives. The button games of both sides are added to the meter after this (1 the grabber wins, -1 the victim wins).
        static bool GrabResultPrefix(StruggleSequence __instance, ref bool __result)
        {
            if (helped != IntPtr.Zero && helped == __instance.Pointer && Is(__instance.m_victimRoot, Mine)) { __instance.m_struggleMeter = float.NegativeInfinity; return true; }
            if (grabs.Count == 0) return true;
            var g = TheirGrab(__instance);
            if (g == null) return true;
            if (g.Result == 0 && link != null) { __result = false; return false; }
            __instance.m_struggleMeter = g.Result == 1 ? float.PositiveInfinity : float.NegativeInfinity;
            return true;
        }

        /// Every frame: forget the ones that are over. A grab that broke off here while it still goes on over there starts again.
        static void HoldGrabs()
        {
            if (game == null || grabs.Count == 0 && ourGrabs.Count == 0) return;
            var active = game.m_characterStruggleManager.m_activeStruggles;
            bool On(IntPtr seq) { for (int k = 0; k < active.Count; k++) if (active[k].Pointer == seq) return true; return false; }
            for (int i = ourGrabs.Count - 1; i >= 0; i--)
            {
                var (seq, who) = ourGrabs[i];
                if (On(seq)) continue;
                ourGrabs.RemoveAt(i);
                if (Sharing) TellGrabEnd(who, 0); // broken off without a result
            }
            for (int i = grabs.Count - 1; i >= 0; i--)
            {
                var g = grabs[i];
                if (g.Seq != null && On(g.Seq.Pointer) && Is(g.Seq.m_victimRoot, g.Victim)) continue;
                g.Seq = null;
                bool dead = g.Grabber.m_isDisposed || g.Victim.m_isDisposed || g.Victim.m_model.m_health.Value <= 0f;
                if (g.Result != 0 || dead || link == null || Time.realtimeSinceStartup > g.Since + GrabRetry) { grabs.RemoveAt(i); continue; }
                try { PlayGrab(g); } catch (Exception e) { grabs.RemoveAt(i); CoopMod.LogLimited("Playing a grab again: " + e); }
            }
        }

        static bool ButtonGamePrefix() => !quietGrab;
    }
}
