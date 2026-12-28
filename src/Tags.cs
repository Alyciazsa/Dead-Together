// Who plays whom: a turning pin above the survivors the two players control, and at the bottom left, on the game's own
// survivor card, the players' names and the other player's health.
using System;
using System.Linq;
using System.Text;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Presentation.Camera;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Presentation.UI.Screens;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppPikPok.UI;
using ITDCoop.Net;
using UnityEngine;
using UnityEngine.UI;

namespace ITDCoop
{
    static unsafe partial class Online
    {
        const float HeadHeight = 2.0f, PinWidth = 18f, PinHeight = 30f, BarWidth = 150f, FaceWidth = 140f, FaceHeight = 84f, FaceScale = FaceHeight / 110f;
        const int PinFrames = 12;
        static readonly Color HostColor = new(0.42f, 0.86f, 0.32f), GuestColor = new(0.32f, 0.7f, 1f), DarkBack = new(0.1f, 0.09f, 0.1f, 0.72f);

        static Canvas tagCanvas;
        static readonly RectTransform[] pins = new RectTransform[2];        // host, player 2
        static readonly Image[] pinImages = new Image[2];
        static readonly Sprite[] pinSprites = new Sprite[2 * PinFrames];
        static RectTransform myLabel, card, cardBack, cardFill;             // the name on the game's card, the other player's card
        static Image cardFillImage;
        static CanvasGroup myFade, cardFade;
        static ASmartText myText, cardText, cardCount;
        static string myName, theirName = "";
        static ShelterHud shelterHud;
        static ScavengeHudScreen tripHud;
        static RectTransform hudName;                                       // the survivor's name on the game's card
        static float hudSearch;
        static RectTransform face;                                          // the picture of the other player's survivor on their card
        static SpriteAsyncImage faceImage;
        static SerializableGuid faceOf;

        static void BuildTags()
        {
            if (tagCanvas != null) return;
            var root = new GameObject("ITDCoop players");
            UnityEngine.Object.DontDestroyOnLoad(root);
            var canvas = root.AddComponent(Il2CppType.Of<Canvas>()).Cast<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 29000; // on the game's survivor card. Everything here hides while a window is open
            var scale = root.AddComponent(Il2CppType.Of<CanvasScaler>()).Cast<CanvasScaler>();
            scale.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scale.referenceResolution = new Vector2(1920f, 1080f);
            scale.matchWidthOrHeight = 1f;
            for (int i = 0; i < 2; i++)
            {
                for (int f = 0; f < PinFrames; f++) pinSprites[i * PinFrames + f] = DrawPin(i == 0 ? HostColor : GuestColor, f * Mathf.PI / 3f / PinFrames);
                pins[i] = Box(root.transform, Color.white, out pinImages[i]);
                pins[i].pivot = new Vector2(0.5f, 0f);
                pins[i].sizeDelta = new Vector2(PinWidth, PinHeight);
            }
            BuildPrompt(root.transform);
            myLabel = Box(root.transform, Color.clear, out _);
            myLabel.pivot = Vector2.zero;
            myLabel.sizeDelta = new Vector2(300f, 30f);
            myText = Label(myLabel);
            myFade = Fade(myLabel);
            card = Box(root.transform, DarkBack, out _);
            card.pivot = Vector2.zero;
            cardText = Label(card); cardCount = Label(card);
            cardFade = Fade(card);
            cardBack = Box(card, new Color(0f, 0f, 0f, 0.7f), out _);
            cardBack.pivot = Vector2.zero;
            cardBack.anchoredPosition = new Vector2(10f, 8f);
            cardBack.sizeDelta = new Vector2(BarWidth, 11f);
            cardFill = Box(cardBack, Color.white, out cardFillImage);
            cardFill.gameObject.SetActive(true);
            BuildVotes(root.transform);
            tagCanvas = canvas;
        }

        static RectTransform Box(Transform parent, Color color, out Image image)
        {
            var go = new GameObject("Box");
            var r = go.AddComponent(Il2CppType.Of<RectTransform>()).Cast<RectTransform>();
            r.SetParent(parent, false);
            r.anchorMin = r.anchorMax = Vector2.zero;
            image = go.AddComponent(Il2CppType.Of<Image>()).Cast<Image>();
            image.color = color;
            image.raycastTarget = false;
            go.SetActive(false);
            return r;
        }

