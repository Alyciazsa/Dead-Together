using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.GamePhase;
using Il2CppDRS.SerializableGuid;
using FlowManager = Il2CppPikPok.TreeFlowManager.FlowManager;

namespace ITDCoop
{
    /// <summary>
    /// The start and the end of the scavenging phase. The game rolls zombies and loot the evening before and keeps them in
    /// the save, so player 2 gets the host's save from the moment the phase starts. On each PC the game runs that PC's own
    /// survivors as the scavengers, with the usual bag, camera and screens. When both are on the same map, the other
    /// survivor is spawned next to them. What happens in between is in Runs.cs.
    /// </summary>
    static unsafe partial class Online
    {
        const float LoadLimit = 120f;  // the host does not wait longer than this for player 2 to load

        static bool trip;               // from the start of the phase until both players finished all their runs
        static bool tripSent, tripReady, passPhase, passExit;
        static bool partnerAdded;       // the list of survivors for the next map is complete
        static bool partnerOut;         // the other player's survivor is not on this map any more
        static bool iAmOut;             // this player has no survivor on this map (any more) and watches
        static bool iAmDead;            // this player's survivor died on this map
        static float tripAt;
        static SerializableGuid tripOwn; // the survivor the game runs on this PC. The game must select this one in the location
        static SerializableGuid partner; // the other player's survivor on this map. Empty while they only watch or are somewhere else
        static GamePhaseScavenge phase, held;

        static bool PlayingTrip => trip && worldLive;

        // The faster PC is on the map first. What its player does there until this PC has loaded the map too is kept, and done as soon as this PC is there.
        static readonly List<(Msg Type, byte[] Data)> earlyMail = new List<(Msg, byte[])>();

        static bool IsEarly(Msg type, byte[] b)
        {
            if (!trip || worldLive || earlyMail.Count >= 5000 || b.Length < 4 || BitConverter.ToInt32(b, 0) != worldId) return false;
            switch (type)
            {
                case Msg.Bag: case Msg.BoxNames: case Msg.Searched: case Msg.Spot: case Msg.Scene: case Msg.Chance: case Msg.NpcNew: case Msg.NpcAsk:
                case Msg.ThingMove: case Msg.ThingState: case Msg.Use: case Msg.Knowledge: case Msg.Thrown: case Msg.Hit: case Msg.Damage: case Msg.Execute: return true;
                default: return false;
            }
        }

        static void ReadEarlyMail()
        {
            if (earlyMail.Count == 0 || !PlayingTrip) return;
            var all = earlyMail.ToArray(); earlyMail.Clear();
            CoopMod.Log.Msg($"The other player was here first: {all.Length} changes ({string.Join(", ", System.Linq.Enumerable.Select(System.Linq.Enumerable.GroupBy(all, x => x.Type), g => $"{g.Key} {System.Linq.Enumerable.Count(g)}"))}).");
            foreach (var (type, b) in all)
                try { Read(type, b); }
                catch (Exception e) when (!IsGone(e)) { CoopMod.LogLimited($"Early {type}: {e}"); }
        }

        // The other player leaves while this PC still opens a map. Taking the survivor or the trip away in that moment leaves the game on its
        // loading picture for good, so that news and everything after it waits until the map is open.
        static readonly Queue<(Msg Type, byte[] Data)> heldMail = new Queue<(Msg, byte[])>();
        static float heldSince; static bool readingHeld;

        static bool MapOpens => trip && FlowManager.Instance is { IsTransitioning: true } f && f.CurrentTransitionState != FlowManager.TransitionState.HidingLoading;

        static bool WaitsForMap(Msg type)
        {
            if (readingHeld || type is Msg.Bye or Msg.Reject) return false;
            return heldMail.Count > 0 || type is Msg.TripOut or Msg.HostAway && MapOpens;
        }

        static void ReadHeldMail()
        {
            if (heldMail.Count == 0) return; float waited = Time.realtimeSinceStartup - heldSince; if (MapOpens && waited < 45f && heldMail.Count < 5000) return;
            CoopMod.Log.Msg($"{heldMail.Count} messages waited {waited:0.0} s for the map."); var l = link; readingHeld = true;
            try { while (heldMail.Count > 0 && link == l) { var (type, b) = heldMail.Dequeue(); Read(type, b); } }
            finally { readingHeld = false; }
        }

        static float nextWaitSay;

