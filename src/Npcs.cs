using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Character;
using Il2CppDRS.Game.AI;
using Il2CppDRS.Game.AI.AIEntities;
using Il2CppDRS.Database.AI.Alertness;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.States;
using Il2CppDRS.Game.Character.Status;
using Il2CppDRS.Game.Input;

namespace ITDCoop
{
    /// <summary>
    /// Zombies and other people of a location. Their AI thinks only on the host's PC. What it decides (the same buttons a
    /// player would press, a path, an emote, how alert it is) goes to player 2's PC, where the game's own character
    /// plays it. So both PCs show real movement, and the host's position keeps the two in the same place.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Npc
        {
            public uint Id;
            public Il2CppDRS.SerializableGuid.SerializableGuid Full;
            public CharacterRoot Root;
            public CharacterInputsRef Inputs;
            public MotorControls Motor;
            public ThreatAiEntity Ai;
            public NpcStatus Status;
            public byte* In => (byte*)Inputs.Pointer + 0x10;
            // host
            public uint Edges;
            public float GapAt, GapFrom; public int GapWay; public bool GapLeft; // jumps over a gap, see Gaps.cs
            public NpcState Sent;
            public float NextFull;
            public byte[] SentPath = Array.Empty<byte>(), SentEmote = new byte[EmoteSize];
            public IntPtr SentAlert, SentAlertSet, SentGrab;
            public byte[] SentLook;
            public List<Arm> Arms;
            // player 2
            public readonly Walk Walk = new Walk { Quiet = true };
            public bool Hit, ReactionsKnown;
            public float ReelsAlone, StrikesAt;
            public Il2CppDRS.Game.AI.HitReaction.AiHitReactionSystem Reactions;
            public float HitAt;
        }

        /// What player 2's PC heard about one of them. Kept apart, because it can arrive before the location is ready.
        sealed class NpcNews
        {
            public NpcState Now;
            public bool Known; public float At; // told by the other PC, last time
            public uint Edges;
            public byte[] Path, Emote, Alert, Grab, Look; // null once applied
            public float MissingSince, NextAsk; public int Asks; public bool WasHere; // not on this PC
            public readonly List<byte[]> Modes = new List<byte[]>();
        }

        const int EmoteSize = 0x28;
        static readonly Dictionary<uint, Npc> npcs = new Dictionary<uint, Npc>();
        static float heardNpcs, nextNobody;
        static readonly Dictionary<uint, NpcNews> news = new Dictionary<uint, NpcNews>();
        static readonly Dictionary<string, UnityEngine.Object> assets = new Dictionary<string, UnityEngine.Object>();
        static float nextNpcSend, nextAlertLook;
        static int npcCount = -1;

        static void PatchNpcs(HarmonyLib.Harmony h)
        {
            var think = Target(typeof(AiEntityManager), nameof(AiEntityManager.Simulate));
            h.Patch(think, Hook(nameof(ThinkPrefix)), Late(nameof(ThinkPostfix))); // other mods steer helpers after the game's own AI
            PatchHabits(h);
        }

        static void ResetNpcs()
        {
            ResetSpots(); ResetLuck();
            npcs.Clear(); news.Clear(); modeOf.Clear(); grabs.Clear(); ourGrabs.Clear(); fights.Clear(); struck.Clear();
            npcCount = -1; heardNpcs = 0f;
            nextNpcSend = nextAlertLook = 0f;
        }

        /// The zombies' own AI stays off on player 2's PC. The host's zombies are repeated instead.
        static bool ThinkPrefix(AiEntityManager __instance)
        {
            if (leads || !trip || link == null) return true;
            try
            {
                __instance.m_aiAlertnessTracker?.BeforeUpdate(); // music
                if (worldLive) RepeatNpcs();
            }
            catch (Exception e) { CoopMod.LogLimited("Repeating the zombies: " + e); }
            return false;
        }

        static void ThinkPostfix()
        {
            if (!leads || !PlayingTrip) return;
            if (!together || link == null) return;
            try { TellNpcs(); }
            catch (Exception e) { CoopMod.LogLimited("Telling what the zombies do: " + e); }
        }

