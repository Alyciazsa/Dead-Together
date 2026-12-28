using System;
using ITDShared;
using System.Collections.Generic;
using System.Net;
using System.Linq;
using System.Net.Sockets;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Il2CppInterop.Runtime;
using Il2CppDRS.Presentation.UI.Screens;
using ASmartText = Il2CppPikPok.UI.ASmartText;
using K = UnityEngine.InputSystem.Key;

namespace ITDCoop
{
    /// <summary>
    /// The co-op pages of the main menu. They are made of copies of the game's own menu items, so they look, sound and
    /// move like the rest of the menu.
    /// </summary>
    static unsafe partial class Online
    {
        enum Page { Main, Coop, Join, Games }

        static MainMenuScreen ui;               // the menu the pages below belong to
        static GameObject mainPage, coopPage, joinPage;
        static Button coopItem, hostItem, joinItem, inviteItem, optionItem, coopBack, joinBack, addressItem, portItem, connectItem;
        static readonly Button[] friendItems = new Button[3];
        static readonly ulong[] friendLobby = new ulong[3];
        static readonly string[] friendName = new string[3];
        static int friendsShown;
        static float nextFriends;
        static ASmartText coopHint, joinHint;
        static Page page;
        static Button selectNext;
        static bool uiShown, menuPatched;
        static float nextMenuLook, nextErase, pageAt;
        static bool hostPending;                // Host was picked: open the place for player 2 once the save is loaded
        static string address, port = "", joinNote = "";
        static readonly Dictionary<IntPtr, string> labels = new Dictionary<IntPtr, string>();

        /// True while the co-op pages tell the player what is going on, so the bar at the top is not needed.
        internal static bool MenuTells => uiShown && page != Page.Main;

        /// The trip waits for player 2 behind a loading screen. That message stays, or the game would look stuck.
        internal static bool HoldsGame => held != null;

        static void UpdateMenu(HarmonyLib.Harmony h)
        {
            if (!menuPatched)
            {
                menuPatched = true;
                h.Patch(Target(typeof(LoadGameScreen), nameof(LoadGameScreen.OnBackInputPressed)), null, Hook(nameof(LoadScreenBack)));
            }
            if (hostPending && role != Role.None) hostPending = false;
            if (hostPending)
            {
                FindGame();
                if (InShelter()) { hostPending = false; StartHost(h); return; }
            }

            float now = Time.realtimeSinceStartup;
            if (ui == null)
            {
                uiShown = false; CloseBrowser();
                if (now < nextMenuLook) return;
                nextMenuLook = now + 1f;
                ui = Find<MainMenuScreen>();
                if (ui == null) return;
                BuildMenu();
            }
            bool shown = ui.isActiveAndEnabled;
            if (shown && !uiShown && !hostPending && role == Role.None) Show(Page.Main);
            uiShown = shown;
            if (!shown) CloseBrowser(); if (!shown || mainPage == null) return;

            if (selectNext != null) { selectNext.Select(); selectNext = null; }
            if (page == Page.Main) return;
            if (page == Page.Join) JoinPage(h);
            var kb = Keyboard.current;
            if (page == Page.Games) { Do(GamesPart, () => GamesPage(h)); if (BackPressed(kb)) Back(); return; }
            if (kb != null && Down(kb, K.Escape)) Back();
        }

