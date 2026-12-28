using System;
using ITDShared;
using System.Collections.Generic;
using System.Linq;
using ITDCoop.Net;
using UnityEngine;
using UnityEngine.UI;
using static ITDShared.Ui;

namespace ITDCoop
{
    /// <summary>
    /// Playing with somebody you don't know, the host's side. A game is private until the host opens it in the pause menu, in one of three ways:
    /// open (in the list, the host is asked before somebody comes in), with a passcode (not in the list, found by typing the four digits into the search)
    /// or with a password (in the list with a lock). Whoever knows the digits comes in without a question.
    /// </summary>
    static unsafe partial class Online
    {
        /// The numbers are part of what the list reads.
        internal enum Room { Private = 0, Open = 1, Code = 2, Password = 3 }

        const int FreeTries = 4; // wrong digits before somebody has to wait

        static Room room; static string roomCode = "", roomName = "", theirKey = ""; static float nextTell; static ulong knocking; static TcpLink knockLink; static Question knockAsk;
        static readonly HashSet<ulong> letIn = new(), refusedUsers = new(); static readonly Dictionary<ulong, (int Wrong, float Until)> wrongTries = new(); static readonly Dictionary<string, string> told = new();

        /// Private is how every game begins.
        static void SetRoom(Room kind, string code = "")
        {
            room = kind; roomCode = code; nextTell = 0f; letIn.Clear(); refusedUsers.Clear(); wrongTries.Clear(); if (lobby == 0 || role != Role.Host) { room = Room.Private; roomCode = ""; return; }
            bool home = InShelter(); inList = home; TellGame(); Tell("kind", ((int)kind).ToString()); TellOpen(home); steam.Public(lobby, kind != Room.Private); if (kind != Room.Private && !home) { CoopMod.Say("You are on a trip. Nobody can find or join your game until you are back in the shelter."); return; }
            CoopMod.Say(kind switch
            {
                Room.Open => "Your game is in the list now. You are asked before anybody comes in.",
                Room.Code => "Your game can be found with your passcode now. The digits are in the pause menu.",
                Room.Password => "Your game is in the list now, with a lock. The digits are in the pause menu.",
                _ => "Your game is private again. Only friends can join."
            });
        }

        static void Tell(string key, string value) { if (told.TryGetValue(key, out var was) && was == value) return; told[key] = value; steam.Set(lobby, key, value); }

