// Co-op through Steam. Hosting also opens a Steam lobby: friends get in with an invite, from Steam's friends list or from the
// mod's Join menu. The lobby is only the meeting place; the game itself runs over a Steam connection between the two PCs.
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Il2CppDRS.Presentation.UI.Screens;
using Il2CppInterop.Runtime;
using ITDCoop.Net;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;

namespace ITDCoop
{
    /// What co-op needs from Steam. The automatic tests put a stand-in in its place, because they have one Steam account only.
    class SteamNet
    {
        SteamApi.Mail mail;

        /// Someone entered or left (506), wants to join (333 or 337), calls (1251), or a call broke off (1252).
        internal virtual void Update(Action<int, byte[]> on) => SteamApi.Update(on);
        internal virtual bool Ready => SteamApi.Start() && SteamApi.LoggedOn;
        internal virtual bool Overlay => SteamApi.Overlay;
        internal virtual ISteamMail Mail => mail ??= new SteamApi.Mail();
        internal virtual void Accept(ulong user) { _ = Mail; mail.Accept(user); }

        /// 1: friends see it and can join.
        protected virtual int Kind => 1;

        /// A lobby for two. Answers 0 when Steam refused.
        internal virtual void Create(Action<ulong> then)
        {
            SteamApi.WarmUp();
            SteamApi.Await(SteamApi.CreateLobby(Kind, 2), d => then(d != null && BitConverter.ToInt32(d, 0) == 1 ? BitConverter.ToUInt64(d, 8) : 0));
        }

        /// Answers 1 when it worked, else Steam's reason.
        internal virtual void Join(ulong lobby, Action<int> then)
        {
            SteamApi.WarmUp();
            SteamApi.Await(SteamApi.JoinLobby(lobby), d => then(d == null || d.Length < 20 ? 0 : BitConverter.ToInt32(d, 16)));
        }

        internal virtual void Public(ulong lobby, bool on) => SteamApi.SetLobbyType(lobby, on ? 2 : Kind);
        internal virtual bool IsFriend(ulong user) => SteamApi.IsFriend(user);

        /// The lobbies of this version where this value is the same, with a free place, from all over the world. Ask one question at a time.
        internal virtual void List(int version, string key, string value, int most, Action<List<ulong>> then) =>
            SteamApi.Await(SteamApi.FindLobbies(version.ToString(), key, value, most), d => { var all = new List<ulong>(); for (int i = 0, n = d == null || d.Length < 4 ? 0 : Math.Min(most, BitConverter.ToInt32(d, 0)); i < n; i++) all.Add(SteamApi.FoundLobby(i)); then(all); });

        /// The country Steam sees this PC in, two letters. Where this PC is in Steam's network, for measuring; no address. How long the way to such a place is, -1 = not known yet.
        internal virtual string MyLand() => SteamApi.Land;
        internal virtual string MyPlace() => SteamApi.Place();
        internal virtual int PingTo(string place) => SteamApi.PingTo(place);
        internal virtual void WarmUp() => SteamApi.WarmUp();

        internal virtual void Leave(ulong lobby) => SteamApi.LeaveLobby(lobby);
        internal virtual void Set(ulong lobby, string key, string value) => SteamApi.SetLobbyData(lobby, key, value);
        internal virtual string Get(ulong lobby, string key) => SteamApi.LobbyData(lobby, key);
        internal virtual void Joinable(ulong lobby, bool on) => SteamApi.SetLobbyJoinable(lobby, on);
        internal virtual ulong Owner(ulong lobby) => SteamApi.LobbyOwner(lobby);
        internal virtual ulong Other(ulong lobby) => SteamApi.OtherIn(lobby);
        internal virtual void Connect(string line) => SteamApi.SetPresence("connect", line);
        internal virtual void InviteWindow(ulong lobby) => SteamApi.InviteWindow(lobby);
        internal virtual List<(ulong Friend, ulong Lobby)> Friends() => SteamApi.FriendsHere();
        internal virtual string NameOf(ulong user) => SteamApi.FriendName(user);
        internal virtual string LaunchLine() => SteamApi.LaunchLine();
    }

    static unsafe partial class Online
    {
        const string JoinLine = "+connect_lobby ";