        static void BuildMenu()
        {
            try
            {
                labels.Clear();
                if (address == null) SetAddress(cfgAddress.Value);
                var panel = ui.m_continueGameButton.transform.parent;
                mainPage = panel.gameObject;
                var template = ui.m_newGameButton.gameObject;

                coopItem = Item(template, panel, "Co-op", () => Show(Page.Coop));
                coopItem.transform.SetSiblingIndex(0);

                coopPage = NewPage(panel, "ITDCoop page");
                hostItem = Item(template, coopPage.transform, "Host", PickSave);
                joinItem = Item(template, coopPage.transform, "Join", () => { joinNote = ""; Show(Page.Join); });
                gamesItem = Item(template, coopPage.transform, "Find a game", () => Do(GamesPart, OpenGames));
                inviteItem = Item(template, coopPage.transform, "Invite friend", InvitePressed);
                optionItem = Item(template, coopPage.transform, "Settings", Panel.Show);
                coopBack = Item(template, coopPage.transform, "Back", Back);
                coopHint = Hint(coopPage.transform);

                joinPage = NewPage(panel, "ITDCoop join page");
                for (int i = 0; i < friendItems.Length; i++)
                {
                    int n = i;
                    friendItems[i] = Item(template, joinPage.transform, "Friend " + i, () => friendAsked = n);
                    friendItems[i].gameObject.SetActive(false);
                }
                friendsShown = 0;
                addressItem = Item(template, joinPage.transform, "IP", () => { });
                portItem = Item(template, joinPage.transform, "Port", () => { });
                connectItem = Item(template, joinPage.transform, "Connect", ConnectPressed);
                joinBack = Item(template, joinPage.transform, "Back", Back);
                joinHint = Hint(joinPage.transform);
                Link(addressItem, portItem, connectItem, joinBack);
                BuildLines(); BuildAbout();
                BuildTags(); Do(ChatPart, BuildChat); Do(GamesPart, BuildWindows);
                Show(Page.Main);
            }
            catch (Exception e) { CoopMod.Log.Error("The co-op menu could not be made. The keys still work. " + e); mainPage = null; }
        }

        static GameObject NewPage(Transform like, string name)
        {
            var go = new GameObject(name);
            var r = go.AddComponent(Il2CppType.Of<RectTransform>()).Cast<RectTransform>();
            var from = like.Cast<RectTransform>();
            r.SetParent(from.parent, false);
            r.SetSiblingIndex(from.GetSiblingIndex() + 1);
            r.anchorMin = from.anchorMin; r.anchorMax = from.anchorMax; r.pivot = from.pivot;
            r.sizeDelta = from.sizeDelta; r.anchoredPosition = from.anchoredPosition; r.localScale = from.localScale;
            var a = like.GetComponent(Il2CppType.Of<VerticalLayoutGroup>()).Cast<VerticalLayoutGroup>();
            var b = go.AddComponent(Il2CppType.Of<VerticalLayoutGroup>()).Cast<VerticalLayoutGroup>();
            b.spacing = a.spacing; b.padding = a.padding; b.childAlignment = a.childAlignment;
            b.childControlWidth = a.childControlWidth; b.childControlHeight = a.childControlHeight;
            b.childForceExpandWidth = a.childForceExpandWidth; b.childForceExpandHeight = a.childForceExpandHeight;
            b.childScaleWidth = a.childScaleWidth; b.childScaleHeight = a.childScaleHeight;
            go.SetActive(false);
            return go;
        }

        /// A copy of one of the game's menu items with another text and another action.
        static Button Item(GameObject template, Transform parent, string label, Action click)
        {
            var go = UnityEngine.Object.Instantiate(template.Cast<UnityEngine.Object>(), parent, false).Cast<GameObject>();
            go.name = "ITDCoop " + label;
            go.SetActive(true);
            foreach (var t in go.GetComponentsInChildren(Il2CppType.Of<MonoBehaviour>(), true))
                if (t.GetIl2CppType().Name.StartsWith("Localise", StringComparison.Ordinal)) UnityEngine.Object.DestroyImmediate(t); // it would put the old text back
            var b = go.GetComponent(Il2CppType.Of<Button>()).Cast<Button>();
            b.onClick = new Button.ButtonClickedEvent();
            b.onClick.AddListener(click);
            SetLabel(b, label);
            return b;
        }

