using System;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Knowledge;
using Il2CppDRS.Game.SharedKnowledge;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// What the survivors learn on a trip: the code of a safe, where a key lies, a new place. What one player finds out, the other one's game knows too.
    /// </summary>
    static unsafe partial class Online
    {
        static bool learning; // this PC adds what the other player found out

        static void PatchKnowledge(HarmonyLib.Harmony h) => Patch(h, typeof(SharedKnowledgeHandler), nameof(SharedKnowledgeHandler.UnlockSharedKnowledge), nameof(LearnPrefix));

        /// Some knowledge is a number (how far a quest's nightmare has gone). The number itself is sent, never what was added, so it can't count twice.
        static void PatchNumbers(HarmonyLib.Harmony h) => h.Patch(Target(typeof(SharedKnowledgeHandler), nameof(SharedKnowledgeHandler.AlterSharedKnowledgeVariable)), postfix: Hook(nameof(NumberPostfix)));

        static void NumberPostfix(SharedKnowledgeHandler __instance, SerializableGuid __0)
        {
            if (link == null || !PlayingTrip && !(AtHomeTogether && Time.realtimeSinceStartup < homeTalkUntil) || learning || replaying) return;
            try
            {
                if (!__instance.m_gameModel.m_sharedKnowledgeVariables.TryGetValue(__0, out float now)) return;
                var b = new byte[24];
                BitConverter.TryWriteBytes(b, worldId);
                Bytes(__0).CopyTo(b, 4);
                BitConverter.TryWriteBytes(b.AsSpan(20), now);
                link.Send(Msg.Knowledge, b);
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing a number that was found out: " + e); }
        }

        static void LearnPrefix(SharedKnowledgeHandler __instance, KnowledgeId __0)
        {
            if (link == null || !PlayingTrip && !(AtHomeTogether && Time.realtimeSinceStartup < homeTalkUntil) || learning || replaying || __0 == null) return;
            try
            {
                if (!__instance.TryGetSharedKnowledgeGuid(__0, out var full) || full.IsEmpty() || __instance.m_gameModel.HasSharedKnowledge(full)) return;
                var b = new byte[36];
                BitConverter.TryWriteBytes(b, worldId);
                Bytes(__0.Guid).CopyTo(b, 4);
                Bytes(full).CopyTo(b, 20);
                link.Send(Msg.Knowledge, b);
            }
            catch (Exception e) { CoopMod.LogLimited("Sharing what was found out: " + e); }
        }

        static void HearKnowledge(byte[] b)
        {
            if (b.Length == 24)
            {
                var number = BitConverter.ToSingle(b, 20);
                if (!float.IsFinite(number)) throw new InvalidDataException("bad knowledge");
                if (!worldLive || BitConverter.ToInt32(b, 0) != worldId || game.m_sharedKnowledgeHandler?.m_gameModel == null) return;
                learning = true;
                try { game.m_sharedKnowledgeHandler.AlterSharedKnowledgeVariable(FromBytes(b[4..20]), number, false); }
                finally { learning = false; }
                return;
            }
            if (b.Length != 36) throw new InvalidDataException("bad knowledge");
            if (!worldLive || BitConverter.ToInt32(b, 0) != worldId) return;
            var id = FromBytes(b[4..20]); var full = FromBytes(b[20..36]);
            var h = game.m_sharedKnowledgeHandler;
            if (h?.m_gameModel == null || full.IsEmpty() || h.m_gameModel.HasSharedKnowledge(full)) return;
            KnowledgeId what = null;
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<KnowledgeId>()))
                if (o?.TryCast<KnowledgeId>() is { } k && Same(k.Guid, id)) { what = k; break; }
            learning = true;
            try
            {
                // Some knowledge belongs to one place. The game takes the place this PC plays, that can be another one.
                if (what != null && h.TryGetSharedKnowledgeGuid(what, out var here) && Same(here, full)) h.UnlockSharedKnowledge(what);
                else { h.m_gameModel.AddSharedKnowledge(full); if (what != null) h.m_locationsManager?.OnSharedKnowledgeUnlocked(what); }
            }
            finally { learning = false; }
        }
    }
}
