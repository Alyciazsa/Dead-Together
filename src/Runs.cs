using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Il2CppPikPok.TreeFlowManager;
using Il2CppDRS.Presentation.UI.LoadingScreens;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.Status;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Input;
using Il2CppDRS.Game.SceneData.Spawn;
using Il2CppDRS.Game.Scavenge;
using Il2CppDRS.Game.ShelterEvents;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model;
using Il2CppDRS.Model.NPC;
using Il2CppDRS.Model.Location;
using Il2CppDRS.Model.Survivor;
using Il2CppDRS.SerializableGuid;
using Phase = Il2CppDRS.Game.Character.Struggle.StruggleSequence.StrugglePhase;

namespace ITDCoop
{
    /// <summary>
    /// Every player goes through a list of runs, one survivor after another, each on a map of its own or on the same one.
    /// Both PCs only speak about zombies, bags and doors while they are on the same map (together). One of them decides
    /// about the zombies there (leads): the one who was there first. Whoever wants to come to a map that is already
    /// running asks that PC, gets the map as it is now, and loads it like any other run.
    /// </summary>
    static unsafe partial class Online
    {
        struct Outing { public SerializableGuid Who, Where; }

        static readonly List<Outing> myRuns = new List<Outing>();         // still to play, without the current one
        static readonly List<Outing> theirRunList = new List<Outing>();   // host: the same for player 2, for when they drop out
        static readonly List<SerializableGuid> wentHome = new List<SerializableGuid>(); // this player's survivors of this trip who are back home alive
        static int tripId;                  // the world both started the trip with
        static bool together, leads;
        static bool ownRun;                 // the current run is one of this player's survivors, not only a view of the other's
        static bool ending;                 // host: the phase is over, the shelter loads
        static SerializableGuid here;       // the map of this PC

        // what the other player does
        static bool theirLive;              // has a survivor out there
        static int theirRuns;               // survivors still to play after that
        static SerializableGuid theirMap, theirWho;
        static bool theirMoving, theyCome;  // loading a map; coming to this one
        static float theirMovingSince;
        static bool awaitOut;               // their survivor died, the message about the body follows
        static bool deathPending;           // somebody died and the host has not decided yet

        // on the way to another map
        static bool moving, oldGone;
        static IntPtr oldRoot;
        static bool joining, joinCarry;     // asked the other PC for its map
        static SerializableGuid joinWho;
        static byte[] came;                 // the answer, until the game is ready to change maps
        static byte[] joinPlace;            // that map, put in place right before it loads
        static bool joined;                 // this map was already running on the other PC
        static float arrivedAt;
        static SerializableGuid selectedHere; // who the game thinks is played on this map
        static (SerializableGuid who, bool carry)? asked; // the other player wants to come here
        static bool skipHome;               // this run does not end at home: the bag stays with the survivor
        static int dropEntry = -1;          // an entry of the game's list of runs that must not show in the results
        static int pick;                    // which of the survivors at home would go out again

        static bool TheyPlay => link != null && (theirLive || theirRuns > 0);

        static void ResetRuns()
        {
            myRuns.Clear(); theirRunList.Clear(); wentHome.Clear(); resting.Clear(); leftAt.Clear(); insideKnown = false; backAt = null;
            together = leads = ownRun = ending = theirLive = theirMoving = theyCome = awaitOut = deathPending = false;
            moving = oldGone = joining = joinCarry = joined = skipHome = false;
            theirRuns = pick = 0;
            here = theirMap = theirWho = joinWho = default;
            joinPlace = came = null; asked = null;
            questions.Clear(); if (asking is { Open: true, Answer: 0 }) unasked = asking; asking = null;
        }

