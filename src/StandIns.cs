using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Character.CharacterData.ShelterCharacter.Traits.TraitDefinitions;
using Il2CppDRS.Database.Character.CharacterData.Survivor;
using Il2CppDRS.Database.Items;
using Il2CppDRS.Database.Visuals.Survivors;
using Il2CppDRS.Game;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// The host's shelter can hold survivors, items and traits of a mod that player 2 does not have. The game can't load such a world. So player 2's game gets
    /// a stand-in for each of them first: something of its own of the same kind, under the number and the name the host's game uses. Only in memory, on player 2's PC.
    /// </summary>
    static unsafe partial class Online
    {
        /// Something the host's game knows. Base: the gender of a survivor, the category of an item.
        sealed class Known { public byte Kind; public SerializableGuid Id, Base; public string Name, Label; }

        static List<Known> theirContent;
        static bool contentSaid;
        static readonly List<UnityEngine.Object> standIns = new List<UnityEngine.Object>(); // kept, or the game's own cleaning takes them away

        static readonly string[] ContentKinds = { "survivor", "item", "trait" };

        static string Text(string key) { try { return string.IsNullOrEmpty(key) ? "" : OneLine(new Il2CppPikPok.Localisation.LocalisedValue(key).ToString(), 60); } catch { return ""; } }

        /// Survivors, items and traits a game knows, those of mods too.
        static List<Known> Content(GameMain g, bool labels)
        {
            var all = new List<Known>();
            var data = g?.m_balancingData; var looks = g?.m_visualsData;
            if (data == null) return all;
            void Add(byte kind, ScriptableObjectGuidProvider x, SerializableGuid of, Func<string> label)
            {
                if (x == null || x.Guid.IsEmpty()) return;
                string l = ""; if (labels) try { l = label() ?? ""; } catch { }
                all.Add(new Known { Kind = kind, Id = x.Guid, Base = of, Name = OneLine(x.name, 60), Label = l });
            }
            var survivors = data.SurvivorBalancing?.m_guidToDefinition;
            if (survivors != null) foreach (var kv in survivors)
                if (kv.Value is { } s) Add(0, s, s.m_genderType, () => looks.SurvivorsPresentationDatabase.TryGetValue(s.Guid, out var p) && p != null ? Text(p.m_nameKey) : "");
            var items = data.InventoryBalancing?.m_itemDict;
            if (items != null) foreach (var kv in items)
                if (kv.Value is { } i) Add(1, i, i.m_category == null ? default : i.m_category.Guid, () => looks.ItemVisualDatabase.m_uiData.TryGetValue(i.Guid, out var u) && u != null ? Text(u.m_displayName) : "");
            var traits = data.TraitsBalancingData?.m_characterTraitDefinitions?.DefinitionsByGuid;
            if (traits != null) foreach (var kv in traits) Add(2, kv.Value, default, () => "");
            return all;
        }

        static void WriteContent(BinaryWriter w)
        {
            List<Known> all = null;
            if (role == Role.Host)
                try { all = Content(game, true); }
                catch (Exception e) when (!IsGone(e)) { CoopMod.LogLimited("Listing survivors and items: " + e); }
            w.Write(all?.Count ?? 0);
            if (all != null) foreach (var x in all) { w.Write(x.Kind); w.Write(Bytes(x.Id)); w.Write(Bytes(x.Base)); w.Write(x.Name); w.Write(x.Label); }
        }

        static List<Known> ReadContent(BinaryReader r, int most)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > most / 35) throw new InvalidDataException("bad list of survivors and items");
            var all = new List<Known>();
            for (int i = 0; i < n; i++)
                all.Add(new Known { Kind = r.ReadByte(), Id = FromBytes(r.ReadBytes(16)), Base = FromBytes(r.ReadBytes(16)), Name = OneLine(r.ReadString(), 60), Label = OneLine(r.ReadString(), 60) });
            return all;
        }

        /// The game generates the survivors of a save here. The data they need is there, nothing of the world is on the screen yet.
        static void SurvivorsPrefix(SurvivorManager __instance, Il2CppSystem.Collections.Generic.IReadOnlyList<Il2CppDRS.Model.Survivor.SurvivorModel> modelsList)
        {
            if (role != Role.Guest || theirContent == null) return;
            AddStandIns();
            try
            {
                var all = modelsList?.TryCast<Il2CppSystem.Collections.Generic.List<Il2CppDRS.Model.Survivor.SurvivorModel>>();
                for (int i = 0; all != null && i < all.Count; i++)
                {
                    // What a save doesn't hold, like the stamina, is filled in from the survivor's data, and that was not there yet for a stand-in.
                    var m = all[i];
                    if (m == null || m.m_stamina != null) continue;
                    string Now() => $"hp={m.m_health?.Value} hunger={m.m_hunger?.Value} sleep={m.m_sleep?.Value} morale={m.m_morale?.Value} traits={m.m_characterTraits?.Count} slots={m.m_equipmentSlotsModel?.m_slots?.Count} stamina={m.m_stamina?.Value}";
                    string before = Now();
                    __instance.PopulateSurvivorModel(m);
                    CoopMod.Log.Msg($"Survivor {Hex(m.Guid)} filled in. Before: {before}, now: {Now()}");
                }
            }
            catch (Exception e) when (!IsGone(e)) { CoopMod.LogLimited("Filling in a stand-in: " + e); }
        }

        static void PatchStandIns(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(SurvivorManager), nameof(SurvivorManager.GenerateSurvivorsFromModels)), Hook(nameof(SurvivorsPrefix)));
        }

        /// Player 2, while the host's world loads: as soon as the data of the game is there.
        static void WatchStandIns() { if (loading && !worldLive) AddStandIns(); }

        static IntPtr standInsFor;

        static void AddStandIns()
        {
            if (role != Role.Guest || theirContent == null) return;
            try
            {
                var g = game != null ? game : Find<GameMain>();
                var data = g?.m_balancingData; var looks = g?.m_visualsData;
                if (data?.SurvivorBalancing?.m_guidToDefinition is not { Count: > 0 } || data.InventoryBalancing?.m_itemDict is not { Count: > 0 } || looks?.SurvivorsPresentationDatabase == null || looks.ItemVisualDatabase == null) return;
                if (standInsFor == g.Pointer) return;
                standInsFor = g.Pointer;
                var mine = Content(g, false);
                var known = new HashSet<(ulong, ulong)>(mine.Select(x => Id2(x.Id)));
                var missing = theirContent.Where(x => !known.Contains(Id2(x.Id))).ToList();
                if (!contentSaid)
                {
                    contentSaid = true;
                    CoopMod.Log.Msg($"The host's game knows {theirContent.Count} survivors, items and traits, {missing.Count} of them are not known here.");
                    for (int k = 0; k < ContentKinds.Length; k++)
                    {
                        var names = missing.Where(x => x.Kind == k).Select(x => x.Label.Length > 0 ? x.Label : x.Name).ToList();
                        if (names.Count > 0) CoopMod.Log.Warning($"Not known here, {ContentKinds[k]}s: " + Names(names, 40));
                    }
                }
                int made = 0;
                foreach (var x in missing)
                    try { StandIn(x, g, mine); made++; }
                    catch (Exception e) when (!IsGone(e)) { CoopMod.Log.Warning($"No stand-in for {ContentKinds[Math.Min((int)x.Kind, 2)]} {x.Name}: {Deepest(e)}"); }
                if (made > 0) CoopMod.Log.Msg($"{made} stand-ins are ready, they look like something this game has.");
            }
            catch (Exception e) when (!IsGone(e)) { CoopMod.LogLimited("Stand-ins: " + e); }
        }

        static T Copy<T>(T of, Known x) where T : ScriptableObjectGuidProvider
        {
            var c = UnityEngine.Object.Instantiate(of.Cast<UnityEngine.Object>()).Cast<T>();
            c.name = x.Name; c.m_guid = x.Id; c.hideFlags = HideFlags.DontUnloadUnusedAsset;
            standIns.Add(c);
            return c;
        }

        /// The game's files still have survivors of an old demo, who can't live any more.
        static bool Whole(SerializableGuid id, GameMain g) =>
            g.m_balancingData.SurvivorBalancing.m_guidToDefinition.TryGetValue(id, out var s) && s != null && !s.name.StartsWith("Pax", StringComparison.Ordinal)
            && s.m_staminaData != null && s.m_hungerData != null && s.m_sleepData != null && s.m_moraleData != null && s.m_attributes != null && s.m_skillTreeData != null
            && g.m_visualsData.SurvivorsPresentationDatabase.m_presentationDatas.TryGetValue(id, out var face) && face != null;

        /// The game shows a text only by its entry in the list of texts.
        static string NameFor(Known x)
        {
            string key = "DEAD_TOGETHER_" + Convert.ToHexString(Bytes(x.Id));
            Il2CppPikPok.Localisation.LocalisationManager.Instance.m_baseLocSet.m_stringTable[key] = new Il2CppPikPok.Localisation.StringTableEntry(key, x.Label.Length > 0 ? x.Label : x.Name);
            return key;
        }

        static void StandIn(Known x, GameMain g, List<Known> mine)
        {
            var data = g.m_balancingData; var looks = g.m_visualsData;
            var kind = mine.Where(y => y.Kind == x.Kind && (y.Kind != 0 || Whole(y.Id, g))).ToList();
            var same = kind.Where(y => Same(y.Base, x.Base)).ToList();
            if (same.Count == 0) same = kind;
            var like = same[Bytes(x.Id)[0] % same.Count];
            switch (x.Kind)
            {
                case 0:
                {
                    var all = data.SurvivorBalancing; var faces = looks.SurvivorsPresentationDatabase.m_presentationDatas;
                    var s = Copy(all.m_guidToDefinition[like.Id], x);
                    all.m_guidToDefinition[x.Id] = s;
                    if (faces.TryGetValue(like.Id, out var face) && face != null)
                    {
                        var p = Copy(face, x);
                        if (x.Label.Length > 0) p.m_nameKey = NameFor(x);
                        faces[x.Id] = p;
                    }
                    break;
                }
                case 1:
                {
                    var all = data.InventoryBalancing.m_itemDict; var icons = looks.ItemVisualDatabase;
                    all[x.Id] = Copy(all[like.Id], x);
                    if (icons.m_uiData.TryGetValue(like.Id, out var u) && u != null)
                        icons.m_uiData[x.Id] = new Il2CppDRS.Database.Visuals.Inventory.InventoryItemUIData { m_displayName = NameFor(x), m_description = "", m_icon = u.m_icon };
                    if (icons.m_audioData.TryGetValue(like.Id, out var a) && a != null) icons.m_audioData[x.Id] = a;
                    break;
                }
                case 2:
                {
                    // Does nothing here: what it changes, the host's game works out.
                    var all = data.TraitsBalancingData.m_characterTraitDefinitions.DefinitionsByGuid;
                    var t = Copy(all[like.Id], x);
                    t.m_effectPairs = new(0); t.m_listenerAndEffects = new(0); t.m_onAddedActions = new(0);
                    all[x.Id] = t;
                    break;
                }
            }
        }
    }
}
