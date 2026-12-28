using System;
using System.Collections.Generic;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Visuals.TextProviders;
using Il2CppDRS.FlowContext;
using Il2CppDRS.Game;
using Il2CppDRS.Presentation.UI.Screens;
using Il2CppDRS.Utils;
using AutoBack = Il2CppDRS.FlowContext.IConfirmationPopupContext.AutoBackEnum;
using ASmartText = Il2CppPikPok.UI.ASmartText;
using FlowManager = Il2CppPikPok.TreeFlowManager.FlowManager;

namespace ITDCoop
{
    /// <summary>
    /// One player died and the other one is alive: the host picks between going on and restarting from the last checkpoint.
    /// Both games stand still until then. The question is the game's own yes/no window.
    /// </summary>
    static unsafe partial class Online
    {
        /// A yes/no question in the game's own window. "No" has to be the harmless answer.
        sealed class Question
        {
            public string Head, Body, Yes, No;
            public Action OnYes, OnNo, OnOpen;
            public bool Open, Leaves; // Leaves: at the edge of the map
            public int Answer; // 1 yes, 2 no
            public float GoneSince;
            public ConfirmationPopupScreen Window;
            public object Context; // kept here so the window's buttons stay alive
        }

        static readonly Queue<Question> questions = new Queue<Question>();
        static Question asking, unasked; // the second one is still on the screen, but nobody needs the answer any more
        static float nextAsk;

        static bool choosing;               // the host picks between going on and restarting
        static int? stopped;                // this game stands still while the host picks
        static bool goesOn;                 // the host picked "continue" on this trip, so the last screen does not ask again
        static float nextDeadLook, deadScreenAt;

        static void Ask(Question q)
        {
            if (asking == null) { asking = q; nextAsk = 0f; } else questions.Enqueue(q);
        }

        /// Every frame.
        static void UpdateQuestion()
        {
            float now = Time.realtimeSinceStartup;
            if (goesOn) DeadScreen(now);
            if (unasked != null && FlowManager.Instance is { IsTransitioning: false } f)
            {
                if (unasked.Answer == 0 && f.ActiveState?.name == "ConfirmationPopup") { Find<ConfirmationPopupScreen>()?.NoClicked(); return; }
                unasked = null;
            }
            var q = asking;
            var flow = q == null ? null : FlowManager.Instance;
            if (flow == null) return;
            if (!q.Open)
            {
                if (now < nextAsk || flow.IsTransitioning) return;
                nextAsk = now + 0.25f;
                var keys = new ConfirmationPopupTextKeys { m_headerKey = ITDShared.Tongue.T(q.Head), m_bodyKey = ITDShared.Tongue.T(q.Body), m_footerKey = "", m_yesKey = ITDShared.Tongue.T(q.Yes), m_noKey = ITDShared.Tongue.T(q.No) };
                var context = new ConfirmationPopupContext((Action)(() => q.Answer = 1), (Action)(() => q.Answer = 2),
                    keys.Cast<IConfirmationPopupLocalisedTextProvider>(), AutoBack.All);
                AllowWindow(flow);
                if (!flow.TriggerWithContext("ConfirmationPopup", context, false, null)) return;
                q.Context = context;
                q.Open = true;
                q.OnOpen?.Invoke();
                CoopMod.Log.Msg("Asking: " + q.Head);
                return;
            }
            if (q.Answer == 0)
            {
                // The pause key opens the pause menu in place of the window. The question comes back when that menu is closed.
                if (flow.IsTransitioning || flow.ActiveState?.name == "ConfirmationPopup") q.GoneSince = 0f;
                else if (q.GoneSince == 0f) q.GoneSince = now;
                else if (now - q.GoneSince > 0.5f && flow.ActiveState?.name is not ("ScavengeMenu" or "ShelterMenu" or "OptionsMenu"))
                {
                    CoopMod.Log.Msg("The question was closed without an answer. Asking again.");
                    q.Open = false; q.Window = null; q.GoneSince = 0f;
                    return;
                }
                if (q.Window == null) q.Window = Find<ConfirmationPopupScreen>();
                if (q.Window != null) SetTexts(q.Window, q);
                return;
            }
            if (flow.IsTransitioning) return; // the window is still closing
            asking = null; nextAsk = 0f;
            CoopMod.Log.Msg("Answer: " + (q.Answer == 1 ? q.Yes : q.No));
            (q.Answer == 1 ? q.OnYes : q.OnNo)();
            if (asking == null && questions.Count > 0) asking = questions.Dequeue();
        }