        static void SetLabel(Button b, string text)
        {
            string en = text; text = ITDShared.Tongue.T(text);
            if (labels.TryGetValue(b.Pointer, out var old) && old == text) return; foreach (var x in b.GetComponentsInChildren(Il2CppType.Of<ASmartText>(), true)) { Ui.Later(x.Cast<ASmartText>(), () => SetLabel(b, en)); break; }
            labels[b.Pointer] = text;
            foreach (var t in b.GetComponentsInChildren(Il2CppType.Of<ASmartText>(), true)) t.Cast<ASmartText>().text = text;
        }

        /// Small text under the items, a copy of the line under the game's logo.
        static ASmartText Hint(Transform parent)
        {
            var like = ui.transform.Find("LogoPanel/Logo/Heading");
            var go = UnityEngine.Object.Instantiate(like.gameObject.Cast<UnityEngine.Object>(), parent, false).Cast<GameObject>();
            go.name = "ITDCoop Hint";
            foreach (var c in go.GetComponents(Il2CppType.Of<MonoBehaviour>()))
                if (c.TryCast<ASmartText>() == null) UnityEngine.Object.DestroyImmediate(c);
            go.SetActive(true);
            var r = go.transform.Cast<RectTransform>();
            r.sizeDelta = new Vector2(640f, 130f);
            var t = go.GetComponent(Il2CppType.Of<ASmartText>()).Cast<ASmartText>();
            t.alignment = TextAnchor.UpperCenter;
            t.horizontalOverflow = Il2CppPikPok.UI.HorizontalWrapMode.Wrap;
            t.verticalOverflow = UnityEngine.VerticalWrapMode.Overflow;
            return t;
        }

        static void Link(params Button[] items)
        {
            for (int i = 0; i < items.Length; i++)
                items[i].navigation = new Navigation
                {
                    mode = Navigation.Mode.Explicit,
                    selectOnUp = items[(i + items.Length - 1) % items.Length],
                    selectOnDown = items[(i + 1) % items.Length]
                };
        }

        static void Show(Page p)
        {
            if (mainPage == null) return;
            page = p;
            pageAt = Time.realtimeSinceStartup;
            mainPage.SetActive(p == Page.Main);
            coopPage.SetActive(p is Page.Coop or Page.Games); // the list of games lies over it
            joinPage.SetActive(p == Page.Join);
            if (p == Page.Main)
            {
                // Up from the first item of the game's own menu leads to Co-op.
                foreach (var s in new[] { ui.m_continueGameButton, ui.m_newGameButton })
                {
                    if (s == null || !s.gameObject.activeSelf) continue;
                    var n = s.navigation; n.selectOnUp = coopItem; s.navigation = n;
                    coopItem.navigation = new Navigation { mode = Navigation.Mode.Explicit, selectOnDown = s };
                    break;
                }
            }
            else if (p == Page.Coop)
            {
                bool on = SteamOn;
                inviteItem.gameObject.SetActive(on); gamesItem.gameObject.SetActive(on);
                if (on) Link(hostItem, joinItem, gamesItem, inviteItem, optionItem, coopBack); else Link(hostItem, joinItem, optionItem, coopBack);
                coopHint.text = ITDShared.Tongue.T("Host loads one of your saves and keeps a place open for player 2. Join connects to the host's PC.");
                selectNext = hostItem;
            }
            else if (p == Page.Games) { }
            else
            {
                nextFriends = 0f; friendAsked = -1;
                LookForFriends();
                selectNext = friendsShown > 0 ? friendItems[0] : address.Length > 0 ? connectItem : addressItem;
            }
        }

        static void Back()
        {
            if (page == Page.Join)
            {
                if (role == Role.Guest) Stop("You stopped joining.");
                Show(Page.Coop);
                selectNext = joinItem;
            }
            else if (page == Page.Games) BrowserBack();
            else if (page == Page.Coop) { Show(Page.Main); selectNext = coopItem; }
        }