        /// Player 2 is on the map and the host, who decides about everything there, still loads it. The zombies stand still until then, and so does player 2.
        static bool WaitsForHost()
        {
            if (!PlayingTrip || leads || !together || !theirMoving || link == null) return false;
            float now = Time.realtimeSinceStartup;
            if (now > arrivedAt + 90f) return false;
            if (now >= nextWaitSay) { nextWaitSay = now + 8f; CoopMod.Say("The other player is still loading this map. Wait a moment."); }
            return true;
        }

        static void ResetTrip()
        {
            earlyMail.Clear();
            trip = tripSent = tripReady = partnerAdded = partnerOut = iAmOut = false;
            partner = tripOwn = default;
            phase = null;
            if (role == Role.Host) watching = false;
            ResetRuns();
            ResetNpcs();
            ResetBags();
            ResetThings();
            ResetDeath();
        }

        static partial void AllMapsAgain(); // only in the test build

        /// Runs when the scavenging phase starts, before the game does anything.
        static bool ScavengePhasePrefix(GamePhaseScavenge __instance)
        {
            try
            {
                if (passPhase) return true;
                AllMapsAgain();
                tripOwn = default;
                if (role == Role.None) return true;
                var runs = __instance.m_scavengingSurvivorsModel;

                if (role == Role.Guest)
                {
                    if (!trip) return true;
                    __instance.m_survivorListCache?.Clear(); // still holds the last trip
                    phase = __instance;
                    ownRun = myRuns.Count > 0;
                    var first = ownRun ? myRuns[0] : new Outing { Who = theirLive ? theirWho : partner, Where = theirMap };
                    if (ownRun) myRuns.RemoveAt(0);
                    iAmOut = watching = !ownRun;
                    runs.Clear();
                    runs.AddOrReassignSurvivorScavenge(first.Who, first.Where);
                    here = first.Where;
                    link?.Send(Msg.TripReady, BitConverter.GetBytes(worldId));
                    return true;
                }

                if (link == null || !greeted) return true;
                if (runs.m_scavengingSurvivorIds.Count == 0 && GuestRuns().Count == 0) return true;
                __instance.m_survivorListCache?.Clear();
                ReleasePuppet();
                worldLive = loading = false;
                var guests = GuestRuns();
                ResetTrip();
                theirRunList.AddRange(guests);
                trip = true;
                phase = held = __instance;
                tripAt = Time.realtimeSinceStartup;
                Waiting("player 2 to load the trip", tripAt, LoadLimit, "go alone");
                CoopMod.Log.Msg("Waiting for player 2 to load the trip.");
                return false;
            }
            catch (Exception e)
            {
                CoopMod.Log.Error("Starting the trip together: " + e);
                ResetTrip();
                held = null;
                return true;
            }
        }

        /// Host: where player 2 wants to go, as far as it is still possible.
        static List<Outing> GuestRuns()
        {
            CleanPicks();
            SettleBags(false);
            return new List<Outing>(guestPicks);
        }

        /// Host: decides who starts where, and tells player 2.
        static void SendTrip()
        {
            var runs = phase.m_scavengingSurvivorsModel;
            myRuns.Clear();
            for (int i = 0; i < runs.m_scavengingSurvivorIds.Count; i++) myRuns.Add(new Outing { Who = runs.m_scavengingSurvivorIds[i], Where = runs.m_scavengingLocationIds[i] });
            // A map both want to visit goes first, so they start it together.
            int mine = -1, theirs = -1;
            for (int i = 0; i < myRuns.Count && mine < 0; i++)
                for (int k = 0; k < theirRunList.Count && mine < 0; k++) if (Same(myRuns[i].Where, theirRunList[k].Where)) { mine = i; theirs = k; }
            if (mine > 0) { var r = myRuns[mine]; myRuns.RemoveAt(mine); myRuns.Insert(0, r); }
            if (theirs > 0) { var r = theirRunList[theirs]; theirRunList.RemoveAt(theirs); theirRunList.Insert(0, r); }

            ownRun = myRuns.Count > 0;
            var first = ownRun ? myRuns[0] : theirRunList[0];
            if (ownRun) myRuns.RemoveAt(0);
            runs.Clear();
            runs.AddOrReassignSurvivorScavenge(first.Who, first.Where);
            here = first.Where;
            iAmOut = watching = !ownRun;
            leads = true;
            together = mine >= 0 || theirRunList.Count == 0 || !ownRun;
            theirLive = theirRunList.Count > 0;
            theirRuns = Math.Max(0, theirRunList.Count - 1);
            theirMoving = true; theirMovingSince = Time.realtimeSinceStartup + LoadLimit;
            if (theirLive) { theirWho = theirRunList[0].Who; theirMap = theirRunList[0].Where; } else theirMap = here;
            partner = together && theirLive ? theirWho : default;
            guestSurvivor = theirLive ? theirWho : default;

            var m = new MemoryStream();
            m.WriteByte((byte)((ownRun ? 1 : 0) | (together ? 2 : 0)));
            m.WriteByte((byte)myRuns.Count);
            m.Write(Bytes(first.Who)); m.Write(Bytes(first.Where));
            foreach (var r in theirRunList) { m.Write(Bytes(r.Who)); m.Write(Bytes(r.Where)); }
            tripSent = true;
            link.Send(Msg.Trip, m.ToArray());
            if (theirRunList.Count > 0) theirRunList.RemoveAt(0);
            Do(CrowdPart, MoreZombies);
            SendWorld(false);
            tripId = worldId;
            CoopMod.Log.Msg($"Trip: the host starts {(ownRun ? "with an own survivor" : "watching")}, {myRuns.Count} more; player 2 {(theirLive ? together ? "on the same map" : "on another map" : "watches")}, {theirRuns} more.");
        }