        static CanvasGroup Fade(RectTransform r)
        {
            var g = r.gameObject.AddComponent(Il2CppType.Of<CanvasGroup>()).Cast<CanvasGroup>();
            g.blocksRaycasts = g.interactable = false;
            return g;
        }

        static ASmartText Label(RectTransform parent)
        {
            var t = Hint(parent);
            t.raycastTarget = false;
            t.alignment = TextAnchor.MiddleLeft;
            t.horizontalOverflow = Il2CppPikPok.UI.HorizontalWrapMode.Overflow;
            t.fontSize = 24;
            var r = t.transform.Cast<RectTransform>();
            r.anchorMin = r.anchorMax = new Vector2(0f, 1f); r.pivot = new Vector2(0f, 1f);
            r.sizeDelta = new Vector2(300f, 30f); r.anchoredPosition = Vector2.zero;
            return t;
        }

        /// One picture of a six-sided crystal, turned by the given angle. Twelve of them make it spin.
        static Sprite DrawPin(Color color, float turn)
        {
            const int W = 48, H = 80;
            var px = new Il2CppStructArray<Color32>(W * H);
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    float up = (y + 0.5f) / H * 2f - 1f, half = (1f - Mathf.Abs(up)) * (W / 2f - 1f), across = x + 0.5f - W / 2f;
                    float cover = Mathf.Clamp01((half - Mathf.Abs(across)) * 0.85f + 0.5f);
                    if (cover <= 0f || half <= 0f) continue; // stays clear
                    float at = Mathf.Asin(Mathf.Clamp(across / half, -1f, 1f)) - turn, step = Mathf.PI / 3f;
                    float side = (Mathf.Floor(at / step) + 0.5f) * step + turn; // where this side of the crystal looks to
                    float light = 0.62f + 0.38f * Mathf.Cos(side + 0.6f) + (up > 0f ? 0.16f : -0.14f);
                    float edge = Mathf.Abs(at / step - Mathf.Round(at / step)) * step * half; // a thin bright line where two sides meet
                    if (edge < 0.9f) light += 0.18f;
                    var c = Color.Lerp(color * light, Color.white, Mathf.Clamp01(light - 1f));
                    c.a = cover * 0.95f;
                    px[y * W + x] = c;
                }
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, true) { hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear }; // drawn smaller than it is
            tex.SetPixels32(px);
            tex.Apply(true, false);
            var s = Sprite.Create(tex, new Rect(0f, 0f, W, H), new Vector2(0.5f, 0.5f));
            s.hideFlags = HideFlags.HideAndDontSave;
            return s;
        }

        /// After the camera moved. Hidden while a window is open and while loading. A player who only watches has no pin.
        static float otherCardSince;
        /// After a newcomer the game's card at the bottom shows them, though player 2 still plays the own survivor.
        static void OwnCard()
        {
            if (role != Role.Guest || !worldLive || watching || shelterHud == null || !shelterHud.isActiveAndEnabled || guestSurvivor.IsEmpty() || Same(shelterHud.m_displayedSurvivor, guestSurvivor)
                || Pcm.m_selectedCharacterIndex != Pcm.GetCharacterIndexForSurvivorGuid(guestSurvivor)) { otherCardSince = 0f; return; }
            if (otherCardSince == 0f) { otherCardSince = Time.unscaledTime; return; }
            if (Time.unscaledTime - otherCardSince < .4f) return;
            otherCardSince = 0f; shelterHud.Refresh(guestSurvivor); CoopMod.Log.Msg("The card at the bottom showed somebody else, now it is the own survivor again.");
        }

        internal static void UpdateTags()
        {
            if (tagCanvas == null) return;
            CharacterRoot me = null, other = null; Camera cam = null;
            string state = null;
            if (Active && worldLive && !loading && !moving && game != null) state = Il2CppPikPok.TreeFlowManager.FlowManager.Instance?.ActiveState?.name;
            bool on = state is "ShelterHud" or "ScavengeHud" && (cam = GameCameraRig.Instance?.m_camera) != null;
            if (on)
            {
                if (!watching) me = Mine;
                other = puppet;
                if (other == null && role == Role.Guest && !trip && !hostWho.IsEmpty()) other = RootOf(hostWho); // at work: the game's own AI moves it
            }
            if (on && state == "ShelterHud") OwnCard();
            int host = role == Role.Host ? 0 : 1;
            ShowPin(host, me, cam);
            ShowPin(1 - host, other, cam);
            ShowCards(on, me, other, host);
            ShowPrompt(on);
        }

        static bool Alive(CharacterRoot r) => r != null && !r.m_isDisposed && r.m_model != null && r.m_characterTransform != null && !r.m_model.IsDead;

        static void ShowPin(int i, CharacterRoot who, Camera cam)
        {
            Vector3 head = default;
            bool on = Alive(who) && (head = cam.WorldToScreenPoint(who.m_characterTransform.position + Vector3.up * HeadHeight)).z > 0f;
            if (pins[i].gameObject.activeSelf != on) pins[i].gameObject.SetActive(on);
            if (!on) return;
            float unit = 1f / tagCanvas.scaleFactor;
            head.y = Math.Max(head.y, BubbleTop(who) + 4f / unit);
            pins[i].anchoredPosition = new Vector2(head.x * unit, head.y * unit + 3f * Mathf.Sin(Time.unscaledTime * 2.2f));
            pinImages[i].sprite = pinSprites[i * PinFrames + (int)(Time.unscaledTime * 10f) % PinFrames];
        }

        /// The names stand on the game's own card at the bottom left. The other player is next to their survivor's picture in the
        /// shelter, above the card on a trip, and has a health bar as long as both are at the same place.
        static void ShowCards(bool on, CharacterRoot me, CharacterRoot other, int host)
        {
            RectTransform name = on ? HudName() : null;
            // A player who watches sees the other one's survivor on the big card, so the name there is the other player's.
            bool mine = me != null;
            // Right after the own survivor died the card still shows them.
            var shown = trip ? Pcm?.m_selectedCharacterRootCache : null;
            bool own = mine || shown != null && !shown.m_isDisposed && !IsPuppet(shown);
            string big = name == null ? null : own ? NameFor(true) : other != null && looking.IsEmpty() ? NameFor(false) : null; // a free survivor is nobody's
            Show(myLabel, big != null);
            if (big != null)
            {
                Write(myText, big, own == (host == 0) ? HostColor : GuestColor);
                Place(myLabel, name, 0f, -4f);
                myFade.alpha = AlphaOf(name);
            }

            RectTransform by = null; bool beside = false;
            if (name != null && mine)
            {
                if (trip) by = name;
                else if (other != null) { by = RowOf(puppet != null ? puppetId : hostWho); beside = by != null; if (beside && ScrolledOut(by)) by = null; }
            }
            Show(card, by != null);
            if (by == null) return;
            bool same = Alive(other);
            Write(cardText, NameFor(false), host == 0 ? GuestColor : HostColor);
            // In the shelter the game shows the picture itself.
            bool pictured = trip && ShowFace(puppet != null ? puppetId : theirWho);
            Show(face ?? card, pictured || face == null);
            float left = pictured ? FaceWidth : 0f, high = pictured ? FaceHeight : same ? 56f : 36f, more = same ? (high - 56f) / 2f : 0f;
            cardText.transform.Cast<RectTransform>().anchoredPosition = new Vector2(left + 10f, same ? -3f - more : 13f - high / 2f);
            cardBack.anchoredPosition = new Vector2(left + 10f, 8f + more);
            // Down: the temporary health that is left, as a number behind the name.
            bool counts = theirFall is { Full: > 0f }; Show(cardCount.transform.Cast<RectTransform>(), counts); float count = 0f;
            if (counts) { Write(cardCount, Mathf.CeilToInt(theirFall.Left).ToString(), Bleeds); count = cardCount.preferredWidth + 12f; cardCount.transform.Cast<RectTransform>().anchoredPosition = cardText.transform.Cast<RectTransform>().anchoredPosition + new Vector2(cardText.preferredWidth + 12f, 0f); }
            card.sizeDelta = new Vector2(left + Mathf.Max(same ? BarWidth : 0f, cardText.preferredWidth + count) + 20f, high);
            if (beside) Place(card, by, by.rect.width + 8f, -56f); else Place(card, by, -10f - left, 40f);
            cardFade.alpha = AlphaOf(by);
            Show(cardBack, same);
            if (!same) return;
            var h = other.m_model.m_health;
            float now = role == Role.Guest && !trip && remoteKnown ? remote.Health : h.Value; // in the shelter only the host's game keeps the health
            float part = h.MaxValue > 0f ? Mathf.Clamp01(now / h.MaxValue) : 0f; if (theirFall is { Full: > 0f } down) part = Mathf.Clamp01(down.Left / down.Full); // down: what is left of the temporary health, in red
            cardFill.anchorMin = Vector2.zero; cardFill.anchorMax = new Vector2(part, 1f);
            cardFill.offsetMin = new Vector2(1.5f, 1.5f); cardFill.offsetMax = new Vector2(-1.5f, -1.5f);
            cardFillImage.color = theirFall != null ? new Color(0.72f, 0.1f, 0.1f) : part > 0.5f ? new Color(0.78f, 0.88f, 0.2f) : part > 0.25f ? new Color(0.9f, 0.62f, 0.2f) : new Color(0.85f, 0.22f, 0.18f);
        }

        /// With many survivors the list scrolls: a row outside of its window is not shown, so the name next to it must not be either.
        static bool ScrolledOut(RectTransform row)
        {
            var view = row.GetComponentInParent(Il2CppType.Of<RectMask2D>())?.TryCast<RectMask2D>()?.rectTransform ?? row.GetComponentInParent(Il2CppType.Of<ScrollRect>())?.TryCast<ScrollRect>()?.viewport;
            return view != null && !view.rect.Contains(view.InverseTransformPoint(row.TransformPoint(row.rect.center)));
        }

        static readonly Color Bleeds = new Color(1f, .42f, .36f);

        /// A small copy of the picture on the game's own card, with the other survivor in it.
        static bool ShowFace(SerializableGuid who)
        {
            if (who.IsEmpty()) return false;
            try
            {
                if (face == null)
                {
                    var big = tripHud?.m_statusUI?.m_nameAndPortraitUi?.m_portraitAsync;
                    var around = big?.transform.parent?.GetComponent(Il2CppType.Of<Image>())?.TryCast<Image>();
                    if (around == null) return false;
                    var box = Box(card, around.color, out var shape);
                    shape.sprite = around.sprite; shape.type = around.type; shape.material = around.material; shape.pixelsPerUnitMultiplier = around.pixelsPerUnitMultiplier;
                    box.gameObject.AddComponent(Il2CppType.Of<Mask>()).Cast<Mask>().showMaskGraphic = around.GetComponent(Il2CppType.Of<Mask>())?.TryCast<Mask>()?.showMaskGraphic ?? false;
                    box.pivot = Vector2.zero; box.sizeDelta = new Vector2(FaceWidth, FaceHeight) / FaceScale; box.localScale = new Vector3(FaceScale, FaceScale, 1f); box.anchoredPosition = Vector2.zero;
                    var copy = UnityEngine.Object.Instantiate(big.gameObject, box).GetComponent(Il2CppType.Of<SpriteAsyncImage>()).Cast<SpriteAsyncImage>();
                    var r = copy.transform.Cast<RectTransform>();
                    r.anchoredPosition += new Vector2(46f, 0f); // next to the name
                    faceImage = copy; faceOf = default; face = box;
                }
                if (!Same(faceOf, who))
                {
                    faceOf = who;
                    if (!game.m_visualsData.SurvivorsPresentationDatabase.TryGetValue(who, out var p) || p == null) { faceOf = default; return false; }
                    var ui = tripHud.m_statusUI.m_nameAndPortraitUi;
                    faceImage.LoadSprite(Il2CppDRS.Presentation.UI.Character.CharacterNameAndPortraitUiBase.ResolvePortrait(p.Cast<Il2CppDRS.Database.Visuals.Character.ICharacterNameAndPortrait>(), ui.m_portraitType), false); // the same kind of picture
                }
                return true;
            }
            catch (Exception e) { CoopMod.LogLimited("The picture of the other survivor: " + e); return false; }
        }

        static void Show(RectTransform r, bool on) { if (r.gameObject.activeSelf != on) r.gameObject.SetActive(on); }

        static void Write(ASmartText t, string text, Color color)
        {
            text = ITDShared.Tongue.T(text);
            if (t.text != text) { t.text = text; t.fontSize = text.Length > 11 ? 19 : 24; } // long names stay left of the round needs
            if (t.color != color) t.color = color;
        }

        /// Puts my box at the top left corner of something in the game's own display, moved by that display's own units.
        static void Place(RectTransform box, RectTransform at, float right, float up)
        {
            var corners = new Il2CppStructArray<Vector3>(4);
            at.GetWorldCorners(corners);
            var canvas = at.GetComponentInParent(Il2CppType.Of<Canvas>())?.TryCast<Canvas>();
            var root = canvas?.rootCanvas;
            Vector2 p = root != null && root.renderMode != RenderMode.ScreenSpaceOverlay ? RectTransformUtility.WorldToScreenPoint(root.worldCamera, corners[1]) : corners[1];
            float unit = 1f / tagCanvas.scaleFactor;
            box.anchoredPosition = new Vector2(p.x * unit + right, p.y * unit + up);
        }

        static float AlphaOf(Transform t)
        {
            float a = 1f;
            for (; t != null; t = t.parent)
                if (t.GetComponent(Il2CppType.Of<CanvasGroup>())?.TryCast<CanvasGroup>() is { } g) { a *= g.alpha; if (g.ignoreParentGroups) break; }
            return a;
        }

        static RectTransform HudName()
        {
            if (hudName != null && hudName.gameObject.activeInHierarchy) return hudName;
            if (Time.unscaledTime < hudSearch) return null;
            hudSearch = Time.unscaledTime + 0.25f;
            hudName = null;
            if (trip) tripHud = tripHud != null ? tripHud : Find<ScavengeHudScreen>(); else shelterHud = shelterHud != null ? shelterHud : Find<ShelterHud>();
            var top = trip ? tripHud?.m_statusUI?.transform : shelterHud?.m_survivorDetailsUI?.transform;
            return hudName = top == null ? null : NameIn(top);
        }

        static RectTransform NameIn(Transform t)
        {
            for (int i = 0; i < t.childCount; i++)
            {
                var c = t.GetChild(i);
                if (!c.gameObject.activeSelf) continue;
                if (c.name == "CharacterName") return c.TryCast<RectTransform>();
                if (NameIn(c) is { } r) return r;
            }
            return null;
        }

        /// The small picture of a survivor in the shelter's list.
        static RectTransform RowOf(SerializableGuid who)
        {
            var data = game.m_survivorManager.GetSurvivorById(who)?.m_data;
            var rows = shelterHud?.m_spawnedOtherSurvivors;
            if (data == null || rows == null) return null;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i] != null && rows[i].m_survivorData?.Pointer == data.Pointer && rows[i].gameObject.activeInHierarchy) return rows[i].transform.TryCast<RectTransform>();
            return null;
        }

        // ---------- names ----------

        /// The Steam name. Both PCs can have the same one, or none: then "Host" and "Player 2".
        static string NameFor(bool mine)
        {
            string a = MyName, b = theirName;
            if (a != "" && b != "" && a != b) return mine ? a : b;
            return mine == (role == Role.Host) ? "Host" : "Player 2";
        }

        static string MyName => myName ??= CleanName(SteamApi.MyName());

        /// A name comes from another PC: short, one line, no formatting marks.
        static string CleanName(string s)
        {
            s = new string((s ?? "").Where(c => !char.IsControl(c) && c != '<' && c != '>').ToArray()).Trim();
            return s.Length > 16 ? s.Substring(0, 15) + "…" : s;
        }

        static void TellName() => link?.Send(Msg.Name, Encoding.UTF8.GetBytes(MyName));

        static void HearName(byte[] b)
        {
            if (b.Length > 200) throw new System.IO.InvalidDataException("bad name");
            theirName = CleanName(Encoding.UTF8.GetString(b));
            SafeLog.Hide(theirName, "<friend>"); SafeLog.Hide(MyName, "<this player>");
        }
    }
}
