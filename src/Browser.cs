using System;
using ITDShared;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ITDCoop.Net;
using Il2CppInterop.Runtime;
using Il2CppPikPok.UI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using K = UnityEngine.InputSystem.Key;
using static ITDShared.Ui;

namespace ITDCoop
{
    /// <summary>
    /// "Find a game": a window over the main menu with every game that is open to the public. Room name, the host's Steam name, survivors in the shelter, day, ping, country
    /// and kind of room, the nearest first. Typing filters by both names; four digits also look for a hidden room with this passcode. Country and ping come from Steam, no address is ever shown.
    /// </summary>
    static unsafe partial class Online
    {
        const int RowsShown = 9, RoomsMost = 50; const float RowHigh = 52f;

        sealed class Found { public ulong Lobby; public string Key = "", Name, Host, Land, LandName, Place; public int People, Day, Ping = -1; public Room Kind; public bool Mine; public string By = ""; /* the passcode that found it */ }
        sealed class Row { public Button Box; public ASmartText Name, Host, People, Day, Ping, Land, Kind; public Image Lock, Flag; public Found Room; }
        enum Sort { Name, Host, People, Day, Ping, Land, Kind }

        static RectTransform roomSheet, roomBar, passSheet; static readonly Row[] roomRows = new Row[RowsShown]; static readonly Button[] roomHeads = new Button[7]; static readonly Image[] roomArrows = new Image[7]; static Button gamesItem, onlyKind, onlyPing, onlyLand, roomAgain, roomBack, passGo, passBack;
        static Field roomSearch; static ASmartText roomCount, roomNote, passHead, passNote; static Digits passDigits; static readonly List<Found> rooms = new(); static List<Found> roomsShown = new(); static bool roomsNew, listing, wasJoining; static float nextList, listSince, nextPings, moveNext; static int listTry, roomTop, moveWas;
        static Sort sortBy = Sort.Ping; static bool sortDown; static bool hideLocked, nearOnly; const int NearPing = 100; static string landOnly = "", codeSought = ""; static Found joinTo, passFor; static string joinKey = "";

        static readonly (string Text, float X, float Wide)[] Columns = { ("Room name", 40f, 330f), ("Host (Steam)", 370f, 240f), ("Characters", 610f, 150f), ("Days", 760f, 100f), ("Ping", 860f, 120f), ("Country", 980f, 220f), ("Room type", 1200f, 150f) };

        static Transform windowRoot;
        /// The mod's own layer for windows, above the game's menus.
        static Transform Windows()
        {
            if (windowRoot != null) return windowRoot; var root = new GameObject("ITDCoop windows"); UnityEngine.Object.DontDestroyOnLoad(root); var canvas = root.AddComponent(Il2CppType.Of<Canvas>()).Cast<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 29500;
            var scale = root.AddComponent(Il2CppType.Of<CanvasScaler>()).Cast<CanvasScaler>(); scale.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize; scale.referenceResolution = new Vector2(1920f, 1080f); scale.matchWidthOrHeight = 1f; root.AddComponent(Il2CppType.Of<GraphicRaycaster>()); return windowRoot = root.transform;
        }

