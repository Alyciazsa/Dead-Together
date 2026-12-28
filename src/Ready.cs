using System;
using System.IO;
using ITDCoop.Net;
using Il2CppDRS.Presentation.UI.Screens;
using UnityEngine;
using ASmartText = Il2CppPikPok.UI.ASmartText;

namespace ITDCoop
{
    /// The next phase in the shelter: player 2 holds the button (R) to say Ready, then the host can hold it to go on.
    static partial class Online
    {
        const float LoadPatience = 60f; // a player 2 who hangs while loading does not stop the host for ever

        static bool ready;          // both PCs: player 2 is ready
        static float readyAt, loadWaitSince, nextReadyLook;
        static ShelterHud hud;
        static ASmartText phaseText;
        static string phaseTextOwn, phaseTextGame; // what this mod wrote there, and what the game had

        static void ResetReady() { ready = false; readyAt = loadWaitSince = 0f; }

        /// Somebody held the button for the next phase. False: the phase stays.
        static bool NextPhasePrefix()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (link == null || trip) return true;
                if (role == Role.Guest)
                {
                    if (OldWorld) { CoopMod.Say("Waiting for the host."); return false; }
                    if (!worldLive) return true;
                    if (now < readyAt + 1f) return false;
                    readyAt = now;
                    ready = !ready;
                    TellReady();
                    CoopMod.Say(ready ? "You are ready. Hold it again to take that back." : "You are not ready any more.");
                    return false;
                }
                if (role != Role.Host || !greeted) return true;
                if (worldLive)
                {
                    loadWaitSince = 0f;
                    if (ready) return true;
                    CoopMod.Say("Player 2 is not ready yet. They have to hold the button for the next phase (R) too.");
                    return false;
                }
                if (loadWaitSince == 0f) loadWaitSince = now;
                if (now - loadWaitSince > LoadPatience) return true;
                CoopMod.Say("Player 2 is still loading.");
                return false;
            }
            catch (Exception e) { CoopMod.LogLimited("Ready for the next phase: " + e); return true; }
        }

        static void TellReady()
        {
            var b = new byte[5];
            BitConverter.TryWriteBytes(b, worldId);
            b[4] = ready ? (byte)1 : (byte)0;
            link.Send(Msg.Ready, b);
        }

        static void HearReady(byte[] b)
        {
            if (b.Length != 5) throw new InvalidDataException("bad ready");
            if (BitConverter.ToInt32(b, 0) != worldId || !worldLive || trip) return;
            ready = b[4] == 1;
            if (role == Role.Host) CoopMod.Say(ready ? "Player 2 is ready." : "Player 2 is not ready any more.");
        }

        /// Four times per second: shows it at the button for the next phase, and forgets it when the phase is over.
        static void UpdateReady()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextReadyLook) return;
            nextReadyLook = now + 0.25f;
            try
            {
                bool shared = link != null && worldLive && !trip && game != null && InShelter();
                if (shared && role == Role.Host)
                {
                    string phase = game.m_gameCycleManager.m_currentCycle?.m_currentPhase?.GetIl2CppType().Name;
                    if (ready && phase != "GamePhaseShelterTask" && phase != "GamePhasePlanCheck") { ready = false; TellReady(); }
                }
                if (!shared && phaseTextOwn == null) return;
                if (hud == null || !hud.isActiveAndEnabled) { hud = Find<ShelterHud>(); phaseText = null; }
                if (hud == null) { phaseTextOwn = null; return; }
                if (phaseText == null) phaseText = hud.m_endPhaseUI?.m_endPhaseText?.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<ASmartText>())?.TryCast<ASmartText>();
                if (phaseText == null) return;
                string shown = phaseText.text;
                if (shown != phaseTextOwn) phaseTextGame = shown;
                string want = !shared ? phaseTextGame
                    : role == Role.Guest ? (ready ? "Ready, waiting for the host" : "Ready?")
                    : ready ? phaseTextGame + " (player 2 is ready)" : "Waiting for player 2 to be ready";
                if (shared) want = ITDShared.Tongue.T(want); if (shown != want) phaseText.text = want;
                phaseTextOwn = shared ? want : null;
            }
            catch (Exception e) { CoopMod.LogLimited("Showing who is ready: " + e); }
        }
    }
}
