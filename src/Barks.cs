using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Actions.Dialogue;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Dialogue.Bark;
using Il2CppDRS.Game.Public;
using Il2CppDRS.Presentation.Bark;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// The bubbles with what the characters say. The game picks a line by chance, so one PC picks it and the other one shows the same line:
    /// each player's PC for their own survivor, for everybody else the PC that decides on this map (at home the host's).
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Bubble { public BarkHandler What; public float Since; }
        sealed class ToldBubble { public int Number; public BarkBubble Showing; }

        static readonly Dictionary<IntPtr, ToldBubble> tellBubble = new Dictionary<IntPtr, ToldBubble>(); // what this PC shows and tells, by the game's sequence
        static readonly Dictionary<int, Bubble> theirBubbles = new Dictionary<int, Bubble>(); // what the other PC tells
        static int bubbleCount;
        static bool copyingBubble;
        static BarkPresenter bubbleScreen;

        static void PatchBarks(HarmonyLib.Harmony h)
        {
            Patch(h, typeof(BarkPresenter), "BarkSequenceStarted", nameof(BubblePrefix));
            Patch(h, typeof(BarkPresenter), "RemoveSequence", nameof(BubbleEndPrefix));
            Patch(h, typeof(BarkPlaybackAction), nameof(BarkPlaybackAction.RunInternal), nameof(TheirLinePrefix));
            Patch(h, typeof(BarkBubble), "SetVisible", nameof(BubbleLinePrefix)); // not BarkOccured: it returns a task, a patch on it crashes the game
        }

        /// "The played survivor says this", in something the other player started and this PC only repeats: here that would be the wrong one.
        /// Their PC lets the right one say it and tells it. A line that is written for their survivor is theirs in any case.
        static bool TheirLinePrefix(BarkPlaybackAction __instance)
        {
            if (role == Role.None || !PlayingTrip) return true;
            try { return __instance.TryCast<CurrentSurvivorBarkPlaybackAction>() == null || !(startingSpot || replaying || theirWalkIn || IsTheirLine(__instance.m_barkSequence)); }
            catch (Exception e) { CoopMod.LogLimited("Whose line it is: " + e); return true; }
        }

        static string NameKeyOf(SerializableGuid who)
        {
            var p = game.m_visualsData.SurvivorsPresentationDatabase; const string head = "CHARACTER_NAME_";
            return !who.IsEmpty() && p != null && p.TryGetValue(who, out var s) && s?.m_nameKey is { } key && key.StartsWith(head) ? key.Substring(head.Length) : null;
        }

        /// The texts of a quest have the name of who says them: ..._PENNY_LINE_02.
        static bool IsTheirLine(SerializableGuid sequence)
        {
            if (partner.IsEmpty() || NameKeyOf(partner) is not { Length: > 1 } them || them == NameKeyOf(Selected())) return false;
            if (bubbleScreen == null) bubbleScreen = Find<BarkPresenter>();
            var all = bubbleScreen?.m_barkPresentationDatabase?.m_barkSequencePresentationDatas?.m_dict ?? bubbleScreen?.m_barkProviderContext?.BarkPresentationDatabase?.m_barkSequencePresentationDatas?.m_dict;
            if (all == null || !all.TryGetValue(sequence, out var lines) || lines?.m_singleBarkPresentationDatas?.m_dict is not { } each) return false;
            foreach (var kv in each) if (kv.Value?.m_stringKey is { } key && System.Text.RegularExpressions.Regex.IsMatch(key, "_" + them + @"(_ALT)?(_LINE_\d+)?(_ALT)?$")) return true;
            return false;
        }

        static void ResetBarks()
        {
            tellBubble.Clear();
            try { foreach (int n in new List<int>(theirBubbles.Keys)) EndBubble(n); }
            catch (Exception e) { CoopMod.LogLimited("Closing the other player's bubbles: " + e); }
            theirBubbles.Clear(); copyingBubble = false;
        }

        static bool BubblesShared => link != null && worldLive && (trip ? Sharing : role == Role.Guest || greeted);

        static SerializableGuid SpeakerId(CharacterRoot r)
        {
            if (Is(r, puppet)) return puppetId;
            if (Is(r, Mine) && !watching) return Selected();
            return Pcm.m_characterRootsToSurvivorIds.TryGetValue(r, out var id) ? id : trip ? IdOf(r) : default;
        }

        /// Is it this PC that picks the lines of these characters? null: no character speaks (a radio, a door), then each PC does it alone.
        static bool? MyBubble(IBarkSequence s)
        {
            bool any = false, theirs = false;
            for (int i = 0; i < s.BarkParticipantCount; i++)
            {
                if (s.GetBarkParticipant(i)?.TryCast<CharacterRoot>() is not { } r) continue;
                any = true;
                if (!watching && !iAmDead && Is(r, Mine)) return true;
                theirs |= Is(r, puppet);
            }
            return !any ? null : !theirs && (trip ? leads : role == Role.Host);
        }

        static bool BubblePrefix(BarkPresenter __instance, IBarkSequence __0)
        {
            if (copyingBubble || !BubblesShared || __0 == null) return true;
            try
            {
                bubbleScreen = __instance;
                var mine = MyBubble(__0);
                BubbleNote(mine == null ? "alone" : mine.Value ? "mine" : "hidden", __0, null);
                if (mine == false) return false;
                if (mine == true) tellBubble[__0.Pointer] = new ToldBubble { Number = ++bubbleCount };
            }
            catch (Exception e) { CoopMod.LogLimited("What a character says: " + e); }
            return true;
        }

        /// The game has set the text and the character of the bubble and shows it now.
        static void BubbleLinePrefix(BarkBubble __instance, bool __0)
        {
            if (!__0) return;
            if (!shownBubbles.Exists(x => x.Pointer == __instance.Pointer)) shownBubbles.Add(__instance);
            if (copyingBubble || !BubblesShared) return;
            try
            {
                var s = __instance.m_barkSequence;
                if (s == null || !tellBubble.TryGetValue(s.Pointer, out var told)) return;
                var at = __instance.m_followTransform;
                CharacterRoot speaker = null;
                for (int i = 0; i < s.BarkParticipantCount && speaker == null; i++)
                {
                    var p = s.GetBarkParticipant(i);
                    if (at != null && p?.FollowTransform is { } f && f.Pointer == at.Pointer) speaker = p.TryCast<CharacterRoot>();
                }
                if (speaker == null) return;
                var who = SpeakerId(speaker);
                if (who.IsEmpty()) return;
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                w.Write(worldId); w.Write(told.Number); w.Write((byte)BubbleWork.Line); w.Write(Bytes(s.BarkSequenceGuid)); w.Write(Bytes(who)); w.Write(__instance.m_text.Key ?? "");
                link.Send(Msg.Bark, m.ToArray());
                told.Showing = __instance;
                BubbleNote("told", s, __instance.m_text.Key);
            }
            catch (Exception e) { CoopMod.LogLimited("Telling what a character says: " + e); }
        }

        enum BubbleWork : byte { Line, Hide, End }

        static void TellBubble(int number, BubbleWork work)
        {
            if (link == null) return;
            var b = new byte[9];
            BitConverter.TryWriteBytes(b, worldId);
            BitConverter.TryWriteBytes(b.AsSpan(4), number);
            b[8] = (byte)work;
            link.Send(Msg.Bark, b);
        }

        static readonly List<BarkBubble> shownBubbles = new List<BarkBubble>();
        static Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3> bubbleCorners;

        /// The top edge on the screen of the bubble this character has now, or 0. The pin goes above it, it would cover the text.
        static float BubbleTop(CharacterRoot who)
        {
            if (shownBubbles.Count == 0) return 0f;
            shownBubbles.RemoveAll(x => x == null || x.m_bubble == null || !x.m_bubble.activeInHierarchy);
            var at = shownBubbles.Count == 0 ? null : who.Cast<IBarkParticipant>().FollowTransform;
            float top = 0f;
            foreach (var x in shownBubbles)
            {
                if (at == null || x.m_followTransform == null || x.m_followTransform.Pointer != at.Pointer) continue;
                if (EdgesOf(x, out _, out float edge)) top = Math.Max(top, edge);
            }
            return top;
        }

        static bool EdgesOf(BarkBubble x, out float low, out float top)
        {
            low = top = 0f; if (x == null || x.m_bubbleRect == null) return false; x.m_bubbleRect.GetWorldCorners(bubbleCorners ??= new(4));
            var canvas = x.m_bubbleRect.GetComponentInParent<Canvas>()?.rootCanvas; var cam = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
            low = RectTransformUtility.WorldToScreenPoint(cam, bubbleCorners[0]).y; top = RectTransformUtility.WorldToScreenPoint(cam, bubbleCorners[1]).y; return true;
        }

        static void WatchBubbles()
        {
            foreach (var t in tellBubble.Values)
                if (t.Showing is { } ui && (ui == null || ui.m_bubble == null || !ui.m_bubble.activeSelf)) { t.Showing = null; TellBubble(t.Number, BubbleWork.Hide); }
        }

        static void BubbleEndPrefix(IBarkSequence __0)
        {
            if (!copyingBubble && __0 != null && tellBubble.Remove(__0.Pointer, out var told)) TellBubble(told.Number, BubbleWork.End);
        }

        static void HearBark(byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b));
            if (r.ReadInt32() != worldId || !BubblesShared) return;
            int number = r.ReadInt32();
            var work = (BubbleWork)r.ReadByte();
            if (work == BubbleWork.End) { EndBubble(number); return; }
            if (work == BubbleWork.Hide) { if (theirBubbles.TryGetValue(number, out var h)) ShowBubble(h, null, null); return; }
            SerializableGuid sequence = FromBytes(r.ReadBytes(16)), who = FromBytes(r.ReadBytes(16));
            string text = r.ReadString();
            if (bubbleScreen == null || bubbleScreen.m_barkProviderContext == null) bubbleScreen = UnityEngine.Object.FindFirstObjectByType<BarkPresenter>();
            var speaker = trip ? CharacterBy(who) : RootOf(who);
            if (bubbleScreen == null || speaker == null || speaker.m_isDisposed) return;
            Bubble bubble;
            copyingBubble = true;
            try
            {
                if (!theirBubbles.TryGetValue(number, out bubble))
                {
                    foreach (var old in new List<int>(theirBubbles.Keys)) if (Time.realtimeSinceStartup - theirBubbles[old].Since > 60f) EndBubble(old);
                    bubble = new Bubble { What = new BarkHandler() };
                    bubble.What.InitialiseSequence(sequence, new Il2CppDRS.Utils.ContextData.ContextData());
                    bubble.What.AddBarkParticipant(who, speaker.Cast<IBarkParticipant>());
                    theirBubbles[number] = bubble;
                    bubbleScreen.BarkSequenceStarted(bubble.What.Cast<IBarkSequence>());
                }
                bubble.Since = Time.realtimeSinceStartup;
                BubbleNote("copied", bubble.What.Cast<IBarkSequence>(), text);
            }
            finally { copyingBubble = false; }
            ShowBubble(bubble, speaker, text);
        }

        static void ShowBubble(Bubble b, CharacterRoot speaker, string text)
        {
            if (bubbleScreen == null || !bubbleScreen.m_sequenceBubbles.TryGetValue(b.What.Cast<IBarkSequence>(), out var ui) || ui == null) return;
            copyingBubble = true;
            try
            {
                if (speaker == null) { ui.SetVisible(false); return; }
                ui.m_text.Key = text;
                ui.m_followTransform = speaker.Cast<IBarkParticipant>().FollowTransform;
                ui.SetVisible(true);
            }
            finally { copyingBubble = false; }
        }

        static void EndBubble(int number)
        {
            if (!theirBubbles.Remove(number, out var bubble) || bubbleScreen == null) return;
            bool before = copyingBubble;
            copyingBubble = true;
            try { bubbleScreen.BarkSequenceEnded(bubble.What.Cast<IBarkSequence>()); }
            finally { copyingBubble = before; }
        }

        [System.Diagnostics.Conditional("TESTMODE")]
        static void BubbleNote(string what, IBarkSequence s, string line)
        {
            var id = s.BarkSequenceGuid;
            var who = s.BarkParticipantCount > 0 ? s.GetBarkParticipant(0)?.TryCast<CharacterRoot>() : null;
            bubbleLog.Add($"{Time.realtimeSinceStartup:0.00} {what} {*(uint*)&id:X8} line={line} by {(who == null ? "-" : Is(who, Mine) ? "me" : Is(who, puppet) ? "other" : "npc")}");
            if (bubbleLog.Count > 60) bubbleLog.RemoveAt(0);
        }
        static readonly List<string> bubbleLog = new List<string>();
    }
}
