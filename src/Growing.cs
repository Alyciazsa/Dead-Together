using System;
using System.Collections.Generic;
using System.IO;
using ITDCoop.Net;
using Il2CppDRS.Game.Character.Operating;
using Il2CppDRS.Game.Environment.Interactable.Module.ShelterStationProviderModule;
using Il2CppDRS.Game.ShelterStations;
using Il2CppDRS.SerializableGuid;
using Items = Il2CppSystem.Collections.Generic.IReadOnlyList<Il2CppDRS.Model.Summary.ItemAndCountModel>;

namespace ITDCoop
{
    /// <summary>
    /// Garden, rain collector and distillery. When a phase ends, the game lets the work of that phase begin to grow. The copy of player 2
    /// does that step before the things of the shelter are there, so there it stayed planned for one phase. The host tells what grows,
    /// and the copy does the game's own step for whatever is missing.
    /// </summary>
    static unsafe partial class Online
    {
        const int GrowSize = 49; // station, slot, recipe, exchange
        static byte[] growsSent, growsHeard; static int growsWorld;

        static IEnumerable<(SerializableGuid Id, DelayedCraftingStation Station)> Growers()
        {
            if (stations == null) CurrentJobs(); // looks for them, they are remembered for some seconds
            foreach (var i in stations.ToArray()) if (i != null && i.m_stationModule?.TryCast<ShelterStationProviderModule>()?.m_shelterStation?.TryCast<DelayedCraftingStation>() is { m_model: not null } s) yield return (i.Guid, s);
        }

        static ExchangeOperation GrowsAt(DelayedCraftingStation s, int slot)
        {
            var ids = s.m_model.m_selectedOperationGuids;
            if (ids == null || slot >= ids.Count || ids[slot].IsEmpty()) return null;
            return game.m_operationsManager.m_operationsDict.TryGetValue(ids[slot], out var o) && o?.TryCast<ExchangeOperation>() is { m_model: { m_hasProduced: false } } x ? x : null;
        }

        /// Host, at home.
        static void TellGrows()
        {
            try
            {
                var m = new MemoryStream(); m.Write(BitConverter.GetBytes(worldId));
                foreach (var (id, s) in Growers())
                    for (int k = 0; k < s.m_model.m_selectedOperationGuids.Count && k < 255; k++)
                        if (GrowsAt(s, k) is { } x) { m.Write(Bytes(id)); m.WriteByte((byte)k); m.Write(Bytes(x.m_model.m_exchangeRecipeDefinitionGuid)); m.Write(Bytes(x.m_model.m_exchangeDataGuid)); }
                var b = m.ToArray();
                if (growsSent != null && b.AsSpan().SequenceEqual(growsSent)) return;
                growsSent = b; link.Send(Msg.Grows, b);
            }
            catch (Exception e) { CoopMod.LogLimited("What grows at home: " + e); }
        }

        static void HearGrows(byte[] b)
        {
            if (b.Length < 4 || (b.Length - 4) % GrowSize != 0 || b.Length > 4 + GrowSize * 256) throw new InvalidDataException("bad list of what grows");
            growsWorld = BitConverter.ToInt32(b, 0); growsHeard = b;
        }

        /// Player 2, at home.
        static void ApplyGrows()
        {
            if (growsHeard == null || growsWorld != worldId) return;
            var b = growsHeard; growsHeard = null;
            try
            {
                var here = new List<(SerializableGuid Id, DelayedCraftingStation Station)>(Growers()); int begun = 0;
                for (int i = 4; i < b.Length; i += GrowSize)
                {
                    var id = FromBytes(b[i..(i + 16)]); int slot = b[i + 16];
                    if (here.Find(x => Same(x.Id, id)).Station is not { } s || slot >= s.m_model.m_selectedOperationGuids.Count || GrowsAt(s, slot) != null) continue;
                    s.m_model.SetSelectedExchange(FromBytes(b[(i + 17)..(i + 33)]), FromBytes(b[(i + 33)..(i + 49)]), slot, new Il2CppSystem.Collections.Generic.List<Il2CppDRS.Model.Summary.ItemAndCountModel>().Cast<Items>());
                    s.ProcessWorkOnSlot(slot, null);
                    if (GrowsAt(s, slot) != null) begun++; else CoopMod.LogLimited("Something grows in the host's game, but not in this copy.");
                }
                if (begun > 0) CoopMod.Log.Msg($"{begun} at home grow in the host's game: begun here too.");
            }
            catch (Exception e) { CoopMod.LogLimited("What grows at home: " + e); }
        }
    }
}
