using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEngine;
using ITDCoop.Net;

namespace ITDCoop
{
    /// <summary>
    /// After a game update something this mod uses can be gone. At the start the mod goes through its own code and looks up everything it uses of the game.
    /// Co-op is made of parts: a part that misses something is turned off alone, and its name is told. Only what online co-op can't do without stops all of it.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Part
        {
            public string Name;
            public string[] Starts;                        // its methods that the rest of the mod calls. All that only they need belongs to the part
            public Action<HarmonyLib.Harmony> Hooks;
            public Msg[] Mail = Array.Empty<Msg>();        // messages that only this part reads
            public HarmonyLib.Harmony Own;
            public string Why;                             // off: what is missing
            public bool Off => Why != null;
        }

        static readonly Part
            TradePart = new Part { Name = "trading", Hooks = h => PatchTrade(h), Mail = new[] { Msg.Trade }, Starts = new[] { nameof(PatchTrade), nameof(UpdateTrade), nameof(HideTradeScreen), nameof(HearTrade) } },
            DownPart = new Part { Name = "going down and helping up", Hooks = h => PatchDown(h), Mail = new[] { Msg.Down, Msg.Help, Msg.Rules }, Starts = new[] { nameof(PatchDown), nameof(UpdateDown), nameof(ResetDown), nameof(HearDown), nameof(HearHelp), nameof(TellRules), nameof(HearRules) } },
            CrowdPart = new Part { Name = "more zombies", Hooks = h => PatchCrowd(h), Starts = new[] { nameof(PatchCrowd), nameof(MoreZombies), nameof(NoMoreZombies) } },
            HealPart = new Part { Name = "healing each other, food and slow healing", Hooks = h => PatchHeal(h), Mail = new[] { Msg.Heal }, Starts = new[] { nameof(PatchHeal), nameof(UpdateHeal), nameof(ResetHeal), nameof(GoesOn), nameof(HearHeal) } },
            ChatPart = new Part { Name = "text chat", Mail = new[] { Msg.Chat }, Starts = new[] { nameof(UpdateChat), nameof(ResetChat), nameof(HearChat), nameof(BuildChat) } },
            GamesPart = new Part { Name = "public games", Starts = new[] { nameof(TellGame), nameof(SetRoom), nameof(OpenGames), nameof(GamesPage), nameof(ShowOpen), nameof(UpdateOpen) } },
            BarkPart = new Part { Name = "speech bubbles", Hooks = h => PatchBarks(h), Mail = new[] { Msg.Bark }, Starts = new[] { nameof(PatchBarks), nameof(WatchBubbles), nameof(HearBark) } },
            FirePart = new Part { Name = "friendly fire", Hooks = h => PatchFriendlyFire(h), Starts = new[] { nameof(PatchFriendlyFire) } },
            FlyingPart = new Part { Name = "thrown things", Hooks = h => PatchFlying(h), Mail = new[] { Msg.Thrown }, Starts = new[] { nameof(PatchFlying), nameof(WatchFlying), nameof(HearThrown) } },
            KnowledgePart = new Part { Name = "shared knowledge", Hooks = h => { PatchKnowledge(h); PatchNumbers(h); }, Mail = new[] { Msg.Knowledge }, Starts = new[] { nameof(PatchKnowledge), nameof(PatchNumbers), nameof(HearKnowledge) } },
            LeavingPart = new Part { Name = "skills, and changes to survivors at home", Hooks = h => PatchLeaving(h), Mail = new[] { Msg.Left, Msg.Shape, Msg.Dog, Msg.Skill }, Starts = new[] { nameof(PatchLeaving), nameof(WatchShapes), nameof(HearLeft), nameof(HearShape), nameof(HearDog), nameof(HearSkill) } },
            ShakePart = new Part { Name = "separate screen shake", Hooks = h => PatchShake(h), Starts = new[] { nameof(PatchShake) } },
            TalkPart = new Part { Name = "talks with people you meet", Hooks = h => PatchTalk(h), Mail = new[] { Msg.Talk, Msg.Recruit }, Starts = new[] { nameof(PatchTalk), nameof(HearTalk), nameof(HearRecruit) } },
            SpotPart = new Part { Name = "events at places on a map", Hooks = h => PatchSpots(h), Mail = new[] { Msg.Spot, Msg.Scene }, Starts = new[] { nameof(PatchSpots), nameof(HearSpot), nameof(HearScene) } },
            QuestPart = new Part { Name = "quests of both survivors", Hooks = h => PatchQuests(h), Mail = new[] { Msg.Steps, Msg.PlanStep }, Starts = new[] { nameof(PatchQuests), nameof(HearSteps), nameof(UpdateSteps), nameof(UpdateFigures), nameof(UpdateQuestThings) } },
            LuckPart = new Part { Name = "same chance on both PCs", Hooks = h => PatchLuck(h), Mail = new[] { Msg.Chance }, Starts = new[] { nameof(PatchLuck), nameof(HearChance) } },
            StrollPart = new Part { Name = "survivors walking around in the shelter", Hooks = h => PatchShelter(h), Mail = new[] { Msg.Stroll }, Starts = new[] { nameof(PatchShelter), nameof(WatchStrolls), nameof(HearStroll) } },
            WatchedPart = new Part { Name = "scenes of a quest for both players", Hooks = h => PatchScenes(h), Mail = new[] { Msg.Watched, Msg.Cams }, Starts = new[] { nameof(PatchScenes), nameof(HearWatched), nameof(UpdateCams), nameof(HearCams), nameof(UpdateScene), nameof(UpdateGuide) } },
            TalkerPart = new Part { Name = "people of a map one can talk to", Mail = new[] { Msg.Talker }, Starts = new[] { nameof(UpdateTalkers), nameof(HearTalker) } },
            RhythmPart = new Part { Name = "dangers that come and go", Mail = new[] { Msg.Rhythm }, Starts = new[] { nameof(TellRhythms), nameof(HearRhythms) } },
            HandsPart = new Part { Name = "what the other survivor holds and wears", Mail = new[] { Msg.Hands }, Starts = new[] { nameof(WatchHands), nameof(HearHands) } },
            ClipPart = new Part { Name = "new animations", Mail = new[] { Msg.Clip }, Starts = new[] { nameof(WatchClips), nameof(HearClip) } },
            NoisePart = new Part { Name = "noises and pushes of other mods", Hooks = h => PatchNoises(h), Mail = new[] { Msg.Noise, Msg.Push }, Starts = new[] { nameof(PatchNoises), nameof(HearNoise), nameof(HearPush), nameof(WatchPushes) } },
            EventPart = new Part { Name = "events at home that a mod adds", Hooks = h => PatchEvents(h), Mail = new[] { Msg.Events }, Starts = new[] { nameof(PatchEvents), nameof(HearEvents) } },
            PosePart = new Part { Name = "poses that a mod makes by itself", Mail = new[] { Msg.Pose, Msg.PoseMask }, Starts = new[] { nameof(BeforeMods), nameof(AfterMods), nameof(HearPose), nameof(HearPoseMask) } },
            MapPart = new Part { Name = "comparing what is in a map", Mail = new[] { Msg.Map }, Starts = new[] { nameof(WatchMap), nameof(HearMap) } },
            LayoutPart = new Part { Name = "things that a mod puts on a map", Hooks = h => PatchLayouts(h), Mail = new[] { Msg.Layout }, Starts = new[] { nameof(PatchLayouts), nameof(HearLayout) } },
            ScanPart = new Part { Name = "scan of other mods", Starts = new[] { nameof(WatchScan) } },
            DodgePart = new Part { Name = "dodging and running of the other survivor", Hooks = h => PatchDodge(h), Starts = new[] { nameof(PatchDodge) } },
            MenuPart = new Part { Name = "co-op in the main menu", Starts = new[] { nameof(RunMenu) } },
            OptionPart = new Part { Name = "the settings popup", Starts = new[] { nameof(UpdateOptions) } },
            CardPart = new Part { Name = "player cards at the bottom left", Starts = new[] { nameof(UpdateCards) } },
            TagPart = new Part { Name = "names above the survivors", Starts = new[] { nameof(UpdateTags) } },
            LinePart = new Part { Name = "messages in the game's style", Starts = new[] { nameof(ShowLines), nameof(UpdateBlack) } },
            SteamPart = new Part { Name = "joining through Steam", Starts = new[] { nameof(RunSteam) } },
            ModsPart = new Part { Name = "comparing mods", Mail = new[] { Msg.Mods }, Starts = new[] { nameof(TellMods), nameof(HearMods), nameof(WatchMods) } },
            StandInPart = new Part { Name = "stand-ins for things of other mods", Hooks = h => PatchStandIns(h), Starts = new[] { nameof(PatchStandIns), nameof(WatchStandIns) } },
            PlacesPart = new Part { Name = "a second survivor on trips from the start", Hooks = h => PatchPlaces(h), Starts = new[] { nameof(PatchPlaces) } },
            PricePart = new Part { Name = "the same prices at traders", Mail = new[] { Msg.Prices }, Starts = new[] { nameof(UpdatePrices), nameof(HearPrices) } },
            CountPart = new Part { Name = "achievements for both players", Hooks = h => PatchCounts(h), Mail = new[] { Msg.Counted }, Starts = new[] { nameof(PatchCounts), nameof(UpdateCounts), nameof(HearCounted) } },
            PlanPart = new Part { Name = "the main quest on the screen", Starts = new[] { nameof(UpdateMainPlan) } };