        static void BuildBrowser()
        {
            var w = Window(Windows(), "ITDCoop rooms window", 1400f, 830f, out roomSheet); Ui.Words(w, 40f, 24f, 700f, 50f, 38, TextAnchor.MiddleLeft, Gold, "Find a game"); roomCount = Ui.Words(w, 960f, 24f, 400f, 50f, 24, TextAnchor.MiddleRight, Faint);
            roomSearch = FieldAt(w, "Search", 40f, 88f, 640f, 56f, "Room name, Steam name, or a 4 digit passcode", 24); roomSearch.Changed = Searched;
            onlyKind = Press(w, "Rooms filter", 696f, 88f, 190f, 56f, "", () => { hideLocked = !hideLocked; roomTop = 0; roomsNew = true; }, 22); onlyPing = Press(w, "Ping filter", 898f, 88f, 210f, 56f, "", () => { nearOnly = !nearOnly; roomTop = 0; roomsNew = true; }, 22);
            onlyLand = Press(w, "Country filter", 1120f, 88f, 240f, 56f, "", () => { var all = Lands(); landOnly = all.Count == 0 ? "" : landOnly.Length == 0 ? all[0] : all.IndexOf(landOnly) is var i && i >= 0 && i + 1 < all.Count ? all[i + 1] : ""; roomTop = 0; roomsNew = true; }, 22);
            for (int i = 0; i < Columns.Length; i++)
            {
                var by = (Sort)i; var (text, x, wide) = Columns[i]; var b = roomHeads[i] = Press(w, "Sort " + text, x, 160f, wide, 40f, text, () => { sortDown = sortBy == by && !sortDown; sortBy = by; roomTop = 0; roomsNew = true; }, 22);
                b.transform.Find("Line").gameObject.SetActive(false); b.targetGraphic = TextOf(b); Tint(b, Color.white, Gold); TextOf(b).alignment = TextAnchor.MiddleLeft; roomArrows[i] = Fill(Ui.Place(b.transform, "Arrow", wide - 34f, 15f, 16f, 10f), Gold, Arrow); roomArrows[i].type = Image.Type.Simple;
            }
            for (int i = 0; i < RowsShown; i++)
            {
                var r = roomRows[i] = new Row(); r.Box = Press(w, "Room " + i, 40f, 206f + i * RowHigh, 1310f, RowHigh - 4f, "", () => PickRoom(r.Room)); var t = r.Box.transform; float high = RowHigh - 4f;
                ASmartText Cell(int col, int size) => Ui.Words(t, Columns[col].X - 26f, 0f, Columns[col].Wide - 20f, high, size, TextAnchor.MiddleLeft, Paper);
                r.Name = Cell(0, 24); r.Host = Cell(1, 24); r.People = Cell(2, 24); r.Day = Cell(3, 24); r.Ping = Cell(4, 24); r.Land = Cell(5, 22); r.Kind = Cell(6, 22); float x = Columns[5].X - 26f;
                r.Flag = Fill(Ui.Place(t, "Flag", x, (high - 24f) / 2f, 34f, 24f), Color.white); r.Flag.type = Image.Type.Simple; r.Flag.preserveAspect = true; var mid = r.Flag.rectTransform; mid.pivot = new Vector2(0f, .5f); mid.anchoredPosition = new Vector2(x, -high / 2f); r.Land.transform.Cast<RectTransform>().anchoredPosition += new Vector2(44f, 0f);
                r.Lock = Fill(Ui.Place(t, "Lock", Columns[6].X - 26f, 11f, 20f, 25f), Gold, Lock); r.Lock.type = Image.Type.Simple;
            }
            roomBar = Ui.Place(w, "Bar", 1356f, 206f, 6f, 100f); Fill(roomBar, new Color(.91f, .64f, .23f, .7f)); roomNote = Ui.Words(w, 40f, 684f, 1320f, 56f, 22, TextAnchor.MiddleLeft, Faint);
            roomAgain = Press(w, "Refresh", 40f, 750f, 260f, 56f, "Refresh", () => { nextList = 0f; joinNote = ""; }); roomBack = Press(w, "Close", 1100f, 750f, 260f, 56f, "Back", Back);

            var p = Window(roomSheet, "ITDCoop password window", 560f, 340f, out passSheet); passHead = Ui.Words(p, 40f, 24f, 480f, 44f, 30, TextAnchor.MiddleLeft, Gold); passNote = Ui.Words(p, 40f, 70f, 480f, 34f, 22, TextAnchor.MiddleLeft, Faint); passDigits = DigitsAt(p, 118f, 124f);
            passDigits.Changed = DrawPass; passGo = Press(p, "Join room", 40f, 254f, 270f, 56f, "Join", GoPass); passBack = Press(p, "Password back", 326f, 254f, 194f, 56f, "Back", ClosePass); passSheet.gameObject.SetActive(false);
            for (int i = 0; i < 4; i++) Lead(passDigits.Box[i], passGo, passGo, i > 0 ? passDigits.Box[i - 1] : null, i < 3 ? passDigits.Box[i + 1] : null); Lead(passGo, passDigits.Box[0], passDigits.Box[0], null, passBack); Lead(passBack, passDigits.Box[0], passDigits.Box[0], passGo);
        }

        static bool BrowserUp => roomSheet != null && roomSheet.gameObject.activeSelf;

