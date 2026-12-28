using System;
using UnityEngine;
using Il2CppDRS.Game.Character;

namespace ITDCoop
{
    static unsafe partial class Online
    {
        /// <summary>
        /// Keeps the copy of a character where the other PC says it is. When the copy is behind, it walks, vaults or climbs
        /// there with the game's own moves. It is only put there directly when that does not work.
        /// </summary>
        sealed class Walk
        {
            // The original jumps over something: so near the copy has to be before it does that too. Further behind it took the ladder it was just passing.
            const float Near = 2.2f;
            const float Nudge = 1.2f; // m/s, too slow to notice while walking

            public float TurnDelay = 0.2f;
            public bool Quiet;
            public float Patience = 6f; // so long it may be on its way before it is put there
            public bool Hold; // does the same special move as the original: do not turn it
            public int Moved; // how often it had to be put in place
            float awaySince, farSince, busySince, bestSince, bestOff, stuckSince, wrongWaySince;
            Vector3 stuckAt;
            bool vaulted;
            float edgeSince;

            public void Restart() { awaySince = farSince = busySince = wrongWaySince = 0f; vaulted = false; }

            static void Shift(CharacterRoot r, float by)
            {
                Vector3 full = r.Motor._transientPosition;
                r.Motor._transientPosition = new Vector3(full.x + by, full.y, full.z);
            }

            void Say(string what) { if (!Quiet) CoopMod.Log.Msg(what); }