        static MelonPreferences_Entry<bool> cfgSteam; static MelonPreferences_Entry<string> cfgRoomName;
        static SteamNet steam = new SteamNet();
        static ulong lobby;             // the lobby this PC is in
        static ulong lobbyMate;         // the other player in it; for player 2 the host
        static ulong caller;            // called before Steam said that they entered
        static bool mateNew, lobbyOpening, lobbyToldReady, lobbyJoinable, inviteWhenOpen;
        static int joinTry;
        static SteamStream steamStream; // the connection, when it runs over Steam
        static ulong invitedTo;
        static string invitedBy = "";
        static float invitedAt;
        static bool launchLineRead;

        static bool steamSeen, steamOff;

        static bool SteamOn
        {
            get
            {
                try { return cfgSteam.Value && !steamOff && steam.Ready; }
                catch (Exception e) { NoSteam(e); return false; }
            }
        }

        static void NoSteam(Exception e)
        {
            steamOff = true;
            CoopMod.Log.Warning("Co-op through Steam is off until the game restarts. Joining by IP still works. " + e);
        }

        static void UpdateSteam(HarmonyLib.Harmony h)
        {
            if (!cfgSteam.Value || steamOff || !uiShown && !steamSeen) return; // Steam is ready long before the main menu shows
            try { RunSteam(h); }
            catch (Exception e) { NoSteam(e); }
        }

        static void RunSteam(HarmonyLib.Harmony h)
        {
            if (!steamSeen)
            {
                steamSeen = true;
                bool on = SteamOn;
                CoopMod.Log.Msg(on ? "Steam: ready, overlay " + (steam.Overlay ? "on" : "off") : "Steam: not connected, co-op works by IP address");
            }
            if (!SteamApi.Alive && steam.GetType() == typeof(SteamNet)) return;
            steam.Update(HearSteam);
            if (!launchLineRead)
            {
                launchLineRead = true;
                var m = Regex.Match(steam.LaunchLine(), @"\+connect_lobby\s+(\d+)");
                if (m.Success && ulong.TryParse(m.Groups[1].Value, out ulong to)) Invited(to, 0);
            }
            // The lobby was opened in the menu, but then another game was started.
            if (lobby != 0 && role == Role.None && !hostPending && !uiShown) LeaveLobby();
            if (role == Role.Host && lobby != 0) WatchLobby();
            if (role == Role.Host || GuestPlaying) UpdatePause(); UpdateOpen();
            if (invitedTo != 0 && role == Role.None && uiShown && mainPage != null && !hostPending) FollowInvite(h);
        }

        static void WatchLobby()
        {
            if (!lobbyToldReady) { lobbyToldReady = true; steam.Set(lobby, "ready", "1"); }
            ulong other = steam.Other(lobby);
            if (other != lobbyMate) { lobbyMate = other; mateNew = other != 0; }
            bool room = link == null;
            Do(GamesPart, TellGame);
            if (room != lobbyJoinable) { lobbyJoinable = room; steam.Joinable(lobby, room); }
        }

        /// Opens the game for friends on Steam. Joining by IP works with or without it.
        static void OpenLobby()
        {
            if (lobby != 0 || lobbyOpening || !SteamOn) return;
            lobbyOpening = true;
            steam.Create(id =>
            {
                lobbyOpening = false;
                bool wanted = role == Role.Host || role == Role.None && (hostPending || uiShown);
                if (id == 0)
                {
                    inviteWhenOpen = false;
                    CoopMod.Log.Warning("Steam did not open a lobby.");
                    if (wanted) CoopMod.Say("Steam can't open your game for friends right now. Joining by IP still works.");
                    return;
                }
                if (!wanted) { steam.Leave(id); return; }
                lobby = id;
                lobbyMate = 0; mateNew = lobbyToldReady = false; lobbyJoinable = true; room = Room.Private; roomCode = ""; told.Clear();
                steam.Set(id, "itdcoop", Hello.Version.ToString());
                steam.Set(id, "ready", "0");
                steam.Connect(JoinLine + id);
                CoopMod.Log.Msg("Friends on Steam can join.");
                if (inviteWhenOpen) Invite();
            });
        }

        static void LeaveLobby()
        {
            joinTry++;
            inviteWhenOpen = false;
            steamStream = null;
            if (lobby == 0) return;
            steam.Leave(lobby);
            steam.Connect("");
            lobby = lobbyMate = caller = knocking = 0; room = Room.Private; roomCode = "";
            mateNew = false;
        }

        /// Opens Steam's own window with the friends to invite.
        static void Invite()
        {
            if (lobby == 0) { inviteWhenOpen = true; OpenLobby(); return; }
            inviteWhenOpen = false;
            if (!steam.Overlay) { CoopMod.Say("Steam's overlay is off, so its invite window can't open. Friends can still pick you in Co-op, Join."); return; }
            steam.InviteWindow(lobby);
        }