        static void OpenGames()
        {
            if (roomSheet == null) return; rooms.Clear(); roomsShown.Clear(); roomsNew = true; joinNote = ""; nextList = 0f; listing = wasJoining = false; roomTop = 0; joinTo = passFor = null; passSheet.gameObject.SetActive(false);
            roomSearch.Text = ""; codeSought = ""; Show(Page.Games); roomSheet.gameObject.SetActive(true); Mute(false); steam.WarmUp(); selectNext = roomSearch.Box;
        }

        static void CloseBrowser() { if (!BrowserUp) return; roomSheet.gameObject.SetActive(false); listTry++; listing = false; CloseWindow(); }

        /// Escape, B or the Back button: first the digits, then the joining, then the window.
        static void BrowserBack()
        {
            if (passSheet.gameObject.activeSelf) { ClosePass(); return; } if (role == Role.Guest) { Stop("You stopped joining."); return; }
            CloseBrowser(); Show(Page.Coop); selectNext = gamesItem;
        }

        // ---------- looking for games ----------

        static Found myRoom; // the room this PC was in: whoever drops out on a trip finds it here, although it is in nobody else's list

        static void KeepRoom() { if (joinTo == null || joinTo.Lobby != lobby) return; myRoom = joinTo; myRoom.Mine = true; }

        static string Code4(string s) { s = s.Trim(); return s.Length == 4 && s.All(c => c is >= '0' and <= '9') ? s : ""; }

        static void Searched() { roomTop = 0; roomsNew = true; string code = Code4(roomSearch.Text); if (code == codeSought) return; codeSought = code; rooms.RemoveAll(r => r.Kind == Room.Code); if (code.Length > 0) nextList = Math.Min(nextList, Time.realtimeSinceStartup + .3f); }

        /// First the open games, then the hidden one with these digits: Steam answers one question at a time.
        static void LookForRooms()
        {
            float now = Time.realtimeSinceStartup; if (listing && now - listSince > 15f) { listing = false; listTry++; nextList = now + 5f; } if (listing || now < nextList) return;
            listing = true; listSince = now; nextList = float.MaxValue; int mine = ++listTry; string code = codeSought;
            void Done(List<Found> all) { listing = false; rooms.Clear(); rooms.AddRange(all); if (myRoom != null && !all.Exists(r => r.Lobby == myRoom.Lobby)) rooms.Insert(0, myRoom); roomsNew = true; nextPings = 0f; nextList = code != codeSought ? 0f : rooms.Count == 0 ? Time.realtimeSinceStartup + 10f : float.MaxValue; } // the list only moves by itself while it is empty
            steam.List(Hello.Version, "open", "1", RoomsMost, some =>
            {
                if (mine != listTry) return; var all = some.Where(id => id != lobby).Select(id => ReadRoom(id, "")).Where(r => r.Kind is Room.Open or Room.Password).ToList(); if (code.Length == 0) { Done(all); return; }
                steam.List(Hello.Version, "code", CodeMark(code), 5, hidden => { if (mine != listTry) return; all.AddRange(hidden.Where(id => id != lobby).Select(id => ReadRoom(id, code)).Where(r => r.Kind == Room.Code)); Done(all); });
            });
        }

