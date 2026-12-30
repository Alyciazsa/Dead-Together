using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;

namespace ITDCoop
{
    /// <summary>
    /// The places in other mods that change the running game, found by the scan. Before such a call Dead Together is asked whether it may happen on this PC.
    /// Both PCs run the same mod, so without this both would steer the same zombie or helper, each in its own way. A no only skips that one call.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Gate
        {
            public string Mod, Name;
            public MethodBase Call;
            public bool Look;             // only something to see or hear
            public int Asked, Skipped;
        }

        static readonly List<Gate> gates = new List<Gate>();
        static bool tapped;
        static HarmonyLib.Harmony tapper;

        static bool OnlyLooks(MethodBase m)
        {
            string at = m.DeclaringType?.FullName ?? "";
            return at.StartsWith("Il2CppAnimancer.") || at.Contains(".Visual") || at.Contains("Audio") || at.Contains("IconModule") || at.Contains(".Bark");
        }

        /// After the report: the hooks of co-op are in, so it is known what already goes through them.
        static void TapMods()
        {
            if (tapped) return;
            tapped = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            tapper = new HarmonyLib.Harmony("alyciax.itdcoop.tap");
            var ours = OurHooks(out _);
            var change = new HarmonyMethod(typeof(Online).GetMethod(nameof(AskFirst), BindingFlags.NonPublic | BindingFlags.Static));
            int done = 0, failed = 0;
            foreach (var s in scans)
                foreach (var m in s.Calls.Where(x => !ours.Contains(x.Key)).SelectMany(x => x.Value).Distinct())
                {
                    if (m.ContainsGenericParameters || m is ConstructorInfo { IsStatic: true }) continue;
                    try { tapScan = s; tapOurs = ours; tapper.Patch(m, transpiler: change); done++; }
                    catch (Exception e) { failed++; CoopMod.LogLimited($"Watching {m.DeclaringType?.Name}.{m.Name} of {s.Name}: " + Deepest(e)); }
                }
            if (done + failed > 0) CoopMod.Log.Msg($"Watching {gates.Count} places in {done} functions of other mods{(failed > 0 ? $", {failed} functions could not be watched" : "")} ({clock.ElapsedMilliseconds} ms).");
        }

        static Scan tapScan;
        static HashSet<MethodBase> tapOurs;