        /// Keeps the list equal to the game's. New ones can appear during the trip.
        static void FindNpcs()
        {
            var m = game.m_nonPlayableCharacterManager;
            int n = m.m_npcIdToCharacterRoots.Count;
            if (n == npcCount) return;
            npcCount = n;
            var gone = new HashSet<uint>(npcs.Keys);
            foreach (var kv in m.m_npcIdToCharacterRoots)
            {
                var id = kv.Key; var root = kv.Value;
                if (root == null || root.m_isDisposed) continue;
                uint key = Key(id);
                gone.Remove(key);
                if (npcs.TryGetValue(key, out var old) && old.Root.Pointer == root.Pointer) continue;
                if (!m.m_aiManager.m_characterRootToAiInputProviders.TryGetValue(root, out var input) || input?.m_aiInputRef == null) { npcCount = -1; continue; } // still appearing
                if (root.m_stateMachine == null) { npcCount = -1; continue; }
                m.m_aiManager.m_characterRootToAiEntity.TryGetValue(root, out var ai);
                if (!m.m_npcStatuses.TryGetValue(root, out var status) || status == null) { npcCount = -1; continue; }
                npcs[key] = new Npc { Id = key, Full = id, Root = root, Inputs = input.m_aiInputRef, Motor = root.m_stateMachine.m_motorControls, Ai = ai?.TryCast<ThreatAiEntity>(), Status = status };
            }
            foreach (var key in gone) npcs.Remove(key);
        }

        static uint Key(Il2CppDRS.SerializableGuid.SerializableGuid id) => *(uint*)&id;

        // ---------- host ----------

        static void TellNpcs()
        {
            FindNpcs();
            float now = Time.realtimeSinceStartup;
            bool send = now >= nextNpcSend, look = now >= nextAlertLook;
            if (send) nextNpcSend = now + SendEvery;
            if (look) nextAlertLook = now + 0.2f;
            MemoryStream all = null;
            foreach (var n in npcs.Values)
            {
                if (n.Root.m_isDisposed) { npcCount = -1; continue; }
                byte* p = n.In;
                uint bits = ReadButtons(p);
                n.Edges |= bits & EdgeMask;
                TellEmote(n);
                if (look) TellAlert(n);
                TellGrab(n);
                TellHabits(n, look);
                if (!send) continue;
                TellPath(n);

                var at = n.Root.CharacterTransform.position;
                var s = new NpcState
                {
                    Id = n.Id, Edges = n.Edges, X = at.x, Y = at.y, Z = at.z, Axis = *(float*)p, AimX = *(float*)(p + 0x14), AimY = *(float*)(p + 0x18),
                    Held = bits & ~EdgeMask | (IsTraversing(n.Root) ? Traversing : 0) | (FacesRight(n.Root) ? FacingRight : 0) | (n.Root.Motor.HasPlanarConstraint ? OnPlane : 0)
                        | (Reactions(n)?.m_critVulnerabilityActive == true ? Vulnerable : 0) | (Reactions(n)?.m_knockdownAndKnockbackImmune == true ? Immune : 0) | (Reactions(n)?.m_retaliationActive == true ? FightsBack : 0) | (IsReeling(n.Root) ? Reels : 0),
                    Health = n.Status == null ? -1f : n.Status.m_model.m_health.Value
                };
                n.Edges = 0;
                if (now < n.NextFull && s.Edges == 0 && !s.Differs(n.Sent)) continue;
                n.Sent = s;
                n.NextFull = now + 1f;
                all ??= new MemoryStream();
                if (all.Length == 0) all.Write(BitConverter.GetBytes(worldId));
                all.Write(s.ToBytes());
            }
            if (send && all == null && now >= nextNobody) { all = new MemoryStream(); all.Write(BitConverter.GetBytes(worldId)); }
            if (all == null) return;
            nextNobody = now + 1f;
            link.Send(Msg.Npcs, all.ToArray());
        }