        /// The lobby opens right here, so a friend can come in while the save still has to be loaded.
        static void InvitePressed()
        {
            if (guard) { coopHint.text = ITDShared.Tongue.T("One moment, the host's game is still being closed."); return; }
            if (!SteamOn) { coopHint.text = ITDShared.Tongue.T("Steam is not connected."); return; }
            coopHint.text = ITDShared.Tongue.T(steam.Overlay
                ? "Pick your friend in Steam's window. Then pick Host and load your save. Your friend waits until you are in the shelter."
                : "Steam's overlay is off, so its invite window can't open. Friends can still pick you in Co-op, Join.");
            Invite();
        }

        static int friendAsked = -1;

        /// Friends who are hosting right now.
        static void LookForFriends()
        {
            if (Time.realtimeSinceStartup < nextFriends) return;
            nextFriends = Time.realtimeSinceStartup + 2f;
            int n = 0;
            if (SteamOn)
                foreach (var (friend, where) in steam.Friends())
                {
                    if (where == 0 || where == lobby || n == friendItems.Length) continue;
                    friendLobby[n] = where;
                    friendName[n] = CleanName(steam.NameOf(friend));
                    SetLabel(friendItems[n], "Join " + friendName[n]);
                    n++;
                }
            if (n == friendsShown) return;
            friendsShown = n;
            var items = new System.Collections.Generic.List<Button>();
            for (int i = 0; i < friendItems.Length; i++)
            {
                friendItems[i].gameObject.SetActive(i < n);
                if (i < n) items.Add(friendItems[i]);
            }
            items.AddRange(new[] { addressItem, portItem, connectItem, joinBack });
            Link(items.ToArray());
            var now = EventSystem.current?.currentSelectedGameObject;
            if (now == null || !now.activeInHierarchy) selectNext = items[0];
        }

        static void PickSave()
        {
            if (guard) { coopHint.text = ITDShared.Tongue.T("One moment, the host's game is still being closed."); return; }
            if (CoopMod.SharedScreenOn) { coopHint.text = ITDShared.Tongue.T("Turn shared-screen co-op off first."); return; }
            if (!ui.m_loadSaveSlotsButton.gameObject.activeSelf) { coopHint.text = ITDShared.Tongue.T("You have no save yet. Start a new game first."); return; }
            hostPending = true;
            ui.OnLoadGamePressed();
        }

        /// The player left the list of saves without picking one.
        static void LoadScreenBack() => hostPending = false;

        // ---------- typing the address ----------

        static void JoinPage(HarmonyLib.Harmony h)
        {
            bool busy = role == Role.Guest;
            var picked = EventSystem.current?.currentSelectedGameObject;
            bool onPort = picked?.Pointer == portItem.gameObject.Pointer;
            if (!busy) { LookForFriends(); TypeAddress(onPort); }
            if (connectAsked) // Enter on a friend's name joins that friend
                for (int i = 0; i < friendsShown; i++)
                    if (picked?.Pointer == friendItems[i].gameObject.Pointer) { connectAsked = false; friendAsked = i; }
            string caret = !busy && Time.realtimeSinceStartup % 1f < 0.5f ? "|" : "";
            SetLabel(addressItem, "IP " + address + (onPort ? "" : caret));
            SetLabel(portItem, "Port " + port + (onPort ? caret : ""));
            SetLabel(connectItem, busy ? "Connecting" : "Connect");
            string text = busy ? Status : joinNote.Length > 0 ? joinNote : friendsShown > 0
                ? "Pick a friend who is hosting, or type the host's IP address. Ctrl+V pastes it."
                : "Friends on Steam who are hosting show up here. Or type the host's IP address, for example 192.168.1.20. Ctrl+V pastes it.";
            text = ITDShared.Tongue.T(text); if (joinHint.text != text) joinHint.text = text;
            if (connectAsked) { connectAsked = false; if (!busy) Connect(h); }
            if (friendAsked >= 0)
            {
                int n = friendAsked; friendAsked = -1;
                if (!busy && n < friendsShown) JoinLobby(h, friendLobby[n], friendName[n]);
            }
        }

