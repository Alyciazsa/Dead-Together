using System;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.Systems.InteractionSystem;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Game.Environment.Interactable.Module.PeekingModule;

namespace ITDCoop
{
    /// <summary>
    /// What a player's survivor is doing, by the game's own list of moves. The copy on the other PC gets the same keys and does most moves
    /// by itself. This tells whether it really does the same, helps where it can't, and writes the ones that were not shown into the log.
    /// </summary>
    static unsafe partial class Online
    {
        /// The order is part of the protocol. Number 0 is a move that is not in the list.
        static readonly string[] MoveNames = ("? Aiming Airborne Anchoring Barge BaseLocomoting ClimbingStepDown ClimbingStepUp CoverEntry CoverExit CoverIdle CoverParent "
                + "CoverSwitching CrawlStepBackward CrawlStepForward Dead Deanchoring Dodge DoorPeekingEntry DoorPeekingExit DoorPeekingIdle "
                + "DoorPeekingParent Downed DownedFalling DownedIdle DownedRecovery DrawingRanged Emoting EmptyFallTrigger ExecuteMoveToPosition "
                + "Executee ExecuteeIdle ExecuteeReaction Executor ExecutorExecute ExecutorLerpToPosition ExecutorPreparing FlatGroundLanding "
                + "ForwardFacingLocomotion Grounded HalfTurning HidingSpotIdle HitReaction HopOnOff Idle InCover Interacting JumpLaunch JumpParent "
                + "JumpRunUp KnockedOff LadderClimbing LadderEntry LadderExit LadderIdle Landing LandingOnLedgeHang LandingOnLedgePullup "
                + "LedgeClimbing LedgeDrop LedgeIdle LedgeTeeter LocomoteToPosition LocomoteToPositionIdle LocomoteToPositionMoving MeleeAttack "
                + "MeleeAttackCancelWindow MeleeDamaging MeleeRecovery MeleeWindUp Moving Navigating NavigationParent Operating ProneIdle Proning "
                + "QuarterTurning RangedAttack RangedAttackAttempt RangedAttackInProgress ReloadingRanged RootMotionEmoting Rushing Shove "
                + "ShoveDamaging ShoveWindup Sneaking Speeding StairsEntry StairsExit Standing Stopping Struggle StruggleEntry StruggleExit "
                + "StruggleHolding StruggleReact SyncedAnimation SyncedAnimationMoving TeleportToPosition Vaulting WindowHang WindowHangDrop "
                + "WindowHangIdle WindowHangToStanding WindowHangToStandingLanding WindowStandingToHanging").Split(' ');
        const int MoveShift = 21;
        const uint MoveBits = 127u << MoveShift;

        static readonly System.Collections.Generic.Dictionary<IntPtr, int> moveNumbers = new System.Collections.Generic.Dictionary<IntPtr, int>();

        static int MoveNumber(CharacterRoot r)
        {
            var leaf = r.m_stateMachine?.m_activeLeafState;
            if (leaf == null) return 0;
            int rush = RushOf(r);
            if (rush != 0) return rush;
            var type = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(leaf.Pointer);
            if (moveNumbers.TryGetValue(type, out int n)) return n;
            string name = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name(type)) ?? "";
            return moveNumbers[type] = Math.Max(0, Array.IndexOf(MoveNames, name.EndsWith("State", StringComparison.Ordinal) ? name[..^5] : name));
        }

        static readonly int RushMove = Array.IndexOf(MoveNames, "Rushing"), BargeMove = Array.IndexOf(MoveNames, "Barge");
        static readonly System.Collections.Generic.Dictionary<IntPtr, string> stateNames = new System.Collections.Generic.Dictionary<IntPtr, string>();