        static readonly Part[] Parts = { TradePart, PricePart, DownPart, CrowdPart, HealPart, TalkerPart, ChatPart, GamesPart, BarkPart, FlyingPart, FirePart, KnowledgePart, LeavingPart, ShakePart, TalkPart, SpotPart, QuestPart, LuckPart, RhythmPart, StrollPart, WatchedPart, HandsPart, ClipPart, NoisePart, EventPart, PosePart, MapPart, LayoutPart, ScanPart, DodgePart, MenuPart, OptionPart, CardPart, TagPart, LinePart, SteamPart, ModsPart, StandInPart, PlacesPart, CountPart, PlanPart };

        static HarmonyLib.Harmony patcher;
        static void RunMenu() => UpdateMenu(patcher);
        static void RunSteam() => UpdateSteam(patcher);

        internal static bool Lines(string first, string second)
        {
            bool drawn = false; // else the plain ones are drawn
            Do(LinePart, () => { UpdateBlack(); drawn = ShowLines(first, second); });
            return drawn;
        }

        internal static void Tags() => Do(TagPart, UpdateTags);

        // ---------- the check ----------

        static Task checking;
        static readonly Dictionary<string, string> gone = new Dictionary<string, string>(); // own method of this class, what it misses
        static readonly List<string> goneElsewhere = new List<string>();                   // needed by the rest of the mod
        static string checkResult;
        static Regex pretend; // test: things that count as missing