        /// In front of each of these calls: May(number, whom, with what), and past the call when the answer is no.
        static IEnumerable<CodeInstruction> AskFirst(IEnumerable<CodeInstruction> code, ILGenerator il)
        {
            var may = typeof(Online).GetMethod(nameof(May), BindingFlags.NonPublic | BindingFlags.Static);
            CodeInstruction before = null;
            foreach (var c in code)
            {
                bool plain = before == null || before.opcode.OpCodeType != OpCodeType.Prefix;
                before = c;
                if (!plain || (c.opcode != OpCodes.Call && c.opcode != OpCodes.Callvirt) || c.operand is not MethodInfo m || m.IsGenericMethod || m.DeclaringType.IsValueType
                    || !tapScan.Calls.ContainsKey(m) || tapOurs.Contains(m)) { yield return c; continue; }

                var ps = m.GetParameters().Select(p => p.ParameterType).ToArray();
                var kept = ps.Select(p => il.DeclareLocal(p)).ToArray();
                var whom = m.IsStatic ? null : il.DeclareLocal(m.DeclaringType);
                var skip = il.DefineLabel(); var end = il.DefineLabel();
                gates.Add(new Gate { Mod = tapScan.Name, Name = Short(m), Call = m, Look = OnlyLooks(m) });

                var first = true;
                CodeInstruction I(OpCode o, object x = null)
                {
                    var n = new CodeInstruction(o, x);
                    if (first) { n.labels.AddRange(c.labels); n.blocks.AddRange(c.blocks.Where(b => b.blockType != ExceptionBlockType.EndExceptionBlock)); first = false; }
                    return n;
                }
                for (int i = ps.Length - 1; i >= 0; i--) yield return I(OpCodes.Stloc, kept[i]);
                if (whom != null) yield return I(OpCodes.Stloc, whom);
                yield return I(OpCodes.Ldc_I4, gates.Count - 1);
                yield return whom != null ? I(OpCodes.Ldloc, whom) : I(OpCodes.Ldnull);
                // Only what can be somebody or something of the game is handed over.
                var things = Enumerable.Range(0, ps.Length).Where(i => typeof(Il2CppObjectBase).IsAssignableFrom(ps[i])).ToArray();
                yield return I(OpCodes.Ldc_I4, things.Length); yield return I(OpCodes.Newarr, typeof(object));
                for (int k = 0; k < things.Length; k++)
                {
                    yield return I(OpCodes.Dup); yield return I(OpCodes.Ldc_I4, k); yield return I(OpCodes.Ldloc, kept[things[k]]); yield return I(OpCodes.Stelem_Ref);
                }
                yield return I(OpCodes.Call, may);
                yield return I(OpCodes.Brfalse, skip);
                if (whom != null) yield return I(OpCodes.Ldloc, whom);
                foreach (var l in kept) yield return I(OpCodes.Ldloc, l);
                yield return new CodeInstruction(c.opcode, m);
                yield return I(OpCodes.Br, end);
                var past = new CodeInstruction(OpCodes.Nop); past.labels.Add(skip); yield return past;
                if (m.ReturnType != typeof(void)) { var none = il.DeclareLocal(m.ReturnType); yield return I(OpCodes.Ldloca, none); yield return I(OpCodes.Initobj, m.ReturnType); yield return I(OpCodes.Ldloc, none); }
                var last = new CodeInstruction(OpCodes.Nop); last.labels.Add(end); last.blocks.AddRange(c.blocks.Where(b => b.blockType == ExceptionBlockType.EndExceptionBlock)); yield return last;
            }
        }

        /// May another mod do this here? Runs inside that mod, so nothing may get out of it.
        static bool May(int number, object whom, object[] with)
        {
            try
            {
                if (link == null || ScanPart.Off) return true;
                var g = gates[number];
                g.Asked++;
                if (g.Look) return true;
                bool ok = g.Call.Name.EndsWith("EnqueueEvent") ? role != Role.Guest || EventPart.Off : MayChange(whom, with);
                if (!ok && g.Skipped++ == 0) CoopMod.Log.Msg($"{g.Mod}: {g.Name} is left to the other PC, which decides here.");
                return ok;
            }
            catch (Exception e) { CoopMod.LogLimited("Asked by another mod: " + e); return true; }
        }

        /// Zombies and helpers belong to the PC that leads the map.
        static bool MayChange(object whom, object[] with)
        {
            if (!trip || leads) return true;
            if (game?.m_nonPlayableCharacterManager?.m_npcIdToCharacterRoots == null) return true; // the map is still loading: nobody is there yet
            if (IsSomebody(whom)) return false;
            foreach (var x in with) if (IsSomebody(x)) return false;
            return true;
        }

        static bool IsSomebody(object x)
        {
            if (x is not Il2CppObjectBase o || o.Pointer == IntPtr.Zero) return false;
            FindNpcs();
            IntPtr p = o.Pointer;
            foreach (var n in npcs.Values)
            {
                if (n.Root.m_isDisposed) continue;
                if (p == n.Root.Pointer || p == n.Inputs.Pointer || p == n.Motor.Pointer || n.Status != null && (p == n.Status.Pointer || p == n.Status.m_model.Pointer || p == n.Status.m_model.m_health.Pointer)
                    || n.Ai != null && p == n.Ai.Pointer) return true;
            }
            return ClassName(p) == nameof(Il2CppDRS.Game.Character.Execution.ExecutionSequence) && new Il2CppDRS.Game.Character.Execution.ExecutionSequence(p).m_executor is { } by && IsSomebody(by);
        }
    }
}