        /// Everything in here was written by a stranger's PC, so it is cut to what fits.
        static Found ReadRoom(ulong id, string by)
        {
            int Num(string key, int most) => int.TryParse(steam.Get(id, key), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? Math.Min(n, most) : 0; string name = RoomName(steam.Get(id, "name")), land = steam.Get(id, "land").ToUpperInvariant();
            if (land.Length != 2 || land.Any(c => c is < 'A' or > 'Z')) land = ""; int kind = Num("kind", 9); string host = CleanName(steam.Get(id, "host")); return new Found { Lobby = id, Name = name.Length > 0 ? name : "Shelter", Host = host.Length > 0 ? host : "?", Land = land, LandName = LandName(land), Place = steam.Get(id, "place"), People = Num("people", 99), Day = Num("day", 9999), Kind = kind is >= 1 and <= 3 ? (Room)kind : Room.Private, By = by };
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetGeoInfoEx(string land, int what, char* into, int room);
        static readonly Dictionary<string, string> landNames = new() { [""] = "" };

        /// Windows knows the names. The letters stay when it doesn't, or when the game's font can't write the name.
        static string LandName(string land)
        {
            if (landNames.TryGetValue(land, out var known)) return known; string name = land; const int FriendlyName = 8;
            try { var b = stackalloc char[100]; int n = GetGeoInfoEx(land, FriendlyName, b, 100); if (n > 1) { string s = new string(b, 0, n - 1); if (s.All(c => c < 0x250)) name = s; } } catch (EntryPointNotFoundException) { }
            return landNames[land] = name;
        }

        static List<string> Lands() => rooms.Where(r => r.Land.Length > 0).Select(r => r.Land).Distinct().OrderBy(LandName, StringComparer.OrdinalIgnoreCase).ToList();

        /// Steam needs some seconds after the start until it knows the way to a room.
        static void MeasurePings()
        {
            float now = Time.realtimeSinceStartup; if (now < nextPings || rooms.All(r => r.Ping >= 0 || r.Place.Length == 0)) return; nextPings = now + 1f;
            foreach (var r in rooms) if (r.Ping < 0 && r.Place.Length > 0) { r.Ping = steam.PingTo(r.Place); if (r.Ping >= 0) roomsNew = true; }
        }

        static bool Fits(Found r)
        {
            string search = roomSearch.Text.Trim(); if (r.Mine) return search.Length == 0 || r.By == Code4(search); if (r.Kind == Room.Code) return r.By == Code4(search); // hidden rooms only answer to their digits
            if (search.Length > 0 && r.Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0 && r.Host.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return !(hideLocked && r.Kind != Room.Open) && (!nearOnly || r.Ping is >= 0 and < NearPing) && (landOnly.Length == 0 || r.Land == landOnly);
        }

        static IEnumerable<Found> Sorted(IEnumerable<Found> all)
        {
            static int Ping(Found r) => r.Ping < 0 ? int.MaxValue : r.Ping; var c = StringComparer.OrdinalIgnoreCase;
            var o = sortBy switch
            {
                Sort.Name => sortDown ? all.OrderByDescending(r => r.Name, c) : all.OrderBy(r => r.Name, c), Sort.Host => sortDown ? all.OrderByDescending(r => r.Host, c) : all.OrderBy(r => r.Host, c), Sort.Kind => sortDown ? all.OrderByDescending(r => r.Kind) : all.OrderBy(r => r.Kind), Sort.People => sortDown ? all.OrderBy(r => r.People) : all.OrderByDescending(r => r.People), Sort.Day => sortDown ? all.OrderBy(r => r.Day) : all.OrderByDescending(r => r.Day),
                Sort.Land => (sortDown ? all.OrderByDescending(r => r.LandName, c) : all.OrderBy(r => r.LandName.Length == 0).ThenBy(r => r.LandName, c)), _ => sortDown ? all.OrderByDescending(r => r.Ping) : all.OrderBy(Ping)
            };
            return o.ThenBy(Ping).ThenBy(r => r.Lobby).ToList().OrderBy(r => !r.Mine); // the own last room stays on top
        }

        // ---------- every frame ----------

        static void GamesPage(HarmonyLib.Harmony h)
        {
            if (!BrowserUp) return; bool busy = role == Role.Guest, asks = passSheet.gameObject.activeSelf; var kb = Keyboard.current;
            if (wasJoining && !busy) { wasJoining = false; nextList = Time.realtimeSinceStartup + 1f; if (joinNote == WrongDigits[1..] && joinTo?.Kind == Room.Password) { OpenPass(joinTo, joinNote); joinNote = ""; } }
            if (!busy && SteamOn) { LookForRooms(); MeasurePings(); } if (asks) { TypeInto(); passDigits.Type(kb); } else TypeInto(busy ? null : roomSearch);
            if (!asks && !busy) MoveRows(kb); if (roomsNew) DrawRooms();
            string text = busy ? Status.Replace("Online co-op: ", "") : joinNote.Length > 0 ? joinNote : !SteamOn ? "Steam is not connected." : listing && rooms.Count == 0 ? "Looking for games." : roomsShown.Count > 0 ? "Pick a room to join. A game is only in the list while its host is in the shelter." : rooms.Count > 0 ? "No room fits your search." : codeSought.Length > 0 ? "No room with these digits right now. Hosts can only be found while they are in the shelter. The list looks again by itself." : "No open games right now. Hosts can only be found while they are in the shelter. The list looks again by itself.";
            if (text.Length > 0 && char.IsLower(text[0])) text = char.ToUpper(text[0]) + text[1..]; text = ITDShared.Tongue.T(text); if (roomNote.text != text) roomNote.text = text; var color = busy ? Gold : joinNote.Length > 0 ? Bad : Faint; if (roomNote.color != color) roomNote.color = color; Ui.Say(roomBack, busy ? "Stop" : "Back"); Ui.Say(roomAgain, listing ? "Looking" : "Refresh");
            if (joinTo != null && !busy && joinKey != null) { var to = joinTo; string key = to.Key = joinKey; joinKey = null; joinNote = ""; JoinLobby(h, to.Lobby, to.Name, key); wasJoining = role == Role.Guest; }
            var at = EventSystem.current?.currentSelectedGameObject; if (at == null || !at.activeInHierarchy) { if (Time.realtimeSinceStartup - pageAt > .3f && selectNext == null && Pushed(kb) != 0) selectNext = asks ? passGo : roomsShown.Count > 0 ? roomRows[0].Box : roomSearch.Box; }
        }

        static void PickRoom(Found r)
        {
            if (r == null || role == Role.Guest || passSheet.gameObject.activeSelf) return; if (r.Mine) { joinTo = r; joinKey = r.Key; return; } if (r.Kind == Room.Password) { OpenPass(r, "Type the 4 digits of this room."); return; } joinTo = r; joinKey = r.Kind == Room.Code ? r.By : "";
        }

        static void OpenPass(Found r, string note) { passFor = r; passHead.text = r.Name; passNote.text = ITDShared.Tongue.T(note); passNote.color = note == WrongDigits[1..] ? Bad : Faint; passDigits.Text = ""; passSheet.gameObject.SetActive(true); passSheet.SetAsLastSibling(); DrawPass(); selectNext = passDigits.Box[0]; }
        static void DrawPass() { passGo.interactable = passDigits.Full; if (passDigits.Full && !passDigits.Box.Any(Marked)) return; if (passDigits.Full && Keyboard.current is { } kb && kb.anyKey.wasPressedThisFrame && !kb[K.Enter].isPressed && !kb[K.NumpadEnter].isPressed && !kb[K.Space].isPressed) selectNext = passGo; }
        static void GoPass() { if (!passDigits.Full || passFor == null) return; joinTo = passFor; joinKey = passDigits.Text; ClosePass(); }
        static void ClosePass() { passSheet.gameObject.SetActive(false); var r = Array.Find(roomRows, x => x.Room != null && x.Room == passFor && x.Box.gameObject.activeSelf); selectNext = r?.Box ?? roomSearch.Box; }

        /// -1 up, 1 down: the arrows, the cross and the stick of a controller.
        static int Pushed(Keyboard kb)
        {
            int way = kb == null ? 0 : (kb[K.DownArrow].isPressed || typingIn == null && kb[K.S].isPressed ? 1 : 0) - (kb[K.UpArrow].isPressed || typingIn == null && kb[K.W].isPressed ? 1 : 0); if (way == 0 && Gamepad.current is { } pad) way = (pad.dpad.down.isPressed || pad.leftStick.down.isPressed ? 1 : 0) - (pad.dpad.up.isPressed || pad.leftStick.up.isPressed ? 1 : 0); return way;
        }

        /// The marked row stays in place at the edge of the list while the rooms move under it.
        static void MoveRows(Keyboard kb)
        {
            int more = Math.Max(0, roomsShown.Count - RowsShown), was = roomTop; float now = Time.realtimeSinceStartup; int way = Pushed(kb); bool step = way != 0 && (way != moveWas || now >= moveNext); if (step) moveNext = now + (way != moveWas ? .4f : .09f); moveWas = way;
            if (step && way > 0 && lastMarked == RowsShown - 1 && Marked(roomRows[^1].Box)) roomTop++; if (step && way < 0 && lastMarked == 0 && Marked(roomRows[0].Box)) roomTop--; lastMarked = Array.FindIndex(roomRows, r => Marked(r.Box));
            if (Mouse.current is { } m) { float turn = m.scroll.y.ReadValue(); if (turn != 0f) roomTop -= turn > 0f ? 2 : -2; } if (kb != null) { if (Down(kb, K.PageDown)) roomTop += RowsShown; if (Down(kb, K.PageUp)) roomTop -= RowsShown; if (Down(kb, K.F5)) nextList = 0f; }
            roomTop = Mathf.Clamp(roomTop, 0, more); if (roomTop != was) roomsNew = true;
        }
        static int lastMarked = -1;

        static void DrawRooms()
        {
            roomsNew = false; if (landOnly.Length > 0 && !rooms.Any(r => r.Land == landOnly)) landOnly = ""; roomsShown = Sorted(rooms.Where(Fits)).ToList(); int n = roomsShown.Count, more = Math.Max(0, n - RowsShown); roomTop = Mathf.Clamp(roomTop, 0, more);
            Ui.Say(onlyKind, "Hide locked"); Ui.Say(onlyPing, "Ping under " + NearPing); Ui.Say(onlyLand, landOnly.Length > 0 ? LandName(landOnly) : "All countries"); foreach (var (b, on) in new[] { (onlyKind, hideLocked), (onlyPing, nearOnly), (onlyLand, landOnly.Length > 0) }) TextOf(b).color = on ? Gold : Paper;
            roomCount.text = ITDShared.Tongue.T(n == 1 ? "1 game" : n + " games"); for (int i = 0; i < Columns.Length; i++) { bool on = i == (int)sortBy; roomArrows[i].gameObject.SetActive(on); roomArrows[i].transform.localRotation = Quaternion.Euler(0f, 0f, on && sortDown ? 180f : 0f); TextOf(roomHeads[i]).text = ITDShared.Tongue.T(Columns[i].Text); }
            for (int i = 0; i < RowsShown; i++)
            {
                var row = roomRows[i]; var r = row.Room = roomTop + i < n ? roomsShown[roomTop + i] : null; if (row.Box.gameObject.activeSelf != (r != null)) row.Box.gameObject.SetActive(r != null); if (r == null) continue;
                Fit(row.Name, r.Name, 24); Fit(row.Host, r.Host, 24); bool locked = r.Kind == Room.Password && !r.Mine; row.Lock.gameObject.SetActive(locked); row.Kind.text = ITDShared.Tongue.T(r.Mine ? "Your last" : r.Kind switch { Room.Password => "Password", Room.Code => "Passcode", _ => "Open" }); row.Kind.transform.Cast<RectTransform>().anchoredPosition = new Vector2(Columns[6].X - 26f + (locked ? 28f : 0f), 0f);
                var flag = Flags.Of(r.Land); row.Flag.gameObject.SetActive(flag != null); if (flag != null) row.Flag.sprite = flag; row.People.text = r.People > 0 ? r.People.ToString() : "?"; row.Day.text = r.Day > 0 ? r.Day.ToString() : "?"; Fit(row.Land, r.Land.Length > 0 ? r.LandName : "?", 22, 160f);
                row.Ping.text = r.Ping >= 0 ? r.Ping + " ms" : "?"; row.Ping.color = r.Ping < 0 ? Faint : r.Ping <= 80 ? Good : r.Ping <= 160 ? Gold : Bad;
            }
            roomBar.gameObject.SetActive(more > 0); if (more > 0) { float all = RowsShown * RowHigh - 4f, part = Mathf.Max(30f, all * RowsShown / n); roomBar.sizeDelta = new Vector2(6f, part); roomBar.anchoredPosition = new Vector2(1356f, -206f - (all - part) * roomTop / more); }
            int last = Math.Min(n, RowsShown) - 1; Button first = last >= 0 ? roomRows[0].Box : roomAgain, end = last >= 0 ? roomRows[last].Box : roomHeads[0]; Lead(roomSearch.Box, roomBack, first, null, onlyKind); Lead(onlyKind, roomBack, roomHeads[3], roomSearch.Box, onlyPing); Lead(onlyPing, roomBack, roomHeads[4], onlyKind, onlyLand); Lead(onlyLand, roomBack, roomHeads[4], onlyPing);
            for (int i = 0; i < Columns.Length; i++) Lead(roomHeads[i], i < 3 ? roomSearch.Box : i == 3 ? onlyKind : i == 4 ? onlyPing : onlyLand, first, i > 0 ? roomHeads[i - 1] : null, i + 1 < Columns.Length ? roomHeads[i + 1] : null);
            for (int i = 0; i <= last; i++) Lead(roomRows[i].Box, i > 0 ? roomRows[i - 1].Box : roomTop > 0 ? null : roomHeads[0], i < last ? roomRows[i + 1].Box : roomTop < more ? null : roomAgain); Lead(roomAgain, end, roomSearch.Box, null, roomBack); Lead(roomBack, end, roomSearch.Box, roomAgain);
        }
    }
}