        internal static void StartCheck()
        {
            checking = Task.Run(Check);
        }

        /// Waits for the check, then says once what it found.
        static void EndCheck()
        {
            if (checking == null) return;
            try { checking.GetAwaiter().GetResult(); }
            catch (Exception e) { CoopMod.Log.Warning("The self-check did not finish, that alone changes nothing: " + e); }
            checking = null;
            if (checkResult != null) CoopMod.Log.Msg(checkResult);
            foreach (var p in Parts) if (p.Off) CoopMod.Log.Warning($"Off with this game version: {p.Name}. Missing: {p.Why}");
            foreach (var x in goneElsewhere) CoopMod.Log.Warning("The game changed something that co-op uses: " + x);
        }

        static void WatchCheck() { if (checking != null && checking.IsCompleted) EndCheck(); }

        /// For the player: empty when everything works.
        static string OffNote()
        {
            var off = Parts.Where(p => p.Off).Select(p => p.Name).ToList();
            return off.Count == 0 ? "" : "The game changed. Off until the mod is updated: " + Names(off, 3) + ".";
        }

        static bool IsGone(Exception e)
        {
            for (; e != null; e = e.InnerException) if (e is MissingMemberException or TypeLoadException or EntryPointNotFoundException) return true;
            return false;
        }