        static bool connectAsked;
        static void ConnectPressed() => connectAsked = true;

        static void Connect(HarmonyLib.Harmony h)
        {
            string a = address + ":" + port;
            if (!SplitAddress(a, out _, out _))
            {
                bool badPort = SplitAddress(address + ":1", out _, out _);
                joinNote = badPort ? "The port is a number from 1 to 65535." : "That is not a full IP address. It looks like 192.168.1.20.";
                selectNext = badPort ? portItem : addressItem;
                return;
            }
            if (cfgAddress.Value != a) { cfgAddress.Value = a; settings.SaveToFile(false); }
            joinNote = "";
            StartJoin(h);
        }

        static void SetAddress(string text)
        {
            text = text.Trim();
            int colon = text.LastIndexOf(':');
            address = colon < 0 ? text : text[..colon];
            port = colon < 0 ? cfgPort.Value.ToString() : text[(colon + 1)..];
        }

        /// Reads the keys by their place on the keyboard, so it works with every keyboard language.
        static void TypeAddress(bool onPort)
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            ref string field = ref (onPort ? ref port : ref address);
            string add = "";
            if (kb[K.LeftCtrl].isPressed || kb[K.RightCtrl].isPressed)
            {
                if (Down(kb, K.V)) foreach (char c in GUIUtility.systemCopyBuffer ?? "") if (c < 128 && char.IsLetterOrDigit(c) || c is '.' or ':' or '-') add += c;
                if (add.Contains(':')) { SetAddress(add.Length > 60 ? add[..60] : add); joinNote = ""; return; }
            }
            else
            {
                for (int i = 0; i <= 9; i++)
                    if (Down(kb, i == 0 ? K.Digit0 : K.Digit1 + (i - 1)) || Down(kb, K.Numpad0 + i)) add += (char)('0' + i);
                if (Down(kb, K.Period) || Down(kb, K.NumpadPeriod)) add += '.';
            }
            if (onPort) add = new string(add.Where(char.IsDigit).ToArray());
            if (add.Length > 0 && field.Length + add.Length <= (onPort ? 5 : 60)) { field += add; joinNote = ""; }

            bool erase = Down(kb, K.Backspace);
            float now = Time.realtimeSinceStartup;
            if (field.Length > 0 && (erase || kb[K.Backspace].isPressed && now >= nextErase))
            {
                nextErase = now + (erase ? 0.4f : 0.05f);
                field = field[..^1];
                joinNote = "";
            }
            if (now > pageAt + 0.3f && (Down(kb, K.Enter) || Down(kb, K.NumpadEnter))) ConnectPressed();
        }

        static bool Down(Keyboard kb, K key)
        {
            return kb[key].wasPressedThisFrame;
        }

        static bool SplitAddress(string text, out string host, out int port)
        {
            host = text.Trim(); port = cfgPort.Value;
            int colon = host.LastIndexOf(':');
            if (colon >= 0)
            {
                if (!int.TryParse(host.Substring(colon + 1), out port)) return false;
                host = host.Substring(0, colon);
            }
            if (host.Length == 0 || port < 1 || port > 65535) return false;
            // "192.168.1" is a valid short form for the system, but not what the player meant.
            foreach (char c in host) if (!char.IsDigit(c) && c != '.') return true;
            return host.Split('.').Length == 4 && IPAddress.TryParse(host, out _);
        }

        /// This PC's address in the home network, to tell player 2. Nothing is sent.
        static string MyAddress()
        {
            try
            {
                using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Connect("192.0.2.1", 9);
                return $"{((IPEndPoint)s.LocalEndPoint).Address}:{cfgPort.Value}";
            }
            catch (SocketException) { return $"port {cfgPort.Value}"; }
        }

        // ---------- short messages at the top of the screen ----------

        static GameObject lineRoot;
        static readonly ASmartText[] lineText = new ASmartText[2];
        static readonly RectTransform[] lineBox = new RectTransform[2];

