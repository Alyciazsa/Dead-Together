using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Il2CppInterop.Runtime;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.ShelterEvents;
using Il2CppDRS.Game.GamePhase;
using Il2CppDRS.Game.ShelterEvents;
using Il2CppDRS.Game.ShelterEvents.PendingEvents;
using Il2CppDRS.Model.ContextProviders;
using Il2CppDRS.Model.ShelterEvents;
using Il2CppDRS.Model.ShelterEvents.PendingEvents;
using Il2CppDRS.SerializableGuid;
using Il2CppPikPok.TreeFlowManager;

namespace ITDCoop
{
    /// <summary>
    /// The events at home that wait to be shown. The game's own are the same on both PCs, a mod can add its own by chance on each PC.
    /// The host tells which events it gets this day, and player 2's PC makes its list the same before it shows them.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class WaitingEvent { public SerializableGuid Id; public byte[] About; public IntPtr Made; public bool Used; }

        /// What the host gets in one part of the day. Shown: the host has come to this part, so nothing is added any more.
        sealed class DayEvents { public bool Shown; public readonly List<WaitingEvent> List = new List<WaitingEvent>(); }

        static readonly Dictionary<string, DayEvents> dayEvents = new Dictionary<string, DayEvents>();
        static int eventCycle = -1;
        static float nextEventLook;
        static ShelterEventDisplayPhase[] dayParts;

        static void PatchEvents(HarmonyLib.Harmony h) => h.Patch(Target(typeof(GamePhaseShelterEvent), nameof(GamePhaseShelterEvent.OnEnterPhase)), Late(nameof(EventsPrefix)), Hook(nameof(EventsPostfix)));

        static void ResetEvents() { dayEvents.Clear(); eventCycle = -1; dayParts = null; nextEventLook = 0f; eventFreed = IntPtr.Zero; }

        static int Cycle => Pcm?.m_gameModel?.m_gameCycle is { } c ? c.CyclesPassed : -1; // -1: between two levels

        static void SameDay(int cycle) { if (eventCycle != cycle) { dayEvents.Clear(); eventCycle = cycle; } }

        static DayEvents PartOf(string name) => dayEvents.TryGetValue(name, out var d) ? d : dayEvents[name] = new DayEvents();

        /// Host: a mod can add an event at any moment of the day.
        static void WatchEvents()
        {
            LetEventShow();
            if (role != Role.Host || !greeted || game == null || trip || Time.realtimeSinceStartup < nextEventLook) return;
            // While a card is up, a mod can add the card that follows from the choice: player 2 needs it at once.
            nextEventLook = Time.realtimeSinceStartup + (EventPhase() == null ? 1f : 0f);
            if (game.m_shelterEventManager is not { } m || Pcm?.m_gameModel?.m_gameCycle == null) return;
            dayParts ??= Resources.FindObjectsOfTypeAll(Il2CppType.Of<ShelterEventDisplayPhase>()).Select(x => x.Cast<ShelterEventDisplayPhase>()).ToArray();
            var now = EventPhase();
            foreach (var p in dayParts) if (p != null) TellEvents(m, p, false, now?.m_eventDisplayPhase?.Pointer == p.Pointer ? now.m_showingEvent : null);
        }

        static float eventStuck; static IntPtr eventFreed;