            /// theirs: the original is vaulting, climbing or on stairs. free: it walks in the background, away from the street.
            public void CatchUp(CharacterRoot root, Vector3 want, bool theirs, bool right, bool free, ref float axis, ref uint bits)
            {
                float now = Time.realtimeSinceStartup;
                Vector3 at = root.CharacterTransform.position;
                float off = Vector3.Distance(at, want), dx = want.x - at.x, dy = want.y - at.y;
                bool mine = IsTraversing(root);

                // The grab started a bit beside the place where it is on the other PC, or somebody stood in the way of the one who is
                // thrown back at its end. Whoever holds the survivor moves with it.
                var holder = GrabberOf(root);
                if ((LeavesGrab(root) || holder != null && InGrab(root)) && off > 0.1f && off < 4f && Mathf.Abs(dy) < 0.5f)
                {
                    float step = Mathf.Min(Mathf.Abs(dx) * 6f, 5f) * Time.deltaTime;
                    Shift(root, Mathf.Clamp(dx, -step, step));
                    if (holder != null && InGrab(root)) Shift(holder, Mathf.Clamp(dx, -step, step));
                }
                if (IsHeld(root)) { if (off < 3f) farSince = 0f; if (farSince == 0f) farSince = now; if (now - farSince < 4f) return; }

                // Staggers at an edge while the original is somewhere else: nothing but turning round ends that.
                if (!theirs && off > 1f && Teeters(root)) { if (edgeSince == 0f) edgeSince = now; if (now - edgeSince > 0.8f) { edgeSince = 0f; Moved++; Say($"The other survivor staggered at an edge {off:0.0} m away and was moved."); PutAt(root, want); Restart(); return; } }
                else edgeSince = 0f;
                // Fell through or past everything there is, while the original stands somewhere above.
                if (!theirs && dy > 8f && MoveName(root) == "Airborne") { Moved++; Say($"The other survivor fell {dy:0} m too deep and was moved."); PutAt(root, want); return; }

                // Not back for a long time, whatever it tries: for example up and down the same ladder.
                if (theirs || off < 2f) awaySince = 0f;
                else if (awaySince == 0f) awaySince = now;
                else if (now - awaySince > Patience && !mine)
                {
                    Moved++; Say($"The other survivor was {off:0.0} m off for a long time and had to be moved.");
                    PutAt(root, want);
                    Restart();
                    return;
                }

                if (mine)
                {
                    if (busySince == 0f) { busySince = now; Say("The other survivor vaults or climbs."); }
                    farSince = 0f;
                    vaulted = true;
                    if (!theirs && IsHanging(root) && now - busySince > 0.3f) // hangs until it is told to climb up or let go
                    {
                        bits &= ~(ClimbUpBit | ClimbDownBit | JumpBit);
                        bits |= (dy > 0.3f || Mathf.Abs(dx) > 1f) && now - busySince < 1.5f ? ClimbUpBit : LedgeDropBit;
                    }
                    if (!theirs && IsOnLadder(root) && now - busySince > 0.5f) bits |= dy > 0.3f ? ClimbUpBit : ClimbDownBit; // the original has left it
                    if (theirs || off < 1f || now - busySince < (MoveName(root).Contains("Pullup") ? 5f : 3f)) return; // let the vault or climb finish; whoever is moved while pulling themself up (3.8 s) stays frozen
                }
                else busySince = 0f;

                float flat = Mathf.Abs(dx);
                bool idle = Mathf.Abs(axis) < 0.05f && bits == 0;
                if (!mine && !theirs && Mathf.Abs(dy) < 0.5f && off < 3f && off > 0.02f)
                {
                    // The further behind, the faster it is pushed. The game moves characters in fixed steps and draws them in between:
                    // the push has to go on top of the last full step, or it takes back a part of the movement in every picture.
                    // The game draws it by itself, so the character and a camera that follows it do not jerk.
                    // What is still missing counts from there too: whoever stands still is not drawn anew, and the same 2 cm added in every
                    // picture were 1.5 m after a few seconds. With the next step they jumped ahead and shuffled back.
                    // While walking the push grows with the distance: their place comes in steps 30 times a second, and a fixed push made the feet slide back and forth.
                    float step = (idle ? Nudge : Mathf.Min(flat * 4f, 4f)) * Time.deltaTime;
                    Vector3 full = root.Motor._transientPosition;
                    float dz = want.z - full.z;
                    root.Motor._transientPosition = new Vector3(full.x + Mathf.Clamp(want.x - full.x, -step, step), full.y, full.z + (free ? Mathf.Clamp(dz, -step, step) : dz));
                }
                // Short taps to turn around can fall between two messages, so the side it faces counts more than the keys.
                if (!mine && !theirs && !Hold && (bits & AimBit) == 0 && off < 0.8f && FacesRight(root) != right)
                {
                    if (wrongWaySince == 0f) wrongWaySince = now;
                    if (now - wrongWaySince >= TurnDelay) axis = Mathf.Max(0.3f, Mathf.Abs(axis)) * (right ? 1f : -1f);
                }
                else wrongWaySince = 0f;

                if (!mine && !theirs && off < (idle ? 0.15f : 0.8f)) { farSince = 0f; if (!idle) vaulted = false; return; }
                if (farSince == 0f) { farSince = bestSince = stuckSince = now; bestOff = off; stuckAt = at; }
                if (off < bestOff - 0.1f) { bestOff = off; bestSince = now; }

                // A vault always lands a step past the obstacle. When the other survivor stands right there, vaulting back would never end.
                bool small = idle && !theirs && (off < 0.5f || vaulted && off < 2f);
                if (mine || off > 10f || now - bestSince > (small ? 0.4f : theirs ? 4f : 1.5f))
                {
                    if (!small) { Moved++; Say($"The other survivor was {off:0.0} m off and had to be moved."); }
                    PutAt(root, want);
                    farSince = busySince = 0f;
                    return;
                }
                if (free || small || !theirs && now - farSince < 0.15f) return;
                if (off > 2f) vaulted = false;

                if (Vector3.Distance(at, stuckAt) > 0.05f) { stuckAt = at; stuckSince = now; }
                bool there = theirs && flat < Near;
                if (there || now - stuckSince > 0.15f || dx * axis < 0f) bits &= ~SprintBit; // the game does not start a normal vault while sprinting
                if (Mathf.Abs(dx) > 0.15f) axis = Mathf.Sign(dx);
                // The floor of a trailer is 0.7 m above the street: walking gets there, and a ladder on the way is not for that.
                if (dy > 1.6f || dy > 0.6f && flat < 1.5f) bits |= ClimbUpBit; else if (dy < -0.6f && flat < 1.5f) bits |= ClimbDownBit;
                if (there && !vaulted || now - stuckSince > 0.35f && (flat > 1.2f || Mathf.Abs(dy) > 0.6f)) bits |= JumpBit | (dy > -0.6f ? ClimbUpBit : 0); // something is in the way
            }
        }
    }
}
