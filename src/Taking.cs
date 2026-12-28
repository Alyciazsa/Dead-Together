using System;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.Game.Environment.Interactable.Response;
using Il2CppDRS.SerializableGuid;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace ITDCoop
{
    /// <summary>
    /// One item that lies around and two players who take it in the same moment. The PC that leads decides who was first:
    /// the other PC asks before its survivor takes it. Its press of the button counts when the answer comes.
    /// </summary>
    static unsafe partial class Online
    {
        const float TakeWait = 1.5f;

        sealed class Taking { public Interactable It; public InteractableState State; public InteractableState.ModeBehaviourSet Mode; public CharacterRoot By; public bool Passive; public (ulong, ulong) Id, At; public float Since; }

        static Taking taking;                           // guest side: waits for the answer
        static bool takeNow;                            // it came
        static (ulong, ulong) takeLock;                 // leading side: the other player takes this now
        static float takeLockUntil;
        static (ulong, ulong) ownTake;                  // leading side: this PC's survivor just took this; its state changes a moment later
        static float ownTakeUntil;

        static void ResetTaking() { taking = null; takeNow = false; takeLockUntil = ownTakeUntil = 0f; }

        [System.Diagnostics.Conditional("TESTMODE")] static void TakeLog(string s) => CoopMod.Log.Msg("TAKE " + s + $" {Time.realtimeSinceStartup:0.000}");

        static bool GivesItems(InteractableState.ModeBehaviourSet mode) => GivesItems(mode.m_responses);

        static bool GivesItems(Il2CppReferenceArray<IInteractionResponseBehaviour> all)
        {
            if (all != null)
                foreach (var r in all)
                {
                    if (r?.TryCast<AddItemsToInventoryResponse>() != null || r?.TryCast<AutoTransferInventoryResponse>() != null) return true;
                    if (r?.TryCast<ConditionalResponse>() is { } c && (GivesItems(c.m_responsesOnSuccess) || GivesItems(c.m_responsesOnFail))) return true;
                }
            return false;
        }

        /// False: not now. It happens a moment later, or not at all.
        static bool MayTake(Interactable it, InteractableState s, InteractableState.ModeBehaviourSet mode, CharacterRoot by, bool passive)
        {
            if (!together || takeNow) return true;
            float now = Time.realtimeSinceStartup;
            var id = ThingId(it);
            TakeLog($"may take leads={leads}");
            if (leads)
            {
                if (now >= takeLockUntil || takeLock != Id2(id)) { ownTake = Id2(id); ownTakeUntil = now + TakeWait; return true; }
                Forget(s, mode);
                CoopMod.Say("The other player was faster.");
                return false;
            }
            Forget(s, mode);
            if (taking != null) return false;
            taking = new Taking { It = it, State = s, Mode = mode, By = by, Passive = passive, Id = Id2(id), At = Id2(s.Guid), Since = now };
            var m = new byte[36];
            BitConverter.TryWriteBytes(m, worldId);
            Bytes(id).CopyTo(m, 4);
            Bytes(s.Guid).CopyTo(m, 20);
            link.Send(Msg.UseAsk, m);
            return false;
        }

        /// Every frame of a trip: no answer at all, then it is done without.
        static void UpdateTaking() { if (taking is { } t && Time.realtimeSinceStartup > t.Since + TakeWait) TakeIt(true); }

        static void TakeIt(bool yes)
        {
            var t = taking; taking = null;
            TakeLog("answer " + yes);
            if (!yes) { CoopMod.Say("The other player was faster."); return; }
            if (t.By == null || t.By.m_isDisposed || t.It.m_activeState?.Pointer != t.State.Pointer) return;
            t.State.m_modeBehaviourSetPendingResponse = t.Mode;
            takeNow = true;
            try { t.It.DoResponse(t.By, t.Passive); }
            finally { takeNow = false; }
        }

        static void Forget(InteractableState s, InteractableState.ModeBehaviourSet mode)
        {
            mode.m_mode?.OnResponse(); // otherwise it asks again in every frame
            s.m_modeBehaviourSetPendingResponse = null;
        }

        static void HearUseAsk(byte[] b)
        {
            if (b.Length != 36) throw new InvalidDataException("bad question about an item");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId) return;
            var id = FromBytes(b[4..20]);
            var it = ThingBy(id);
            bool yes = it == null || Same(it.ActiveStateId, FromBytes(b[20..36])); // a thing this PC does not have is nobody else's
            if (it != null && ownTake == Id2(id) && Time.realtimeSinceStartup < ownTakeUntil) yes = false;
            TakeLog("asked: " + yes);
            if (yes) { takeLock = Id2(id); takeLockUntil = Time.realtimeSinceStartup + TakeWait; }
            var m = new byte[37];
            b.CopyTo(m, 0);
            m[36] = (byte)(yes ? 1 : 0);
            link.Send(Msg.UseAnswer, m);
        }

        static void HearUseAnswer(byte[] b)
        {
            if (b.Length != 37) throw new InvalidDataException("bad answer about an item");
            if (!PlayingTrip || BitConverter.ToInt32(b, 0) != worldId || taking is not { } t) return;
            if (t.Id == Id2(FromBytes(b[4..20])) && t.At == Id2(FromBytes(b[20..36]))) TakeIt(b[36] == 1);
        }

        /// The other player took it: an own press of the button that still waits is void.
        static void Taken(Interactable it, InteractableState s, InteractableState.ModeBehaviourSet set)
        {
            if (!GivesItems(set) && !Talks(set.m_responses)) return;
            if (takeLock == Id2(ThingId(it))) takeLockUntil = 0f;
            TakeLog($"taken, own waits={taking != null} pending={s.m_modeBehaviourSetPendingResponse != null}");
            if (taking is { } t && t.Id == Id2(ThingId(it))) { taking = null; CoopMod.Say("The other player was faster."); }
            if (s.m_modeBehaviourSetPendingResponse is { } mine) { Forget(s, mine); CoopMod.Say("The other player was faster."); }
        }
    }
}