        /// Player 2: the host's day can begin with a card. The game can't show a card straight from the loading picture, the screen would stay black for ever.
        /// So it goes into the shelter first and shows the card there.
        static void LetEventShow()
        {
            if (role != Role.Guest || !loading && eventFreed == IntPtr.Zero) { eventStuck = 0f; return; }
            var ph = EventPhase(); var ev = ph?.m_showingEvent; var flow = ev == null ? null : FlowManager.Instance;
            if (flow == null || flow.IsTransitioning || flow.m_queuedTriggers is { Count: > 0 } || flow.ActiveState?.name is not ("GameLoop" or "ShelterHud")) { eventStuck = 0f; return; }
            float now = Time.realtimeSinceStartup; if (eventStuck == 0f) eventStuck = now; if (now - eventStuck < (flow.ActiveState.name == "ShelterHud" ? .2f : 1f)) return; eventStuck = 0f;
            if (flow.ActiveState.name == "GameLoop")
            {
                var task = Resources.FindObjectsOfTypeAll(Il2CppType.Of<GamePhaseShelterTask>()).Select(x => x.Cast<GamePhaseShelterTask>()).FirstOrDefault(x => x.m_gameMain?.Pointer == game.Pointer); if (task == null) return;
                task.m_currentShelter ??= game.m_mapData.GetLocationDataByGuid<Il2CppDRS.Database.Levels.ShelterLocationData>(game.GameModel.m_locations.m_currentShelterLocationGuid);
                CoopMod.Log.Msg("The day begins with a card, into the shelter first."); eventFreed = ev.Cast<Il2CppSystem.Object>().Pointer; task.DoShelterFlow(); return;
            }
            if (eventFreed != ev.Cast<Il2CppSystem.Object>().Pointer) return; eventFreed = IntPtr.Zero;
            ShelterEventsUtils.DoShelterEventFlow(ev, game, (Il2CppSystem.Action)(Action)(() => ph.ShowNextEvent()), false, null);
        }

        static GamePhaseShelterEvent EventPhase() => game?.m_gameCycleManager?.m_currentCycle?.m_currentPhase?.TryCast<GamePhaseShelterEvent>();

        /// Host: a mod can add a card right here that is shown first, so this is told afterwards.
        static void EventsPostfix(GamePhaseShelterEvent __instance)
        {
            if (link == null || role != Role.Host) return;
            try { if (__instance.m_eventDisplayPhase is { } when && __instance.m_shelterEventManager is { } m) TellEvents(m, when, true, __instance.m_showingEvent); }
            catch (Exception e) { CoopMod.LogLimited("The same events on both PCs: " + e); }
        }

        static void EventsPrefix(GamePhaseShelterEvent __instance)
        {
            if (link == null || role != Role.Guest) return;
            try
            {
                var when = __instance.m_eventDisplayPhase; var m = __instance.m_shelterEventManager;
                if (when == null || m == null) return;
                if (eventCycle == Cycle && dayEvents.TryGetValue(when.name, out var d)) SameEvents(m, when, d);
            }
            catch (Exception e) { CoopMod.LogLimited("The same events on both PCs: " + e); }
        }

        static List<IPendingShelterEvent> QueueOf(ShelterEventManager m, ShelterEventDisplayPhase when)
        {
            var o = new List<IPendingShelterEvent>();
            if (!m.m_eventQueues.TryGetValue(when, out var q) || q == null) return o;
            for (int i = q.Count; i > 0; i--) { var x = q.Dequeue(); o.Add(x); q.Enqueue(x); }
            return o;
        }

        static PassiveShelterEvent Passive(IPendingShelterEvent x) => x?.TryCast<PassiveShelterEvent>();

        static void TellEvents(ShelterEventManager m, ShelterEventDisplayPhase when, bool shown, IPendingShelterEvent showing = null)
        {
            SameDay(Cycle);
            var d = PartOf(when.name);
            bool news = shown && !d.Shown;
            foreach (var x in QueueOf(m, when).Prepend(showing).Select(Passive).Where(x => x?.m_data != null))
            {
                if (d.List.Count >= 50 || d.List.Any(y => y.Made == x.Pointer)) continue;
                var about = x.m_contextProviderModels?.TryCast<Il2CppSystem.Collections.Generic.List<AContextProviderModel>>();
                d.List.Add(new WaitingEvent { Id = x.m_data.Guid, Made = x.Pointer, About = about == null ? Array.Empty<byte>() : Write(about) });
                news = true;
            }
            d.Shown |= shown;
            if (news) SendEvents(when.name, d);
        }

        static void SendEvents(string when, DayEvents d)
        {
            var o = new MemoryStream(); var w = new BinaryWriter(o, Encoding.UTF8);
            w.Write(eventCycle); w.Write(when); w.Write(d.Shown); w.Write((byte)d.List.Count);
            foreach (var x in d.List) { w.Write(Bytes(x.Id)); w.Write(x.About.Length); w.Write(x.About); }
            w.Flush();
            link.Send(Msg.Events, o.ToArray());
        }