        static void PatchRuns(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(ScavengingResultsModel), nameof(ScavengingResultsModel.ProcessFoundItems)), Hook(nameof(HomePrefix)));
            h.Patch(Target(typeof(Inventory), nameof(Inventory.TransferAllToOther)), Hook(nameof(HomeBagPrefix)));
            h.Patch(Target(typeof(ShelterEventManager), "DRS_Game_Scavenge_IScavengeCompleteListener_SurvivorCompletedScavenge"), Hook(nameof(HomePrefix)));
        }

        static bool HomePrefix() => !skipHome;

        static bool HomeBagPrefix(ref bool __result)
        {
            if (!skipHome) return true;
            __result = true;
            return false;
        }

        // ---------- every frame of a trip ----------

        static bool RunTrip()
        {
            AddPartner();
            if (!worldLive)
            {
                if (Arrived()) Arrive();
                return true;
            }
            if (!InTrip()) { MapGone(); return role == Role.Guest; }
            // Adding a survivor to a running map makes the game select it a moment later.
            if (!Same(Pcm.m_gameModel.SelectedSurvivorId, selectedHere)) Pcm.m_gameModel.SelectedSurvivorId = selectedHere;
            SkipCard();
            AnswerGo();
            if (!Ready()) return true;
            RememberInside();
            if (came != null) { var b = came; came = null; ComeAlong(b); }
            PickAgain();
            NextStep();
            return true;
        }

        /// The game does not start another map while it shows the card of the current one, or while a window opens or closes.
        static bool Ready()
        {
            var f = FlowManager.Instance;
            float now = Time.realtimeSinceStartup;
            if (f == null || f.IsTransitioning || f.ActiveState is not { } s || s.name == "ScavengeIntro" || s.name == "ConfirmationPopup") { busyAt = now; return false; }
            return now > busyAt + 0.3f;
        }

        static float busyAt;

        static float nextSkip;

        /// Nobody has to press a button on the loading screen only to watch.
        static void SkipCard()
        {
            float now = Time.realtimeSinceStartup;
            if (!watching || now < nextSkip) return;
            nextSkip = now + 0.5f;
            if (FlowManager.Instance is { IsTransitioning: true } && Find<PressToContinueLoadingScreen>() is { } card) card.m_continuePressed = true;
        }

        static bool Arrived()
        {
            if (moving && !oldGone)
            {
                var r = Pcm?.m_selectedCharacterRootCache;
                oldGone = r == null || r.m_isDisposed || r.Pointer != oldRoot;
                if (!oldGone) return false;
            }
            return InTrip();
        }

        /// The map is ready and this PC's survivor stands in it.
        static void Arrive()
        {
            bool first = !moving;
            moving = false; loading = false; worldLive = true;
            arrivedAt = Time.realtimeSinceStartup;
            insideKnown = false;
            if (!joined) { mapSeen.Clear(); nextMapLook = 0f; mapMine = new List<(string, Vector3)>(); LookAtMap(); }
            BackWhereLeft();
            selectedHere = Pcm.m_gameModel.SelectedSurvivorId;
            if (role == Role.Guest) { hostWho = partner; hostJobs = null; stations = null; jobsNew = false; looking = default; }
            if (joined && !together) // the other player left while this map was loading
            {
                CoopMod.Log.Msg("The other player already left this map.");
                RemovePartner();
                TakeLead();
            }
            else if (partnerOut) RemovePartner(); // went home while this map was loading
            byte[] me = joined && together && !watching ? Write(game.m_survivorManager.GetSurvivorById(tripOwn).m_model) : Array.Empty<byte>();
            var m = new MemoryStream();
            m.Write(BitConverter.GetBytes(tripId)); m.Write(BitConverter.GetBytes(worldId)); m.WriteByte((byte)(joined && together ? 1 : 0));
            m.Write(Bytes(watching ? default : tripOwn)); m.Write(Bytes(here)); m.Write(me);
            link?.Send(Msg.Here, m.ToArray());
            Status = "Online co-op: scavenging";
            CoopMod.Log.Msg($"On the map {PlaceName(here)}, day {game.m_gameCycleManager.DaysPassed}, as {(role == Role.Host ? "host" : "player 2")}: {(ownRun ? Same(Selected(), tripOwn) ? "own survivor" : "the WRONG survivor" : "watching")}, {(together ? "together" : "alone")}, {(leads ? "leads" : "follows")}.");
            if (watching) CoopMod.Say(role == Role.Host ? "Watching player 2." : "Watching the host.");
            else if (!together) CoopMod.Say(role == Role.Host ? $"Player 2 is on another map: {PlaceName(theirMap)}." : $"The host is on another map: {PlaceName(theirMap)}.");
            else if (first || joined) CoopMod.Say(role == Role.Host ? (partner.IsEmpty() ? "Player 2 is watching this trip." : "Player 2 is here with you.") : "You are scavenging with the host.");
        }

        /// The level went away without this mod: the phase is over, or the player left to the menu.
        static void MapGone()
        {
            ReleasePuppet();
            worldLive = false;
            bool host = role == Role.Host;
            ResetTrip();
            if (host) { watching = false; link?.Send(Msg.HostAway, Array.Empty<byte>()); }
            Status = host ? "Online co-op: player 2 waits until you are back in the shelter" : "Online co-op: waiting for the host to get home";
        }

        /// This player has nobody on this map any more: play the next own survivor, else watch the other player, else the trip is over.
        static void NextStep()
        {
            if (!iAmOut || ending || joining || deathPending || asking != null || deadAt > 0f || link == null && role == Role.Guest) return;
            if (iAmDead && !toldDead) { toldDead = true; TellOut(true); }
            if (myRuns.Count > 0)
            {
                var next = myRuns[0];
                if (TheyPlay && Same(next.Where, theirMap)) { Join(next.Who, false); return; }
                myRuns.RemoveAt(0);
                TellMoves(next.Who, next.Where, false, false);
                together = false; leads = true; partner = default; joined = false;
                Move(next.Who, next.Where, true, false);
                return;
            }
            if (TheyPlay)
            {
                if (!together && !theyCome) Join(default, false);
                return;
            }
            bool coming = theirMoving && Time.realtimeSinceStartup < theirMovingSince + 90f;
            if (role == Role.Host && !awaitOut && !(link != null && coming)) EndTrip();
        }

        // ---------- leaving ----------

        static ScavengingExitController ExitOf() => Pcm?.m_sceneInitializer?.m_scavengingExitController;

        /// The survivor walked out while the other player is still busy.
        static void AskLeave()
        {
            var root = Mine;
            var walksOff = root?.m_inputProvider;
            if (root != null) Pcm.SetCharacterPlayerInputDriven(root); // wait at the edge of the map until it is decided
            string they = role == Role.Host ? "player 2" : "the host";
            string then = myRuns.Count > 0 ? $"Send home: this survivor brings the bag home, then you play your next survivor ({myRuns.Count} left)."
                : $"Send home: this survivor brings the bag home and you watch {they}.";
            bool same = together || theyCome;
            Ask(new Question
            {
                Leaves = true, Head = "Leave this location?", Yes = "Send home", No = same ? "Stay" : "Join them",
                Body = then + "\n" + (same ? $"Stay: keep playing here with {they}." : $"Join them: go to {they}'s map with this survivor and play on together."),
                OnYes = () => { if (root != null && !root.m_isDisposed && walksOff != null) root.SetInputProvider(walksOff); GoHome(); },
                OnNo = () =>
                {
                    if (together || theyCome || !TheyPlay || !PlayingTrip) { StayHere(); return; }
                    Join(tripOwn, true);
                }
            });
        }

        /// Takes back what the game did when the survivor touched the exit.
        static void StayHere()
        {
            var exit = ExitOf(); var root = Pcm?.m_selectedCharacterRootCache;
            if (exit == null || root == null || root.m_isDisposed) return;
            exit.m_exitTriggered = false;
            root.m_characterStatus?.TryCast<IImmunityStatusProvider>()?.ImmunityStatus?.DeregisterImmunityProvider(exit.Cast<IImmunityProvider>());
            Pcm.SetCharacterPlayerInputDriven(root);
        }

        static void GoHome()
        {
            iAmOut = watching = true;
            if (insideKnown) leftAt[Id2(tripOwn)] = (here, inside, insideRight);
            if (!wentHome.Exists(x => Same(x, tripOwn))) wentHome.Add(tripOwn);
            Do(HealPart, GoesOn); TellOut(false);
            if (together && puppet != null) Follow(puppet);
            CoopMod.Say(myRuns.Count > 0 ? "Your survivor goes home. Your next survivor is on the way."
                : TheyPlay ? (role == Role.Host ? "Your survivor goes home. Now watching player 2." : "Your survivor goes home. Now watching the host.") : "Your survivor goes home.");
        }

        /// Tells that this player's survivor is off the map. Player 2 also tells how the survivor is, and whoever was alone tells how the map is now.
        static void TellOut(bool dead)
        {
            if (link == null) return;
            var m = new MemoryStream(); var w = new BinaryWriter(m);
            w.Write(tripId); w.Write((byte)(dead ? 1 : 0)); w.Write((byte)myRuns.Count);
            w.Write(Bytes(tripOwn)); w.Write(Bytes(here));
            WritePart(w, role == Role.Guest && !dead ? Write(game.m_survivorManager.GetSurvivorById(tripOwn).m_model) : null);
            WritePart(w, together ? null : Write(ModelOf(here)));
            link.Send(Msg.TripOut, m.ToArray());
        }

        static void HearOut(byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b));
            if (b.Length < 46) throw new InvalidDataException("bad message about leaving");
            if (!trip || r.ReadInt32() != tripId) return;
            bool dead = r.ReadByte() == 1;
            theirRuns = r.ReadByte();
            var who = FromBytes(r.ReadBytes(16)); var where = FromBytes(r.ReadBytes(16));
            var survivor = ReadPart(r); var place = ReadPart(r);
            theirLive = awaitOut = false;
            if (role == Role.Host && !dead)
            {
                try
                {
                    // The bag stays with the survivor until everybody is home: they may turn around and go back in.
                    if (survivor != null) TakeOver(game.m_survivorManager.GetSurvivorById(who), Read<SurvivorModel>(survivor));
                    Rest(who, where);
                }
                catch (Exception e) { CoopMod.Log.Error("Taking over player 2's survivor: " + e); }
            }
            if (place != null) TakePlace(where, place);
            if (together && !dead) RemovePartner();
            CoopMod.Log.Msg($"The other player's survivor {(dead ? "is dead" : "went home")}, {theirRuns} more to play.");
            if (!dead) CoopMod.Say(role == Role.Host ? "Player 2's survivor went home." : "The host's survivor went home.");
            if (joining && !TheyPlay) StopJoining("They are not out any more.");
        }

        // ---------- from map to map ----------

        /// Tells that this PC leaves its map now and where it goes.
        static void TellMoves(SerializableGuid who, SerializableGuid where, bool joins, bool carry)
        {
            if (link == null) return;
            var m = new MemoryStream(); var w = new BinaryWriter(m);
            w.Write(tripId); w.Write((byte)(joins ? 1 : 0)); w.Write((byte)myRuns.Count);
            w.Write(Bytes(who)); w.Write(Bytes(where)); w.Write(Bytes(here));
            WritePart(w, carry && !together ? Write(ModelOf(here)) : null);
            link.Send(Msg.Moves, m.ToArray());
        }

        static void HearMoves(byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b));
            if (b.Length < 58) throw new InvalidDataException("bad message about the next map");
            if (!trip || r.ReadInt32() != tripId) return;
            bool joins = r.ReadByte() == 1;
            theirRuns = r.ReadByte();
            var who = FromBytes(r.ReadBytes(16)); theirMap = FromBytes(r.ReadBytes(16));
            var from = FromBytes(r.ReadBytes(16)); var place = ReadPart(r);
            theirLive = !who.IsEmpty();
            if (theirLive) { theirWho = who; Played(who); resting.RemoveAll(x => Same(x.Who, who)); }
            theirMoving = true; theirMovingSince = Time.realtimeSinceStartup;
            theyCome = joins;
            if (place != null) TakePlace(from, place);
            CoopMod.Log.Msg($"The other player goes to {PlaceName(theirMap)}{(joins ? " (this map)" : "")}, {(theirLive ? "playing" : "watching")}, {theirRuns} more.");
            if (!together) return;
            if (worldLive) { RemovePartner(); TakeLead(); }
            together = false;
        }

        /// The other PC is not on this map any more, so this one decides from now on.
        static void TakeLead()
        {
            CloseTrade(null, true);
            bool had = leads;
            leads = true; together = false;
            partner = default; partnerOut = true;
            foreach (var g in grabs.ToArray()) try { if (g.Result == 0 && g.Seq != null) g.Seq.SetState(Phase.Canceled); } catch (Exception e) { CoopMod.LogLimited("Ending a grab: " + e); }
            grabs.Clear(); ourGrabs.Clear(); fights.Clear();
            if (!had) CoopMod.Log.Msg("This PC decides about the zombies here now.");
        }

        static void RemovePartner()
        {
            CloseTrade(null, true);
            var root = partner.IsEmpty() ? null : RootOf(partner);
            ReleasePuppet();
            partnerOut = true;
            if (partnerDead || root == null || root.m_isDisposed || Is(root, Pcm.m_selectedCharacterRootCache)) return;
            forced = true;
            try { Pcm.DespawnSurvivorFromRoot(root, true); }
            catch (Exception e) { CoopMod.LogLimited("Removing the other survivor from the location: " + e); }
            finally { forced = false; }
        }

        /// Ends this PC's run and starts the given one, the way the game goes from one scavenger to the next.
        static void Move(SerializableGuid who, SerializableGuid where, bool homeFirst, bool watch)
        {
            CoopMod.Log.Msg($"Next map: {PlaceName(where)}.");
            CloseTrade(null, true);
            bool mine = ownRun;
            if (mine) Do(HealPart, GoesOn);
            ReleasePuppet();
            worldLive = false; loading = true;
            partnerAdded = partnerOut = theyCome = false;
            moving = true; oldGone = false;
            oldRoot = Pcm.m_selectedCharacterRootCache?.Pointer ?? IntPtr.Zero;
            iAmOut = watching = watch;
            // Everybody's bag goes into the store at the end of the trip. Player 2's survivors come home on the host's PC.
            if (mine && homeFirst && role == Role.Host) Rest(tripOwn, here);
            here = where;
            ResetNpcs(); ResetBags(); ResetThings(); ResetBodies();
            if (!watch) resting.RemoveAll(x => Same(x.Who, who));
            var runs = phase.m_scavengingSurvivorsModel;
            int at = runs.m_currentScavengingIndex;
            for (int i = at - 1; i >= 0; i--) // out again: only the last run of a survivor counts
                if (Same(runs.m_scavengingSurvivorIds[i], who)) { runs.m_scavengingSurvivorIds.RemoveAt(i); runs.m_scavengingLocationIds.RemoveAt(i); runs.m_currentScavengingIndex = --at; }
            runs.m_scavengingSurvivorIds.Insert(at + 1, who);
            runs.m_scavengingLocationIds.Insert(at + 1, where);
            phase.m_survivorListCache.Clear();
            dropEntry = at;
            Progress(true);
            ownRun = !watch;
        }

        static void Progress(bool skip)
        {
            passExit = true; skipHome = skip;
            try { game.m_gameCycleManager.DRS_Game_Public_IProgressPhaseHandler_ProgressCurrentPhase(); }
            finally { passExit = skipHome = false; }
        }

        /// Takes a run off the game's list once the game went past it.
        static void DropEntry()
        {
            if (dropEntry < 0 || game == null) return;
            var runs = game.m_scavengingSurvivorsManager.m_model;
            if (dropEntry >= runs.m_scavengingSurvivorIds.Count) { dropEntry = -1; return; }
            if (runs.m_currentScavengingIndex <= dropEntry) return;
            runs.m_scavengingSurvivorIds.RemoveAt(dropEntry);
            runs.m_scavengingLocationIds.RemoveAt(dropEntry);
            runs.m_currentScavengingIndex--;
            dropEntry = -1;
        }

        /// Gives runs back to the game's own list, for playing on without the other player.
        static void QueueAll(List<Outing> more)
        {
            var runs = game?.m_scavengingSurvivorsManager?.m_model;
            if (runs == null) return;
            foreach (var r in more) { runs.m_scavengingSurvivorIds.Add(r.Who); runs.m_scavengingLocationIds.Add(r.Where); }
        }

        static void Played(SerializableGuid who) => theirRunList.RemoveAll(x => Same(x.Who, who));

        /// Host: player 2 is gone. Their survivor comes home and the host plays what is left of their runs.
        static void GuestGone()
        {
            CloseTrade(null, true); // their offer goes home in their bag
            if (!trip) return;
            if (theirLive && !partnerDead && tripSent && held == null)
            {
                Rest(theirWho, theirMap);
            }
            RestingHome();
            if (worldLive && together) RemovePartner();
            leads = true; together = false;
            // Not loaded yet: take player 2's survivor off the spawn list again.
            if (!worldLive && partnerAdded && phase?.m_survivorListCache is { Count: 2 } list) list.RemoveAt(1);
            if (held != null)
            {
                if (!ownRun && tripSent) phase.m_scavengingSurvivorsModel.Clear();
                QueueAll(myRuns);
                return;
            }
            QueueAll(myRuns);
            QueueAll(theirRunList);
            myRuns.Clear();
            if (joining && joinCarry && worldLive) StayHere();
            joining = false; came = null;
        }

        // ---------- coming to the other player's map ----------

        /// who: this player's survivor who comes along, empty to only watch. carry: straight from this map, with everything in the bag.
        static void Join(SerializableGuid who, bool carry)
        {
            joining = true; joinWho = who; joinCarry = carry;
            var b = new byte[21];
            BitConverter.TryWriteBytes(b, tripId);
            Bytes(who).CopyTo(b, 4);
            b[20] = (byte)(carry ? 1 : 0);
            link.Send(Msg.Go, b);
            CoopMod.Log.Msg($"Asking for the other player's map, {(who.IsEmpty() ? "to watch" : carry ? "with the survivor from here" : "with a survivor from home")}.");
            if (!who.IsEmpty()) CoopMod.Say("Going to the other player's map.");
        }

        static void StopJoining(string why)
        {
            joining = false; came = null;
            if (!joinCarry) return;
            StayHere();
            CoopMod.Say(why + " You are still on your map. Walk out again to go home.");
        }

        static void HearGo(byte[] b)
        {
            if (b.Length != 21) throw new InvalidDataException("bad wish to join");
            if (trip && BitConverter.ToInt32(b, 0) == tripId) asked = (FromBytes(b[4..20]), b[20] != 0);
        }

        /// The other player wants to come to this map.
        static void AnswerGo()
        {
            if (asked == null || link == null) return;
            if (joining)
            {
                if (role == Role.Guest) { asked = null; return; } // both asked at once: the host stays and answers
                joining = false;
                if (joinCarry) StayHere();
            }
            if (iAmOut && (myRuns.Count > 0 || deathPending)) return; // answered on the next map
            var (who, carry) = asked.Value;
            asked = null;
            if (iAmOut) { link.Send(Msg.Come, BitConverter.GetBytes(tripId)); return; }
            var m = new MemoryStream(); var w = new BinaryWriter(m);
            worldId++;
            w.Write(tripId); w.Write(worldId); w.Write(Bytes(tripOwn)); w.Write(Bytes(here));
            WritePart(w, Write(ModelOf(here)));
            WritePart(w, Write(game.m_survivorManager.GetSurvivorById(tripOwn).m_model));
            WritePart(w, null); // the survivor who comes is known best over there, with the bag
            link.Send(Msg.Come, m.ToArray());
            together = false; leads = true; partner = default;
            theyCome = true; theirMoving = true; theirMovingSince = Time.realtimeSinceStartup;
            CoopMod.Log.Msg($"The other player comes to this map, {m.Length / 1024} KB.");
        }

        static void HearCome(byte[] b)
        {
            if (b.Length < 4) throw new InvalidDataException("bad map");
            if (joining) came = b;
        }

        static void ComeAlong(byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b));
            if (!trip || r.ReadInt32() != tripId || !joining || !worldLive) return;
            if (b.Length == 4) { StopJoining("They are not out any more."); return; }
            int id = r.ReadInt32();
            var leader = FromBytes(r.ReadBytes(16)); var where = FromBytes(r.ReadBytes(16));
            var place = ReadPart(r); var theirs = ReadPart(r); var mine = ReadPart(r);
            bool carry = joinCarry, watch = joinWho.IsEmpty();
            joining = false;
            for (int i = 0; i < myRuns.Count; i++) if (Same(myRuns[i].Who, joinWho)) { myRuns.RemoveAt(i); break; }
            wentHome.RemoveAll(x => Same(x, joinWho));
            TellMoves(joinWho, where, true, carry);
            theirWho = leader; theirMap = where; theirLive = true;
            TakeOver(game.m_survivorManager.GetSurvivorById(leader), Read<SurvivorModel>(theirs));
            if (mine != null) TakeOver(game.m_survivorManager.GetSurvivorById(joinWho), Read<SurvivorModel>(mine));
            worldId = id;
            ReleasePuppet();
            partner = leader;
            leads = false; together = true; joined = true;
            joinPlace = place;
            bool again = !watch && !carry && ownRun && Same(joinWho, tripOwn); // back in from the exit, before the bag was unpacked at home
            Move(watch ? leader : joinWho, where, !carry && !again, watch);
        }

        /// The other PC has loaded its next map.
        static void HearHere(byte[] b)
        {
            if (b.Length < 41) throw new InvalidDataException("bad arrival");
            if (!trip || BitConverter.ToInt32(b, 0) != tripId) return;
            theirMoving = false;
            var who = FromBytes(b[9..25]);
            theirMap = FromBytes(b[25..41]);
            CoopMod.Log.Msg($"The other player arrived, {(b[8] == 1 ? "together" : "alone")}.");
            if (b[8] != 1 || BitConverter.ToInt32(b, 4) != worldId || !worldLive || !Same(theirMap, here)) return;
            theyCome = false;
            together = true; leads = true;
            TellScene();
            partner = who; partnerOut = partnerDead = false;
            remoteKnown = false;
            if (!who.IsEmpty())
            {
                theirLive = true; theirWho = who;
                var s = game.m_survivorManager.GetSurvivorById(who);
                TakeOver(s, Read<SurvivorModel>(b[41..]));
                SpawnHere(s);
                CoopMod.Say(role == Role.Host ? "Player 2 came to your map." : "The host came to your map.");
            }
            TellAll();
        }

        /// Puts a survivor into the running map, at the place where everybody starts.
        static void SpawnHere(Survivor s)
        {
            if (RootOf(s.Guid) is { m_isDisposed: false }) return;
            var points = new Il2CppSystem.Collections.Generic.List<ShelterCharacterSpawnPoint>();
            foreach (var o in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<ShelterCharacterSpawnPoint>(), FindObjectsSortMode.None)) points.Add(o.Cast<ShelterCharacterSpawnPoint>());
            var one = new Il2CppSystem.Collections.Generic.List<Survivor>();
            one.Add(s);
            Pcm.SpawnSurvivors(one.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<Survivor>>(), points.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<ShelterCharacterSpawnPoint>>());
            CoopMod.Log.Msg($"The other survivor appears at one of {points.Count} places.");
        }

        /// The other PC came later, so it hears everything about this map once.
        static void TellAll()
        {
            FindNpcs();
            foreach (var n in npcs.Values) { n.Sent = default; n.NextFull = 0f; n.SentPath = new byte[] { 255 }; n.SentEmote = new byte[EmoteSize]; n.SentAlert = n.SentGrab = IntPtr.Zero; n.SentLook = null; n.Arms = null; }
            foreach (var t in things.Values) t.Sent = null;
            FindBodies();
            var theirs = BagOf(partner);
            foreach (var inv in AllBags())
            {
                if (inv.m_model == null || SameBag(inv, theirs)) continue;
                var id = bodyOf.TryGetValue(inv.Pointer, out var body) ? body : inv.m_model.m_guid;
                var now = Pack(inv.m_model);
                bagKnown[Id2(id)] = now;
                TellBag(id, now);
            }
        }

        // ---------- home, but not unpacked yet ----------

        sealed class Resting { public SerializableGuid Who, Where; }

        /// Host: survivors who left the maps. Their bags go into the shelter's store when the trip is over.
        static readonly List<Resting> resting = new List<Resting>();
        /// Where this player's survivors walked out: map, last place well inside of it, side they looked at.
        static readonly Dictionary<(ulong, ulong), (SerializableGuid where, Vector3 at, bool right)> leftAt = new Dictionary<(ulong, ulong), (SerializableGuid, Vector3, bool)>();
        static Vector3 inside;
        static bool insideKnown, insideRight;
        static float nextInside;
        static (Vector3 at, bool right)? backAt;
        static Bounds[] exits;

        static void Rest(SerializableGuid who, SerializableGuid where)
        {
            resting.RemoveAll(x => Same(x.Who, who));
            resting.Add(new Resting { Who = who, Where = where });
        }

        static void RestingHome()
        {
            foreach (var x in resting.ToArray())
                try { GuestIsHome(x.Who, x.Where, null); }
                catch (Exception e) { CoopMod.Log.Error("Bringing a survivor home: " + e); }
            resting.Clear();
        }

        /// Keeps the last place that is not at the edge of the map, so coming back does not touch the exit again.
        static void RememberInside()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextInside || iAmOut || iAmDead || watching) return;
            nextInside = now + 0.2f;
            var root = Mine;
            if (root == null || root.m_isDisposed || MoveOf(root) != 0) return;
            if (backAt != null)
            {
                var (to, _) = backAt.Value; backAt = null;
                if (Vector3.Distance(root.CharacterTransform.position, to) > 3f) root.Motor.SetPosition(to, true); // the game's way in moved them
            }
            if (!insideKnown)
            {
                var all = new List<Bounds>();
                foreach (var o in UnityEngine.Object.FindObjectsByType(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppDRS.Game.Environment.Traversal.ScavengingExitVolume>(), FindObjectsSortMode.None))
                    foreach (var c in o.Cast<Component>().GetComponentsInChildren(Il2CppInterop.Runtime.Il2CppType.Of<Collider>(), true)) all.Add(c.Cast<Collider>().bounds);
                exits = all.ToArray();
            }
            Vector3 at = root.CharacterTransform.position;
            foreach (var e in exits) if (Mathf.Abs(at.x - e.center.x) < e.extents.x + 2f && Mathf.Abs(at.y - e.center.y) < e.extents.y + 2f) return;
            inside = at; insideRight = FacesRight(root); insideKnown = true;
        }

        /// A survivor who goes back into the map they left stands where they left it, not at the start.
        static void BackWhereLeft()
        {
            if (watching || !leftAt.Remove(Id2(tripOwn), out var left) || !Same(left.where, here)) return;
            var root = Mine;
            if (root == null || root.m_isDisposed) return;
            root.Motor.SetPosition(left.at, true);
            backAt = (left.at, left.right);
            Follow(root);
            CoopMod.Log.Msg($"Back where the survivor left the map: {left.at.x:0.0}, {left.at.y:0.0}.");
        }

        // ---------- the watching player goes out again ----------

        static int turn; // the switch keys while watching

        /// While watching: the switch keys go through this player's survivors who are already home, the spectate key sends one back in.
        static bool GoBackPossible() => iAmOut && watching && !joining && !deathPending && !ending && myRuns.Count == 0 && TheyPlay && theirLive;

        static void PickAgain()
        {
            int by = turn; turn = 0;
            if (!GoBackPossible()) return;
            wentHome.RemoveAll(x => game.m_survivorManager.GetSurvivorById(x) is not { } s || s.m_model.IsDead);
            string they = role == Role.Host ? "player 2" : "the host";
            Status = $"Online co-op: watching {they}";
            if (by != 0)
            {
                if (wentHome.Count == 0) { CoopMod.Say("You have no survivor who can go back in."); return; }
                pick = ((pick + by) % wentHome.Count + wentHome.Count) % wentHome.Count;
                CoopMod.Say($"{NameOf(wentHome[pick])} ({pick + 1} of {wentHome.Count})");
            }
            if (!TakePressed()) return;
            if (wentHome.Count == 0) { CoopMod.Say("You have no survivor who can go back in."); return; }
            Join(wentHome[Math.Min(pick, wentHome.Count - 1)], false);
        }

        static string NameOf(SerializableGuid who)
        {
            try
            {
                var p = game.m_visualsData.SurvivorsPresentationDatabase;
                if (p != null && p.TryGetValue(who, out var s) && s != null)
                {
                    string name = new Il2CppPikPok.Localisation.LocalisedValue(s.m_nameKey).ToString();
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Name of a survivor: " + e); }
            return "Survivor";
        }

        // ---------- a map as bytes ----------

        static LocationModel ModelOf(SerializableGuid where) => game.m_locationsManager.m_locationidToLocation[where].m_model;

        /// Puts a map into this PC's world as the other PC left it, and does what the game does after a visit: the dead stay dead.
        static void TakePlace(SerializableGuid where, byte[] place, bool loadsNow = false)
        {
            if (joinPlace != null && Same(where, here)) { joinPlace = place; return; } // newer news about the map that loads next
            if (!loadsNow && (worldLive || moving) && Same(where, here)) return; // this PC is on it and knows better
            if (!game.m_locationsManager.m_locationidToLocation.TryGetValue(where, out var location)) { CoopMod.Log.Warning("The other player's map is not known here."); return; }
            var model = Read<LocationModel>(place);
            var zombies = new Il2CppSystem.Collections.Generic.List<NpcModel>(); var humans = new Il2CppSystem.Collections.Generic.List<NpcModel>();
            ITDShared.Tools.OnlyMap = true; try { model.m_npcSpawnLayoutModel.ProcessAfterScavenge(zombies, humans); } finally { ITDShared.Tools.OnlyMap = false; }
            if (role == Role.Host) Pcm.m_gameModel.ProcessDeadGlobalNpcs(zombies, humans);
            location.m_model = model;
            game.m_locationsManager.m_locationsModel.m_locationModels[where] = model.Cast<ILocationModel>();
            CoopMod.Log.Msg($"Took over {PlaceName(where)} from the other PC: {zombies.Count} zombies and {humans.Count} people died there.");
        }

        static void WritePart(BinaryWriter w, byte[] part) { w.Write(part?.Length ?? 0); if (part != null) w.Write(part); }

        /// Null when it is empty.
        static byte[] ReadPart(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("bad part of a message");
            return n == 0 ? null : r.ReadBytes(n);
        }
    }
}
