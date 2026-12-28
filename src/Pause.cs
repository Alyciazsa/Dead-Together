using System;
using Il2CppPikPok.TreeFlowManager;
using ITDCoop.Net;
using ITDShared;
using UnityEngine;

namespace ITDCoop
{
    /// <summary>
    /// Pausing. Both players in the same place: the pause menu (Esc) or the settings (F10) of either one stops the game for both, and it goes on when both have closed them.
    /// In different places only the own map stops. Talks, the bag and boxes still stop nothing while the other player is there, see WorldRuns.
    /// The question at the edge of a map stops the game too, when the other player is not on this map.
    /// </summary>
    static unsafe partial class Online
    {
        static bool menuHere, theirMenu, toldMenu; static object toldMenuTo;
        static int? menuStop;                    // the game stands still because of a menu

        static bool SamePlace => link != null && worldLive && !loading && !moving && (trip ? PlayingTrip && together : InShelter());

        /// What the other player reads while the game stands still.
        internal static string PausedBy => menuStop != null && theirMenu && !menuHere && SamePlace ? $"Paused: {Them} has the menu open." : null;

        static bool MenuOpen()
        {
            if (Panel.Open) return true;
            var f = FlowManager.Instance; if (f == null) return false; if (f.IsTransitioning) return menuHere;
            for (var s = f.ActiveState; s != null; s = s.Parent) if (s.name is "ScavengeMenu" or "ShelterMenu" or "OptionsMenu") return true;
            return menuHere && f.ActiveState?.name is "ConfirmationPopup" or "GenericPopup" && asking is not { Open: true }; // "Quit?" over the menu
        }

        static bool AtTheEdge => asking is { Open: true, Leaves: true, Answer: 0 } && !together;

        /// Every frame, before the game's time is looked at.
        static void UpdatePauses()
        {
            if (link == null) { theirMenu = menuHere = toldMenu = false; toldMenuTo = null; }
            else
            {
                menuHere = MenuOpen();
                if (!ReferenceEquals(toldMenuTo, link)) { toldMenuTo = link; toldMenu = theirMenu = false; }
                if (menuHere != toldMenu && (role == Role.Guest || greeted)) { toldMenu = menuHere; link.Send(Msg.Pause, new[] { menuHere ? (byte)1 : (byte)0 }); }
            }
            bool stop = link != null && (Panel.Open || AtTheEdge || (menuHere || theirMenu) && SamePlace);
            if (stop == (menuStop != null)) return;
            try
            {
                var time = game == null ? null : game.SimulationTimeManager;
                if (stop) { if (time != null) menuStop = time.AppendPauseContext().Handle; }
                else { int h = menuStop.Value; menuStop = null; time?.ReleaseContext(h); }
            }
            catch (Exception e) { menuStop = null; CoopMod.LogLimited("Pausing: " + e); }
        }

        static void HearPause(byte[] b)
        {
            if (b.Length != 1) throw new System.IO.InvalidDataException("bad pause");
            theirMenu = b[0] != 0;
        }
    }
}