        static string StateName(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase state)
        {
            var type = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_get_class(state.Pointer);
            if (stateNames.TryGetValue(type, out var name)) return name;
            return stateNames[type] = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name(type)) ?? "";
        }

        /// Running with full force (dodge while sprinting) and through a door. These are outer states: what is active inside them has no name of its own.
        static int RushOf(CharacterRoot r)
        {
            var x = r.m_stateMachine.m_topLevelContainer?.TryCast<Il2CppDRS.Game.Character.States.ACharacterState>()?.m_currentChildState;
            if (x == null || StateName(x) != "GroundedState") return 0;
            x = x.TryCast<Il2CppDRS.Game.Character.States.ACharacterState>()?.m_currentChildState;
            if (x == null || StateName(x) != "RushingState") return 0;
            x = x.TryCast<Il2CppDRS.Game.Character.States.ACharacterState>()?.m_currentChildState;
            return x != null && StateName(x) == "BargeState" ? BargeMove : RushMove;
        }

        static string TheirMove => MoveNames[Math.Min((int)((remote.Held & MoveBits) >> MoveShift), MoveNames.Length - 1)];
        static string MoveName(CharacterRoot r) => MoveNames[MoveNumber(r)];

        static bool IsPeek(string move) => move == "DoorPeekingEntry" || move == "DoorPeekingIdle";

        static float peekEndSince;

        /// Looking through a door that is a little open. The door may already be open on this PC before the copy gets there, then the game does not let it look.
        static void Peek(CharacterRoot r, string theirs, string mine, ref float axis, ref uint bits)
        {
            var m = r.m_stateMachine?.m_motorControls;
            if (m == null) return;
            if (IsPeek(theirs))
            {
                peekEndSince = 0f;
                if (IsPeek(mine)) { axis = FacesRight(r) ? 1f : -1f; bits = 0; return; } // it lasts as long as the survivor pushes against the door
                if (m.CurrentPeekingModule == null && m.CurrentInteractable is { } door && door.m_modules != null)
                    foreach (var kv in door.m_modules)
                        if (kv.Value?.TryCast<InteractablePeekingModule>() is { } look) { m.CurrentPeekingModule = look.Cast<IInteractablePeekingModule>(); break; }
                return;
            }
            if (!IsPeek(mine)) { peekEndSince = 0f; if (mine != "DoorPeekingExit") m.CurrentPeekingModule = null; return; }
            float now = Time.realtimeSinceStartup;
            if (peekEndSince == 0f) peekEndSince = now;
            axis = 0f; bits = 0; // letting go ends it
            if (now - peekEndSince > 1f) m.CurrentPeekingModule = null;
        }

        /// A crouching character that walks against a closed door starts to look through it. The copy does that only when the original does:
        /// when it is still behind a door that the original closed, it has to get to the other side.
        static bool PeekSystemPrefix(Il2CppDRS.Game.Character.Systems.DoorPeekingSystem.CharacterDoorPeekingSystem __instance)
        {
            if (puppet == null || __instance.m_root is not { } r || r.Pointer != puppet.Pointer || IsPeek(TheirMove)) return true;
            if (__instance.m_peekingSightTargetsEnabled) { __instance.SetSightTargetsEnabled(false); __instance.m_peekingSightTargetsEnabled = false; }
            return false;
        }

        // ---------- long jumps ----------

        static float theirJumpAt;
        static bool jumpedToo;

        /// A long jump needs a sprint up to the edge. When the copy gets there, the original may be in the air already and hold no key any more.
        static void JumpAfter(CharacterRoot r, string theirs, string mine, ref float axis, ref uint bits)
        {
            float now = Time.realtimeSinceStartup;
            if (theirs.StartsWith("Jump", StringComparison.Ordinal))
            {
                if (now - theirJumpAt > 0.5f) jumpedToo = false;
                theirJumpAt = now;
            }
            if (mine.StartsWith("Jump", StringComparison.Ordinal)) jumpedToo = true;
            if (jumpedToo || now - theirJumpAt > 1.5f || IsTraversing(r) || IsHeld(r)) return;
            float dx = remote.X - r.CharacterTransform.position.x;
            if (Mathf.Abs(dx) < 0.5f) return;
            axis = Mathf.Sign(dx);
            bits = bits & ~(ClimbUpBit | ClimbDownBit | JumpBit) | SprintBit;
        }

        // ---------- dodges, blows and shoves ----------

        // Sent with the pressed buttons: the game let the player dodge, forward or back, and which way it faces then.
        const uint DodgeNow = 1u << 21, DodgeForward = 1u << 22, DodgeRight = 1u << 23, DodgeBit = 1u << 13, MeleeBit = 1u << 12, ShoveBit = 1u << 20;
        static uint myDodge, theirDodge;
        static float myDodgeAt;    // the game's step in which it was allowed
        static string quick;       // the short move the other player does now
        static bool quickShown;
        static float quickNext;

        static void DodgePrefix(Il2CppDRS.Game.Character.States.MotorControls __instance, bool __0, bool __1)
        {
            if (link == null || __instance == null || Pcm?.m_selectedCharacterRootCache?.m_stateMachine?.m_motorControls is not { } m || m.Pointer != __instance.Pointer) return;
            myDodge = DodgeNow | (__0 ? DodgeForward : 0) | (FacesRight(Pcm.m_selectedCharacterRootCache) != __1 ? DodgeRight : 0);
            myDodgeAt = Time.fixedTime;
        }

        /// The same button dodges and, at full speed, starts a rush. Which one it was shows a step later.
        static uint TakeDodge(CharacterRoot r)
        {
            if (myDodge == 0) return 0;
            if (RushOf(r) != 0) { myDodge = 0; return 0; }
            if (MoveName(r) != "Dodge" && Time.fixedTime - myDodgeAt < 1.5f * Time.fixedDeltaTime) return 0;
            uint d = myDodge;
            myDodge = 0;
            return d;
        }

        static bool rushNow; // the other player rushes, the copy does not yet

        /// The original had the speed for a rush, the copy may still be a little slower.
        static bool MaxSpeedPrefix(CharacterRoot __0, ref bool __result)
        {
            if (!rushNow || puppet == null || __0 == null || __0.Pointer != puppet.Pointer) return true;
            __result = true;
            return false;
        }

        static void Dodge(CharacterRoot r, uint how)
        {
            var m = r.m_stateMachine?.m_motorControls;
            if (m == null) return;
            bool right = (how & DodgeRight) != 0, turn = FacesRight(r) != right;
            if (turn) m.TargetForward = new Vector3(right ? 1f : -1f, 0f, 0f);
            m.SetReadyToDodge((how & DodgeForward) != 0, turn);
        }

        static string Quick(string move) => move == "Dodge" ? "Dodge" : move == "Rushing" || move == "Barge" ? "Rush" : move.StartsWith("Melee", StringComparison.Ordinal) ? "Melee" : move.StartsWith("Shove", StringComparison.Ordinal) ? "Shove" : null;

        /// The original already paid for the move with stamina and passed the game's checks. The copy may be a moment behind, still turning or out of breath,
        /// so it gets the stamina and is told again until it does the same.
        static void QuickMoves(CharacterRoot r, string theirs, string mine, ref uint bits)
        {
            float now = Time.realtimeSinceStartup;
            string q = Quick(theirs);
            if (q != quick) { quick = q; quickShown = false; quickNext = q == "Rush" ? now : now + 0.07f; }
            if (q != null && Quick(mine) == q) quickShown = true;
            uint dodge = theirDodge & DodgeNow;
            bits &= ~DodgeBit;
            rushNow = q == "Rush" && !quickShown;
            if (q == "Rush")
            {
                if (r.m_model.m_stamina is { } breath && rushNow && breath.Value < breath.MaxValue) breath.Value = breath.MaxValue;
                theirDodge &= ~DodgeNow;
                return;
            }
            if (q != null && !quickShown && now >= quickNext)
            {
                quickNext = now + 0.07f;
                if (q == "Dodge") dodge = DodgeNow; else bits |= q == "Melee" ? MeleeBit : ShoveBit;
            }
            if (dodge == 0 && (bits & (MeleeBit | ShoveBit)) == 0) return;
            var stamina = r.m_model.m_stamina;
            if (stamina.Value < stamina.MaxValue) stamina.Value = stamina.MaxValue;
            if (dodge != 0) Dodge(r, theirDodge);
            theirDodge &= ~DodgeNow; // how it went is kept for another try
        }

        // ---------- moves the other PC did not show ----------

        sealed class Shown { public string Move, Instead; public float From, To; }

        static readonly System.Collections.Generic.List<Shown> theirMoves = new System.Collections.Generic.List<Shown>();
        static readonly System.Collections.Generic.Dictionary<string, float> copyDid = new System.Collections.Generic.Dictionary<string, float>();
        static readonly System.Collections.Generic.Dictionary<string, (int all, int shown)> moveCount = new System.Collections.Generic.Dictionary<string, (int, int)>();
        static readonly System.Collections.Generic.Dictionary<string, int> missed = new System.Collections.Generic.Dictionary<string, int>();

        /// Standing around has no name of its own in the game. Without this a copy that only turns on the spot kept looking the old way.
        static bool JustStands(CharacterRoot r) => r.m_stateMachine?.m_activeLeafState is { } leaf && StateName(leaf) == "EmptyState";

        static string Kind(string move) => move switch
        {
            "Idle" or "Moving" or "Stopping" or "HalfTurning" or "QuarterTurning" or "ForwardFacingLocomotion" or "BaseLocomoting" or "Standing" or "Speeding" or "Grounded" => "Walk",
            "CoverIdle" or "CoverEntry" or "CoverSwitching" or "InCover" or "HidingSpotIdle" => "Cover",
            _ => IsPeek(move) ? "Peek" : move
        };

        /// Every move of the original has to show up on the copy, at most a moment later.
        static void CompareMoves(string theirs, string mine)
        {
            float now = Time.realtimeSinceStartup;
            copyDid[Kind(mine)] = now;
            var last = theirMoves.Count > 0 ? theirMoves[^1] : null;
            if (last == null || last.To != 0f || Kind(last.Move) != Kind(theirs))
            {
                if (last != null && last.To == 0f) last.To = now;
                theirMoves.Add(last = new Shown { Move = theirs, From = now });
            }
            if (Kind(mine) != Kind(theirs)) last.Instead = mine;
            while (theirMoves.Count > 1 && theirMoves[0].To != 0f && now - theirMoves[0].To > 0.5f)
            {
                var m = theirMoves[0];
                theirMoves.RemoveAt(0);
                bool shown = copyDid.TryGetValue(Kind(m.Move), out float when) && when >= m.From - 0.2f;
                moveCount.TryGetValue(m.Move, out var c);
                moveCount[m.Move] = (c.all + 1, c.shown + (shown ? 1 : 0));
                if (shown) continue;
                string what = $"{m.Move} was shown as {m.Instead}";
                missed.TryGetValue(what, out int n);
                missed[what] = n + 1;
                if (n < 3) CoopMod.Log.Msg($"The other survivor's move {what} for {m.To - m.From:0.00} s.");
            }
        }

        // ---------- searching, picking locks and other things done by holding a button ----------

        const uint HoldBit = 1u << 1, UseBit = 1u << 2, UseEndBit = 1u << 3;
        static SerializableGuid myFocus, theirFocus;
        static float nextSearch;

        /// Tells which thing the own survivor stands at, so the copy uses the same one when there are several.
        static void TellFocus(CharacterRoot r)
        {
            var id = r.m_stateMachine?.m_motorControls?.CurrentInteractable?.Guid ?? default;
            if (Same(id, myFocus)) return;
            myFocus = id;
            var b = new byte[20];
            BitConverter.TryWriteBytes(b, worldId);
            Bytes(id).CopyTo(b, 4);
            link.Send(Msg.Focus, b);
        }

        static void HearFocus(byte[] b)
        {
            if (b.Length != 20) throw new System.IO.InvalidDataException("bad thing");
            if (BitConverter.ToInt32(b, 0) == worldId) theirFocus = FromBytes(b[4..]);
        }

        static ICharacterInteractionSystem handsOf;
        static IntPtr handsRoot;

        static ICharacterInteractionSystem Hands(CharacterRoot r)
        {
            if (handsRoot == r.Pointer) return handsOf;
            handsRoot = r.Pointer; handsOf = null;
            var all = r.m_systemsList;
            for (int i = 0; all != null && i < all.Count; i++) if (all[i]?.TryCast<CharacterInteractionSystem>() is { } s) handsOf = s.Cast<ICharacterInteractionSystem>();
            return handsOf;
        }

        /// The copy only makes the movement: PressPrefix and the others below keep it from really using the thing.
        static void Search(CharacterRoot r, string theirs, string mine, ref float axis, ref uint bits)
        {
            bool on = theirs == "Interacting";
            var want = on || IsPeek(theirs) ? theirFocus : default;
            if (Hands(r) is { } hands && !Same(hands.ForceFocusInteractable, want)) hands.ForceFocusInteractable = want;
            if (on)
            {
                bits = HoldBit;
                if (mine == "Interacting") { axis = 0f; return; }
                if (Time.realtimeSinceStartup < nextSearch) return;
                nextSearch = Time.realtimeSinceStartup + 0.1f;
                bits |= UseBit;
            }
            else if (mine == "Interacting") bits |= UseEndBit;
        }

        static bool PressPrefix(CharacterRoot __0, ref bool __result) { if (!IsPuppet(__0)) return true; __result = false; return false; }
        static bool HoldPrefix(CharacterRoot __1, ref bool __result) { if (!IsPuppet(__1)) return true; __result = false; return false; }
        static bool ReleasePrefix(CharacterRoot __0) => !IsPuppet(__0);
    }
}