        /// Host: a player's survivor has just died.
        static void AskHost(bool hostDied)
        {
            if (choosing) return; // one answer counts for both
            if (phase == null || !phase.RestartPhasePermitted()) { GoOn(); return; } // this save was made without going back
            choosing = true;
            string goOn;
            if (hostDied)
                goOn = myRuns.Count > 0 ? "you play your next survivor." : !TheyPlay ? "go back to the shelter without them."
                    : together ? "player 2 plays on and can loot your body. You watch until they are done." : "player 2 plays on. You watch until they are done.";
            else
                goOn = theirRuns > 0 ? "player 2 plays their next survivor." : iAmOut && myRuns.Count == 0 ? "go back to the shelter without them."
                    : together ? "you play on and can loot the body. Player 2 watches until you are done." : "you play on. Player 2 watches you until you are done.";
            Ask(new Question
            {
                Head = hostDied ? "You died" : together ? "Player 2 died" : "Player 2 died on their map", Yes = "Restart", No = "Continue",
                Body = "Continue: " + goOn + "\nRestart: both of you go back to the last checkpoint.",
                OnOpen = () => { StandStill(true); link?.Send(Msg.Choice, With(tripId, new byte[] { 1 })); },
                OnYes = () => { choosing = false; StandStill(false); CoopMod.Log.Msg("The host restarts from the last checkpoint."); RestartPhase(FlowManager.Instance); },
                OnNo = () => { choosing = false; StandStill(false); GoOn(); }
            });
        }

        static void GoOn()
        {
            CoopMod.Log.Msg("The host continues.");
            goesOn = true;
            deathPending = false;
            link?.Send(Msg.Choice, With(tripId, new byte[] { 0 }));
        }

        /// The game only opens its yes/no window from menus. This lets it open while walking around on a map as well.
        static void AllowWindow(FlowManager flow)
        {
            for (var s = flow.ActiveState; s != null; s = s.Parent)
            {
                if (s.GetTrigger("ConfirmationPopup") != null) return;
                if (s.name != "ScavengeHud") continue;
                s.m_triggers.Add(new Il2CppPikPok.TreeFlowManager.FlowTrigger { m_name = "ConfirmationPopup", m_targetState = s.GetTrigger("GenericPopup")?.m_targetState ?? "" });
                return;
            }
        }

        static void SetTexts(ConfirmationPopupScreen w, Question q)
        {
            string head = ITDShared.Tongue.T(q.Head), body = ITDShared.Tongue.T(q.Body), yes = ITDShared.Tongue.T(q.Yes), no = ITDShared.Tongue.T(q.No);
            if (Shows(w.m_header, head) && Shows(w.m_body, body) && Shows(w.m_yesText, yes) && Shows(w.m_noText, no)) return;
            w.m_header.Value = head;
            w.m_body.Value = body;
            w.m_yesText.Value = yes;
            w.m_noText.Value = no;
        }

        static bool Shows(Component c, string text)
        {
            var t = c.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<ASmartText>());
            return t == null || t.Cast<ASmartText>().text == text;
        }

        /// What the game does for "Reload Last Phase".
        static void RestartPhase(FlowManager flow)
        {
            ReleasePuppet();
            worldLive = loading = false;
            ResetTrip();
            link?.Send(Msg.HostAway, Array.Empty<byte>());
            Status = "Online co-op: back to the last checkpoint";
            flow.Cast<IRestartFlowHandler>().SetRestartFlow(game.Cast<Il2CppDRS.Game.IGameSaveManager>().SaveSlotInfo);
            flow.Restart();
        }