        static string Deepest(Exception e) { while (e.InnerException != null) e = e.InnerException; return OneLine(e.Message, 200); }

        static void TurnOff(Part p, string why)
        {
            if (p.Off) return;
            p.Why = why;
            try { p.Own?.UnpatchSelf(); } catch (Exception e) { CoopMod.Log.Warning("Taking back the hooks: " + e); }
            p.Own = null;
            CoopMod.Log.Warning($"Off with this game version: {p.Name}. Missing: {why}");
            if (checking == null) CoopMod.Say("The game changed. Off until the mod is updated: " + p.Name + ".");
        }

        /// One part does its work of this frame. What goes wrong there does not reach the others.
        static void Do(Part p, Action work)
        {
            if (p.Off) return;
            try { work(); }
            catch (InvalidDataException) { throw; }
            catch (Exception e) when (IsGone(e)) { TurnOff(p, Deepest(e)); }
            catch (Exception e) { CoopMod.LogLimited(p.Name + ": " + e); }
        }

        /// The hooks of a part, all or none.
        static void HookPart(HarmonyLib.Harmony h, Part p)
        {
            if (p.Off || p.Own != null) return;
            p.Own = new HarmonyLib.Harmony(h.Id + "." + Array.IndexOf(Parts, p));
            try { p.Hooks(p.Own); }
            catch (Exception e) { TurnOff(p, Deepest(e)); }
        }

        static Part PartOf(Msg m) => Parts.FirstOrDefault(p => Array.IndexOf(p.Mail, m) >= 0);

        /// A method of the game to hook.
        static MethodInfo Target(Type t, string name)
        {
            if (pretend != null && pretend.IsMatch(t.Name + "." + name)) throw new MissingMethodException(t.Name, name);
            return HarmonyLib.AccessTools.DeclaredMethod(t, name) ?? throw new MissingMethodException(t.Name, name);
        }

