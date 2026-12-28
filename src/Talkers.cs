using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using SerializableGuid = Il2CppDRS.SerializableGuid.SerializableGuid;
using Il2CppDRS.Game.AI.ConversationSystem;

namespace ITDCoop
{
    /// <summary>
    /// Whether somebody on a map can be talked to, and about what. The game keeps that in the person's AI, which only runs on the PC that leads,
    /// and places a survivor walks into change it on the other one. So the one who plays the quest could stand in front of Joe's father and not
    /// be offered a talk. Each PC tells what changed there.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Talker
        {
            public IntPtr Root; public AiConversationSystem It;
            public float HeldAt; public bool Seen, On; public SerializableGuid About; // as last known on both
            public bool Busy, ToldBusy, Held; // a talk of this PC's player with them; of the other one's; and this PC keeps them standing for it
            public bool Told, ToldOn; public SerializableGuid ToldAbout; // from the other PC, not done here yet
        }

        static readonly Dictionary<uint, Talker> talkers = new Dictionary<uint, Talker>();
        static int talkersWorld; static float nextTalkers;

        static void UpdateTalkers()
        {
            float now = Time.realtimeSinceStartup; if (now < nextTalkers) return; nextTalkers = now + .2f;
            if (link == null || !PlayingTrip || !together || MapOpens) { foreach (var x in talkers.Values) LetGo(x); return; }
            if (talkersWorld != worldId) { talkersWorld = worldId; talkers.Clear(); }
            FindNpcs();
            foreach (var n in npcs.Values)
            {
                if (n.Root == null || n.Root.m_isDisposed || n.Root.m_model?.TryCast<Il2CppDRS.Model.NPC.NpcModel>() is not { m_isHuman: true } model || model.IsDead) continue;
                if (!talkers.TryGetValue(n.Id, out var t)) talkers[n.Id] = t = new Talker();
                if (t.Root != n.Root.Pointer || t.It == null)
                {
                    t.It = null; t.Seen = false; t.Root = n.Root.Pointer;
                    if (!game.m_aiEntityManager.m_characterRootToAiEntity.TryGetValue(n.Root, out var ai) || ai?.m_systemsDictionary == null) continue;
                    foreach (var x in ai.m_systemsDictionary) if (x.Value?.TryCast<AiConversationSystem>() is { } it) { t.It = it; break; }
                    if (t.It == null) continue;
                }
                var talk = t.It.Cast<IAiConversationSystem>(); bool first = !t.Seen; t.Seen = true;
                if (t.Told)
                {
                    t.Told = false;
                    if (!t.ToldAbout.IsEmpty() && !Same(talk.CurrentConversationId, t.ToldAbout)) talk.TrySetCurrentConversation(t.ToldAbout);
                    if (t.It.m_conversationEnabled != t.ToldOn) talk.SetConversationEnabled(t.ToldOn);
                    t.On = t.It.m_conversationEnabled; t.About = talk.CurrentConversationId;
                    // The game's AI stands still while it knows of a talk. It runs here, the talk is on the other PC: Joe's father walked off in the middle of it.
                    if (!t.ToldBusy) LetGo(t);
                    else if (leads && !t.It.m_conversationRunning) { t.It.m_conversationRunning = t.Held = true; t.HeldAt = now; CoopMod.Log.Msg($"{n.Id:X8} listens to the other player."); }
                    CoopMod.Log.Msg($"{n.Id:X8} can be talked to here: {t.On}."); continue;
                }
                if (t.Held && now > t.HeldAt + 180f) LetGo(t);
                bool busy = t.It.m_conversationRunning && !t.Held, on = t.It.m_conversationEnabled; var about = talk.CurrentConversationId;
                if (first && !leads) { t.On = on; t.About = about; t.Busy = busy; continue; } // as the person came, the other PC knows better
                if (on == t.On && busy == t.Busy && Same(about, t.About)) continue;
                t.On = on; t.About = about; t.Busy = busy;
                var b = new byte[25]; BitConverter.TryWriteBytes(b, worldId); BitConverter.TryWriteBytes(b.AsSpan(4), n.Id); b[8] = (byte)((on ? 1 : 0) | (busy ? 2 : 0)); Bytes(about).CopyTo(b, 9);
                link.Send(Msg.Talker, b);
            }
        }

        static void LetGo(Talker t)
        {
            if (!t.Held) return; t.Held = false;
            try { if (t.It != null) t.It.m_conversationRunning = false; } catch (Exception) { } // the person is gone with the map
        }

        /// World id, who, whether they talk (1) and are in a talk with that player (2), about what.
        static void HearTalker(byte[] b)
        {
            if (b.Length != 25) throw new InvalidDataException("bad talker");
            if (!trip || BitConverter.ToInt32(b, 0) != worldId) return;
            if (talkersWorld != worldId) { talkersWorld = worldId; talkers.Clear(); }
            uint id = BitConverter.ToUInt32(b, 4);
            if (!talkers.TryGetValue(id, out var t)) { if (talkers.Count >= 500) return; talkers[id] = t = new Talker(); }
            t.Told = true; t.ToldOn = (b[8] & 1) != 0; t.ToldBusy = (b[8] & 2) != 0; t.ToldAbout = FromBytes(b[9..25]);
        }
    }
}