        /// Guest: the host starts the scavenging phase. The world follows.
        static void HearTrip(byte[] b)
        {
            if (b.Length < 34 || (b.Length - 34) % 32 != 0 || b.Length > 34 + 32 * 16) throw new InvalidDataException("bad trip message");
            ReleasePuppet();
            worldLive = loading = false;
            ResetTrip();
            trip = true;
            for (int i = 34; i < b.Length; i += 32) myRuns.Add(new Outing { Who = FromBytes(b[i..(i + 16)]), Where = FromBytes(b[(i + 16)..(i + 32)]) });
            theirLive = (b[0] & 1) != 0;
            theirRuns = b[1];
            together = (b[0] & 2) != 0;
            leads = !together;
            theirWho = FromBytes(b[2..18]);
            theirMap = FromBytes(b[18..34]);
            theirMoving = true; theirMovingSince = Time.realtimeSinceStartup + LoadLimit;
            partner = together && theirLive ? theirWho : default;
            CoopMod.Say(!together ? "The host goes scavenging and you go to your own map. Loading the trip." : "The host goes scavenging. Loading the trip.");
        }

        /// Host, every frame. Returns true while a trip is going on.
        static bool HostTrip()
        {
            if (held != null)
            {
                if (link == null) { LetPhaseStart(); return false; }
                if (!tripSent)
                {
                    if (game.m_gameSaveInProgress) return true;
                    if (theirRunList.Count == 0 && !guestSurvivor.IsEmpty()) CoopMod.Say("Player 2 did not pick a map and watches this trip.");
                    try { SendTrip(); }
                    catch (Exception e) { CoopMod.Log.Error("Sending the trip: " + e); GoAlone("The trip could not be sent to player 2. You go alone."); }
                    return true;
                }
                if (tripReady) { CoopMod.Log.Msg("Player 2 is ready, the trip starts."); LetPhaseStart(); }
                else if (TakeHeld()) GoAlone("You go without player 2.");
                else if (!Waiting("player 2 to load the trip", tripAt, LoadLimit, "go alone")) GoAlone("Player 2 did not load in time. You go alone.");
                return true;
            }
            return trip && RunTrip();
        }

        /// Shows what the host waits for, and how to stop waiting. False when the time is up.
        static bool Waiting(string what, float since, float limit, string or)
        {
            int left = Mathf.CeilToInt(since + limit - Time.realtimeSinceStartup);
            Status = $"Online co-op: waiting for {what}, {Math.Max(left, 0)} s. Hold {cfgTakeKey.Value} to {or}";
            return left > 0;
        }

        static void GoAlone(string why)
        {
            CoopMod.Say(why);
            link?.Send(Msg.HostAway, Array.Empty<byte>());
            if (!ownRun && tripSent) { phase.m_scavengingSurvivorsModel.Clear(); watching = false; }
            QueueAll(myRuns);
            ResetTrip();
            Status = "Online co-op: player 2 waits until you are back in the shelter";
            LetPhaseStart();
        }