        static PauseMenuScreen pause;
        static Button pauseInvite, pausePublic, pauseWatch;
        static float nextPauseLook;

        /// An Invite item in the pause menu, as long as nobody plays along.
        static void UpdatePause()
        {
            if (pause == null)
            {
                if (Time.realtimeSinceStartup < nextPauseLook) return;
                nextPauseLook = Time.realtimeSinceStartup + 0.2f;
                pause = Find<PauseMenuScreen>();
                if (pause == null) return;
                pauseInvite = null;
                Button go = null;
                foreach (var x in pause.GetComponentsInChildren(Il2CppType.Of<Button>(), true)) if (x.name == "Options") go = x.Cast<Button>();
                if (go == null) return;
                pauseInvite = Item(go.gameObject, go.transform.parent, "Invite friend", Invite);
                pauseInvite.transform.SetSiblingIndex(go.transform.GetSiblingIndex());
                pausePublic = Item(go.gameObject, go.transform.parent, "Open to public", () => { if (room == Room.Private) ShowOpen(); else SetRoom(Room.Private); });
                pausePublic.transform.SetSiblingIndex(go.transform.GetSiblingIndex());
                pauseWatch = Item(go.gameObject, go.transform.parent, "Spectate", WatchFromMenu);
                pauseWatch.transform.SetSiblingIndex(go.transform.GetSiblingIndex());
                pauseRows = 0;
            }
            if (pauseInvite == null) return;
            bool show = link == null && SteamOn;
            if (pauseInvite.gameObject.activeSelf != show) pauseInvite.gameObject.SetActive(show);
            if (pausePublic.gameObject.activeSelf != show) pausePublic.gameObject.SetActive(show);
            SetLabel(pausePublic, room == Room.Private ? "Open to public" : roomCode.Length > 0 ? $"Make private ({roomCode})" : "Make private"); pausePublic.interactable = lobby != 0;
            bool watch = GuestPlaying && !trip && !watching && InShelter() && !Packing;
            if (pauseWatch.gameObject.activeSelf != watch) pauseWatch.gameObject.SetActive(watch);
            int rows = (show ? 2 : 0) + (watch ? 1 : 0), more = rows - pauseRows;
            if (more == 0) return;
            pauseRows = rows;
            var list = pauseInvite.transform.parent;
            float row = pauseInvite.transform.Cast<RectTransform>().rect.height + list.GetComponent(Il2CppType.Of<VerticalLayoutGroup>()).Cast<VerticalLayoutGroup>().spacing; row *= more;
            var panel = list.parent.Cast<RectTransform>();
            panel.sizeDelta += new Vector2(0f, row);
            panel.anchoredPosition -= new Vector2(0f, row * (1f - panel.pivot.y)); // the top stays where it is
            foreach (string part in new[] { "Heading", list.name }) if (panel.Find(part) is { } t) t.Cast<RectTransform>().anchoredPosition += new Vector2(0f, row); // these hang on the bottom edge
        }
        static int pauseRows; // items of this mod that are shown

        /// Player 2 lets go of their survivor in the shelter. On a trip nobody may be left standing among zombies.
        static void WatchFromMenu()
        {
            if (!GuestPlaying || trip || watching || !InShelter()) return;
            Il2CppPikPok.TreeFlowManager.FlowManager.Instance?.Trigger("Back", false, null);
            TakeOrWatch(default); string next = KeyFor("NextCharacter");
            CoopMod.Say($"You are watching. {(next.Length > 0 ? next : "The key for the next survivor")} shows the free survivors, {cfgTakeKey.Value} plays the one you see.");
        }

