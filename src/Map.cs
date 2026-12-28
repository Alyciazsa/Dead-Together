using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.ShelterStations;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.Game.Environment.Interactable.Module.ShelterStationProviderModule;
using Il2CppDRS.Game.ShelterStations;
using Il2CppDRS.SerializableGuid;
using ByteList = Il2CppSystem.Collections.Generic.List<byte>;
using ReadOnlyBytes = Il2CppSystem.Collections.Generic.IReadOnlyList<byte>;

namespace ITDCoop
{
    /// <summary>
    /// The map table in the shelter. In co-op two survivors can go scavenging from the start, one for each player,
    /// and player 2 picks their own map there.
    /// </summary>
    static unsafe partial class Online
    {
        static int CoopPlaces = 2;

        static bool mapReady;              // the map table that was already there when co-op started has its second place
        static readonly List<Outing> guestPicks = new List<Outing>(); // who player 2 sends where on the next trip. The host has the last word
        static byte[] sentPlans;           // host: what player 2 knows: their picks, then who of the host goes where
        static byte[] hostPlans;           // guest: the same
        static float nextPlans;

        static bool placesPatched;

        /// Always on, also without co-op: a save made during a co-op trip can have two survivors at the map table,
        /// and the second one would lose their place when that save is loaded without co-op.
        static void PatchPlaces(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(MapStation), nameof(MapStation.FillInSlotWithCapacity)), null,
                Hook(nameof(MapPlacesPostfix)));
        }

        /// Runs when the game asks a map table how many survivors it can send. The save is not touched: without co-op the game
        /// goes back to its own number, unless someone is already waiting at the extra place.
        static void MapPlacesPostfix(MapStation __instance, ByteList __0)
        {
            try
            {
                int want = role == Role.None ? 0 : CoopPlaces;
                var used = __instance.m_interactableMultiAssignmentModel?.m_operationsSlots;
                for (int i = 0; used != null && i < used.Count; i++) if (!used[i].IsEmpty()) want = Math.Max(want, i + 1);
                byte room = __0.Count > 0 ? __0[0] : (byte)1;
                while (__0.Count < want) __0.Add(room);
            }
            catch (Exception e) { CoopMod.LogLimited("Places at the map table: " + e); }
        }

        static bool IsMap(Interactable i) => i?.m_stationModule?.StationDefinition?.TryCast<MapStationDefinition>() != null;

        static MapStation MapTable()
        {
            var all = game.m_interactableManager.m_allInteractables;
            for (int i = 0; i < all.Count; i++)
                if (IsMap(all[i])) return all[i].m_stationModule.TryCast<ShelterStationProviderModule>()?.m_shelterStation?.TryCast<MapStation>();
            return null;
        }

        /// The map table counts its places when the shelter loads, so count again when co-op starts or stops in the shelter.
        static void RecountMapPlaces()
        {
            try
            {
                var table = MapTable();
                if (table == null) { CoopMod.Log.Msg("No map table in this shelter."); return; }
                var places = new ByteList();
                table.FillInSlotWithCapacity(places);
                table.m_assignmentModule.InitSlots(places.Cast<ReadOnlyBytes>());
                CoopMod.Log.Msg($"The map table can send {table.m_assignmentModule.SlotCount} survivor(s).");
            }
            catch (Exception e) { CoopMod.Log.Error("Places at the map table: " + e); }
        }

        // ---------- host ----------

        static Il2CppSystem.Collections.Generic.List<SerializableGuid> RunWho => game.m_scavengingSurvivorsManager.m_model.m_scavengingSurvivorIds;
        static Il2CppSystem.Collections.Generic.List<SerializableGuid> RunWhere => game.m_scavengingSurvivorsManager.m_model.m_scavengingLocationIds;

        /// Which of the host's trips goes to this location, or -1.
        static int HostGoesTo(SerializableGuid where)
        {
            var all = RunWhere;
            for (int i = 0; i < all.Count; i++) if (Same(all[i], where)) return i;
            return -1;
        }

        static int Places() => MapTable()?.m_assignmentModule.SlotCount ?? CoopPlaces;

        static bool IsPicked(SerializableGuid who) => guestPicks.Exists(x => Same(x.Who, who));

        /// Host: forgets the picks of survivors who can't go any more.
        static void CleanPicks()
        {
            guestPicks.RemoveAll(x =>
            {
                var s = game.m_survivorManager.GetSurvivorById(x.Who);
                if (s == null || s.Model.IsDead || s.Model.Left || !s.Model.OperationId.IsEmpty()) return true;
                var who = RunWho;
                for (int i = 0; i < who.Count; i++) if (Same(who[i], x.Who)) return true;
                return false;
            });
        }

        /// How many survivors player 2 may send. One place always stays for the host.
        static int GuestPlaces() => Math.Max(0, Places() - Math.Max(1, RunWho.Count));

        /// Host: player 2 picked a map for the survivor they play, or takes the pick back with an empty map.
        static void GuestPicked(SerializableGuid who, SerializableGuid where)
        {
            TryPick(who, where);
            if (worldLive && InShelter() && Same(who, guestSurvivor) && !IsPicked(who)) ReturnBag(who); // stays home, and so do the things
        }

        static void TryPick(SerializableGuid who, SerializableGuid where)
        {
            sentPlans = null; // always answer
            nextPlans = 0f;
            if (!worldLive || !InShelter() || who.IsEmpty() || !Same(who, guestSurvivor)) return;
            CleanPicks();
            if (!where.IsEmpty() && !CanReach(where)) { CoopMod.Say($"Player 2 can't go to {PlaceName(where)} from this shelter."); return; }
            int room = GuestPlaces();
            if (!where.IsEmpty() && (room == 0 || guestPicks.Exists(x => Same(x.Where, where))))
            {
                if (room == 0) CoopMod.Say("Player 2 wants to go too, but you already send everyone the map table allows.");
                return;
            }
            guestPicks.RemoveAll(x => Same(x.Who, who));
            if (where.IsEmpty()) { CoopMod.Say($"Player 2: {NameOf(who)} stays home."); return; }
            while (guestPicks.Count >= room) guestPicks.RemoveAt(guestPicks.Count - 1); // the table is full: this one goes instead of the last one
            guestPicks.Add(new Outing { Who = who, Where = where });
            CoopMod.Say(HostGoesTo(where) >= 0 ? $"Player 2 goes with you to {PlaceName(where)}." : $"Player 2 sends {NameOf(who)} to {PlaceName(where)}. Pick the same map to go together.");
        }

        /// The game would silently never start a trip to a place that is locked, closed or too far from this shelter.
        static bool CanReach(SerializableGuid where)
        {
            var places = game?.m_locationsManager;
            var model = places?.m_locationsModel;
            if (model == null || !model.m_unlockedLocations.Contains(where) || !places.m_locationidToLocation.ContainsKey(where)) return false;
            if (places.m_locationidToLocation[where].m_model.Unavailable) return false;
            return game.m_mapData.GetLocationByGuid<Il2CppDRS.Database.Levels.Map.MapShelterLocationData>(model.m_currentShelterLocationGuid)?.IsReachable(where) ?? false;
        }

        /// Host, in the shelter: tells player 2 who goes where.
        static void SendPlans()
        {
            if (Time.realtimeSinceStartup < nextPlans) return;
            nextPlans = Time.realtimeSinceStartup + 0.3f;
            CleanPicks();
            var who = RunWho; var where = RunWhere;
            var all = new List<Outing>(guestPicks);
            for (int i = 0; i < Math.Min(who.Count, where.Count); i++) all.Add(new Outing { Who = who[i], Where = where[i] });
            var b = new byte[2 + all.Count * 32];
            b[0] = (byte)guestPicks.Count;
            b[1] = (byte)Math.Max(0, GuestPlaces() - guestPicks.Count);
            for (int i = 0; i < all.Count; i++) { Bytes(all[i].Who).CopyTo(b, 2 + i * 32); Bytes(all[i].Where).CopyTo(b, 18 + i * 32); }
            Status = "Online co-op: playing" + (guestPicks.Count == 0 ? who.Count == 0 ? "" : ". Player 2 has not picked a map and would only watch the trip"
                : guestPicks.Count > 1 ? $". Player 2 sends {guestPicks.Count} survivors" : HostGoesTo(guestPicks[0].Where) >= 0 ? ". Player 2 goes with you" : who.Count == 0 ? ". Player 2 picked a map" : ". Player 2 picked another map");
            if (sentPlans != null && b.AsSpan().SequenceEqual(sentPlans)) return;
            sentPlans = b;
            link.Send(Msg.Plans, b);
        }

        /// The last step of sending a survivor. Stopping it later would leave that survivor standing at the map table without a trip.
        static bool SendScavengerPrefix(SerializableGuid __0, SerializableGuid __1)
        {
            try
            {
                if (GuestPlaying) { GuestPacked(__0, __1); return false; }
                if (!HostOnly()) return false;
                if (role != Role.Host || !worldLive) return true;
                if (IsGuests(__0)) { CoopMod.Say(IsPicked(__0) ? "Player 2 sends that survivor. Pick another one." : "That is player 2's survivor. Pick another one."); return false; }
                int others = 0;
                var who = RunWho;
                for (int i = 0; i < who.Count; i++) if (!Same(who[i], __0)) others++;
                CleanPicks();
                if (guestPicks.Count == 0 || others + 1 + guestPicks.Count <= Places()) return true;
                CoopMod.Say("Player 2 goes scavenging too, so there is no place for another survivor.");
                return false;
            }
            catch (Exception e) { CoopMod.LogLimited("Sending a survivor: " + e); return true; }
        }

        // ---------- guest ----------

        /// Player 2 presses "prepare" on the map: the game opens its packing screen.
        static bool PickedMapPrefix(SerializableGuid __0)
        {
            if (!GuestPlaying) return true;
            if (watching) { CoopMod.Say("You are only watching."); return false; }
            int other = guestPicks.FindIndex(x => Same(x.Where, __0) && !Same(x.Who, guestSurvivor));
            if (other >= 0) { CoopMod.Say($"{NameOf(guestPicks[other].Who)} already goes there for you."); return false; }
            if (hostPlans != null && hostPlans[1] == 0 && guestPicks.Count == 0) { CoopMod.Say("The host already sends everyone the map table allows."); return false; }
            game.m_scavengingSurvivorsManager.m_model.ClearDesiredItems(); // the host packs these again, not this PC
            AskHost(StockWork.Open, Array.Empty<byte>());
            return true;
        }

        /// Player 2 is done packing. This only picks the map, the host starts the trip.
        static void GuestPacked(SerializableGuid who, SerializableGuid where)
        {
            if (watching || !Same(who, guestSurvivor)) { CoopMod.Say("You can only send your own survivor."); return; }
            var b = new byte[32];
            Bytes(who).CopyTo(b, 0); Bytes(where).CopyTo(b, 16);
            link.Send(Msg.Pick, b);
            Il2CppPikPok.TreeFlowManager.FlowManager.Instance.Trigger("ShelterHud"); // like the game does
        }

        static bool Packing => Find<Il2CppDRS.Presentation.UI.Screens.ScavengeEquipScreen>() is { } s && s.isActiveAndEnabled;

        static void ReadPlans(byte[] b)
        {
            if (b.Length < 2 || (b.Length - 2) % 32 != 0 || b.Length > 2 + 32 * 32 || b[0] * 32 > b.Length - 2) throw new InvalidDataException("bad trip plans");
            var old = hostPlans;
            hostPlans = b;
            var before = new List<Outing>(guestPicks);
            guestPicks.Clear();
            var maps = new List<SerializableGuid>();
            for (int i = 2; i < b.Length; i += 32)
                if (i < 2 + b[0] * 32) guestPicks.Add(new Outing { Who = FromBytes(b[i..(i + 16)]), Where = FromBytes(b[(i + 16)..(i + 32)]) });
                else maps.Add(FromBytes(b[(i + 16)..(i + 32)]));
            if (!GuestPlaying || trip) return;
            bool mapsChanged = old == null ? maps.Count > 0 : !old.AsSpan(2 + old[0] * 32).SequenceEqual(b.AsSpan(2 + b[0] * 32));
            string host = maps.Count == 0 ? "The host has not picked a map yet." : "The host goes to " + string.Join(" and ", maps.ConvertAll(PlaceName)) + ".";
            var added = guestPicks.FindAll(x => !before.Exists(y => Same(x.Who, y.Who) && Same(x.Where, y.Where)));
            var gone = before.FindAll(x => !guestPicks.Exists(y => Same(x.Who, y.Who)));
            string say = "";
            foreach (var x in added) say += $"{NameOf(x.Who)} goes to {PlaceName(x.Where)}{(maps.Exists(y => Same(y, x.Where)) ? " together with the host" : "")}. ";
            foreach (var x in gone) say += $"{NameOf(x.Who)} stays home. ";
            if (added.Count > 0 && b[1] > 0) say += "Switch to another survivor to send one more. ";
            if (mapsChanged || say != "" && maps.Count == 0) say += host + (guestPicks.Count == 0 && maps.Count > 0 ? " Pick the same map at the map table to go along." : "");
            if (say == "" && old != null && b[1] == 0 && old.AsSpan().SequenceEqual(b)) say = "The host already sends everyone the map table allows.";
            if (say != "") CoopMod.Say(say.Trim());
        }

        static string PlaceName(SerializableGuid where)
        {
            try
            {
                if (game?.m_visualsData?.m_locationPresentationDatabase is { } all && all.TryGetLocationTexts(where, out var texts) && texts != null)
                {
                    string name = new Il2CppPikPok.Localisation.LocalisedValue(texts.m_displayNameKey).ToString();
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
            }
            catch (Exception e) { CoopMod.LogLimited("Name of a location: " + e); }
            return "a location without a name";
        }
    }
}
