using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ITDCoop.Net;
using ITDShared;
using MelonLoader;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using K = UnityEngine.InputSystem.Key;
using Il2CppDRS.Game.Character;
using Il2CppInterop.Runtime;
using Il2CppPikPok.TreeFlowManager;
using Il2CppPikPok.UI;
using Il2CppDRS.Presentation.Bark;
using HarmonyLib;
using Il2CppDRS.Game.Dialogue.Bark;
using Il2CppDRS.Game.Public;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// Text chat. A key opens a line to type in; what is sent stands in a small box at the bottom right for a while, and in a bubble above the survivor of the player who wrote it.
    /// </summary>
    static unsafe partial class Online
    {
        const int ChatLongest = 160, ChatLines = 10, ChatShort = 5, ChatKept = 100; const float ChatHighest = 440f;

        static MelonPreferences_Entry<string> cfgChatKey; static MelonPreferences_Entry<bool> cfgChatHides; static MelonPreferences_Entry<float> cfgChatSeconds; // for the box and the bubble
        static readonly List<(bool Mine, string Who, string Text)> chat = new();
        static GameObject chatRoot; static RectTransform chatBox; static readonly ASmartText[] chatWho = new ASmartText[ChatLines + 1], chatWords = new ASmartText[ChatLines + 1]; // the last one is the line you type
        static string typing;               // null: the line is closed
        static float chatUntil, eraseAt, blink, scrollAt, chatSeen; static int chatBack; static ASmartText chatOlder; static int typedFrame; // chatBack: how many lines you went back
        static bool chatChanged; static readonly List<InputActionMap> deaf = new(); static readonly Queue<float> theirRate = new();
        static Il2CppSystem.Action<char> onChar; static Keyboard charsFrom;
        sealed class Said { public BarkHandler What; public BarkBubble Ui; public string Text; public float Until, Lift; }
        static readonly Said[] said = new Said[2]; // above my survivor, above the other one

        internal static bool Typing => typing != null;

        static void InitChat(MelonPreferences_Category c)
        {
            cfgChatKey = c.CreateEntry("ChatKey", "Enter", description: "Online co-op: opens the line to write to the other player. Enter sends it, Esc closes it.");
            cfgChatHides = c.CreateEntry("ChatHides", true, description: "Online co-op: the chat box goes away by itself. All messages are there again when you open the chat.");
            cfgChatSeconds = c.CreateEntry("ChatSeconds", 4f, description: "Online co-op: seconds a new message stays in the chat box and in the bubble above the survivor.", validator: new Steps(2f, 20f, 1f));
        }

        static void ResetChat() { CloseChat(); chat.Clear(); theirRate.Clear(); chatUntil = 0f; for (int i = 0; i < 2; i++) EndSaid(i); if (chatRoot != null) chatRoot.SetActive(false); }

        static bool MayChat => link != null && (role == Role.Guest || greeted) && worldLive && !loading && !moving && FlowManager.Instance?.ActiveState?.name is "ScavengeHud" or "ShelterHud";

        /// Every frame.
        static void UpdateChat()
        {
            if (typing != null && (!MayChat || Keyboard.current == null)) CloseChat();
            if (typing == null) { if (MayChat && Time.frameCount > typedFrame + 1 && CoopMod.Pressed(cfgChatKey)) OpenChat(); }
            else TypeChat(Keyboard.current);
            for (int i = 0; i < 2; i++) if (said[i] is { } s && Time.realtimeSinceStartup > s.Until) EndSaid(i); else KeepSaid(i);
            DrawChat();
        }

        // ---------- typing ----------

        static void OpenChat()
        {
            typing = ""; chatBack = 0; typedFrame = Time.frameCount; blink = Time.realtimeSinceStartup; chatChanged = true; Tools.Typing = true;
            foreach (var set in Resources.FindObjectsOfTypeAll(Il2CppType.Of<InputActionAsset>())) // the game doesn't hear the keys while you type
                foreach (var map in set.Cast<InputActionAsset>().m_ActionMaps ?? new(0)) if (map != null && map.enabled) { map.Disable(); deaf.Add(map); }
            onChar ??= DelegateSupport.ConvertDelegate<Il2CppSystem.Action<char>>((Action<char>)Typed); charsFrom = Keyboard.current; charsFrom.add_onTextInput(onChar);
        }

        static void CloseChat()
        {
            if (typing == null) return; typing = null; chatBack = 0; typedFrame = Time.frameCount; chatChanged = true; Tools.Typing = false; charsFrom?.remove_onTextInput(onChar); charsFrom = null;
            foreach (var map in deaf) try { map.Enable(); } catch (Exception e) { CoopMod.LogLimited("Keys after the chat: " + e); } deaf.Clear();
        }

        static void Typed(char c) { if (typing != null && Time.frameCount > typedFrame && !char.IsControl(c) && typing.Length < ChatLongest) { typing += c; chatChanged = true; } }

        static void TypeChat(Keyboard kb)
        {
            float now = Time.realtimeSinceStartup;
            if ((kb[K.LeftCtrl].isPressed || kb[K.RightCtrl].isPressed) && kb[K.V].wasPressedThisFrame) foreach (char c in GUIUtility.systemCopyBuffer ?? "") Typed(c is '\n' or '\r' or '\t' ? ' ' : c);
            bool first = kb[K.Backspace].wasPressedThisFrame;
            if (typing.Length > 0 && (first || kb[K.Backspace].isPressed && now >= eraseAt)) { eraseAt = now + (first ? .4f : .05f); typing = typing[..^(typing.Length > 1 && char.IsLowSurrogate(typing[^1]) ? 2 : 1)]; chatChanged = true; }
            float wheel = Mouse.current?.scroll.ReadValue().y ?? 0f; int go = wheel > 0f || kb[K.UpArrow].isPressed ? 1 : wheel < 0f || kb[K.DownArrow].isPressed ? -1 : 0;
            if (go != 0 && now >= scrollAt) { scrollAt = now + .12f; ScrollChat(go); }
            if (Down(kb, K.Escape)) { CloseChat(); return; }
            if (Time.frameCount <= typedFrame || !Down(kb, K.Enter) && !Down(kb, K.NumpadEnter)) return;
            string text = CleanChat(typing); CloseChat(); if (text.Length == 0) return;
            link?.Send(Msg.Chat, Encoding.UTF8.GetBytes(text)); Hear(true, text);
        }

        static void ScrollChat(int by) { chatBack = Math.Clamp(chatBack + by, 0, Math.Max(0, chat.Count - ChatShort)); chatChanged = true; }

        /// One line, no formatting marks: it may come from another PC.
        static string CleanChat(string s)
        {
            s = new string((s ?? "").Where(c => !char.IsControl(c)).Select(c => c == '<' ? '‹' : c == '>' ? '›' : c).ToArray()).Trim(); return s.Length > ChatLongest ? s[..ChatLongest] : s;
        }

        static void HearChat(byte[] b)
        {
            if (b.Length > ChatLongest * 4) throw new InvalidDataException("chat line too long");
            float now = Time.realtimeSinceStartup; while (theirRate.Count > 0 && now - theirRate.Peek() > 5f) theirRate.Dequeue(); if (theirRate.Count >= 8) return; theirRate.Enqueue(now);
            string text = CleanChat(Encoding.UTF8.GetString(b)); if (text.Length > 0) Hear(false, text);
        }

        static void Hear(bool mine, string text)
        {
            chat.Add((mine, NameFor(mine), text)); if (chat.Count > ChatKept) chat.RemoveAt(0); if (chatBack > 0) chatBack = Math.Min(chatBack + 1, chat.Count - 1); chatUntil = Time.realtimeSinceStartup + cfgChatSeconds.Value; chatChanged = true;
            Say(mine ? 0 : 1, text);
        }

        // ---------- the bubble ----------

        static CharacterRoot Writer(int i) => i == 0 ? (watching ? null : Mine) : partner.IsEmpty() || partnerOut && trip ? null : puppet is { m_isDisposed: false } p ? p : RootOf(partner);

        static void Say(int i, string text)
        {
            EndSaid(i); var who = Writer(i); if (who == null || who.m_isDisposed) return;
            if (bubbleScreen == null || bubbleScreen.m_barkProviderContext == null) bubbleScreen = UnityEngine.Object.FindFirstObjectByType<BarkPresenter>(); if (bubbleScreen == null) return;
            bool before = copyingBubble; copyingBubble = true;
            try
            {
                var what = new BarkHandler(); what.InitialiseSequence(AnyBubble(), new Il2CppDRS.Utils.ContextData.ContextData()); what.AddBarkParticipant(who.m_model.Guid, who.Cast<IBarkParticipant>());
                bubbleScreen.BarkSequenceStarted(what.Cast<IBarkSequence>()); bool there = bubbleScreen.m_sequenceBubbles.TryGetValue(what.Cast<IBarkSequence>(), out var ui) && ui != null;
                if (!there) return;
                said[i] = new Said { What = what, Ui = ui, Text = text, Until = Time.realtimeSinceStartup + cfgChatSeconds.Value }; ui.m_followTransform = who.Cast<IBarkParticipant>().FollowTransform; ui.SetVisible(true); KeepSaid(i);
            }
            catch (Exception e) { CoopMod.LogLimited("A chat bubble: " + e); }
            finally { copyingBubble = before; }
        }

        /// The game only shows a bubble for one of its own conversations, so one of these lends its look. The words are ours.
        static SerializableGuid bubbleLook;
        static SerializableGuid AnyBubble()
        {
            if (!bubbleLook.IsEmpty()) return bubbleLook;
            foreach (var all in new[] { bubbleScreen.m_barkPresentationDatabase, bubbleScreen.m_barkProviderContext?.BarkPresentationDatabase })
                if (all != null && all.m_barkSequencePresentationDatas?.m_dict is { Count: > 0 } known) foreach (var kv in known) { bubbleLook = kv.Key; return bubbleLook; }
            return bubbleLook;
        }

        /// The game would look the words up in its own texts. When both speak next to each other, the newer bubble goes above the other one.
        static void KeepSaid(int i)
        {
            if (said[i] is not { Ui: { } ui } s || ui == null) return; if (ui.m_text?.m_text is { } t && t.text != s.Text) t.text = s.Text;
            bool above = said[1 - i] is { Ui: { } other } o && other != null && o.Until < s.Until && ui.m_followTransform is { } a && other.m_followTransform is { } b && a != null && b != null && Mathf.Abs(a.position.x - b.position.x) < 2.5f && Mathf.Abs(a.position.y - b.position.y) < 1f;
            float lift = 0f;
            if (above && Il2CppDRS.Presentation.Camera.GameCameraRig.Instance?.m_camera is { } cam && EdgesOf(ui, out float low, out _) && EdgesOf(said[1 - i].Ui, out float otherLow, out float otherTop))
            {
                // the bubbles keep their size on the screen, whatever the camera does: so measure there how much is missing
                var feet = ui.m_followTransform.position; float metre = cam.WorldToScreenPoint(feet + Vector3.up).y - cam.WorldToScreenPoint(feet).y;
                lift = metre < 1f ? s.Lift : Mathf.Clamp(s.Lift + (otherTop + (otherTop - otherLow) * .25f - low) / metre, 0f, 3f);
            }
            if (Mathf.Abs(lift - s.Lift) < .01f) return; ui.m_worldOffset += new Vector3(0f, lift - s.Lift, 0f); s.Lift = lift;
        }

        static void EndSaid(int i)
        {
            if (said[i] is not { } s) return; said[i] = null; if (s.Lift != 0f && s.Ui != null) s.Ui.m_worldOffset -= new Vector3(0f, s.Lift, 0f); if (bubbleScreen == null) return; bool before = copyingBubble; copyingBubble = true;
            try { bubbleScreen.BarkSequenceEnded(s.What.Cast<IBarkSequence>()); } catch (Exception e) { CoopMod.LogLimited("A chat bubble: " + e); } finally { copyingBubble = before; }
        }

        // ---------- the box ----------

        /// Made while the main menu is there, from its text.
        static void BuildChat()
        {
            if (chatRoot != null) return; var root = new GameObject("ITDCoop chat"); UnityEngine.Object.DontDestroyOnLoad(root);
            var canvas = root.AddComponent(Il2CppType.Of<Canvas>()).Cast<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 29000;
            var scale = root.AddComponent(Il2CppType.Of<CanvasScaler>()).Cast<CanvasScaler>(); scale.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize; scale.referenceResolution = new Vector2(1920f, 1080f); scale.matchWidthOrHeight = 1f;
            var box = new GameObject("Box"); chatBox = box.AddComponent(Il2CppType.Of<RectTransform>()).Cast<RectTransform>(); chatBox.SetParent(root.transform, false); chatBox.anchorMin = chatBox.anchorMax = chatBox.pivot = new Vector2(1f, 0f);
            var back = box.AddComponent(Il2CppType.Of<Image>()).Cast<Image>(); back.color = new Color(.05f, .05f, .05f, .78f); back.raycastTarget = false;
            for (int i = 0; i <= ChatLines; i++) { chatWho[i] = Line(); chatWords[i] = Line(); chatWords[i].color = new Color(.93f, .91f, .87f); } chatOlder = Line(); chatOlder.color = new Color(.72f, .7f, .66f); root.SetActive(false); chatRoot = root;
            ASmartText Line()
            {
                var t = Hint(chatBox); t.raycastTarget = false; t.alignment = TextAnchor.UpperLeft; t.fontStyle = FontStyle.Normal; var r = t.transform.Cast<RectTransform>(); r.anchorMin = r.anchorMax = r.pivot = new Vector2(0f, 1f); return t;
            }
        }
        const float ChatWide = 560f;

        static Color NameColor(bool mine) => mine == (role == Role.Host) ? HostColor : GuestColor;

        static void DrawChat()
        {
            if (chatRoot == null) return; float now = Time.realtimeSinceStartup; if (!ChatRoom && now < chatUntil) chatUntil += Math.Min(now - chatSeen, 1f); chatSeen = now; /* the seconds wait while a window is open */ bool on = typing != null || chat.Count > 0 && (now < chatUntil || !cfgChatHides.Value) && worldLive && ChatRoom;
            if (chatRoot.activeSelf != on) { chatRoot.SetActive(on); chatChanged = true; } if (!on) return;
            if (typing != null && now - blink > .5f) { blink = now; chatChanged = true; } if (!chatChanged) return; chatChanged = false;
            // the newest lines that have room, or older ones while you look back
            chatBox.anchoredPosition = new Vector2(-40f, trip ? 48f : 172f); int last = chat.Count - chatBack, most = typing != null ? ChatLines : ChatShort, first = last; float used = 0f;
            while (first > 0 && last - first < most) { float h = Write(last - first, chat[first - 1].Mine, Tongue.T(chat[first - 1].Who) + ":", chat[first - 1].Text, NameColor(chat[first - 1].Mine)) + 6f; if (used + h > ChatHighest && last > first) break; used += h; first--; }
            bool older = typing != null && (first > 0 || chatBack > 0); float down = 12f; chatOlder.gameObject.SetActive(older);
            if (older) { var t = chatOlder.transform.Cast<RectTransform>(); t.sizeDelta = new Vector2(ChatWide - 36f, 30f); t.anchoredPosition = new Vector2(18f, -down); chatOlder.text = Tongue.T("Mouse wheel: older messages"); down += 34f; }
            for (int i = 0; i < ChatLines; i++) { bool show = first + i < last; chatWho[i].gameObject.SetActive(show); chatWords[i].gameObject.SetActive(show); if (show) { var m = chat[first + i]; float h = Write(i, m.Mine, Tongue.T(m.Who) + ":", m.Text, NameColor(m.Mine)); Put(i, down); down += h + 6f; } }
            bool type = typing != null; chatWho[ChatLines].gameObject.SetActive(type); chatWords[ChatLines].gameObject.SetActive(type);
            if (type) { float h = Write(ChatLines, true, Tongue.T("Say:"), typing.Replace('<', '‹').Replace('>', '›') + ((int)(now * 2f) % 2 == 0 ? "|" : " "), new Color(.91f, .64f, .23f)); Put(ChatLines, down); down += h + 6f; }
            chatBox.sizeDelta = new Vector2(ChatWide, down + 6f);

            // writes a line and says how high it is
            static float Write(int i, bool mine, string who, string words, Color color)
            {
                chatWho[i].text = who; chatWho[i].color = color; chatWords[i].text = words; var a = chatWho[i].transform.Cast<RectTransform>(); a.sizeDelta = new Vector2(ChatWide, 30f); float wide = Mathf.Min(chatWho[i].preferredWidth, ChatWide * .45f) + 10f; a.sizeDelta = new Vector2(wide, 30f);
                var b = chatWords[i].transform.Cast<RectTransform>(); b.sizeDelta = new Vector2(ChatWide - 36f - wide, 30f); float high = Mathf.Max(24f, chatWords[i].preferredHeight); b.sizeDelta = new Vector2(ChatWide - 36f - wide, high); return high;
            }
            static void Put(int i, float down) { var a = chatWho[i].transform.Cast<RectTransform>(); a.anchoredPosition = new Vector2(18f, -down); chatWords[i].transform.Cast<RectTransform>().anchoredPosition = new Vector2(18f + a.sizeDelta.x, -down); }
        }
        /// Only over the running game. A window of the game (bag, map, menu) has its own things at the bottom right.
        static bool ChatRoom => FlowManager.Instance?.ActiveState?.name is "ScavengeHud" or "ShelterHud";

    }
}