        /// The game's "Dead" screen would ask the same question again at the end of the trip, so it only shows for a moment.
        static void DeadScreen(float now)
        {
            if (trip && worldLive && !iAmOut) return;
            if (now < nextDeadLook) return;
            nextDeadLook = now + 0.25f;
            var w = Find<ScavengeDeadScreen>();
            if (w == null || w.m_scavengeDeathContext == null) { deadScreenAt = 0f; if (!trip && InShelter()) goesOn = false; return; }
            if (w.m_restartFlowButtons != null && w.m_restartFlowButtons.gameObject.activeSelf) w.m_restartFlowButtons.gameObject.SetActive(false);
            if (deadScreenAt == 0f) { deadScreenAt = now; return; }
            if (now < deadScreenAt + 4f) return;
            goesOn = false; deadScreenAt = 0f;
            w.SetRestartPhaseButton(false);
        }

        /// Guest: the host is choosing, or has chosen to go on.
        static void HearChoice(byte[] b)
        {
            if (b.Length != 5 || !trip || BitConverter.ToInt32(b, 0) != tripId) return;
            StandStill(b[4] != 0);
            if (b[4] == 2) { CoopMod.Say("The host chose to continue."); return; } // it was about the third one
            if (b[4] == 0) { deathPending = false; goesOn = true; }
            CoopMod.Say(b[4] != 0 ? "The host is choosing: continue, or restart from the last checkpoint."
                : !iAmDead ? "The host chose to continue." + (together ? " You can loot the body." : "")
                : myRuns.Count > 0 ? "The host chose to continue. Your next survivor is on the way." : "The host chose to continue. You watch until the trip is over.");
        }

        // ---------- what does not stop the game ----------

        static bool worldRuns, pausesInBackground;

        /// Both players are on a trip: a talk or the loot window on one PC may not stop the zombies and the other player. A menu does, for both: see Pause.cs.
        static bool WorldRuns => PlayingTrip && together && link != null && stopped == null && menuStop == null && !partnerOut && !partner.IsEmpty();

        static bool PausePrefix(SimulationTimeManager __instance)
        {
            if (!WorldRuns || __instance.m_pauseContext.Count == 0) return true;
            var slow = __instance.m_timeContextStack;
            __instance.SetTimeScale(slow != null && slow.Count > 0 ? slow[0].TimeScale : 1f);
            return false;
        }

        static float nextResume;

        /// The game stops everybody when its window is not in front. With another player connected only the own keys stop, which the game does separately.
        static bool PauseUnfocusedPrefix() => !(Active && link != null);

        /// Every frame.
        static void KeepRunning()
        {
            if (link != null && game != null && game.m_pauseStateSource != null && Time.realtimeSinceStartup >= nextResume) // stopped before the other player came
            {
                nextResume = Time.realtimeSinceStartup + 1f;
                game.PauseOrResumeSimulation(true);
            }
            if (!Application.runInBackground) { Application.runInBackground = true; pausesInBackground = true; } // the other player goes on when this window is not in front
            UpdatePauses();
            if (worldRuns == WorldRuns) return;
            worldRuns = !worldRuns;
            (game?.SimulationTimeManager)?.TryCast<SimulationTimeManager>()?.EvaluateTimeContext();
        }

        static void StandStill(bool on)
        {
            try
            {
                var time = game == null ? null : game.SimulationTimeManager;
                if (on && stopped == null && time != null) stopped = time.AppendPauseContext().Handle;
                else if (!on && stopped != null) { int h = stopped.Value; stopped = null; time?.ReleaseContext(h); }
            }
            catch (Exception e) { stopped = null; CoopMod.LogLimited("Pausing for the host's choice: " + e); }
        }
    }
}
