using System;
using System.Collections.Generic;
using System.IO;
using ITDCoop.Net;
using SerializableGuid = Il2CppDRS.SerializableGuid.SerializableGuid;
using PriceTable = Il2CppSystem.Collections.Generic.Dictionary<Il2CppDRS.SerializableGuid.SerializableGuid, int>;

namespace ITDCoop
{
    /// <summary>
    /// What the game's own traders ask and pay. Their goods are a bag like any other and shared already, but each PC rolls the prices by itself
    /// when a trader comes. The host's prices count.
    /// </summary>
    static unsafe partial class Online
    {
        static readonly Dictionary<(ulong, ulong), byte[]> priceKnown = new Dictionary<(ulong, ulong), byte[]>(); // host: last told, guest: last heard
        static float priceAt;

        static void UpdatePrices()
        {
            float now = UnityEngine.Time.unscaledTime;
            if (now < priceAt) return;
            priceAt = now + 1f;
            if (link == null || game?.m_traderManager?.m_tradersModel?.m_traderModels is not { } all) return;
            foreach (var kv in all)
            {
                if (kv.Value?.m_stockPrices == null || kv.Value.m_wantPrices == null) continue;
                var id = Id2(kv.Key); priceKnown.TryGetValue(id, out var known);
                if (role != Role.Host && known == null) continue;
                var b = PriceList(kv.Key, kv.Value.m_stockPrices, kv.Value.m_wantPrices);
                if (known != null && b.AsSpan().SequenceEqual(known)) continue;
                if (role == Role.Host) { priceKnown[id] = b; link.Send(Msg.Prices, b); }
                else UsePrices(known);
            }
        }

        /// trader, how many of the first table, then item and price, first what they ask, then what they pay. Always in the same order.
        static byte[] PriceList(SerializableGuid trader, PriceTable asks, PriceTable pays)
        {
            using var m = new MemoryStream(); using var w = new BinaryWriter(m);
            w.Write(Bytes(trader)); w.Write((ushort)asks.Count);
            foreach (var table in new[] { asks, pays })
            {
                var rows = new List<(ulong, ulong, byte[], int)>();
                foreach (var q in table) { var k = Id2(q.Key); rows.Add((k.Item1, k.Item2, Bytes(q.Key), q.Value)); }
                rows.Sort((x, y) => x.Item1 != y.Item1 ? x.Item1.CompareTo(y.Item1) : x.Item2.CompareTo(y.Item2));
                foreach (var r in rows) { w.Write(r.Item3); w.Write(r.Item4); }
            }
            return m.ToArray();
        }

        static void HearPrices(byte[] b)
        {
            if (b.Length < 18 || b.Length > 18 + 2000 * 20 || (b.Length - 18) % 20 != 0 || BitConverter.ToUInt16(b, 16) * 20 > b.Length - 18) throw new InvalidDataException("bad prices");
            if (role == Role.Host) return;
            var id = Id2(FromBytes(b[0..16]));
            if (!priceKnown.ContainsKey(id) && priceKnown.Count >= 200) return;
            priceKnown[id] = b; priceAt = 0f;
        }

        static void UsePrices(byte[] b)
        {
            var trader = FromBytes(b[0..16]); var all = game.m_traderManager.m_tradersModel.m_traderModels;
            if (!all.TryGetValue(trader, out var it)) return;
            int asks = BitConverter.ToUInt16(b, 16), rows = (b.Length - 18) / 20;
            it.m_stockPrices.Clear(); it.m_wantPrices.Clear();
            for (int i = 0; i < rows; i++)
            {
                int at = 18 + i * 20; var item = FromBytes(b[at..(at + 16)]); int price = BitConverter.ToInt32(b, at + 16);
                if (i < asks) it.m_stockPrices[item] = price; else it.m_wantPrices[item] = price;
            }
            CoopMod.Log.Msg($"A trader's prices are the host's now ({rows}).");
        }
    }
}