        /// Two lines in the game's own lettering. They live outside the menu, so they stay when a level loads.
        static void BuildLines()
        {
            if (lineRoot != null) return;
            var root = new GameObject("ITDCoop messages");
            UnityEngine.Object.DontDestroyOnLoad(root);
            var canvas = root.AddComponent(Il2CppType.Of<Canvas>()).Cast<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 30000;
            var scale = root.AddComponent(Il2CppType.Of<CanvasScaler>()).Cast<CanvasScaler>();
            scale.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scale.referenceResolution = new Vector2(1920f, 1080f);
            scale.matchWidthOrHeight = 1f;
            for (int i = 0; i < 2; i++)
            {
                var box = new GameObject("Line");
                var r = box.AddComponent(Il2CppType.Of<RectTransform>()).Cast<RectTransform>();
                r.SetParent(root.transform, false);
                r.anchorMin = r.anchorMax = r.pivot = new Vector2(0.5f, 1f);
                r.anchoredPosition = new Vector2(0f, -24f - 54f * i);
                var back = box.AddComponent(Il2CppType.Of<Image>()).Cast<Image>();
                back.color = new Color(0.1f, 0.09f, 0.1f, 0.8f);
                back.raycastTarget = false;
                var t = Hint(r);
                t.raycastTarget = false;
                t.alignment = TextAnchor.MiddleCenter;
                t.horizontalOverflow = Il2CppPikPok.UI.HorizontalWrapMode.Overflow;
                var tr = t.transform.Cast<RectTransform>();
                tr.anchorMin = Vector2.zero; tr.anchorMax = Vector2.one; tr.pivot = new Vector2(0.5f, 0.5f);
                tr.sizeDelta = Vector2.zero; tr.anchoredPosition = Vector2.zero;
                box.SetActive(false);
                lineText[i] = t; lineBox[i] = r;
            }
            lineRoot = root;
        }

        static GameObject blackRoot;

        /// A black picture behind everything the game shows while player 2's world is changed.
        internal static void UpdateBlack()
        {
            BackToMenu(); bool on = NothingToSee;
            if (blackRoot == null)
            {
                if (!on) return;
                var root = new GameObject("ITDCoop black");
                UnityEngine.Object.DontDestroyOnLoad(root);
                var canvas = root.AddComponent(Il2CppType.Of<Canvas>()).Cast<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = -32000;
                var box = new GameObject("Black");
                var r = box.AddComponent(Il2CppType.Of<RectTransform>()).Cast<RectTransform>();
                r.SetParent(root.transform, false);
                r.anchorMin = Vector2.zero; r.anchorMax = Vector2.one; r.sizeDelta = Vector2.zero;
                var picture = box.AddComponent(Il2CppType.Of<Image>()).Cast<Image>();
                picture.color = Color.black;
                picture.raycastTarget = false;
                blackRoot = root;
            }
            if (blackRoot.activeSelf != on) blackRoot.SetActive(on);
            if (on) blackRoot.GetComponent(Il2CppType.Of<Canvas>()).Cast<Canvas>().sortingOrder = toMenu ? 28500 : -32000; // on the way back to the menu nothing of the place is shown
        }

        /// False when the lines can't be drawn this way (before the main menu was there).
        internal static bool ShowLines(string first, string second)
        {
            if (lineRoot == null) return false;
            for (int i = 0; i < 2; i++)
            {
                string text = i == 0 ? first : second;
                if (lineText[i] == null) return false;
                var go = lineBox[i].gameObject;
                bool on = !string.IsNullOrEmpty(text);
                if (go.activeSelf != on) go.SetActive(on);
                if (!on || lineText[i].text == text) continue;
                lineText[i].text = text;
                lineBox[i].sizeDelta = new Vector2(Mathf.Min(lineText[i].preferredWidth + 56f, 1800f), 46f);
            }
            return true;
        }
    }
}