        /// A hook that can't run would stop the game's own method too.
        static HarmonyLib.HarmonyMethod Hook(string name)
        {
            if (gone.TryGetValue(name, out var what)) throw new MissingMethodException(what);
            return new HarmonyLib.HarmonyMethod(typeof(Online).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static) ?? throw new MissingMethodException(nameof(Online), name));
        }

        // ---------- reading the own code ----------

        static readonly OpCode[] one = new OpCode[256], two = new OpCode[256];

        /// Runs beside the game: it only looks things up and calls nothing.
        static void Check()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var f in typeof(OpCodes).GetFields())
                if (f.GetValue(null) is OpCode o) { if (o.Size == 1) one[o.Value & 255] = o; else two[o.Value & 255] = o; }

            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            var asm = typeof(Online).Assembly;
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }

            var calls = new Dictionary<MethodBase, List<MethodBase>>();
            var bad = new Dictionary<MethodBase, string>();
            var named = new Dictionary<string, MethodBase>();
            int looked = 0;
            foreach (var t in types)
            {
                MethodBase[] ms;
                try { ms = t.GetMethods(all).Cast<MethodBase>().Concat(t.GetConstructors(all)).ToArray(); }
                catch (Exception e) when (IsGone(e)) { goneElsewhere.Add(Deepest(e)); continue; } // a signature
                foreach (var m in ms) { calls[m] = new List<MethodBase>(); if (t == typeof(Online)) named[m.Name] = m; }
            }
            foreach (var m in calls.Keys.ToArray())
            {
                string missing = null;
                try { looked += Read(m, asm, named, calls[m], ref missing); }
                catch (Exception e) when (IsGone(e)) { missing = Deepest(e); }
                if (missing != null) { bad[m] = missing; if (m.DeclaringType == typeof(Online)) gone[m.Name] = missing; }
            }

            // Whose is it? What the rest reaches without going through a part is not the part's alone.
            var starts = new Dictionary<MethodBase, Part>();
            foreach (var p in Parts) foreach (var s in p.Starts) if (named.TryGetValue(s, out var m)) starts[m] = p;
            HashSet<MethodBase> Reach(IEnumerable<MethodBase> from, bool intoParts)
            {
                var seen = new HashSet<MethodBase>(from); var todo = new Stack<MethodBase>(seen);
                while (todo.Count > 0)
                    foreach (var x in calls[todo.Pop()])
                        if (calls.ContainsKey(x) && (intoParts || !starts.ContainsKey(x)) && seen.Add(x)) todo.Push(x);
                return seen;
            }
            var called = new HashSet<MethodBase>(calls.Values.SelectMany(x => x));
            var rest = Reach(calls.Keys.Where(m => !called.Contains(m) && !starts.ContainsKey(m)), false);
            foreach (var x in bad)
                if (rest.Contains(x.Key) && !goneElsewhere.Contains(x.Value)) goneElsewhere.Add(x.Value);
            foreach (var p in Parts)
            {
                var own = Reach(p.Starts.Where(named.ContainsKey).Select(s => named[s]), false);
                own.ExceptWith(rest);
                foreach (var m in own) if (bad.TryGetValue(m, out var what)) { p.Why = what; break; }
            }
            checkResult = $"Self-check: {looked} uses of the game looked up in {clock.ElapsedMilliseconds} ms, " + (bad.Count == 0 ? "nothing is missing." : $"{bad.Count} functions of this mod miss something.");
        }

        /// Everything one method uses. Own methods go to the list, the first thing that is gone comes back.
        static int Read(MethodBase m, Assembly asm, Dictionary<string, MethodBase> named, List<MethodBase> calls, ref string missing)
        {
            var body = m.GetMethodBody();
            var il = body?.GetILAsByteArray();
            if (il == null) return 0;
            foreach (var v in body.LocalVariables) _ = v.LocalType;
            var ofType = m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
            var ofMethod = m.IsGenericMethod ? m.GetGenericArguments() : null;
            int n = 0;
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
                    case OperandType.InlineString:
                        // Hooks are named by text.
                        if (named.TryGetValue(m.Module.ResolveString(BitConverter.ToInt32(il, i)), out var hook) && hook != m) calls.Add(hook);
                        i += 4; break;
                    case OperandType.InlineMethod: case OperandType.InlineField: case OperandType.InlineType: case OperandType.InlineTok:
                    {
                        int token = BitConverter.ToInt32(il, i); i += 4;
                        try
                        {
                            var x = m.Module.ResolveMember(token, ofType, ofMethod);
                            if (x is MethodInfo { IsGenericMethod: true } g) x = g.GetGenericMethodDefinition();
                            var owner = x as Type ?? x.DeclaringType;
                            if (owner?.Assembly == asm)
                            {
                                if (x is MethodBase own) calls.Add(own);
                                if (typeof(System.Runtime.CompilerServices.IAsyncStateMachine).IsAssignableFrom(owner) || owner.Name.StartsWith("<") && typeof(System.Collections.IEnumerator).IsAssignableFrom(owner))
                                    calls.AddRange(owner.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly));
                                break;
                            }
                            n++;
                            if (pretend != null && pretend.IsMatch(owner?.Name + "." + x.Name)) missing ??= owner?.Name + "." + x.Name;
                        }
                        catch (Exception e) when (IsGone(e)) { missing ??= Deepest(e); }
                        break;
                    }
                    default: i += 4; break;
                }
            }
            return n;
        }
    }
}
