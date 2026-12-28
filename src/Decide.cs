using System;
using System.IO;
using System.Collections.Generic;
using ITDCoop.Net;
using Il2CppDRS.Database.ShelterEvents;
using Il2CppDRS.Game.ShelterEvents.PendingEvents;
using Il2CppDRS.Model.ContextProviders;
using Il2CppDRS.Presentation.UI.Screens.ShelterEvents;
using Il2CppDRS.SerializableGuid;
using Il2CppInterop.Runtime;
using Il2CppPikPok.UI;
using UnityEngine;
using UnityEngine.UI;

namespace ITDCoop
{
    /// <summary>
    /// Story events in the shelter that ask for a choice ("A Wanderer": accept or deny the dog). Both PCs show the card.
    /// An event about the survivor of one player is decided by that player. Everything else is a vote: each player sees what the other one
    /// picked, and when both picked the same, it is taken after five seconds. The host's PC does the counting, so both get the same.
    /// </summary>
    static partial class Online
    {
        const float KeepChoice = 180f;     // player 2 may still be reading the cards before it
        const float CountFrom = 5f;        // both picked the same: time to change your mind
        const float AloneAfter = 4f;       // the other PC is past the cards and doesn't get this one
        const float OtherCardAfter = 10f;  // the other PC shows another card
        const float NoWorldAfter = 12f;    // host: player 2 has no copy of this shelter

        enum CardWork : byte { View, Decided }
        enum CardAt : byte { Elsewhere, Card, Past }
        enum Decides : byte { Unknown, Host, Guest, Vote }

        /// What one PC tells the other about its card. Card is the event: the choices have the same ids in every event.
        sealed class CardView
        {
            public CardAt At;
            public SerializableGuid Card, Pick, About;
            public Decides Who;
            public bool Counting;
        }

        static CardView myCard = new CardView(), theirCard = new CardView();
        static byte[] sentCard;
        static float cardSince, countAt, otherSince, noWorldSince, nextCardLook, doneAt;
        static SerializableGuid doneCard;                  // decided, the game is closing it
        static bool deciding, alone;
        static SimpleShelterEventWithChoicesScreen cardScreen;

        static SerializableGuid hostChoice, hostCard;      // guest: what was decided, until this PC's card has it too
        static int hostChoiceWorld;
        static float hostChoiceAt;

        static readonly RectTransform[] voteBox = new RectTransform[3]; // the host's name, player 2's name, the line above the choices
        static readonly ASmartText[] voteText = new ASmartText[3];

        static void ResetChoice()
        {
            hostChoice = doneCard = default; hostChoiceAt = countAt = otherSince = noWorldSince = 0f;
            myCard = new CardView(); theirCard = new CardView(); sentCard = null; alone = false; cardScreen = null;
            HideVotes();
        }

        // ---------- the card on this PC ----------

        static SimpleShelterEventWithChoicesScreen OpenCard()
        {
            if (cardScreen != null && cardScreen.isActiveAndEnabled && CardId(cardScreen, out _)) return cardScreen;
            cardScreen = null;
            foreach (var x in UnityEngine.Object.FindObjectsByType(Il2CppType.Of<SimpleShelterEventWithChoicesScreen>(), FindObjectsSortMode.None))
            {
                var s = x.Cast<SimpleShelterEventWithChoicesScreen>();
                if (s.isActiveAndEnabled && CardId(s, out _)) return cardScreen = s;
            }
            return null;
        }

        static bool CardId(SimpleShelterEventWithChoicesScreen s, out SerializableGuid id)
        {
            id = default;
            var list = s.m_choiceUIList;
            if (list == null || list.Count == 0 || list[0] == null || !list[0].isActiveAndEnabled) return false;
            id = EventOf(s, out _)?.m_guid ?? default;
            return !id.IsEmpty();
        }

