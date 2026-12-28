using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppDRS.Game.Environment.Traversal;
using UnityEngine;
using ITDCoop.Net;

namespace ITDCoop
{
    /// A person of the game (or a follower of another mod) jumps over a gap on the host's PC. The jump key is told once, and the copy on the other PC is a bit
    /// behind then: it walked off the edge and fell. So the copy is told where the jump began: it runs on to that edge, jumps there itself and holds on to its direction until it lands.
    static unsafe partial class Online
    {
        static (Vector3 At, int Way)[] gapMarks = Array.Empty<(Vector3, int)>();
        static float gapMarksAt = -99f;

        static bool AtGap(Vector3 at, int way)
        {
            float now = Time.realtimeSinceStartup;
            if (now - gapMarksAt > 20f)
            {
                gapMarksAt = now; var l = new List<(Vector3, int)>();
                foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<JumpVolume>()))
                    if (o.TryCast<JumpVolume>() is { } v && v.gameObject.scene.IsValid() && v.m_launchPoint != null) l.Add((v.m_launchPoint.position, v.Direction.ToString().Contains("Right") ? 1 : -1));
                gapMarks = l.ToArray();
            }
            foreach (var g in gapMarks) if (g.Way == way && Mathf.Abs(g.At.y - at.y) < 1f && Mathf.Abs(g.At.x - at.x) < 1.8f) return true;
            return false;
        }

        /// Staggers at the edge of a ledge. The game holds them there until they turn round or jump: walking on and even being moved do nothing.
        static bool Teeters(Il2CppDRS.Game.Character.CharacterRoot r)
        {
            var s = r.m_stateMachine?.m_topLevelContainer?.ActiveChildState?.ActiveChildState?.ActiveChildState; if (s == null) return false; // Grounded, Standing, LedgeTeeter
            var type = IL2CPP.il2cpp_object_get_class(s.Pointer);
            if (!teeters.TryGetValue(type, out bool yes)) teeters[type] = yes = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(type)) == "LedgeTeeterState";
            return yes;
        }
        static readonly Dictionary<IntPtr, bool> teeters = new();

        /// Moves somebody at once. Whoever fell keeps the speed otherwise, and falls through the floor there. In the middle of a climb, a pull-up or a fall
        /// they would go on with it in the air at the new place: then the game's own way to put somebody elsewhere is used, which ends the move first.
        static void PutAt(Il2CppDRS.Game.Character.CharacterRoot r, Vector3 to)
        {
            r.Motor.BaseVelocity = Vector3.zero;
            if ((IsTraversing(r) || Teeters(r)) && r.m_stateMachine?.m_motorControls is { } m) m.RequestTeleport(to, FacesRight(r) ? Vector3.right : Vector3.left);
            else r.Motor.SetPosition(to, true);
        }

        /// Before the catching up, which would climb down or walk back: true when the copy jumps by itself right now.
        static bool GapJump(Npc n, in NpcState told, bool pressed, ref float axis, ref uint bits)
        {
            float now = Time.realtimeSinceStartup;
            if (pressed && (told.Held & SprintBit) != 0 && Mathf.Abs(told.Axis) > .5f && now - n.GapAt > 1f && AtGap(new Vector3(told.X, told.Y, told.Z), Math.Sign(told.Axis)))
            { n.GapAt = now; n.GapWay = Math.Sign(told.Axis); n.GapLeft = false; n.GapFrom = told.X; }
            if (n.GapWay == 0) return false;
            string mine = MoveName(n.Root); bool jumps = mine.StartsWith("Jump", StringComparison.Ordinal), air = mine == "Airborne";
            if (jumps || air) n.GapLeft = true;
            float before = (n.GapFrom - n.Root.CharacterTransform.position.x) * n.GapWay;
            var to = new Vector3(told.X, told.Y, told.Z); float off = Vector3.Distance(n.Root.CharacterTransform.position, to); bool over = now - n.GapAt > .6f && (told.Held & Traversing) == 0; // landed there
            if (IsHeld(n.Root) || now - n.GapAt > 5f || over && !jumps && !air && off < 1.5f) { n.GapWay = 0; return false; }
            if (over && off > 1.5f && (!n.GapLeft || !jumps && !air)) { n.GapWay = 0; PutAt(n.Root, to); CoopMod.Log.Msg($"Missed the jump, {off:0.0} m off, put to the other side."); return false; }
            if (n.GapLeft && !jumps && !air) { if (off < 1.5f || Mathf.Abs(to.y - n.Root.CharacterTransform.position.y) < 1f) { n.GapWay = 0; return false; } axis = 0f; bits = 0; return true; }
            if (!n.GapLeft && (before < -1.5f || before > 5f || now - n.GapAt > 1.5f)) { axis = 0f; bits = 0; return true; } // too late: waits below until it can be put there
            axis = n.GapWay; bits = SprintBit | (!n.GapLeft && before < .5f ? JumpBit : 0); return true;
        }
    }
}