        static void HearSteam(int id, byte[] b)
        {
            if (id == SteamApi.LobbyJoinRequested && b.Length >= 16) Invited(BitConverter.ToUInt64(b, 0), BitConverter.ToUInt64(b, 8));
            else if (id == SteamApi.PresenceJoinRequested && b.Length > 8)
            {
                var m = Regex.Match(Encoding.UTF8.GetString(b, 8, b.Length - 8), @"^\+connect_lobby (\d+)");
                if (m.Success && ulong.TryParse(m.Groups[1].Value, out ulong to)) Invited(to, BitConverter.ToUInt64(b, 0));
            }
            else if (id == SteamApi.SessionRequest)
            {
                // Only the player in the lobby gets through. Steam may tell about them a moment later.
                ulong who = SteamApi.UserIn(b, 0);
                if (who == 0 || lobby == 0) return;
                caller = who;
                if (steam.Other(lobby) == who) steam.Accept(who);
            }
            else if (id == SteamApi.SessionFailed)
            {
                if (steamStream != null && SteamApi.UserIn(b, 0) == lobbyMate) steamStream.Break("The connection through Steam broke off.");
            }
            else if (id == SteamApi.LobbyChatUpdate && b.Length >= 28 && lobby != 0 && BitConverter.ToUInt64(b, 0) == lobby && BitConverter.ToUInt64(b, 8) == lobbyMate)
            {
                const int Entered = 1, LostSteam = 4;
                int change = BitConverter.ToInt32(b, 24);
                if (change == Entered || change == LostSteam) return; // without Steam's servers the connection itself may live on
                if (steamStream != null) steamStream.Break(role == Role.Host ? "The other player left." : "The host closed the game.");
                else if (role == Role.Guest) { Stop("The host closed the game."); return; }
                if (role == Role.Host) { lobbyMate = 0; mateNew = false; }
            }
        }

        static void LinkSteam(ulong with, int number)
        {
            theirKey = ""; var s = steamStream = new SteamStream(steam.Mail, with, number);
            link = new TcpLink(s, "Steam", s.Close);
            if (caller == with) steam.Accept(with);
            caller = 0;
        }

        // ---------- player 2 ----------

        /// An invite was accepted, or "Join Game" was picked in Steam.
        static void Invited(ulong to, ulong friend)
        {
            if (to == 0 || to == lobby) return;
            invitedTo = to;
            invitedBy = friend == 0 ? "" : CleanName(steam.NameOf(friend));
            invitedAt = Time.realtimeSinceStartup;
            string name = invitedBy.Length > 0 ? invitedBy : "your friend";
            if (role != Role.None) CoopMod.Say($"To join {name}, leave this co-op game and go to the main menu.");
            else if (!uiShown) CoopMod.Say($"To join {name}, go to the main menu.");
        }

        static void FollowInvite(HarmonyLib.Harmony h)
        {
            ulong to = invitedTo;
            invitedTo = 0;
            if (Time.realtimeSinceStartup - invitedAt > 900f) return;
            Show(Page.Join);
            JoinLobby(h, to, invitedBy);
        }

        static string roomKey = ""; // player 2: the digits for the room that is being joined

        static void JoinLobby(HarmonyLib.Harmony h, ulong id, string name, string key = "")
        {
            joinNote = ""; roomKey = key;
            if (role != Role.None) return;
            if (!SteamOn) { joinNote = "Steam is not connected."; return; }
            if (!Prepare(h)) return;
            LeaveLobby();
            guard = true;
            role = Role.Guest;
            CoopMod.Log.Msg("This PC is player 2 and joins through Steam.");
            Status = "Online co-op: joining " + (name.Length > 0 ? name : "your friend");
            int mine = joinTry;
            steam.Join(id, result =>
            {
                if (mine != joinTry || role != Role.Guest) { if (result == 1) steam.Leave(id); return; }
                if (result != 1)
                {
                    if (result == 2 && myRoom?.Lobby == id) { rooms.Remove(myRoom); myRoom = null; roomsNew = true; }
                    Stop(result switch
                    {
                        2 => "That game is not open any more.",
                        3 => "Only Steam friends of the host can join.",
                        4 => "That game already has two players.",
                        _ => $"Steam could not join that game (reason {result})."
                    });
                    return;
                }
                lobby = id;
                lobbyMate = steam.Owner(id);
                string version = steam.Get(id, "itdcoop");
                if (version.Length == 0 || lobbyMate == 0) Stop("That friend is not hosting co-op.");
                else if (version != Hello.Version.ToString()) Stop("The host has another version of the co-op mod.");
            });
        }

        /// Player 2 is in the lobby. The host may still have to load their save.
        static void CallHost()
        {
            if (lobby == 0 || lobbyMate == 0) return;
            if (steam.Get(lobby, "ready") != "1") { Status = "Online co-op: waiting for the host to load their save"; return; }
            ResetSession();
            LinkSteam(lobbyMate, new System.Random().Next(1, int.MaxValue));
            if (roomKey.Length > 0) link.Send(Msg.RoomKey, Encoding.UTF8.GetBytes(roomKey));
            link.Send(Msg.Hello, Hello.Make(build));
            Status = "Online co-op: connected, waiting for the host";
            CoopMod.Log.Msg(Status);
        }
    }
}