        static void SendInfo(Msg type, uint id, byte[] what)
        {
            var b = new byte[8 + what.Length];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId);
            BitConverter.TryWriteBytes(b.AsSpan(4), id);
            what.CopyTo(b, 8);
            link.Send(type, b);
        }

        /// The way from the background to the street: a list of points the character walks along.
        static void TellPath(Npc n)
        {
            byte* list = *(byte**)((byte*)n.Motor.Pointer + 0x238);
            int count = list == null ? 0 : Math.Min(*(int*)(list + 0x18), 100);
            bool failed = *((byte*)n.Motor.Pointer + 0x240) != 0;
            var b = Array.Empty<byte>();
            if (list != null)
            {
                b = new byte[5 + count * 12];
                b[0] = (byte)(failed ? 1 : 0);
                BitConverter.TryWriteBytes(b.AsSpan(1), *(int*)((byte*)n.Motor.Pointer + 0x244));
                if (count > 0) new ReadOnlySpan<byte>(*(byte**)(list + 0x10) + 0x20, count * 12).CopyTo(b.AsSpan(5));
            }
            // The index moves on by itself on the other PC.
            if (b.Length == n.SentPath.Length && (b.Length == 0 || b[0] == n.SentPath[0] && b.AsSpan(5).SequenceEqual(n.SentPath.AsSpan(5)))) return;
            n.SentPath = b;
            SendInfo(Msg.NpcPath, n.Id, b);
        }

        /// Eating, sitting, banging on a door: an animation with a name.
        static void TellEmote(Npc n)
        {
            var now = new ReadOnlySpan<byte>((byte*)n.Motor.Pointer + 0x1C8, EmoteSize);
            if (now.SequenceEqual(n.SentEmote)) return;
            n.SentEmote = now.ToArray();
            string name = "";
            var type = BitConverter.ToInt64(n.SentEmote, 0);
            if (type != 0 && n.SentEmote[8] != 0) name = new UnityEngine.Object((IntPtr)type).name;
            var text = System.Text.Encoding.UTF8.GetBytes(name);
            var b = new byte[EmoteSize + text.Length];
            n.SentEmote.CopyTo(b, 0);
            b.AsSpan(0, 8).Clear(); b.AsSpan(0x10, 8).Clear(); // addresses mean nothing on the other PC
            text.CopyTo(b, EmoteSize);
            SendInfo(Msg.NpcEmote, n.Id, b);
        }

        static void TellAlert(Npc n)
        {
            var type = n.Ai?.m_alertnessSystem?.CurrentAlertnessType;
            if (type == null) return;
            var set = Alertness(n)?.m_currentAlertnessSet?.m_data;
            var at = set == null ? IntPtr.Zero : set.Pointer;
            if (type.Pointer == n.SentAlert && at == n.SentAlertSet) return;
            n.SentAlert = type.Pointer; n.SentAlertSet = at;
            SendInfo(Msg.NpcAlert, n.Id, Bytes(type.Guid).Concat(System.Text.Encoding.UTF8.GetBytes(SetName(set))).ToArray());
        }

        static Il2CppDRS.Game.AI.Alertness.SensorChannelAlertnessSystem Alertness(Npc n) => n.Ai?.m_alertnessSystem?.TryCast<Il2CppDRS.Game.AI.Alertness.SensorChannelAlertnessSystem>();

        static string SetName(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase set) => set?.TryCast<Il2CppDRS.Database.AI.Alertness.IAlertnessSetData>()?.Name ?? "";

        /// An enemy only takes an alert level of the set it is in, so the set comes first. The level goes by its id: the game has
        /// two different ones with the name "Aggro" and two with the name "Avoid". False = try again later.
        static bool SetAlert(Npc n, byte[] what)
        {
            var id = FromBytes(what);
            string name = System.Text.Encoding.UTF8.GetString(what, 16, what.Length - 16);
            var system = Alertness(n);
            AiAlertnessStateType type = null;
            var own = system?.m_data?.m_alertnessStateTypes; // the levels this enemy knows
            for (int i = 0; own != null && i < own.Count; i++) if (own[i] != null && Same(own[i].Guid, id)) { type = own[i]; break; }
            type ??= ByGuid(id)?.TryCast<AiAlertnessStateType>();
            if (type == null) return false;
            if (system != null && name.Length > 0 && SetName(system.m_currentAlertnessSet?.m_data) != name)
                foreach (var set in system.m_data.AlertnessSets)
                    if (SetName(set) == name) { n.Ai.m_alertnessSystem.SetAlertnessSet(set.Cast<Il2CppDRS.Database.AI.Alertness.IAlertnessSetData>()); break; }
            n.Ai?.m_alertnessSystem?.SetState(type);
            return true;
        }

        /// How it would grab somebody. The grab itself is decided by the PC of the player it grabs.
        static void TellGrab(Npc n)
        {
            var type = n.Motor.m_currentStruggleType;
            var at = type == null ? IntPtr.Zero : type.Pointer;
            if (at == n.SentGrab) return;
            n.SentGrab = at;
            SendInfo(Msg.NpcGrab, n.Id, type == null ? Array.Empty<byte>() : Bytes(type.Guid));
        }

        // ---------- player 2 ----------

        static void HearNpcs(byte[] b)
        {
            if (b.Length < 4 || (b.Length - 4) % NpcState.Size != 0) throw new InvalidDataException("bad zombie list");
            if (!trip || BitConverter.ToInt32(b, 0) != worldId) return;
            heardNpcs = Time.realtimeSinceStartup;
            for (int i = 4; i < b.Length; i += NpcState.Size)
            {
                var s = NpcState.FromBytes(b, i);
                var n = NewsOf(s.Id);
                n.Now = s;
                n.Known = true; n.At = heardNpcs;
                n.Edges |= s.Edges & EdgeMask;
            }
        }

        static NpcNews NewsOf(uint id)
        {
            if (news.TryGetValue(id, out var n)) return n;
            if (news.Count > 500) throw new InvalidDataException("too many zombies");
            return news[id] = new NpcNews();
        }

        static void HearInfo(Msg type, byte[] b)
        {
            if (b.Length < 8 || b.Length > 2000) throw new InvalidDataException("bad zombie message");
            if (!trip || BitConverter.ToInt32(b, 0) != worldId) return;
            var n = NewsOf(BitConverter.ToUInt32(b, 4));
            var what = b[8..];
            if (type == Msg.NpcPath)
            {
                if (what.Length != 0 && (what.Length < 5 || (what.Length - 5) % 12 != 0)) throw new InvalidDataException("bad zombie path");
                n.Path = what;
            }
            else if (type == Msg.NpcEmote)
            {
                if (what.Length < EmoteSize) throw new InvalidDataException("bad zombie emote");
                n.Emote = what;
            }
            else if (type == Msg.NpcGrab)
            {
                if (what.Length != 0 && what.Length != 16) throw new InvalidDataException("bad zombie grab");
                n.Grab = what;
            }
            else if (type == Msg.NpcMode)
            {
                if (what.Length != 33) throw new InvalidDataException("bad zombie attack");
                n.Modes.RemoveAll(x => x.AsSpan(0, 16).SequenceEqual(what.AsSpan(0, 16)));
                n.Modes.Add(what);
            }
            else if (type == Msg.NpcLook)
            {
                if (what.Length < 23 || what.Length > 200) throw new InvalidDataException("bad zombie look");
                n.Look = what;
            }
            else if (what.Length < 16) throw new InvalidDataException("bad zombie alert level");
            else n.Alert = what;
        }

        static void RepeatNpcs()
        {
            FindNpcs();
            List<Npc> gone = null;
            foreach (var n in npcs.Values)
            {
                if (n.Root.m_isDisposed) { npcCount = -1; continue; }
                byte* p = n.In;
                new Span<byte>(p, InputSize).Clear();
                if (!news.TryGetValue(n.Id, out var s) || !s.Known) { if (OnlyHere(n)) { gone ??= new List<Npc>(); gone.Add(n); } continue; }
                // Every living zombie is told at least once a second. This one died there, and the hit got lost here.
                if (heardNpcs > s.At + 4f && Time.realtimeSinceStartup < heardNpcs + 1.5f && n.Status?.m_model is { } life && life.m_health.Value > 0f)
                {
                    CoopMod.Log.Msg($"Zombie {n.Id:X8} is dead on the other PC and falls here too.");
                    life.m_health.Value = 0f;
                    continue;
                }
                if (s.Path != null) { SetPath(n, s.Path); s.Path = null; }
                if (s.Emote != null) { SetEmote(n, s.Emote); s.Emote = null; }
                if (s.Grab != null)
                {
                    n.Motor.m_currentStruggleType = s.Grab.Length == 0 ? null : ByGuid(FromBytes(s.Grab))?.TryCast<Il2CppDRS.Database.Character.Struggle.StruggleTypeId>();
                    s.Grab = null;
                }
                if (s.Alert != null && SetAlert(n, s.Alert)) s.Alert = null;
                if (s.Modes.Count > 0) s.Modes.RemoveAll(x => SetMode(n, x));
                KeepModes(n);
                if (s.Look != null) { SetLook(n, s.Look); s.Look = null; }

                SetVulnerable(n, (s.Now.Held & Vulnerable) != 0);
                SetFightsBack(n, (s.Now.Held & FightsBack) != 0, (s.Now.Held & Immune) != 0);
                // A zombie that strikes back while it still staggers here: it stands up first, so the press waits for that.
                bool strikes = (s.Edges & MeleeBit) != 0;
                if (strikes && IsReeling(n.Root)) { if (n.StrikesAt == 0f) n.StrikesAt = Time.realtimeSinceStartup; } else n.StrikesAt = 0f;
                bool wait = n.StrikesAt != 0f && Time.realtimeSinceStartup < n.StrikesAt + 0.4f;
                EndReeling(n, (s.Now.Held & Reels) != 0, wait);
                uint bits = WaitsForGrab(n.Root) ? 0 : (s.Now.Held & ~EdgeMask | s.Edges) & ButtonMask;
                bool jump = (s.Edges & JumpBit) != 0;
                s.Edges = wait ? MeleeBit : 0;
                float axis = s.Now.Axis;
                bool onPlane = (s.Now.Held & OnPlane) != 0;
                n.Root.Motor.HasPlanarConstraint = onPlane;
                if (GapJump(n, s.Now, jump, ref axis, ref bits)) n.Walk.Restart(); else
                n.Walk.CatchUp(n.Root, new Vector3(s.Now.X, s.Now.Y, s.Now.Z), (s.Now.Held & Traversing) != 0, (s.Now.Held & FacingRight) != 0, !onPlane, ref axis, ref bits);
                WriteInputs(p, axis, bits, s.Now.AimX, s.Now.AimY);
            }
            AskForMissing();
            if (gone == null) return;
            foreach (var n in gone) game.m_nonPlayableCharacterManager.DespawnNpc(n.Root, true);
            npcCount = -1;
            CoopMod.Log.Msg($"{gone.Count} zombies are not on the other PC any more and were removed.");
        }

        /// This PC came to a map that was already running, and the other PC never spoke of this one.
        static bool OnlyHere(Npc n) => joined && news.Count > 0 && Time.realtimeSinceStartup > arrivedAt + 5f;

        static void SetPath(Npc n, byte[] b)
        {
            if (b.Length == 0) { n.Motor.m_navigationPath = null; return; }
            var list = new Il2CppSystem.Collections.Generic.List<Vector3>();
            for (int i = 5; i < b.Length; i += 12) list.Add(new Vector3(BitConverter.ToSingle(b, i), BitConverter.ToSingle(b, i + 4), BitConverter.ToSingle(b, i + 8)));
            n.Motor.m_navigationPath = list;
            n.Motor.m_navigationFailed = b[0] != 0;
            n.Motor.m_navigationPathIndex = Math.Clamp(BitConverter.ToInt32(b, 1), 0, Math.Max(0, list.Count - 1));
        }

        static void SetEmote(Npc n, byte[] b)
        {
            string name = System.Text.Encoding.UTF8.GetString(b, EmoteSize, b.Length - EmoteSize);
            var type = name.Length == 0 ? null : Asset<EmotingType>(name);
            byte* at = (byte*)n.Motor.Pointer + 0x1C8;
            b.AsSpan(0, EmoteSize).CopyTo(new Span<byte>(at, EmoteSize));
            *(IntPtr*)at = type == null ? IntPtr.Zero : type.Pointer; // an asset, it stays loaded
            *(IntPtr*)(at + 0x10) = IntPtr.Zero;
            at[0x18] = 0; // the place it happens at is reached by position
            if (type == null) at[8] = 0;
        }

        /// Both PCs run the same game, so its data objects are found by name.
        static T Asset<T>(string name) where T : UnityEngine.Object
        {
            string key = typeof(T).Name + "/" + name;
            if (assets.TryGetValue(key, out var had) && had != null) return had.TryCast<T>();
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<T>()))
                if (o != null && o.name == name) { assets[key] = o; return o.TryCast<T>(); }
            CoopMod.LogLimited($"Not found on this PC: {key}");
            return null;
        }

        /// Which way a character faces, or will face when it is turning around right now.
        static bool FacesRight(CharacterRoot r)
        {
            if ((MoveOf(r) & 8) != 0 && r.m_stateMachine.m_activeLeafState.TryCast<Il2CppDRS.Game.Character.States.ConcreteStates.Locomotion.ATurningState>() is { } turn)
            {
                float x = (turn.m_targetRotation * Vector3.forward).x;
                if (Mathf.Abs(x) > 0.1f) return x > 0f;
            }
            return r.CharacterTransform.forward.x > 0f;
        }

        static void WriteInputs(byte* p, float axis, uint bits, float aimX, float aimY)
        {
            *(float*)p = axis;
            for (int i = 0; i < Buttons.Length; i++) p[Buttons[i]] = (byte)((bits >> i) & 1);
            *(float*)(p + 0x14) = aimX; *(float*)(p + 0x18) = aimY;
        }
    }
}
