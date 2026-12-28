using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ITDCoop
{
    /// <summary>
    /// Reads the code of every other mod and lists which functions of the running game it calls. Nothing of the mod is run for that.
    /// What only builds new items, survivors or texts at the start is the same on both PCs and is left out.
    /// </summary>
    static unsafe partial class Online
    {
        /// How a change that another mod makes reaches the other PC.
        enum Way { Each, None, Now, Later }

        sealed class Scan
        {
            public string Name, Version;
            public int Functions, Millis;
            public readonly Dictionary<MethodBase, HashSet<MethodBase>> Calls = new Dictionary<MethodBase, HashSet<MethodBase>>(); // function of the game, who calls it
            public readonly HashSet<MethodBase> Hooks = new HashSet<MethodBase>();                                                 // functions of the game it changes
            public string Trouble;
            public bool Bones;            // it turns or moves parts of the scene by itself, which can be the bones of a survivor
        }

        static readonly List<Scan> scans = new List<Scan>();
        static Task scanning;
        static bool scanTold;

        // Only asks, or only makes something new that nobody uses yet.
        static readonly Regex asks = new Regex(@"^(get_|op_|\.c|Get|TryGet|Find|Is|Has|Can|Should|Count|First|Any|Compare|Contains|Evaluate|Equals|ToString|Generate(Damage|Event)$|Initiali[sz]e$)|_(TryGet|Get|Is|Has|Can|Any|Generate)[A-Za-z]*$|(Exists|InProgress|InStruggle|WillSucceed)$");
        static readonly Regex plans = new Regex(@"^Il2CppDRS\.Game\.(Actions|Conditions|ContextProviders)\b");

        // What is kept the same by looking at the result, whoever changed it.
        static readonly (Regex What, Way How)[] watched =
        {
            // Zombies and helpers: only the PC that leads does it (ModTap.cs), the other one is told the result. Events at home: ModEvents.cs.
            (new Regex(@"^(CharacterInputsRef\.|NpcStatus\.|ExecutionSequence\.|AAiEntity\.|ShelterEventManager\.EnqueueEvent|ClampedObservableFloat\.|Damage\.)"), Way.Now),
            // The mod makes these parts of a survivor, a talk or a picture on each PC by itself, in the same way.
            (new Regex(@"^(ACharacterState\.(AddChildState|AddTransition|set_m_systemsList)|ACharacterNoise\.set_|EquipmentHelper\.set_EmptyEquipmentSlots|ExposedIconModule\.|InteractableSimplePriorityModule\.set_m_data|NpcConversationObject\.set_|AiConversationSystem\.set_|CriticalExecuteChanceDamageComponent\.|IAudioPlayer\.|NonPlayableCharacterManager\.SpawnNpc)"), Way.Each),
            (new Regex(@"^(MotorControls|CharacterAnimation|AnimancerComponent|AnimancerLayer)\."), Way.Now),
            // What lies on a map: the PC that leads tells it before the things appear (Layouts.cs).
            (new Regex(@"^(LootPopulator|LootManager|LootLayoutModel|LootPointModel|LocationModel)\."), Way.Now),
            (new Regex(@"^(Inventory|InventoryStack|InventoryStackModel|InventoryItem|EquipmentSlotModel|EquipmentModel|DurabilityItemComponent|IAmmoProvider|AmmoComponent|DepleteDurability\w*)\."), Way.Now),
            (new Regex(@"^(BarkManager|IBarkSequencePlayer|INoiseRegister|ICollisionReceiver|SharedKnowledgeHandler|IInteractable\w*Module|BargeVolume)\."), Way.Now),
            (new Regex(@"^(CharacterTraitSystem|RelationshipHandler|IRelationshipHandler|RomanceOutcomeHandler|IRomanceOutcomeHandler|SurvivorPairRelationshipModel|SurvivorManager|PlansManager|IPlan|LocationsManager|GameModel|RecruitmentModel|\w*ShelterEventsModel|CycleEventsResultsModel|AWorkstation)\."), Way.Later),
        };

        static bool ChangesGame(MethodBase m)
        {
            string at = m.DeclaringType?.FullName ?? "";
            return (at.StartsWith("Il2CppDRS.Game.") || at.StartsWith("Il2CppDRS.Model.") || at.StartsWith("Il2CppAnimancer.")) && !plans.IsMatch(at) && !asks.IsMatch(m.Name);
        }

        static string Short(MethodBase m) => Regex.Replace(m.DeclaringType?.Name ?? "?", "`.*", "") + "." + Regex.Replace(m.Name, "^(DRS_|PikPok_).*_", "");

        static Way WayOf(MethodBase m, HashSet<MethodBase> ours)
        {
            if (ours.Contains(m)) return Way.Now;
            string s = Short(m);
            foreach (var (what, how) in watched) if (what.IsMatch(s)) return how;
            return Way.None;
        }

        /// A mod made for two players says so: [assembly: AssemblyMetadata("DeadTogether", "own")]. Nothing in it is held back.
        static bool KnowsUs(Assembly a) { try { return a.GetCustomAttributes<AssemblyMetadataAttribute>().Any(x => x.Key == "DeadTogether" && x.Value == "own"); } catch { return false; } }

        /// Runs beside the game, after all mods are loaded.
        static void StartScan()
        {
            if (scanning != null) return;
            var mods = MelonLoader.MelonBase.RegisteredMelons.Where(m => m?.Info != null && m is not CoopMod).Select(m => (m.Info.Name, m.Info.Version, m.MelonAssembly?.Assembly)).ToList();
            scanning = Task.Run(() =>
            {
                Codes();
                foreach (var (name, version, asm) in mods) if (asm != null && !KnowsUs(asm)) lock (scans) scans.Add(ScanMod(name, version, asm));
            });
        }

        static Scan ScanMod(string name, string version, Assembly asm)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var scan = new Scan { Name = OneLine(name, 60), Version = OneLine(version, 30) };
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); scan.Trouble = "some of its classes don't load"; }
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var t in types)
            {
                MethodBase[] ms;
                try { ms = t.GetMethods(all).Cast<MethodBase>().Concat(t.GetConstructors(all)).ToArray(); }
                catch (Exception) { scan.Trouble = "some of its functions can't be read"; continue; }
                foreach (var m in ms)
                    try
                    {
                        scan.Functions++;
                        foreach (var x in Uses(m))
                        {
                            if (x.DeclaringType?.FullName == "UnityEngine.Transform" && x.Name is "set_localRotation" or "set_rotation" or "set_localEulerAngles" or "set_eulerAngles" or "SetLocalPositionAndRotation" or "SetPositionAndRotation" or "Rotate") scan.Bones = true;
                            if (x is MethodBase to && ChangesGame(to)) { if (!scan.Calls.TryGetValue(to, out var from)) scan.Calls[to] = from = new HashSet<MethodBase>(); from.Add(m); }
                        }
                    }
                    catch (Exception) { scan.Trouble = "some of its functions can't be read"; }
            }
            scan.Millis = (int)clock.ElapsedMilliseconds;
            return scan;
        }

        static void Codes()
        {
            foreach (var f in typeof(OpCodes).GetFields())
                if (f.GetValue(null) is OpCode o) { if (o.Size == 1) one[o.Value & 255] = o; else two[o.Value & 255] = o; }
        }

        /// Everything a function calls. What can't be found is left out.
        static IEnumerable<MemberInfo> Uses(MethodBase m)
        {
            var il = m.GetMethodBody()?.GetILAsByteArray();
            if (il == null) yield break;
            var ofType = m.DeclaringType is { IsGenericType: true } g ? g.GetGenericArguments() : null;
            var ofMethod = m.IsGenericMethod ? m.GetGenericArguments() : null;
            for (int i = 0; i < il.Length;)
            {
                var op = il[i] == 0xFE ? two[il[i + 1]] : one[il[i]];
                i += op.Size;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: i++; break;
                    case OperandType.InlineVar: i += 2; break;
                    case OperandType.InlineI8: case OperandType.InlineR: i += 8; break;
                    case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                    case OperandType.InlineMethod:
                    {
                        MemberInfo x = null;
                        try { x = m.Module.ResolveMember(BitConverter.ToInt32(il, i), ofType, ofMethod); } catch (Exception) { }
                        i += 4;
                        if (x != null) yield return x;
                        break;
                    }
                    default: i += 4; break;
                }
            }
        }

        /// The game's functions that Dead Together itself listens to: what a mod does there is told to the other PC.
        static HashSet<MethodBase> OurHooks(out Dictionary<string, HashSet<MethodBase>> others)
        {
            var ours = new HashSet<MethodBase>(); others = new Dictionary<string, HashSet<MethodBase>>();
            foreach (var m in HarmonyLib.Harmony.GetAllPatchedMethods().ToArray())
            {
                var info = HarmonyLib.Harmony.GetPatchInfo(m);
                if (info == null) continue;
                foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers))
                {
                    var asm = p.PatchMethod?.DeclaringType?.Assembly;
                    if (asm == null) continue;
                    if (asm == typeof(Online).Assembly) { ours.Add(m); continue; }
                    string at = m.DeclaringType?.FullName ?? "";
                    if (!at.StartsWith("Il2CppDRS.")) continue;
                    string key = asm.GetName().Name;
                    if (!others.TryGetValue(key, out var set)) others[key] = set = new HashSet<MethodBase>();
                    set.Add(m);
                }
            }
            return ours;
        }

        static void WatchScan()
        {
            if (scanning == null) StartScan();
            else if (!scanTold && patched) TellScan();
        }

        /// Once, when co-op has put in its own hooks: what will be the same on both PCs, mod by mod.
        static void TellScan()
        {
            if (scanTold || scanning == null || !scanning.IsCompleted) return;
            scanTold = true;
            if (scanning.Exception != null) CoopMod.Log.Warning("The scan of the other mods did not finish: " + Deepest(scanning.Exception));
            foreach (var l in ScanReport(false)) CoopMod.Log.Msg(l);
            TapMods();
            WatchBodies();
        }

        static IEnumerable<string> ScanReport(bool full)
        {
            var ours = OurHooks(out var others);
            foreach (var s in scans)
            {
                var way = s.Calls.Keys.ToLookup(m => WayOf(m, ours));
                int n = s.Calls.Count;
                string more = s.Trouble == null ? "" : " (" + s.Trouble + ")";
                if (n == 0) { yield return $"Mod scan: {s.Name} {s.Version}: doesn't change the running game, nothing to sync{more}."; continue; }
                string List(Way w, int max) => Names(way[w].Select(Short).Distinct().OrderBy(x => x).ToList(), max);
                yield return $"Mod scan: {s.Name} {s.Version}: {n} ways to change the running game in {s.Functions} functions, read in {s.Millis} ms{more}. " +
                    $"{way[Way.Now].Count()} are the same on both PCs at once, {way[Way.Later].Count()} with the next day or trip, {way[Way.Each].Count()} the mod does on each PC by itself, {way[Way.None].Count()} are not synced" +
                    (way[Way.None].Any() ? ": " + List(Way.None, full ? 200 : 8) : "") + ".";
                if (full) { yield return "  at once: " + List(Way.Now, 200); yield return "  later: " + List(Way.Later, 200); yield return "  each PC: " + List(Way.Each, 200); }
            }
            if (full) foreach (var o in others) yield return $"  hooks of {o.Key}: " + Names(o.Value.Select(m => (ours.Contains(m) ? "+" : "") + Short(m)).OrderBy(x => x).ToList(), 200);
        }
    }
}