        static void HearEvents(byte[] b)
        {
            if (role != Role.Guest) return;
            try
            {
                var r = new BinaryReader(new MemoryStream(b), Encoding.UTF8);
                int cycle = r.ReadInt32(); string when = r.ReadString(); bool shown = r.ReadBoolean(); int n = r.ReadByte();
                var list = new List<WaitingEvent>();
                for (int i = 0; i < n; i++)
                {
                    var id = FromBytes(r.ReadBytes(16)); int size = r.ReadInt32();
                    if (size < 0 || size > b.Length) throw new InvalidDataException("bad events");
                    list.Add(new WaitingEvent { Id = id, About = r.ReadBytes(size) });
                }
                SameDay(cycle);
                if (dayEvents.Count >= 50 && !dayEvents.ContainsKey(when)) return;
                var d = PartOf(when);
                d.Shown = shown;
                foreach (var x in list.Skip(d.List.Count).ToList()) d.List.Add(x); // the host only ever adds at the end
                if (d.List.Any(x => !x.Used) && eventCycle == Cycle && EventPhase() is { } now && now.m_eventDisplayPhase?.name == when) SameEvents(now.m_shelterEventManager, now.m_eventDisplayPhase, d, true);
            }
            catch (EndOfStreamException) { throw new InvalidDataException("bad events"); }
        }

        static IPendingShelterEvent MakeEvent(ShelterEventManager m, AShelterEventData data, Il2CppSystem.Collections.Generic.List<AContextProviderModel> about)
        {
            var model = m.m_shelterEventsModel.TryCast<ShelterEventsModel>()?.DRS_Model_ShelterEvents_IShelterEventsModel_CreatePendingEvent<PassiveShelterEventModel>(data.Guid, about);
            return model == null ? null : m.DRS_Game_ShelterEvents_IShelterEventQueueProvider_GenerateEvent(data, model.Cast<IShelterEventModel>(), m.m_shelterEventsModel);
        }

        static void SameEvents(ShelterEventManager m, ShelterEventDisplayPhase when, DayEvents host, bool more = false)
        {
            var mine = QueueOf(m, when);
            var passive = mine.Where(x => Passive(x)?.m_data != null).ToList();
            var next = mine.Except(passive).ToList();
            bool changed = false;
            foreach (var h in host.List.Where(x => !x.Used))
            {
                h.Used = true;
                int at = passive.FindIndex(x => Same(Passive(x).m_data.Guid, h.Id));
                if (at >= 0) { changed |= at > 0; next.Add(passive[at]); passive.RemoveAt(at); continue; }
                var data = Resources.FindObjectsOfTypeAll(Il2CppType.Of<AShelterEventData>()).Select(x => x.Cast<AShelterEventData>()).FirstOrDefault(x => Same(x.Guid, h.Id));
                if (data == null) { CoopMod.Log.Warning($"The host gets an event that this PC doesn't know: {Hex(h.Id)}."); continue; }
                var about = h.About.Length == 0 ? new Il2CppSystem.Collections.Generic.List<AContextProviderModel>() : Read<Il2CppSystem.Collections.Generic.List<AContextProviderModel>>(h.About);
                var made = MakeEvent(m, data, about);
                if (made == null) { CoopMod.Log.Warning($"The host's event {data.name} could not be made here."); continue; }
                next.Add(made); changed = true;
                CoopMod.Log.Msg($"The host gets the event {data.name}, so it comes here too.");
            }
            foreach (var x in passive)
            {
                if (more || !host.Shown) { next.Add(x); continue; } // the host may still get it
                changed = true;
                CoopMod.Log.Msg($"The host doesn't get the event {Passive(x).m_data.name}, so it doesn't come here either.");
            }
            if (!changed) return;
            if (!m.m_eventQueues.TryGetValue(when, out var q) || q == null)
            {
                foreach (var x in next) m.DRS_Game_ShelterEvents_IShelterEventQueueProvider_EnqueueEvent(when, x);
                return;
            }
            while (q.Count > 0) q.Dequeue();
            foreach (var x in next) q.Enqueue(x);
        }
    }
}