        /// The event on the card, and the survivors or places the game picked for it.
        static AShelterEventData EventOf(SimpleShelterEventWithChoicesScreen s, out Il2CppSystem.Collections.Generic.List<AContextProviderModel> models)
        {
            var o = s.ShelterEventWithChoicesUiContext?.Cast<Il2CppSystem.Object>();
            if (o?.TryCast<PassiveShelterEvent>() is { } a) { models = a.m_contextProviderModels?.TryCast<Il2CppSystem.Collections.Generic.List<AContextProviderModel>>(); return a.m_data; }
            if (o?.TryCast<CyclesPassedShelterEvent>() is { } b) { models = b.m_contextProviderModels?.TryCast<Il2CppSystem.Collections.Generic.List<AContextProviderModel>>(); return b.m_data; }
            models = null;
            return null;
        }

        static ShelterEventChoiceUI ChoiceOn(SimpleShelterEventWithChoicesScreen s, SerializableGuid choice)
        {
            var list = s.m_choiceUIList;
            if (choice.IsEmpty()) return null;
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].isActiveAndEnabled && Same(list[i].m_choiceGuid, choice)) return list[i];
            return null;
        }

        /// The survivors the game made this event about. Empty: it is about the shelter.
        static List<SerializableGuid> AboutWhom(SimpleShelterEventWithChoicesScreen s)
        {
            var about = new List<SerializableGuid>();
            var data = EventOf(s, out var models);
            for (int i = 0; models != null && i < models.Count; i++)
            {
                var m = models[i];
                if (m == null) continue;
                if (m.TryCast<SurvivorContextProviderModel>() is { } one) about.Add(one.m_character);
                else if (m.TryCast<ShelterCharacterPairContextProviderModel>() is { } two) { about.Add(two.m_firstCharacter); about.Add(two.m_secondCharacter); }
                else if (m.TryCast<SurvivorPairRelationshipContextProviderModel>() is { } pair) { about.Add(pair.m_firstSurvivor); about.Add(pair.m_secondSurvivor); }
            }
            about.RemoveAll(x => x.IsEmpty());
            // The personal stories ("Character_Mei_02_…", "SM_Robbie_Person_Wayne_…") say it only in their file name.
            var story = System.Text.RegularExpressions.Regex.Match(data?.name ?? "", "^(?:Character|SM)_([A-Za-z]+)_");
            if (story.Success && WhoHasFile($"Survivor_{story.Groups[1].Value}_Presentation") is { } person && !about.Exists(x => Same(x, person))) about.Add(person);
            return about;
        }

        static SerializableGuid? WhoHasFile(string name)
        {
            var ids = Pcm.m_gameModel.m_survivorIds; var files = game.m_visualsData.SurvivorsPresentationDatabase;
            for (int i = 0; files != null && i < ids.Count; i++)
                if (files.TryGetValue(ids[i], out var f) && f != null && string.Equals(f.Cast<UnityEngine.Object>().name, name, StringComparison.OrdinalIgnoreCase)) return ids[i];
            return null;
        }

        /// Host: who decides this event, and about whom it is.
        static Decides WhoDecides(SimpleShelterEventWithChoicesScreen s, out SerializableGuid about)
        {
            about = default;
            if (guestSurvivor.IsEmpty()) return worldLive ? Decides.Host : Decides.Vote; // a spectator does nothing. Still loading: not known yet
            SerializableGuid mine = Pcm.m_gameModel.SelectedSurvivorId, theirs = guestSurvivor;
            bool host = false, guest = false;
            foreach (var x in AboutWhom(s))
            {
                if (Same(x, mine)) { host = true; if (!guest) about = x; }
                else if (Same(x, theirs)) { guest = true; if (!host) about = x; }
            }
            if (host == guest) { about = default; return Decides.Vote; }
            return host ? Decides.Host : Decides.Guest;
        }

        /// Somebody clicked a choice. False: the game does nothing yet, the click is only a vote.
        static bool ChoicePrefix(ShelterEventChoiceUI __instance)
        {
            try
            {
                if (!CanVote || trip || deciding) return true;
                nextCardLook = 0f;
                UpdateCards();
                if (cardScreen == null || myCard.At != CardAt.Card || ChoiceOn(cardScreen, __instance.m_choiceGuid) == null) return false; // still opening or closing
                var who = Deciding();
                if (!alone && who == (role == Role.Host ? Decides.Guest : Decides.Host))
                {
                    CoopMod.Say($"{NameFor(false)} decides this.");
                    return false;
                }
                myCard.Pick = __instance.m_choiceGuid;
                nextCardLook = 0f;
                return false;
            }
            catch (Exception e) { CoopMod.LogLimited("Choice of an event: " + e); return true; }
        }

        /// Only the host waits for a greeting.
        static bool CanVote => link != null && (role == Role.Guest || greeted);

        static bool TheyAreHere => theirCard.At == CardAt.Card && Same(theirCard.Card, myCard.Card);

        static Decides Deciding() => role == Role.Host ? myCard.Who : TheyAreHere ? theirCard.Who : Decides.Unknown;

        // ---------- the vote ----------

        static void UpdateCards()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextCardLook) return;
            nextCardLook = now + 0.1f;
            if (!CanVote || trip || game == null || !InShelter()) { if (myCard.At != CardAt.Elsewhere) { myCard = new CardView(); SendCard(); } HideVotes(); return; }
            if (hostChoiceAt != 0f && now > hostChoiceAt + KeepChoice) hostChoiceAt = 0f;
            if (Il2CppPikPok.TreeFlowManager.FlowManager.Instance is not { IsTransitioning: false }) return;

            var s = OpenCard();
            if (s == null)
            {
                string phase = game.m_gameCycleManager.m_currentCycle?.m_currentPhase?.GetIl2CppType().Name;
                var at = phase == "GamePhaseShelterTask" ? CardAt.Past : CardAt.Elsewhere;
                if (myCard.At != at) myCard = new CardView { At = at };
                doneCard = default; countAt = otherSince = noWorldSince = 0f; alone = false;
                HideVotes(); SendCard();
                return;
            }
            CardId(s, out var id);
            if (Same(id, doneCard))
            {
                if (now < doneAt + 3f) { HideVotes(); return; }
                doneCard = default; // the game didn't take it
            }
            if (myCard.At != CardAt.Card || !Same(id, myCard.Card))
            {
                myCard = new CardView { At = CardAt.Card, Card = id };
                cardSince = now; countAt = otherSince = noWorldSince = 0f;
            }
            if (role == Role.Host) myCard.Who = WhoDecides(s, out myCard.About);

            // Decided on the host's PC while this card was not open yet, or just now.
            if (role == Role.Guest && hostChoiceAt != 0f && hostChoiceWorld == worldId && Same(hostCard, id) && ChoiceOn(s, hostChoice) != null)
            {
                hostChoiceAt = 0f;
                Finish(s, hostChoice);
                return;
            }

            bool here = TheyAreHere;
            otherSince = theirCard.At == CardAt.Card && !here ? otherSince == 0f ? now : otherSince : 0f;
            noWorldSince = role == Role.Host && !worldLive && !loading ? noWorldSince == 0f ? now : noWorldSince : 0f;
            alone = theirCard.At == CardAt.Past && now > cardSince + AloneAfter || otherSince != 0f && now > otherSince + OtherCardAfter
                || noWorldSince != 0f && now > noWorldSince + NoWorldAfter;

            var take = default(SerializableGuid);
            if (alone) take = myCard.Pick;
            else if (role == Role.Host)
            {
                var theirs = here ? theirCard.Pick : default;
                bool same = myCard.Who == Decides.Vote && !myCard.Pick.IsEmpty() && Same(myCard.Pick, theirs);
                if (!same) countAt = 0f; else if (countAt == 0f) countAt = now + CountFrom;
                if (myCard.Who == Decides.Host) take = myCard.Pick;
                else if (myCard.Who == Decides.Guest) take = theirs;
                else if (same && now >= countAt) take = theirs;
                myCard.Counting = same;
            }
            else if (!here || !theirCard.Counting) countAt = 0f;
            else if (countAt == 0f) countAt = now + CountFrom;

            if (!take.IsEmpty())
            {
                if (Finish(s, take)) return;
                myCard.Pick = default; countAt = 0f; // it can't be paid any more
            }
            SendCard();
            ShowVotes(s, now);
        }

        /// The game takes this choice, on player 2's PC too.
        static bool Finish(SimpleShelterEventWithChoicesScreen s, SerializableGuid choice)
        {
            var ui = ChoiceOn(s, choice);
            if (ui == null || !ui.m_selectButton.interactable) return false;
            if (role == Role.Host)
            {
                var m = new MemoryStream(); var w = new BinaryWriter(m);
                w.Write(worldId); w.Write((byte)CardWork.Decided); w.Write(Bytes(myCard.Card)); w.Write(Bytes(choice));
                link.Send(Msg.Decision, m.ToArray());
            }
            CoopMod.Log.Msg($"Event decided ({(alone ? "alone" : Deciding().ToString())}).");
            doneCard = myCard.Card; doneAt = Time.realtimeSinceStartup;
            myCard = new CardView(); countAt = 0f;
            SendCard(); HideVotes();
            deciding = true;
            try { ui.Selected(); }
            finally { deciding = false; }
            return true;
        }

        // ---------- telling each other ----------

        static void SendCard()
        {
            var m = new MemoryStream(); var w = new BinaryWriter(m);
            w.Write(worldId); w.Write((byte)CardWork.View); w.Write((byte)myCard.At); w.Write(Bytes(myCard.Card)); w.Write(Bytes(myCard.Pick));
            w.Write((byte)myCard.Who); w.Write(Bytes(myCard.About)); w.Write(myCard.Counting);
            var b = m.ToArray();
            if (link == null || sentCard != null && b.AsSpan().SequenceEqual(sentCard)) return;
            sentCard = b;
            link.Send(Msg.Decision, b);
        }

        static void HearDecision(byte[] b)
        {
            if (b.Length < 5) throw new InvalidDataException("bad choice");
            int world = BitConverter.ToInt32(b, 0);
            SerializableGuid Id(int at) => FromBytes(b.AsSpan(at, 16).ToArray());
            if (b[4] == (byte)CardWork.View && b.Length == 56 && b[5] <= (byte)CardAt.Past && b[38] <= (byte)Decides.Vote)
            {
                // From the world before this one: they are not here yet.
                theirCard = world != worldId ? new CardView()
                    : new CardView { At = (CardAt)b[5], Card = Id(6), Pick = Id(22), Who = (Decides)b[38], About = Id(39), Counting = b[55] != 0 };
                nextCardLook = 0f;
            }
            else if (b[4] == (byte)CardWork.Decided && b.Length == 37 && role == Role.Guest)
            {
                hostCard = Id(5); hostChoice = Id(21); hostChoiceWorld = world; hostChoiceAt = Time.realtimeSinceStartup;
                nextCardLook = 0f;
            }
            else throw new InvalidDataException("bad choice");
        }

        // ---------- what the players see ----------

        static void BuildVotes(Transform root)
        {
            for (int i = 0; i < voteBox.Length; i++)
            {
                voteBox[i] = Box(root, i == 2 ? Color.clear : DarkBack, out _);
                voteBox[i].pivot = new Vector2(0f, i == 2 ? 0f : 0.5f);
                voteText[i] = Label(voteBox[i]);
                var r = voteText[i].transform.Cast<RectTransform>();
                r.anchorMin = r.anchorMax = r.pivot = new Vector2(0f, 0.5f);
                r.anchoredPosition = new Vector2(i == 2 ? 0f : 12f, 0f);
                if (i < 2) voteText[i].color = i == 0 ? HostColor : GuestColor;
            }
        }

        static void HideVotes()
        {
            foreach (var r in voteBox) if (r != null && r.gameObject.activeSelf) r.gameObject.SetActive(false);
        }

        /// The names stand beside the choice each player picked, the line above the choices says how it is decided.
        static void ShowVotes(SimpleShelterEventWithChoicesScreen s, float now)
        {
            if (voteBox[0] == null) return;
            string they = NameFor(false);
            bool here = TheyAreHere;
            var who = Deciding();
            var about = role == Role.Host ? myCard.About : here ? theirCard.About : default;
            bool mineToDecide = who == (role == Role.Host ? Decides.Host : Decides.Guest);
            string line;
            if (alone) line = $"{they} doesn't get this event. You decide.";
            else if (who == Decides.Unknown || !here && who != Decides.Host) line = $"Waiting for {they} to get to this event.";
            else if (who == Decides.Vote)
                line = countAt != 0f ? $"You agree. Taken in {Mathf.Clamp(Mathf.CeilToInt(countAt - now), 1, (int)CountFrom)}"
                    : myCard.Pick.IsEmpty() ? theirCard.Pick.IsEmpty() ? "Vote: you both have to pick the same." : $"{they} picked. Pick the same, or something else."
                    : theirCard.Pick.IsEmpty() ? $"Waiting for {they} to pick." : "You don't agree yet. Both have to pick the same.";
            else if (about.IsEmpty()) line = mineToDecide ? $"{they} is only watching. You decide." : $"You are watching. {they} decides.";
            else line = $"This is about {NameOf(about)}. " + (mineToDecide ? "You decide." : $"{they} decides.");

            float unit = 1f / tagCanvas.scaleFactor;
            Vector2 At(RectTransform r, int corner)
            {
                var corners = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3>(4);
                r.GetWorldCorners(corners);
                var root = r.GetComponentInParent(Il2CppType.Of<Canvas>())?.TryCast<Canvas>()?.rootCanvas;
                Vector2 p = root != null && root.renderMode != RenderMode.ScreenSpaceOverlay ? RectTransformUtility.WorldToScreenPoint(root.worldCamera, corners[corner]) : corners[corner];
                return p * unit;
            }
            void Put(int i, string text, Vector2 at, float high)
            {
                text = ITDShared.Tongue.T(text); if (voteText[i].text != text) voteText[i].text = text;
                voteBox[i].sizeDelta = new Vector2(voteText[i].preferredWidth + 24f, high);
                voteBox[i].anchoredPosition = at;
                if (!voteBox[i].gameObject.activeSelf) voteBox[i].gameObject.SetActive(true);
            }
            var top = s.m_choiceUIList[0];
            if (top != null) Put(2, line, At(top.transform.Cast<RectTransform>(), 1) + new Vector2(0f, 8f), 34f);
            float used = 0f; ShelterEventChoiceUI first = null;
            for (int i = 0; i < 2; i++)
            {
                bool my = i == 0 == (role == Role.Host);
                var ui = ChoiceOn(s, my ? myCard.Pick : here ? theirCard.Pick : default);
                if (ui == null) { if (voteBox[i].gameObject.activeSelf) voteBox[i].gameObject.SetActive(false); continue; }
                var r = ui.transform.Cast<RectTransform>();
                Vector2 right = At(r, 2), low = At(r, 3);
                float shift = first != null && Same(first.m_choiceGuid, ui.m_choiceGuid) ? used : 0f;
                Put(i, NameFor(my), new Vector2(right.x + 12f + shift, (right.y + low.y) / 2f), 40f);
                if (i == 0) { first = ui; used = voteBox[0].sizeDelta.x + 8f; }
            }
        }
    }
}