        static SerializableGuid Selected()
        {
            var p = Pcm;
            var r = p?.m_selectedCharacterRootCache;
            return r != null && p.m_characterRootsToSurvivorIds.TryGetValue(r, out var id) ? id : default;
        }

        /// While the old level unloads the game selects whoever is left there, and it would start the trip with that one.
        /// Both survivors are on the spawn list, so that could be the other player's. True when the index was decided here.
        static bool KeepOwnSurvivor(PlayableCharacterManager pcm, ref int index)
        {
            if (tripOwn.IsEmpty() || pcm.m_sceneInitializer == null || !pcm.m_sceneInitializer.m_isScavengeLevel) return false;
            int mine = pcm.GetCharacterIndexForSurvivorGuid(tripOwn);
            if (mine < 0) return false;
            index = mine;
            return true;
        }

        static void LetPhaseStart()
        {
            var p = held;
            held = null;
            if (p == null) return;
            passPhase = true;
            try { p.OnEnterPhase(); }
            finally { passPhase = false; }
        }

        /// Puts the other survivor on the list the game spawns from when the location has loaded.
        static void AddPartner()
        {
            if (partnerAdded || phase == null) return;
            var list = phase.m_survivorListCache;
            if (list == null || list.Count != 1) return;
            partnerAdded = true;
            tripOwn = list[0];
            if (joinPlace != null) { var place = joinPlace; joinPlace = null; TakePlace(here, place, true); }
            bool alone = partner.IsEmpty() || Same(partner, list[0]);
            if (!alone) list.Add(partner);
            CoopMod.Log.Msg(alone ? "Trip: one survivor." : "Trip: two survivors.");
        }

        static bool InTrip()
        {
            var p = Pcm;
            if (!partnerAdded || p == null || p.m_sceneInitializer == null || !p.m_sceneInitializer.m_isScavengeLevel) return false;
            var r = p.m_selectedCharacterRootCache;
            return r != null && !r.m_isDisposed && (worldLive || partner.IsEmpty() || RootOf(partner) != null);
        }

        /// Guest, every frame. Returns true while a trip is going on.
        static bool GuestTrip() => trip && pendingWorld == null && RunTrip();

        /// The game calls this when a player walks out of the location (and in the shelter for the next phase, which only the host may do).
        static bool ProgressPrefix()
        {
            if (held != null) { CoopMod.Say("Waiting for player 2 to load the trip."); return false; }
            if (OldWorld) { CoopMod.Say("Waiting for the host."); return false; }
            if (passExit || !PlayingTrip) return HostOnly();
            if (iAmOut || joining || asking != null) return false;
            if (link == null) return true;
            if (TheyPlay) AskLeave(); else GoHome();
            return false;
        }

        static void EndTrip()
        {
            deadRoot = IntPtr.Zero;
            ending = true;
            RestingHome(); if (role == Role.Host) Do(CrowdPart, NoMoreZombies);
            if (!ownRun)
            {
                dropEntry = phase.m_scavengingSurvivorsModel.m_currentScavengingIndex;
                // The shelter starts with the selected survivor: the host's own, never the one player 2 just brought home.
                var next = wentHome.Count > 0 ? wentHome[^1] : SomeoneElse(phase.m_scavengingSurvivorsModel.m_scavengingSurvivorIds);
                if (!next.IsEmpty()) Pcm.m_gameModel.SelectedSurvivorId = selectedHere = next;
            }
            CoopMod.Log.Msg("Everyone is done, the trip ends.");
            Progress(!ownRun);
        }

        /// Host, whose survivors all died: someone who stayed at home, best without a job.
        static SerializableGuid SomeoneElse(Il2CppSystem.Collections.Generic.List<SerializableGuid> sentOut)
        {
            SerializableGuid busy = default;
            var ids = Pcm.m_gameModel.m_survivorIds;
            for (int i = 0; i < ids.Count; i++)
            {
                var m = game.m_survivorManager.GetSurvivorById(ids[i])?.Model;
                if (m == null || m.IsDead || m.Left || Same(ids[i], theirWho)) continue;
                bool away = false;
                for (int k = 0; k < sentOut.Count; k++) away |= Same(sentOut[k], ids[i]);
                if (away) continue;
                if (m.OperationId.IsEmpty()) return ids[i];
                if (busy.IsEmpty()) busy = ids[i];
            }
            return busy;
        }
    }
}