        /// The search needs something to compare. The digits themselves stay out of what everybody can read.
        static string CodeMark(string code) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("Dead Together " + Hello.Version + " " + code)))[..16];

        /// A game is only in the list while the host is in the shelter, so that whoever comes in can choose a character.
        static void TellOpen(bool home)
        {
            Tell("code", home && room == Room.Code ? CodeMark(roomCode) : ""); Tell("open", !home || room == Room.Private ? "0" : room == Room.Code ? "2" : "1");
        }
        static bool inList;
        static bool OnATrip => Pcm?.m_sceneInitializer is { } level && level != null && level.m_isScavengeLevel;

        static void InOrOutOfList()
        {
            bool home = InShelter(); if (home == inList || !home && !OnATrip) return; inList = home; TellOpen(home); nextTell = 0f; // between two places nothing changes
            if (link == null) CoopMod.Say(home ? "You are home. Your game is in the list again." : "You are on a trip. Nobody can find or join your game until you are back in the shelter.");
        }

        /// What the list shows about this game.
        static void TellGame()
        {
            if (room == Room.Private || lobby == 0) return; InOrOutOfList(); if (Time.realtimeSinceStartup < nextTell) return; string place = steam.MyPlace(); nextTell = Time.realtimeSinceStartup + (place.Length > 0 ? 15f : 3f);
            Tell("name", roomName.Length > 0 ? roomName : UsualName); Tell("host", MyName.Length > 0 ? MyName : "Host"); Tell("day", (game?.m_gameCycleManager?.m_cycleModel?.CyclesPassed / 2 + 1 ?? 1).ToString());
            Tell("people", Living().ToString()); Tell("land", steam.MyLand()); if (place.Length > 0) Tell("place", place);
        }

        static int Living() { int n = 0; if (game?.m_survivorManager?.m_idToCharacter is { } all) foreach (var s in all) if (s.Value?.m_model?.m_health is { } h && h.Value > 0f) n++; return n; }

        static string UsualName => RoomName(MyName.Length > 0 ? MyName + "'s shelter" : "Shelter");
        static string RoomName(string s) { s = new string((s ?? "").Where(c => !char.IsControl(c) && c != '<' && c != '>').ToArray()).Trim(); return s.Length > 26 ? s[..26].TrimEnd() : s; }

        static bool TurnAway(string why) { link.Send(Msg.Reject, System.Text.Encoding.UTF8.GetBytes(why)); return true; }

        /// Somebody wants to come in. True while they have to wait or when they were turned away.
        static bool Knock(byte[] hello)
        {
            ulong who = link?.Peer == "Steam" ? lobbyMate : 0; string key = theirKey; theirKey = ""; if (who == 0) return false; bool known = letIn.Contains(who) || steam.IsFriend(who);
            if (room != Room.Private && !known && !InShelter()) return TurnAway(JustLeft);
            if (room is Room.Code or Room.Password && (key.Length > 0 || !known))
            {
                if (key.Length == 0) return TurnAway("!This room needs 4 digits."); float now = Time.realtimeSinceStartup; wrongTries.TryGetValue(who, out var w);
                if (now < w.Until) return TurnAway($"!Too many wrong tries. Wait {Mathf.CeilToInt(w.Until - now)} seconds.");
                if (key == roomCode) { wrongTries.Remove(who); letIn.Add(who); return false; }
                w.Wrong++; if (w.Wrong >= FreeTries) w.Until = now + 30f * (1 << Math.Min(7, w.Wrong - FreeTries)); wrongTries[who] = w; return TurnAway(WrongDigits);
            }
            if (known) return false; if (refusedUsers.Contains(who)) return TurnAway("not right now.");
            bool asked = knocking == who; knocking = who; knockLink = link; link.Send(Msg.Knock, Array.Empty<byte>()); if (asked) return true; // they left and came back before the host answered
            AskIn(who); return true;
        }
        const string JustLeft = "!The host is on a trip now. Look again later: the game is in the list while the host is in the shelter.";
        const string WrongDigits = "!The 4 digits are wrong.";

        static void AskIn(ulong who)
        {
            string name = CleanName(steam.NameOf(who)); if (name.Length == 0) name = "Somebody";
            Ask(knockAsk = new Question
            {
                Head = "Co-op", Body = name + " wants to join your game. Let them in?", Yes = "Yes", No = "No",
                OnYes = () => { knocking = 0; letIn.Add(who); if (link == knockLink && link != null) { if (InShelter()) Greet(); else TurnAway(JustLeft); } else CoopMod.Say(name + " is not there any more."); },
                OnNo = () => { knocking = 0; refusedUsers.Add(who); if (link == knockLink && link != null) TurnAway("not right now."); }
            });
        }

        /// Every frame: the question goes when they stop waiting, and comes back when something else took it from the screen.
        static void UpdateKnock()
        {
            if (knocking == 0 || asking == knockAsk || questions.Contains(knockAsk)) return;
            if (link != null && link == knockLink) AskIn(knocking); else knocking = 0;
        }

        static bool theyChoose; // player 2 came from the list: they start by choosing a character

        static void Greet()
        {
            greeted = true; theyChoose = room != Room.Private && link.Peer == "Steam"; link.Send(Msg.Welcome, Array.Empty<byte>()); TellName(); Do(DownPart, TellRules); Do(ModsPart, TellMods); CoopMod.Say("Player 2 connected.");
        }

        // ---------- the host's window in the pause menu ----------

        static RectTransform openSheet; static readonly Button[] openKinds = new Button[3]; static readonly ASmartTextPair[] openWords = new ASmartTextPair[3]; static Field openName; static Digits openDigits; static Button openNew, openGo, openStop; static Il2CppPikPok.UI.ASmartText openNote, openDigitWord; static Room openKind = Room.Open;
        struct ASmartTextPair { public Il2CppPikPok.UI.ASmartText Head, Text; }

        static bool OpenWindowUp => openSheet != null && openSheet.gameObject.activeSelf;

        static void BuildOpen()
        {
            var w = Window(Windows(), "ITDCoop open window", 860f, 720f, out openSheet); Ui.Words(w, 40f, 24f, 780f, 48f, 38, TextAnchor.MiddleLeft, Gold, "Open your game"); Ui.Words(w, 40f, 74f, 780f, 30f, 22, TextAnchor.MiddleLeft, Warn, "Players can only find and join your game while you are in the shelter.");
            string[] head = { "Open", "Passcode", "Password" }, text = { "In the list for everybody. You are asked before somebody comes in.", "Hidden. Whoever types your 4 digits into the search finds it and comes right in.", "In the list with a lock. Whoever types your 4 digits comes right in." };
            for (int i = 0; i < 3; i++)
            {
                int n = i; var b = openKinds[i] = Press(w, "Kind " + head[i], 40f, 118f + i * 100f, 780f, 90f, "", () => { openKind = (Room)(n + 1); DrawOpen(); });
                openWords[i] = new ASmartTextPair { Head = Ui.Words(b.transform, 24f, 8f, 730f, 38f, 28, TextAnchor.MiddleLeft, Paper, head[i]), Text = Ui.Words(b.transform, 24f, 46f, 740f, 34f, 20, TextAnchor.MiddleLeft, Faint, text[i]) };
            }
            Ui.Words(w, 40f, 436f, 170f, 56f, 26, TextAnchor.MiddleLeft, Paper, "Room name"); openName = FieldAt(w, "Room name", 220f, 436f, 600f, 56f, "The name of your shelter", 26);
            openDigitWord = Ui.Words(w, 40f, 520f, 170f, 84f, 26, TextAnchor.MiddleLeft, Paper, "4 digits"); openDigits = DigitsAt(w, 220f, 520f); openDigits.Changed = DrawOpen; openNew = Press(w, "New digits", 580f, 534f, 240f, 56f, "Other digits", () => { openDigits.Text = Dice(); DrawOpen(); });
            openNote = Ui.Words(w, 40f, 520f, 780f, 84f, 22, TextAnchor.MiddleLeft, Faint, "Friends you invite still come in without a question."); openGo = Press(w, "Open the game", 40f, 632f, 520f, 60f, "Open the game", OpenIt, 28); openStop = Press(w, "Cancel", 580f, 632f, 240f, 60f, "Cancel", CloseOpen, 28);
        }

        static string Dice() => System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 10000).ToString("0000");

        static void ShowOpen()
        {
            if (lobby == 0 || openSheet == null) return; if (openName.Text.Length == 0) openName.Text = RoomName(cfgRoomName.Value.Length > 0 ? cfgRoomName.Value : UsualName); if (!openDigits.Full) openDigits.Text = Dice();
            openSheet.gameObject.SetActive(true); Mute(false); DrawOpen(); openKinds[(int)openKind - 1].Select();
        }

        static void DrawOpen()
        {
            bool digits = openKind != Room.Open; for (int i = 0; i < 3; i++) { bool on = i == (int)openKind - 1; Tint(openKinds[i], on ? Gold : new Color(.55f, .52f, .48f, .8f), on ? Color.white : Gold); openWords[i].Head.color = on ? Gold : Paper; openWords[i].Text.color = on ? Paper : Faint; }
            foreach (var b in openDigits.Box) b.gameObject.SetActive(digits); openNew.gameObject.SetActive(digits); openDigitWord.gameObject.SetActive(digits); openNote.gameObject.SetActive(!digits); openGo.interactable = !digits || openDigits.Full;
            var d = openDigits.Box; for (int i = 0; i < 3; i++) Lead(openKinds[i], i > 0 ? openKinds[i - 1] : openStop, i < 2 ? openKinds[i + 1] : openName.Box); Lead(openName.Box, openKinds[2], digits ? d[0] : openGo);
            for (int i = 0; i < 4; i++) Lead(d[i], openName.Box, openGo, i > 0 ? d[i - 1] : null, i < 3 ? d[i + 1] : openNew); Lead(openNew, openName.Box, openStop, d[3]); Lead(openGo, digits ? d[0] : openName.Box, openKinds[0], null, openStop); Lead(openStop, digits ? openNew : openName.Box, openKinds[0], openGo);
        }

        static void OpenIt()
        {
            if (openKind != Room.Open && !openDigits.Full) return; roomName = RoomName(openName.Text); cfgRoomName.Value = roomName == UsualName ? "" : roomName; var kind = openKind; string code = kind == Room.Open ? "" : openDigits.Text; CloseOpen(); SetRoom(kind, code);
        }

        static void CloseOpen() { if (!OpenWindowUp) return; openSheet.gameObject.SetActive(false); CloseWindow(); if (pausePublic != null && pausePublic.gameObject.activeInHierarchy) pausePublic.Select(); }

        /// Every frame while the host's game runs.
        static void UpdateOpen()
        {
            if (!OpenWindowUp) return; if (lobby == 0 || link != null || pause == null || !pause.isActiveAndEnabled) { CloseOpen(); return; }
            TypeInto(openName); var kb = UnityEngine.InputSystem.Keyboard.current; if (typingIn == null && openKind != Room.Open) openDigits.Type(kb); if (BackPressed(kb)) CloseOpen();
        }

        static bool BackPressed(UnityEngine.InputSystem.Keyboard kb) => kb != null && Down(kb, UnityEngine.InputSystem.Key.Escape) || UnityEngine.InputSystem.Gamepad.current is { } pad && pad.buttonEast.wasPressedThisFrame;
    }
}
