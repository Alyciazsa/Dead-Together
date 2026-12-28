using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Inventory.ItemUser;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// What the survivors hold and wear on a trip. A saved world does not say it, so the host tells it with the copy of the world.
    /// During the trip each PC tells what its own survivor holds.
    /// </summary>
    static unsafe partial class Online
    {
        const float HandsAgain = 3f; // told again after this time, in case the other PC was still loading

        sealed class Told { public SerializableGuid Who; public List<(SerializableGuid type, SerializableGuid what, SerializableGuid kind)> Worn; public float Next; public int Tries; }

        static readonly Dictionary<(ulong, ulong), Told> handsTold = new Dictionary<(ulong, ulong), Told>();
        static byte[] handsKnown;
        static float nextHands, handsSent;

        static void ResetHands() { handsTold.Clear(); handsKnown = null; nextHands = handsSent = 0f; }

        static byte[] HandsOf(SerializableGuid who, out bool any)
        {
            any = false;
            var m = game.m_survivorManager.GetSurvivorById(who)?.m_model.m_equipmentSlotsModel;
            if (m?.m_slots == null) return null;
            var types = new List<SerializableGuid>();
            foreach (var kv in m.m_slots) types.Add(kv.Key);
            var s = new MemoryStream();
            s.Write(Bytes(who)); s.WriteByte((byte)types.Count);
            foreach (var t in types)
            {
                var w = Worn(m, t); any |= !w.IsEmpty();
                s.Write(Bytes(t)); s.Write(Bytes(w)); s.Write(Bytes(w.IsEmpty() ? default : m.GetEquipmentDefIdForSlot(t)));
            }
            return s.ToArray();
        }

        static void TellHands(byte[] hands)
        {
            var b = new byte[4 + hands.Length];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId);
            hands.CopyTo(b, 4);
            link.Send(Msg.Hands, b);
        }

        /// Host: goes after a copy of the world.
        static void TellAllHands()
        {
            var ids = Pcm.m_gameModel.m_survivorIds;
            for (int i = 0; i < ids.Count; i++)
                if (HandsOf(ids[i], out bool any) is { } hands && any) TellHands(hands);
        }

        static void HearHands(byte[] b)
        {
            if (b.Length < 21 || b.Length != 21 + b[20] * 48) throw new InvalidDataException("bad hands");
            if (BitConverter.ToInt32(b, 0) != worldId) return;
            var h = new Told { Who = FromBytes(b[4..20]), Worn = new List<(SerializableGuid, SerializableGuid, SerializableGuid)>() };
            for (int i = 21; i < b.Length; i += 48) h.Worn.Add((FromBytes(b[i..(i + 16)]), FromBytes(b[(i + 16)..(i + 32)]), FromBytes(b[(i + 32)..(i + 48)])));
            handsTold[Id2(h.Who)] = h;
        }

        /// Every frame while a world is played.
        static void WatchHands()
        {
            if (link == null) return;
            if (!PlayingTrip) { WatchClothes(); return; }
            try
            {
                float t = Time.realtimeSinceStartup;
                if (t < nextHands) return;
                nextHands = t + 0.1f;
                bool playing = !watching && !iAmDead && Mine != null;
                // First what was packed for the own survivor: once, afterwards the player decides.
                if (playing && handsTold.TryGetValue(Id2(tripOwn), out var own))
                {
                    if (!Hold(own, t) && own.Tries < 4) return;
                    handsTold.Remove(Id2(tripOwn));
                }
                if (!together) { handsKnown = null; return; }
                if (!partner.IsEmpty() && puppet != null && handsTold.TryGetValue(Id2(partner), out var theirs)) Hold(theirs, t);
                if (!playing || HandsOf(tripOwn, out _) is not { } now) return;
                if (handsKnown != null && now.AsSpan().SequenceEqual(handsKnown) && t - handsSent < HandsAgain) return;
                handsKnown = now; handsSent = t;
                TellHands(now);
            }
            catch (Exception e) { CoopMod.LogLimited("What is in the hands: " + e); }
        }

        /// True when this survivor holds what it should. The game changes things a moment after it was asked to, and asking twice undoes it.
        static bool Hold(Told h, float t)
        {
            var s = game.m_survivorManager.GetSurvivorById(h.Who);
            var root = RootOf(h.Who);
            var hands = root?.m_equipment; var model = s?.m_model.m_equipmentSlotsModel; var bag = s?.m_inventory;
            if (hands == null || root.m_isDisposed || model == null || bag?.m_model == null) return false;
            bool same = true;
            foreach (var (type, what, kind) in h.Worn)
                if (IsClothes(model, type)) Dress(root, model, type, what, kind); else same &= !Has(model, type) || Same(Worn(model, type), what);
            if (same) { h.Tries = 0; return true; }
            if (t < h.Next) return false;
            h.Next = t + 0.8f; h.Tries++;
            foreach (var (type, what, _) in h.Worn)
            {
                if (IsClothes(model, type) || !Has(model, type) || Same(Worn(model, type), what)) continue;
                if (what.IsEmpty()) { hands.Unequip(type); continue; }
                int at = IndexOf(bag, what);
                if (at >= 0) bag.UseItemAtIndex(at, s.Cast<IItemUser>());
            }
            return false;
        }
    }
}
