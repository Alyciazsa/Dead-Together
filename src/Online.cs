using System;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Utils;
using FlowManager = Il2CppPikPok.TreeFlowManager.FlowManager;
using Il2CppDRS.Game;
using Il2CppDRS.Game.AI;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Database.ShelterStations;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.Game.Environment.Interactable.Module.AssignmentModule;
using Il2CppDRS.Game.Environment.Interactable.Response;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Public.PresentationCallbackHandlers;
using Il2CppDRS.Game.GamePhase;
using Il2CppDRS.Game.Input;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Game.ShelterStations;
using Il2CppDRS.Game.Scavenge;
using Il2CppDRS.Presentation.UI.Screens;
using Il2CppDRS.SerializableGuid;
using Il2CppDRS.Utils.Saves;
using Il2CppPikPok.Core.KVS.IO;
using Il2CppPikPok.PlatformServices.Standalone;
using Stance = Il2CppDRS.Game.Character.States.MotorControls.CharacterStance;

namespace ITDCoop
{
    /// <summary>
    /// Online co-op by IP address. This stage covers the shelter: player 2 loads a copy of the host's world,
    /// both walk their own survivor, and only the host runs the shelter.
    /// </summary>
    static unsafe partial class Online
    {
        enum Role { None, Host, Guest }

        const int DefaultPort = 7777;
        const int FirstSlot = 90, LastSlot = 99;
        const string Marker = "ITDCoop-slot.txt";
        const float SendEvery = 1f / 30f;

        static MelonPreferences_Entry<string> cfgJoinKey, cfgTradeKey, cfgAddress;
        static MelonPreferences_Entry<int> cfgPort;

        static Role role;
        static bool patched;
        static bool guard;          // set when joining, stays until the host's game is gone from memory: nothing is saved on this PC
        static bool hadWorld;       // the host's game was loaded here since the game was started
        static TcpHost listener;
        static TcpLink link;
        static Task<TcpClient> connecting;
        static bool greeted;
        static string build;

        // world
        static int worldId;         // host: last world sent. guest: world being played
        static bool worldLive;      // both players are in the same shelter
        static WorldReceiver receiver;
        static byte[] pendingWorld;
        static SerializableGuid guestSurvivor;
        static readonly System.Collections.Generic.List<SerializableGuid> roster = new System.Collections.Generic.List<SerializableGuid>(); // guest: survivors that may be taken
        static float nextRoster, nextRefusal, nextWorldTry;
        static bool forced;
        static readonly System.Collections.Generic.List<SerializableGuid> asleep = new System.Collections.Generic.List<SerializableGuid>(); // survivors player 2 sent to bed and may wake
        static readonly System.Collections.Generic.Dictionary<string, SerializableGuid> bedOf = new System.Collections.Generic.Dictionary<string, SerializableGuid>(); // host: their sleep operations
        static System.Collections.Generic.List<Interactable> stations;
        static System.Collections.Generic.List<byte[]> hostJobs; // guest: who works where on the host's PC
        static byte[] sentJobs;
        static bool jobsNew;
        static SerializableGuid hostWho; // guest: the survivor the host plays
        static float nextJobs, nextStations;
        static SerializableGuid looking, lookTo; // guest: the free survivor the camera is on while watching. Empty = the host
        static bool lookNow;
        static float nextBed;
        static bool watching;       // player 2 has no survivor and follows the host. The host sees this as an empty survivor id
        static bool loading;
        static int sentCycle; // a day has two: daytime and night
        static float menuSeenAt, awayAt, nextLook;
        static bool epilogue;                  // host: the pictures of a finished escape plan
        static int epilogueCycle = -1;         // when that was

        // the other player's survivor on this PC
        static CharacterRoot puppet;
        static SerializableGuid puppetId;
        static CharacterInputsRef puppetInputs;
        static AiCharacterInputProvider puppetProvider;
        static PlayerState remote;
        static bool remoteKnown;
        static uint remoteEdges;
        static readonly Walk walk = new Walk { TurnDelay = 0f };
        static readonly System.Collections.Generic.Dictionary<IntPtr, int> moves = new System.Collections.Generic.Dictionary<IntPtr, int>();

        static uint myEdges;
        static float nextSend;

        static GameMain game;
        static MainMenuScreen menu;

        public static bool Active => role != Role.None;
        public static string Status { get; private set; } = "";

        // ---------- the game's input block (CharacterInputs, 0x24 bytes) ----------

        const int InputSize = 0x24;
        // Order is part of the protocol.
        static readonly int[] Buttons = { 0x4, 0x5, 0x6, 0x7, 0x8, 0x9, 0xA, 0xB, 0xC, 0xD, 0xE, 0xF, 0x10, 0x11, 0x12, 0x13, 0x1C, 0x1D, 0x1E, 0x1F, 0x20 };
        const uint EdgeMask = (1u << 0) | (1u << 2) | (1u << 3) | (1u << 9) | (1u << 10) | (1u << 11) | (1u << 12) | (1u << 13) | (1u << 16) | (1u << 18) | (1u << 19) | (1u << 20);
        // In the shelter the other survivor only moves: no interacting, no weapons.
        const uint ShelterMask = ~((1u << 1) | (1u << 2) | (1u << 3) | (1u << 12) | (1u << 15) | (1u << 16) | (1u << 17) | (1u << 18) | (1u << 19) | (1u << 20));

        const uint SprintBit = 1u << 4, AimBit = 1u << 15, ClimbUpBit = 1u << 7, ClimbDownBit = 1u << 8, JumpBit = 1u << 9, LedgeDropBit = 1u << 14;
        const uint ButtonMask = (1u << 21) - 1;
        // Held also says: vaulting, climbing or on stairs; which way the character faces; not in the background.
        const uint Traversing = 1u << 31, FacingRight = 1u << 30, OnPlane = 1u << 29;
        const uint Crouching = 1u << 28, SneakBit = 1u; // only for survivors: the button switches between both, so one missed press would turn it around for good
        // In a location the other survivor also fights. Doors, loot and other things to use are left to their own PC.
        const uint TripMask = ~((1u << 1) | (1u << 2) | (1u << 3));

        static uint ReadButtons(byte* p)
        {
            uint bits = 0;
            for (int i = 0; i < Buttons.Length; i++) if (p[Buttons[i]] != 0) bits |= 1u << i;
            return bits;
        }

        // ---------- setup ----------

        static MelonPreferences_Category settings;

        public static string Keys => "pick Co-op in the main menu to host or join";

        public static void Init(MelonPreferences_Category c)
        {
            settings = c;
            cfgJoinKey = c.CreateEntry("JoinKey", "F11", description: "Online co-op, only in the main menu: join the PC in HostAddress, or stop joining. In a game it does nothing.");
            cfgTakeKey = c.CreateEntry("TakeSurvivorKey", "Space", description: "Online co-op, while you watch: take the survivor that the button at the bottom of the screen names.");
            cfgTradeKey = c.CreateEntry("TradeKey", "T", description: "Online co-op, on a trip: hold it next to the other player to ask for a trade, or to say yes when they ask.");
            InitRules(c); InitChat(c);
            cfgAddress = c.CreateEntry("HostAddress", "", description: "Online co-op, player 2: the host's IP address, for example 192.168.1.20 or 192.168.1.20:7777.");
            cfgRoomName = c.CreateEntry("RoomName", "", description: "The name of your game in the list of open games. Empty: your Steam name.");
            cfgSteam = c.CreateEntry("Steam", true, description: "Online co-op: while you host, your Steam friends can join, and you can join theirs. Off: only by IP address.");
            cfgPort = c.CreateEntry("Port", DefaultPort, description: "Online co-op: the port for hosting, and for joining when the address has none.");
            if (Unsafe.SizeOf<SerializableGuid>() != 16) throw new InvalidOperationException("survivor id size changed");
            RemoveCopiedWorld();
        }

        static bool ApplyPatches(HarmonyLib.Harmony h)
        {
            if (patched) return true;
            EndCheck();
            try { HookNeeded(h); }
            catch (Exception e)
            {
                CoopMod.Log.Error("The game changed something that online co-op can't do without, it stays off until the mod is updated: " + e);
                if (!CoopMod.SharedScreenOn) h.UnpatchSelf();
                neededGone = Deepest(e);
                return false;
            }
            foreach (var p in Parts) if (p.Hooks != null) HookPart(h, p);
            return patched = true;
        }

        static string neededGone;
        static string NeedsUpdate() => "The game changed. Online co-op is off until this mod is updated.";

        static void PatchDodge(HarmonyLib.Harmony h)
        {
            Patch(h, typeof(Il2CppDRS.Game.Character.States.MotorControls), "SetReadyToDodge", nameof(DodgePrefix));
            Patch(h, typeof(Il2CppDRS.Game.Character.CharacterHelper), "IsCharacterAtMaxSpeed", nameof(MaxSpeedPrefix));
        }

        static void HookNeeded(HarmonyLib.Harmony h)
        {
            // No game may be saved on the guest's PC: both PCs can share one set of cloud saves. What it counts for achievements is the player's own and is kept, see Counts.cs.
            Patch(h, typeof(GameMain), nameof(GameMain.DRS_Game_IGameSaveManager_SaveGame), nameof(NoSave));
            Patch(h, typeof(GameMain), nameof(GameMain.DRS_Game_IGameSaveManager_DeleteSave), nameof(NoSave));
            Patch(h, typeof(Il2CppDRS.Game.PlayerProgression.PlayerProgressionManager), "RequestSave", nameof(NoCounts));
            Patch(h, typeof(Il2CppSteamworks.SteamRemoteStorage), "FileWriteAsync", nameof(NoCloudAsync));
            Patch(h, typeof(Il2CppSteamworks.SteamRemoteStorage), "FileWrite", nameof(NoCloud));
            Patch(h, typeof(Il2CppSteamworks.SteamRemoteStorage), "FileDelete", nameof(NoCloud));
            Patch(h, typeof(Il2CppSteamworks.SteamRemoteStorage), "FileForget", nameof(NoCloud));

            Patch(h, typeof(PlayableCharacterManager), nameof(PlayableCharacterManager.UpdateSelectedCharacter), nameof(SelectPrefix));
            Patch(h, typeof(AssignCharacterResponse), nameof(AssignCharacterResponse.DoResponseInternal), nameof(AssignPrefix));
            Patch(h, typeof(AShelterStationUiAccessResponse), nameof(AShelterStationUiAccessResponse.DoResponseInternal), nameof(StationPrefix));
            Patch(h, typeof(OpenShelterInventoryResponse), nameof(OpenShelterInventoryResponse.DoResponseInternal), nameof(HostOnlyResponse));
            Patch(h, typeof(ShelterStationManager), nameof(ShelterStationManager.DRS_Game_Public_PresentationCallbackHandlers_IQuickAssignCallbackHandler_DoQuickAssign), nameof(QuickAssignPrefix));
            Patch(h, typeof(InventoryManager), nameof(InventoryManager.OnUseItem), nameof(UseItemPrefix));
            Patch(h, typeof(GamePlansCharactersInventoryScreenCallbackHandler), nameof(GamePlansCharactersInventoryScreenCallbackHandler.DRS_Game_Public_PresentationCallbackHandlers_IPlansCharactersInventoryScreenCallbackHandler_EvictSurvivor), nameof(HostOnly));
            Patch(h, typeof(InventoryManager), nameof(InventoryManager.OnItemTransferred), nameof(MovePrefix));
            Patch(h, typeof(InventoryManager), nameof(InventoryManager.OnTransferAll), nameof(MoveAllPrefix));
            Patch(h, typeof(ShelterStationManager), nameof(ShelterStationManager.TryUnassignAndRefundCharacter), nameof(UnassignPrefix));
            Patch(h, typeof(ScavengingSurvivorsManager), nameof(ScavengingSurvivorsManager.AssignScavengingSurvivor), nameof(ScavengePrefix));
            Patch(h, typeof(GameCycleManager), nameof(GameCycleManager.DRS_Game_Public_IProgressPhaseHandler_ProgressCurrentPhase), nameof(ProgressPrefix));
            Patch(h, typeof(Il2CppDRS.Presentation.UI.Screens.ShelterHud), nameof(Il2CppDRS.Presentation.UI.Screens.ShelterHud.ProgressPhase), nameof(NextPhasePrefix));
            h.Patch(Target(typeof(Il2CppDRS.Presentation.UI.Screens.ShelterEvents.ShelterEventChoiceUI), "Selected"),
                Hook(nameof(ChoicePrefix)));
            Patch(h, typeof(GamePhaseScavenge), nameof(GamePhaseScavenge.OnEnterPhase), nameof(ScavengePhasePrefix));
            Patch(h, typeof(MapStation), nameof(MapStation.PickedLocationCallback), nameof(PickedMapPrefix));
            Patch(h, typeof(MapStation), nameof(MapStation.AssignScavengerCallback), nameof(SendScavengerPrefix));
            Patch(h, typeof(MapStation), nameof(MapStation.CancelScavengeCallback), nameof(CancelPackingPrefix));
            Patch(h, typeof(MapStation), nameof(MapStation.UnassignScavengeCallback), nameof(HostOnly));
            Patch(h, typeof(Il2CppDRS.Game.Location.LocationsManager), nameof(Il2CppDRS.Game.Location.LocationsManager.MoveToShelter), nameof(HostOnly));
            PatchNpcs(h);
            PatchDamage(h);
            PatchFights(h);
            PatchDeath(h);
            PatchThings(h);
            PatchRuns(h);
            h.Patch(Target(typeof(PlayerInputProvider), nameof(PlayerInputProvider.GatherDeviceInputs)), null,
                Hook(nameof(WatcherInput)));
        }

        static void Patch(HarmonyLib.Harmony h, Type type, string method, string prefix)
        {
            var target = Target(type, method);
            h.Patch(target, Hook(prefix));
        }

        // ---------- saves ----------

        static bool NoSave() => !guard;
        static bool NoCounts() => !guard || !CountPart.Off;

        static bool IsProgress(string file) => file != null && (file.StartsWith("gamesave", StringComparison.OrdinalIgnoreCase)
            || !otherAccount && file.StartsWith("progression", StringComparison.OrdinalIgnoreCase)); // two PCs may share one Steam account and its cloud

        static bool NoCloudAsync(string __0, ref Il2CppSteamworks.SteamAPICall_t __result)
        {
            if (!guard || !IsProgress(__0)) return true;
            __result = default;
            CoopMod.Log.Warning("Stopped a cloud save on player 2's PC: " + __0);
            return false;
        }

        static bool NoCloud(string __0, ref bool __result)
        {
            if (!guard || !IsProgress(__0)) return true;
            __result = false;
            CoopMod.Log.Warning("Stopped a cloud change on player 2's PC: " + __0);
            return false;
        }

        // ---------- shelter rules ----------

        static bool GuestPlaying => role == Role.Guest && worldLive;

        /// Player 2's old world, while the host's next one is on its way. It must not go on by itself: the new one could not be loaded over a phase that is just changing.
        static bool OldWorld => role == Role.Guest && link != null && hadWorld && !worldLive && (!loading || restartOld != null);

        static bool HostOnly()
        {
            if (!GuestPlaying || forced || trip && !watching) return true;
            CoopMod.Say("Only the host can do that.");
            return false;
        }

        static bool AssignPrefix(AssignCharacterResponse __instance, CharacterRoot __0) => BedOrHost(__instance.m_parent, __0);

        /// Player 2 may open the map with their own survivor to pick a map.
        static bool StationPrefix(AShelterStationUiAccessResponse __instance, CharacterRoot __0) =>
            GuestPlaying && !watching && __0 != null && __0.Pointer == Pcm.m_selectedCharacterRootCache?.Pointer && IsMap(__instance.m_parent) || BedOrHost(__instance.m_parent, __0);

        static bool QuickAssignPrefix(SerializableGuid __0)
        {
            if (!GuestPlaying) return true;
            if (!watching && game.m_interactableManager.m_interactables.TryGetValue(__0, out var i) && IsBed(i)) { AskForBed(i); return false; }
            return HostOnly();
        }

        /// Player 2 may send their own survivor to bed. Everything else at a station is up to the host.
        static bool BedOrHost(Interactable i, CharacterRoot r)
        {
            if (GuestPlaying && !watching && r != null && r.Pointer == Pcm.m_selectedCharacterRootCache?.Pointer && IsBed(i)) { AskForBed(i); return false; }
            return HostOnlyResponse(r);
        }

        /// The game calls its beds the Rest Area.
        static bool IsBed(Interactable i) => i?.m_stationModule?.StationDefinition?.TryCast<RestAreaStationDefinition>() != null;

        static void AskForBed(Interactable i)
        {
            if (Time.realtimeSinceStartup < nextBed) return;
            nextBed = Time.realtimeSinceStartup + 1f;
            link.Send(Msg.Sleep, Bytes(i.Guid));
        }

        /// Puts a survivor in the first free bed, the way the game's own Rest Area screen does.
        static bool PutToBed(SerializableGuid bed, SerializableGuid who)
        {
            var s = game.m_survivorManager.GetSurvivorById(who);
            var root = RootOf(who);
            if (s == null || root == null || !s.Model.OperationId.IsEmpty()) return false;
            if (!game.m_interactableManager.m_interactables.TryGetValue(bed, out var i) || !IsBed(i) || !i.m_stationModule.IsUnlocked()) return false;
            var beds = i.m_assignmentModule;
            for (int slot = 0; beds != null && slot < beds.SlotCount; slot++)
            {
                if (!beds.GetAssignedCharacterInSlot(slot, 0).IsEmpty()) continue;
                beds.AssignCharacter(root, slot, 0);
                if (s.Model.OperationId.IsEmpty()) return false;
                try
                {
                    var station = i.m_stationModule.TryCast<Il2CppDRS.Game.Environment.Interactable.Module.ShelterStationProviderModule.ShelterStationProviderModule>()?.m_shelterStation?.TryCast<RestAreaStation>();
                    var states = station?.GetTreatableStates(s);
                    if (states != null && states.Count > 0) station.m_traitModel.TreatState(who, states[random.Next(states.Count)]);
                }
                catch (Exception e) { CoopMod.LogLimited("Choosing what the rest heals: " + e); }
                CoopMod.Log.Msg($"Survivor put in bed {slot + 1} of {beds.SlotCount}.");
                return true;
            }
            return false;
        }

        /// A spectator can do nothing except pause and switch to a survivor: no walking, inventory, plans, stations or next phase.
        static void WatcherInput(PlayerInputProvider __instance)
        {
            if (takeKeyDown && !CoopMod.Held(cfgTakeKey)) takeKeyDown = false;
            bool wait = WaitsForHost();
            if (!worldLive || !wait && !watching && !takeKeyDown || role != Role.Guest && !trip) return;
            if (trip && !wait) turn += __instance._NextCharacter_k__BackingField ? 1 : __instance._PrevCharacter_k__BackingField ? -1 : 0;
            byte* p = (byte*)__instance.Pointer;
            for (int i = 0x10; i < 0x10 + InputSize; i++) p[i] = 0;
            p[0x44] = 0;                                    // next phase
            for (int i = 0x48; i <= 0x4F; i++) p[i] = 0;    // inventory, survivor info, plans, quick equip, station assignment
        }

        /// Host: puts player 2's survivor to bed and answers with the bed, or with nothing when that is not possible.
        static void PutGuestToBed(SerializableGuid bed)
        {
            if (!worldLive || guestSurvivor.IsEmpty() || !InShelter()) return;
            bool ok = PutToBed(bed, guestSurvivor);
            if (ok)
            {
                ReleasePuppetOnly();
                asleep.Add(guestSurvivor);
                bedOf[Convert.ToHexString(Bytes(guestSurvivor))] = game.m_survivorManager.GetSurvivorById(guestSurvivor).Model.OperationId;
                guestSurvivor = default;
                nextRoster = 0f;
                nextRefusal = Time.realtimeSinceStartup + 1f; // updates already on their way still name that survivor
                CoopMod.Say("Player 2 sent their survivor to bed and is watching.");
            }
            else CoopMod.Log.Msg("Player 2's survivor could not use the bed.");
            link.Send(Msg.Sleep, ok ? Bytes(bed) : Array.Empty<byte>());
        }

        /// Host: player 2 wakes a survivor they sent to bed. Survivors the host sent to bed stay in bed.
        static void WakeForGuest(SerializableGuid who)
        {
            if (!worldLive || !InShelter()) return;
            CheckSleepers();
            bool ok = asleep.Exists(x => Same(x, who)) && Wake(who);
            CoopMod.Log.Msg("Player 2 wakes a survivor: " + (ok ? "done." : "not possible."));
            nextRoster = 0f;
            SendRoster();
            link.Send(Msg.Wake, ok ? Bytes(who) : Array.Empty<byte>());
        }

        static bool Wake(SerializableGuid who)
        {
            var s = game.m_survivorManager.GetSurvivorById(who);
            if (s == null) return false;
            forced = true;
            try { if (!s.Model.OperationId.IsEmpty()) game.m_shelterStationManager.TryUnassignAndRefundCharacter(s); }
            finally { forced = false; }
            return s.Model.OperationId.IsEmpty();
        }

        /// Host: forgets sleepers who got up or got another job since.
        static void CheckSleepers() => asleep.RemoveAll(id =>
        {
            var s = game.m_survivorManager.GetSurvivorById(id);
            return s == null || s.Model.IsDead || s.Model.OperationId.IsEmpty() || !Same(s.Model.OperationId, bedOf[Convert.ToHexString(Bytes(id))]);
        });

        // ---------- jobs: player 2 sees who works where ----------

        const int JobSize = 34; // survivor, station, slot, position in slot

        /// Everyone's current job in this shelter, in a fixed order.
        static System.Collections.Generic.List<byte[]> CurrentJobs()
        {
            if (stations == null || Time.realtimeSinceStartup >= nextStations)
            {
                nextStations = Time.realtimeSinceStartup + 5f; // stations can be built
                stations = new System.Collections.Generic.List<Interactable>();
                var every = game.m_interactableManager.m_allInteractables;
                for (int i = 0; i < every.Count; i++)
                    if (every[i] != null && every[i].m_stationModule != null && every[i].m_assignmentModule != null) stations.Add(every[i]);
            }
            var jobs = new System.Collections.Generic.List<byte[]>();
            foreach (var i in stations)
            {
                if (i == null || i.m_assignmentModule is not { } work) { nextStations = 0f; continue; } // taken down or rebuilt a moment ago
                var slots = work.TryCast<InteractableAssignmentModule>()?.m_assignmentSlots;
                for (int slot = 0; slot < work.SlotCount && slot < 255; slot++)
                {
                    int places = slots != null && slot < slots.Count ? slots[slot].Capacity : 1;
                    for (int place = 0; place < places && place < 255; place++)
                    {
                        var who = work.GetAssignedCharacterInSlot(slot, place);
                        if (who.IsEmpty()) continue;
                        var b = new byte[JobSize];
                        Bytes(who).CopyTo(b, 0); Bytes(i.Guid).CopyTo(b, 16);
                        b[32] = (byte)slot; b[33] = (byte)place;
                        jobs.Add(b);
                    }
                }
            }
            return jobs;
        }

        static void SendJobs()
        {
            if (Time.realtimeSinceStartup < nextJobs) return;
            nextJobs = Time.realtimeSinceStartup + 0.3f; TellGrows();
            var b = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.SelectMany(CurrentJobs(), x => x));
            if (sentJobs != null && b.AsSpan().SequenceEqual(sentJobs)) return;
            sentJobs = b;
            link.Send(Msg.Jobs, b);
        }

        static bool HasJob(SerializableGuid who)
        {
            var id = Bytes(who);
            return hostJobs != null && hostJobs.Exists(j => j.AsSpan(0, 16).SequenceEqual(id));
        }

        static void ReadJobs(byte[] b)
        {
            if (b.Length % JobSize != 0 || b.Length > JobSize * 256) throw new InvalidDataException("bad job list");
            hostJobs = new System.Collections.Generic.List<byte[]>();
            for (int i = 0; i < b.Length; i += JobSize) hostJobs.Add(b[i..(i + JobSize)]);
            jobsNew = true;
        }

        /// Guest: makes this copy of the shelter match the host's jobs.
        static void ApplyJobs()
        {
            if (!jobsNew || hostJobs == null) return;
            jobsNew = false;
            if (puppet != null && HasJob(puppetId)) ReleasePuppetOnly(); // the host's own survivor started working
            var now = CurrentJobs();
            bool In(System.Collections.Generic.List<byte[]> all, byte[] j) => all.Exists(x => x.AsSpan().SequenceEqual(j));
            int left = 0, put = 0;
            foreach (var j in now)
            {
                if (In(hostJobs, j)) continue;
                var root = RootOf(FromBytes(j[..16]));
                if (root != null && Station(j) is { } i && i.m_assignmentModule.UnassignCharacter(root, out _, out _, j[32])) left++;
            }
            foreach (var j in hostJobs)
            {
                if (In(now, j)) continue;
                var id = FromBytes(j[..16]);
                var root = RootOf(id);
                if (root == null || Same(id, guestSurvivor) || !(Station(j) is { } i)) continue;
                if (j[32] >= i.m_assignmentModule.SlotCount) { CoopMod.LogLimited("The host's station has more places than this copy."); continue; }
                i.m_assignmentModule.AssignCharacter(root, j[32], j[33]);
                put++;
            }
            if (left + put > 0) CoopMod.Log.Msg($"Jobs from the host: {put} started, {left} stopped.");
        }

        static Interactable Station(byte[] job) =>
            game.m_interactableManager.m_interactables.TryGetValue(FromBytes(job[16..32]), out var i) && i?.m_assignmentModule != null ? i : null;

        /// Guest: the host's answer to waking a survivor.
        static void WakeAnswer(byte[] b)
        {
            if (b.Length != 0 && b.Length != 16) throw new InvalidDataException("bad wake message");
            if (!GuestPlaying || !watching) return;
            if (b.Length == 0) { CoopMod.Say("That survivor can't be woken now. Ask the host."); return; }
            var id = FromBytes(b);
            if (!Wake(id)) CoopMod.Log.Warning("The survivor did not leave the bed on this PC.");
            TakeOrWatch(id);
            CoopMod.Say("Your survivor is awake. You are playing.");
        }

        /// Guest: the host's answer.
        static void BedAnswer(byte[] b)
        {
            if (b.Length != 0 && b.Length != 16) throw new InvalidDataException("bad bed message");
            if (!GuestPlaying || watching) return;
            if (b.Length == 0) { CoopMod.Say("No free bed right now."); return; }
            if (!PutToBed(FromBytes(b), guestSurvivor)) CoopMod.Log.Warning("The host's bed is not free on this PC.");
            TakeOrWatch(default);
            CoopMod.Say($"Your survivor went to bed. You are watching. Pick another one with the switch keys.");
        }

        /// Player 2 may use items on their own survivor. The host does the same, so both PCs stay equal.
        static bool UseItemPrefix(InventoryManager __instance, InventoryUseItemCallbackContext __0, ref bool __result)
        {
            if (trip && !watching && !lootMoving && Active)
            {
                SerializableGuid f = __0.FromInventoryId, t = __0.ToInventoryId, who = __0.UserId; int at = __0.StackIndex;
                if (!LootNow(f, t, at, () => game.m_inventoryManager.OnUseItem(new InventoryUseItemCallbackContext(f, at, who, t)))) { __result = false; return false; }
            }
            if (!GuestPlaying || trip && !watching) return true;
            __result = false;
            try
            {
                if (watching) { CoopMod.Say("You are only watching."); return false; }
                if (!Same(__0.UserId, guestSurvivor)) { CoopMod.Say("You can only use items on your own survivor."); return false; }
                if (!__instance.TryGetItemInstanceAtIndex(__0.FromInventoryId, __0.StackIndex, out var item)) return false;
                var b = new byte[52];
                Bytes(__0.FromInventoryId).CopyTo(b, 0);
                Bytes(__0.ToInventoryId).CopyTo(b, 16);
                Bytes(item.Definition.Guid).CopyTo(b, 32);
                BitConverter.TryWriteBytes(b.AsSpan(48), __0.StackIndex);
                AskHost(StockWork.UseItem, b);
                return true;
            }
            catch (Exception e) { CoopMod.LogLimited("Using an item: " + e); return false; }
        }

        static void GuestUsedItem(byte[] b)
        {
            if (b.Length != 52) throw new InvalidDataException("bad item message");
            if (!worldLive || guestSurvivor.IsEmpty() || !InShelter()) return;
            SerializableGuid from = FromBytes(b[..16]), to = FromBytes(b[16..32]), what = FromBytes(b[32..48]);
            int index = BitConverter.ToInt32(b, 48);
            var m = game.m_inventoryManager;
            index = m.m_allInventories.ContainsKey(to) ? FindStack(from, what, index) : -1;
            bool ok = index >= 0 && m.OnUseItem(new InventoryUseItemCallbackContext(from, index, guestSurvivor, to));
            CoopMod.Log.Msg("Player 2 used an item: " + (ok ? "done here too." : "not possible here."));
        }

        static bool HostOnlyResponse(CharacterRoot __0)
        {
            if (IsPuppet(__0)) return false;
            var mine = Pcm?.m_selectedCharacterRootCache;
            if (__0 == null || mine == null || __0.Pointer != mine.Pointer) return true; // the game's own AI
            return HostOnly();
        }

        static bool IsPuppet(CharacterRoot r) => r != null && puppet != null && r.Pointer == puppet.Pointer;

        static bool UnassignPrefix(Survivor __0, ref bool __result)
        {
            var id = __0 == null ? default : __0.Guid;
            if (GuestPlaying && !forced && asleep.Exists(x => Same(x, id)))
            {
                if (Time.realtimeSinceStartup >= nextBed) { nextBed = Time.realtimeSinceStartup + 1f; link.Send(Msg.Wake, Bytes(id)); }
            }
            else if (HostOnly() && !IsGuests(id)) return true;
            __result = false;
            return false;
        }

        static bool ScavengePrefix(SerializableGuid __0)
        {
            if (!HostOnly()) return false;
            if (!IsGuests(__0)) return true;
            CoopMod.Say("That is player 2's survivor. Pick another one.");
            return false;
        }

        static bool IsGuests(SerializableGuid id) => !id.IsEmpty() && role == Role.Host && worldLive && (Same(id, guestSurvivor) || !trip && IsPicked(id));

        /// The host skips player 2's survivor. Player 2 cycles through the survivors the host reports as free.
        static bool SelectPrefix(PlayableCharacterManager __instance, ref int __0)
        {
            try
            {
                if (forced) return true;
                if (!PlayingTrip && KeepOwnSurvivor(__instance, ref __0)) return true;
                if (role == Role.None || !worldLive && !(role == Role.Guest && loading)) return true;
                int n = __instance.m_numSurvivors, from = __instance.m_selectedCharacterIndex;
                if (n < 1 || __0 < 0) return true;
                if (PlayingTrip)
                {
                    int own = __instance.GetCharacterIndexForSurvivorGuid(tripOwn);
                    return own < 0 || __0 == own; // not here: the game already loads the next trip or the shelter
                }
                var now = __instance.m_selectedCharacterRootCache;
                if (worldLive && (now == null || now.m_isDisposed)) return true;
                if (role == Role.Guest && worldLive)
                {
                    // Player 2 only looks at the next free survivor here (after the last one comes the host). The spectate key takes control.
                    if (Time.unscaledTime - newcomerAt < 1.5f || FlowState() == "RecruitmentProfile") return false; // the game shows somebody new by itself: player 2 keeps their own survivor
                    var all = Choices();
                    if (all.Count == 0) { CoopMod.Say("No free survivor right now."); return false; }
                    int stops = all.Count + 1, stop = all.FindIndex(x => Same(x, watching ? looking : guestSurvivor));
                    if (stop < 0) stop = stops - 1;
                    stop = (stop + (n > 2 && __0 == (from + n - 1) % n ? stops - 1 : 1)) % stops;
                    lookTo = stop < all.Count ? all[stop] : default;
                    lookNow = true;
                    return false;
                }
                if (!worldLive)
                {
                    int mine = __instance.GetCharacterIndexForSurvivorGuid(guestSurvivor);
                    if (mine >= 0) __0 = mine;
                    return true;
                }
                int step = n > 2 && __0 == (from + n - 1) % n ? n - 1 : 1;
                for (int i = 0; i < n; i++, __0 = (__0 + step) % n)
                {
                    var root = __instance.GetCharacterRootAtIndex(__0);
                    if (root == null || !__instance.m_characterRootsToSurvivorIds.TryGetValue(root, out var id)) continue;
                    if (!Same(id, guestSurvivor)) return true;
                }
                CoopMod.Say("No other free survivor.");
                return false;
            }
            catch (Exception e) { CoopMod.LogLimited("Choosing a survivor: " + e); return true; }
        }

        static void SelectForced(SerializableGuid id)
        {
            forced = true;
            try { Pcm.DRS_Game_Public_Character_ICharacterSelector_SelectCharacter(id); }
            finally { forced = false; }
        }

        // ---------- every frame ----------

        public static void Update(HarmonyLib.Harmony h)
        {
            try
            {
                patcher = h;
                WatchCheck();
                if (!placesPatched && checking == null) { placesPatched = true; HookPart(h, PlacesPart); }
                if (checking == null) Do(ScanPart, WatchScan);
                if (link != null) { Do(EventPart, WatchEvents); Do(MapPart, WatchMap); if (!trip) { Do(TalkPart, UpdateTalk); Do(QuestPart, UpdateSteps); } }
                Do(MenuPart, RunMenu);
                Do(SteamPart, RunSteam);
                if (CoopMod.Pressed(cfgJoinKey)) { if (role == Role.None) StartJoin(h); else if (role == Role.Guest && !hadWorld) Stop("You stopped joining."); } // many people press F11 for a full screen: never leaves a running game
                UpdateReady();
                Do(TradePart, HideTradeScreen);
                Do(OptionPart, UpdateOptions);
                Do(CardPart, UpdateCards);
                if (guard && role == Role.None) OwnGamesAgain();
                if (!Active) { if (menuStop != null) UpdatePauses(); return; }
                FindGame();
                if (game != null) { UpdateQuestion(); UpdateKnock(); TellGame(); DropEntry(); }
                KeepRunning();
                if (role == Role.Host) UpdateHost(); else UpdateGuest();
                if (!Active) return;
                Receive();
                Do(HealPart, UpdateHeal); Do(ChatPart, UpdateChat); Do(CountPart, UpdateCounts); Do(PlanPart, UpdateMainPlan);
                if (link != null) { Do(ModsPart, WatchMods); Do(StandInPart, WatchStandIns); }
                if (!worldLive && role == Role.Host) priceKnown.Clear();
                if (worldLive) { DrivePuppet(); SendMine(); WatchBags(); Do(PricePart, UpdatePrices); Do(HandsPart, WatchHands); Do(ClipPart, WatchClips); Do(NoisePart, WatchPushes); Do(TradePart, UpdateTrade); Do(DownPart, UpdateDown); Do(BarkPart, WatchBubbles); Do(FlyingPart, WatchFlying); Do(LeavingPart, WatchShapes); Do(TalkPart, UpdateTalk); Do(WatchedPart, UpdateScene); Do(WatchedPart, UpdateGuide); Do(WatchedPart, UpdateCams); Do(QuestPart, UpdateSteps); Do(QuestPart, UpdateQuestThings); Do(QuestPart, UpdateFigures); WatchThings(); Do(RhythmPart, TellRhythms); Do(TalkerPart, UpdateTalkers); Do(StrollPart, WatchStrolls); WatchBoxes(); if (PlayingTrip) Deaths(); }
            }
            catch (InvalidDataException e)
            {
                if (role == Role.Host && link != null) DropGuest("Their PC sent something unexpected: " + e.Message);
                else Stop("Online co-op stopped: " + e.Message);
            }
            catch (Exception e) when (IsGone(e) && Active)
            {
                CoopMod.Log.Error("The game changed something that online co-op can't do without: " + e);
                neededGone = Deepest(e);
                Stop(NeedsUpdate());
            }
            catch (Exception e) { CoopMod.LogLimited("Online: " + e); }
        }

        static void FindGame()
        {
            if (Time.realtimeSinceStartup < nextLook) return;
            nextLook = Time.realtimeSinceStartup + 0.5f;
            if (game == null) game = Find<GameMain>();
            if (role == Role.Guest && !worldLive) menu = Find<MainMenuScreen>();
        }

        /// Unity's own generic version throws here when nothing is found.
        static T Find<T>() where T : UnityEngine.Object
        {
            var o = UnityEngine.Object.FindAnyObjectByType(Il2CppInterop.Runtime.Il2CppType.Of<T>());
            return o == null ? null : o.TryCast<T>();
        }

        static PlayableCharacterManager Pcm => game == null ? null : game.m_playableCharacterManager;

        /// The day log and the attack on the barricade: they still change the shelter.
        static bool NightIsOn()
        {
            string phase = game.m_gameCycleManager.m_currentCycle?.m_currentPhase?.GetIl2CppType().Name;
            return phase is "GamePhaseOperations" or "GamePhaseNewCycleCard" or "GamePhaseScavengeResults" or "GamePhaseZombieAttack" or "GamePhaseShelterAttack" or "GamePhaseShelterClearThreat"
                or "GamePhaseShelterThreatActivity" or "GamePhaseShelterSurvivorAttack"
                // A copy from the day log right after the ending of a plan never finishes loading.
                || phase == "GamePhaseCycleSummary" && epilogueCycle == game.m_gameCycleManager.m_cycleModel.CyclesPassed;
        }

        /// True while a survivor is walking around the shelter under this player's control.
        static bool InShelter()
        {
            var p = Pcm;
            if (p == null || p.m_sceneInitializer == null || p.m_sceneInitializer.m_isScavengeLevel) return false;
            var r = p.m_selectedCharacterRootCache;
            return r != null && !r.m_isDisposed;
        }

        static bool Prepare(HarmonyLib.Harmony h)
        {
            if (CoopMod.SharedScreenOn) { CoopMod.Say("Turn shared-screen co-op off first."); return false; }
            if (neededGone != null || !ApplyPatches(h)) { CoopMod.Say(NeedsUpdate()); return false; }
            if (OffNote() is { Length: > 0 } off) CoopMod.Say(off);
            build = Application.version + "/" + Application.buildGUID;
            CoopMod.Log.Msg($"Game build {build}, protocol {Hello.Version}, {SystemInfo.operatingSystem}, {Screen.width}x{Screen.height}");
            nextLook = 0f;
            return true;
        }

        static void StartHost(HarmonyLib.Harmony h)
        {
            if (guard) { CoopMod.Say("This is still the host's game. Go to the main menu and load your own to host."); return; }
            if (!Prepare(h)) return;
            try { listener = new TcpHost(cfgPort.Value); }
            catch (SocketException e) { CoopMod.Say($"Port {cfgPort.Value} can't be used: {e.Message}"); return; }
            role = Role.Host;
            Status = "Online co-op: waiting for player 2";
            CoopMod.Log.Msg("This PC is the host.");
            OpenLobby();
            CoopMod.Say($"Player 2 can join now: {MyAddress()}" + (SteamOn ? ", or through Steam: pause the game and pick Invite friend" : ""));
        }

        static void StartJoin(HarmonyLib.Harmony h)
        {
            settings.LoadFromFile(false); // the address can be changed while the game runs
            if (!SplitAddress(cfgAddress.Value, out string host, out int port)) { CoopMod.Say("No host address yet. Pick Co-op, then Join in the main menu."); return; }
            if (Find<MainMenuScreen>() == null) { CoopMod.Say("Go to the main menu first, then join."); return; }
            if (!Prepare(h)) return;
            guard = true;
            role = Role.Guest;
            Status = $"Online co-op: connecting to {host}:{port}";
            SafeLog.Hide(host, "<address>");
            CoopMod.Log.Msg("This PC is player 2 and joins by address.");
            connecting = Task.Run(() => TcpLink.Connect(host, port, 8000));
        }

        static float ownSince;

        /// Player 2 has left. In the main menu the host's game is gone: every save, new game and list of unlocked things is read
        /// from its file when a game starts, and nothing was written into those files. So saving is allowed again.
        static void OwnGamesAgain()
        {
            if (toMenu || worldGone || menu == null || !menu.isActiveAndEnabled || FlowManager.Instance is not { IsTransitioning: false } flow || flow.ActiveState?.name != "MainMenu" || Find<GameMain>() != null) { ownSince = 0f; return; }
            if (ownSince == 0f) ownSince = Time.realtimeSinceStartup;
            if (Time.realtimeSinceStartup - ownSince < 1f) return;
            ownSince = 0f; game = null;
            RemoveCopiedWorld();
            guard = hadWorld = false;
            CoopMod.Log.Msg("The host's game is gone from memory. Own games can be played and hosted again.");
        }

        static void Stop(string why)
        {
            if (!Active) return;
            if (role == Role.Host) GuestGone();
            ReleasePuppet();
            link?.Send(Msg.Bye, Array.Empty<byte>());
            link = null; // closes itself after the goodbye is sent
            LeaveLobby();
            listener?.Dispose(); listener = null;
            connecting?.ContinueWith(t => { if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose(); else _ = t.Exception; });
            connecting = null;
            bool wasHost = role == Role.Host, between = worldGone;
            role = Role.None; rules = OwnRules; // the host's numbers counted only in the host's game
            if (pausesInBackground) { pausesInBackground = false; Application.runInBackground = false; }
            ResetSession();
            LetPhaseStart();
            if (wasHost && game != null && InShelter()) RecountMapPlaces();
            mapReady = false;
            Status = "";
            if (!wasHost && guard)
            {
                if (hadWorld) { if (FlowManager.Instance?.ActiveState?.name != "MainMenu") why += " This is still the host's game, it isn't saved here. Go to the main menu to play your own."; if (between) { toMenu = true; toMenuNext = 0f; } }
                else guard = false; // nothing of the host's game was loaded here
            }
            joinNote = why;
            CoopMod.Say(why);
        }

        static void ResetSession()
        {
            CloseTrade(null, true); priceKnown.Clear();
            theirName = ""; SafeLog.Hide(null, "<friend>");
            greeted = worldLive = loading = remoteKnown = watching = wasThere = false;
            receiver = null; pendingWorld = null; heldMail.Clear(); restartSlot = 0; ResetReady(); ResetChat(); ResetCounts(); ResetBarks(); ResetFlying(); ResetHands(); ResetChoice(); ResetMods(); ResetClips(); pushes.Clear(); pushedAt.Clear(); ResetEvents(); ResetPoses(); ResetMapCheck(); ResetLayouts(); ResetClothes();
            remoteEdges = myEdges = 0;
            awayAt = menuSeenAt = nextBed = 0f; epilogue = false; epilogueCycle = -1;
            asleep.Clear(); bedOf.Clear();
            stations = null; hostJobs = null; sentJobs = null; growsSent = null; jobsNew = false;
            nextJobs = nextStations = 0f;
            looking = lookTo = default;
            lookNow = false;
            guestPicks.Clear(); sentPlans = hostPlans = null; nextPlans = 0f;
            sentPlaces = hostPlaces = null; nextPlaces = 0f;
            packers.Clear(); guestWants = null; ResetStock();
            ResetTrip();
        }

        public static void Quit()
        {
            try { link?.Dispose(); listener?.Dispose(); if (lobby != 0 && SteamApi.Alive) LeaveLobby(); }
            catch (Exception e) { CoopMod.Log.Warning("Closing online co-op: " + e.Message); }
            try { if (guard) RemoveCopiedWorld(); }
            catch (Exception e) { CoopMod.Log.Warning("Closing online co-op: " + e.Message); }
        }

        // ---------- host ----------

        static void UpdateHost()
        {
            if (link != null && !link.Open && !link.HasMail) DropGuest(link.CloseReason);
            while (listener.TryAccept(out var c))
            {
                if (link != null) { c.Close(); continue; }
                ResetSession();
                link = new TcpLink(c);
                CoopMod.Log.Msg("Player 2 is connecting.");
            }
            if (link == null && mateNew)
            {
                mateNew = false;
                ResetSession();
                LinkSteam(lobbyMate, 0);
                CoopMod.Log.Msg("Player 2 is connecting through Steam.");
            }
            if (game != null && HostTrip()) return;
            if (!mapReady && game != null && InShelter()) { mapReady = true; RecountMapPlaces(); }
            if (link == null || !greeted) return;

            bool here = InShelter();
            if (FlowManager.Instance?.ActiveState?.name == "PlanEpilogue") { epilogue = true; if (game?.m_gameCycleManager?.m_cycleModel is { } gone) epilogueCycle = gone.CyclesPassed; } else if (here) epilogue = false;
            if (worldLive || loading)
            {
                // The next part of the day or a trip changes the world, so player 2 needs a fresh copy afterwards.
                if (here && game.m_gameCycleManager.m_cycleModel.CyclesPassed == sentCycle)
                {
                    awayAt = 0f;
                    if (worldLive) { SendRoster(); SendJobs(); SendPlans(); SendPlaces(); SendStock(); }
                    return;
                }
                // The ending of an escape plan takes the shelter away for a moment. Player 2 sees it too, in the copy they have.
                if (epilogue && !here) { awayAt = 0f; return; }
                if (awayAt == 0f) awayAt = Time.realtimeSinceStartup;
                if (Time.realtimeSinceStartup - awayAt < 2f) return;
                awayAt = 0f;
                WorldNote("away", here);
                ReleasePuppet();
                worldLive = loading = false;
                link.Send(Msg.HostAway, Array.Empty<byte>());
                Status = "Online co-op: player 2 waits until you are back in the shelter";
            }
            if (!here || game.m_gameSaveInProgress || NightIsOn() || epilogue || Time.realtimeSinceStartup < nextWorldTry) return;
            nextWorldTry = Time.realtimeSinceStartup + 3f;
            WorldNote("send", here);
            SendWorld();
        }

        [System.Diagnostics.Conditional("TESTMODE")]
        static void WorldNote(string what, bool here) => CoopMod.Log.Msg($"WORLD {what} here={here} cycle={game.m_gameCycleManager.m_cycleModel.CyclesPassed} sent={sentCycle} phase={game.m_gameCycleManager.m_currentCycle?.m_currentPhase?.GetIl2CppType().Name}");

        static void DropGuest(string why)
        {
            if (InShelter()) SettleBags(true);
            GuestGone();
            ReleasePuppet();
            link.Dispose();
            link = null;
            steamStream = null;
            ResetSession();
            LetPhaseStart();
            Status = "Online co-op: waiting for player 2";
            CoopMod.Say("Player 2 left. " + why);
        }

        static void SendWorld(bool pick = true)
        {
            if (pick) SettleBags(true); else packers.Clear(); // on a trip the bags go along
            ResetStock();
            if (pick) PickGuestSurvivor(out guestSurvivor); // empty when nobody is free: player 2 starts by watching
            // Written to a temporary file, so the host's own save is not touched.
            string dir = Path.Combine(Path.GetTempPath(), "ITDCoop");
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir, "world*")) File.Delete(old);
            var stream = new KeyValueSaveFileStream("world", dir);
            if (!game.m_gameSave.SaveTo(stream.Cast<IKeyValueSaveFileStream>())) throw new IOException("the game could not write the world");
            var files = Directory.GetFiles(dir, "world*.sav");
            if (files.Length != 1) throw new IOException("the copied world was not found");
            byte[] world = File.ReadAllBytes(files[0]);
            File.Delete(files[0]);

            worldId++;
            ResetReady();
            sentJobs = null; growsSent = null; stations = null;
            guestPicks.Clear(); sentPlans = sentPlaces = null;
            sentCycle = game.m_gameCycleManager.m_cycleModel.CyclesPassed;
            link.Send(Msg.WorldBegin, WorldReceiver.Begin(worldId, Bytes(guestSurvivor), world));
            for (int i = 0; i < world.Length; i += WorldReceiver.PartSize)
                link.Send(Msg.WorldPart, world[i..Math.Min(world.Length, i + WorldReceiver.PartSize)]);
            TellAllHands();
            loading = true;
            Status = "Online co-op: player 2 is loading";
            CoopMod.Log.Msg($"Sent world {worldId}, {world.Length / 1024} KB.");
        }

        /// Survivors player 2 may walk: alive, in the shelter, without a job, and not the host's own.
        static System.Collections.Generic.List<SerializableGuid> FreeSurvivors()
        {
            var pcm = Pcm;
            var ids = pcm.m_gameModel.m_survivorIds;
            var mine = pcm.m_selectedCharacterRootCache;
            var free = new System.Collections.Generic.List<SerializableGuid>();
            for (int i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                var s = game.m_survivorManager.GetSurvivorById(id);
                if (s == null || s.Model.IsDead || s.Model.Left) continue;
                var r = RootOf(id);
                if (r == null || r.m_isDisposed || r.Pointer == mine.Pointer) continue;
                bool current = worldLive && (Same(id, guestSurvivor) || !trip && IsPicked(id));
                if (current || s.Model.OperationId.IsEmpty()) free.Add(id);
            }
            return free;
        }

        static bool PickGuestSurvivor(out SerializableGuid id)
        {
            var before = guestSurvivor; // the one they had yesterday
            id = default;
            var free = FreeSurvivors();
            if (free.Count == 0) return false;
            bool choose = theyChoose; theyChoose = false;
            int same = before.IsEmpty() ? -1 : free.FindIndex(x => Same(x, before));
            if (same < 0 && choose) return false;
            id = free[same >= 0 ? same : random.Next(free.Count)];
            return true;
        }

        static readonly System.Random random = new System.Random();

        static void SendRoster()
        {
            if (Time.realtimeSinceStartup < nextRoster) return;
            nextRoster = Time.realtimeSinceStartup + 0.5f;
            var free = FreeSurvivors();
            CheckSleepers();
            var b = new byte[1 + (free.Count + asleep.Count) * 16];
            b[0] = (byte)free.Count;
            for (int i = 0; i < free.Count; i++) Bytes(free[i]).CopyTo(b, 1 + i * 16);
            for (int i = 0; i < asleep.Count; i++) Bytes(asleep[i]).CopyTo(b, 1 + (free.Count + i) * 16);
            link.Send(Msg.Roster, b);
        }

        /// Player 2 switched survivor. The host has the last word, so two players never hold the same one.
        static bool LetGuestTake(SerializableGuid who)
        {
            if (who.IsEmpty())
            {
                if (guestSurvivor.IsEmpty()) return false;
                ReleasePuppetOnly();
                guestSurvivor = default;
                nextRoster = 0f;
                CoopMod.Say("Player 2 is watching. Their survivor is free for you.");
                return false;
            }
            if (Same(who, guestSurvivor)) return true;
            foreach (var id in FreeSurvivors())
                if (Same(id, who))
                {
                    ReleasePuppetOnly(); // the old one goes back to the shelter and can get a job
                    guestSurvivor = who;
                    nextRoster = 0f;
                    return true;
                }
            if (Time.realtimeSinceStartup >= nextRefusal)
            {
                nextRefusal = Time.realtimeSinceStartup + 0.5f;
                link.Send(Msg.Assign, Bytes(guestSurvivor));
            }
            return false;
        }

        // ---------- guest ----------

        static float atMenuSince; static bool wasThere; // player 2 was in the host's game since a world was loaded the last time

        static void UpdateGuest()
        {
            if (connecting != null)
            {
                if (!connecting.IsCompleted) return;
                var t = connecting;
                connecting = null;
                if (t.Status != TaskStatus.RanToCompletion)
                {
                    Stop("Could not reach the host: " + t.Exception?.GetBaseException().Message);
                    return;
                }
                ResetSession();
                link = new TcpLink(t.Result);
                link.Send(Msg.Hello, Hello.Make(build));
                Status = "Online co-op: connected, waiting for the host";
                CoopMod.Log.Msg(Status);
            }
            else if (link == null) CallHost();
            if (link == null) return;
            if (!link.Open && !link.HasMail) { Stop(link.CloseReason); return; }

            // Esc, Exit, Yes: player 2 went to the main menu and has left the game with that.
            if (worldLive) wasThere = true;
            if (!wasThere || restartSlot != 0 || FlowManager.Instance?.ActiveState?.name != "MainMenu") atMenuSince = 0f;
            else if (atMenuSince == 0f) atMenuSince = Time.realtimeSinceStartup;
            else if (Time.realtimeSinceStartup - atMenuSince > .5f) { atMenuSince = 0f; Stop("You left online co-op."); return; }
            if (Restarting()) return;
            if (pendingWorld != null) TryLoadWorld();
            else if (GuestTrip()) { }
            else if (loading && InShelter())
            {
                var pcm = Pcm;
                if (!guestSurvivor.IsEmpty() && pcm.GetCharacterIndexForSurvivorGuid(guestSurvivor) < 0) return; // still appearing
                roster.Clear();
                loading = false;
                worldLive = true;
                hostJobs = null; stations = null; jobsNew = false;
                stockAsked = 0;
                guestPicks.Clear(); hostPlans = hostPlaces = null;
                game.m_scavengingSurvivorsManager.m_model.Clear(); // the host's trips would block the same maps for player 2
                TakeOrWatch(guestSurvivor);
                link.Send(Msg.WorldLoaded, BitConverter.GetBytes(worldId));
                Status = "Online co-op: playing";
                firstChoice = guestSurvivor.IsEmpty(); if (!firstChoice) CoopMod.Say("You are in the host's shelter.");
            }
            else if (worldLive && InShelter())
            {
                if (watching && TakePressed()) TakeSurvivor();
                else if (lookNow) LookAt(lookTo);
                lookNow = false;
                ApplyJobs(); ApplyPlaces(); ApplyStock(); ApplyGrows(); AskAgain();
            }
            else if (worldLive)
            {
                ReleasePuppet();
                worldLive = false;
                loading = true; // comes back by itself after a cutscene
            }
        }

        static void TakeSurvivor()
        {
            if (Packing) { CoopMod.Say("Finish packing first."); return; }
            if (Choices().Count == 0) { CoopMod.Say("No free survivor right now."); return; }
            var id = Offered();
            if (asleep.Exists(x => Same(x, id))) { link.Send(Msg.Wake, Bytes(id)); return; }
            if (!roster.Exists(x => Same(x, id))) { CoopMod.Say("That survivor is busy now. Pick another one."); return; }
            TakeOrWatch(id);
            CoopMod.Say("You are playing this survivor.");
        }

        /// Guest: the survivors to choose from, free ones first, then the ones player 2 sent to bed.
        static System.Collections.Generic.List<SerializableGuid> Choices()
        {
            var all = new System.Collections.Generic.List<SerializableGuid>(roster);
            all.AddRange(asleep);
            return all;
        }

        static bool firstChoice; // guest: came into the shelter without a survivor

        /// Player 2 begins with a look at the first free survivor instead of at the host.
        static void StartChoosing()
        {
            if (!firstChoice || !worldLive || !watching || !InShelter()) return; firstChoice = false; if (roster.Count == 0) { CoopMod.Say("No survivor is free right now. You watch the host until one is."); return; }
            LookAt(roster[0]); string next = KeyFor("NextCharacter"); CoopMod.Say($"Choose your character: {(next.Length > 0 ? next : "the key for the next survivor")} shows the next one, {cfgTakeKey.Value} plays the one you see.");
        }

        /// The key the game uses for something, as the player has set it.
        static string KeyFor(string action)
        {
            try
            {
                foreach (var set in Resources.FindObjectsOfTypeAll(Il2CppType.Of<UnityEngine.InputSystem.InputActionAsset>())) foreach (var map in set.Cast<UnityEngine.InputSystem.InputActionAsset>().m_ActionMaps ?? new(0))
                {
                    if (map == null) continue;
                    foreach (var b in map.m_Bindings ?? new(0))
                    {
                        string at = string.IsNullOrEmpty(b.m_OverridePath) ? b.m_Path : b.m_OverridePath; if (b.m_Action != action || at?.StartsWith("<Keyboard>/") != true) continue; at = at[11..];
                        string name = UnityEngine.InputSystem.Keyboard.current?.TryGetChildControl(at)?.displayName; return string.IsNullOrEmpty(name) ? at.ToUpperInvariant() : name;
                    }
                }
            }
            catch (Exception e) { CoopMod.LogLimited("The key for " + action + ": " + e.Message); }
            return "";
        }

        /// Puts the camera on a free survivor without controlling them. An empty id goes back to the host.
        static void LookAt(SerializableGuid id)
        {
            if (!watching) TakeOrWatch(default);
            var root = id.IsEmpty() ? puppet ?? RootOf(hostWho) : RootOf(id);
            looking = root == null ? default : id;
            if (root != null) Follow(root);
            if (!looking.IsEmpty() && asleep.Exists(x => Same(x, id))) CoopMod.Say("This survivor is sleeping.");
            else CoopMod.Say(looking.IsEmpty() ? "Watching the host." : $"Free survivor {roster.FindIndex(x => Same(x, id)) + 1} of {roster.Count}.");
        }

        /// Walks the given survivor, or lets go of the current one and follows the host when the id is empty.
        static void TakeOrWatch(SerializableGuid id)
        {
            var pcm = Pcm;
            guestSurvivor = id;
            watching = id.IsEmpty();
            looking = default;
            if (watching)
            {
                pcm.SetCharacterAiDriven(pcm.m_selectedCharacterRootCache);
                { var host = puppet ?? RootOf(hostWho); if (host != null) Follow(host); }
                return;
            }
            var root = RootOf(id);
            if (root == null) return;
            if (IsPuppet(root)) ReleasePuppetOnly();
            SelectForced(id);
            // Selecting the survivor that was already selected does nothing in the game, so hand over control here.
            if (!root.IsInputProviderUsed(pcm.m_playerInputs.Cast<ICharacterInputProvider>())) pcm.SetCharacterPlayerInputDriven(root);
            Follow(root);
        }

        static void Follow(CharacterRoot root)
        {
            var rig = Il2CppDRS.Presentation.Camera.GameCameraRig.Instance;
            if (rig == null) return;
            rig.DRS_Game_Public_Camera_ICameraRig_FollowTransform(root.CharacterTransform, Il2CppDRS.Static.CameraType.Character);
            var los = rig.m_lineOfSightSystem;
            if (los != null) los.LineOfSightOrigin = root.CharacterTransform;
        }

        static int restartSlot; // the world that loads in place of the running one, 0 = none
        static float restartAt;
        static GameMain restartOld; // the world before it, until the game has removed it

        /// True until the old world is gone. It must not be taken for the new one. The new one must not be missed either: a trip puts its
        /// survivors on the map behind the loading screen, which stays until this player presses Continue.
        static bool Restarting()
        {
            if (restartSlot == 0) return false;
            float past = Time.realtimeSinceStartup - restartAt;
            if (past > 4f && menu != null && menu.isActiveAndEnabled)
            {
                // Not expected: the game went to the main menu after all. Load from there.
                CoopMod.Log.Warning("The game went to the main menu instead of loading.");
                menu.LoadGameDirect((ushort)restartSlot, false);
                restartSlot = 0; restartOld = null; game = null;
                return false;
            }
            if (restartOld is { } old)
            {
                if (old != null && (past < 1f || FlowManager.Instance is { IsTransitioning: true })) { game = null; return true; }
                restartOld = null;
                game = null;
            }
            else if (worldLive) restartSlot = 0;
            return false;
        }

        static bool worldGone; static float goneAt; static GameMain goneWorld; // the old world is on its way out and the next one is not there yet

        /// Between the old world and the loading screen the game draws nothing but a blue background. This goes on until the next world is there,
        /// however long this PC takes, and also when online co-op has ended meanwhile.
        static bool NothingToSee
        {
            get
            {
                if (!worldGone) return false; float past = Time.realtimeSinceStartup - goneAt;
                if (goneWorld is { } old && old != null && past < 60f) return false; goneWorld = null;
                bool there = past > 4f && Find<MainMenuScreen>() != null; if (there) toMenu = false;
                // The world is there before its first picture. That comes with the screen after the loading, when the game has finished changing to it.
                if (!there && !toMenu && Pcm?.m_sceneInitializer is { } i && i != null) there = role == Role.Guest ? worldLive : FlowManager.Instance is { IsTransitioning: false };
                if (there) { worldGone = false; return false; }
                return true;
            }
        }

        static bool toMenu; static float toMenuNext; static string flowAt = "";

        /// As if Esc was pressed in the game. Its pause menu needs to be told what it shows, so it can't be opened from outside.
        static void PressPause()
        {
            var pm = game?.m_playerManager; var pi = pm?.m_playerInputs; if (pi == null) return;
            var field = Il2CppInterop.Runtime.IL2CPP.GetIl2CppField(Il2CppInterop.Runtime.Il2CppClassPointerStore<Il2CppDRS.Game.Input.PlayerInputProvider>.NativeClassPtr, "<Pause>k__BackingField"); if (field == IntPtr.Zero) return;
            *(byte*)((byte*)pi.Pointer + (int)Il2CppInterop.Runtime.IL2CPP.il2cpp_field_get_offset(field)) = 1; pm.ProcessPlayerSpecificInputs();
        }

        /// Online co-op ended while the next place was loading. The place is a copy of the host's, nobody else is in it: straight to the main menu.
        static void BackToMenu()
        {
            if (!toMenu) return; float now = Time.realtimeSinceStartup; if (role != Role.None || !worldGone) { toMenu = false; return; }
            if (now < toMenuNext) return; toMenuNext = now + .1f; if (now - goneAt > 120f) { toMenu = false; return; }
            // the loading picture of a trip waits for its button
            if (goneWorld == null && Find<Il2CppDRS.Presentation.UI.LoadingScreens.PressToContinueLoadingScreen>() is { m_continuePressed: false } wait && wait.m_pressToContinueButton is { } go && go.gameObject.activeInHierarchy) { go.onClick.Invoke(); return; }
            if (goneWorld != null || FlowManager.Instance is not { } flow || flow.IsTransitioning || flow.m_queuedTriggers is { Count: > 0 }) { flowStill = 0f; return; }
            string at = flow.ActiveState?.name ?? ""; if (flowStill == 0f || at != flowAt) { flowStill = now; flowAt = at; } if (now - flowStill < 1.5f) return; flowStill = 0f; // right after a change the game may still go on by itself
            bool Has(string way) { for (var st = flow.ActiveState; st != null; st = st.Parent) for (int i = 0; st.m_triggers != null && i < st.m_triggers.Count; i++) if (st.m_triggers[i].m_name == way) return true; return false; }
            // Esc, Exit, Yes, like a player: any other way leaves the main menu without its picture
            if (at is "ScavengeHud" or "ShelterHud") PressPause();
            else if (at == "ConfirmationPopup" ? PressButton("YesButton") : PressButton("ExitButton")) toMenuNext = now + .5f;
            else if (Has("MainMenu") && now - goneAt > 40f) { CoopMod.Log.Msg("Back to the main menu without its button."); flow.Trigger("MainMenu", true, null); toMenuNext = now + 3f; }
        }

        static bool PressButton(string name)
        {
            foreach (var x in UnityEngine.UI.Selectable.allSelectablesArray)
                if (x != null && x.name == name && x.isActiveAndEnabled && x.IsInteractable() && x.TryCast<UnityEngine.EventSystems.ISubmitHandler>() is { } button) { button.OnSubmit(new UnityEngine.EventSystems.BaseEventData(UnityEngine.EventSystems.EventSystem.current)); return true; }
            return false;
        }

        static float flowStill;

        static void TryLoadWorld()
        {
            FlowManager flow = null;
            if (menu != null && menu.isActiveAndEnabled)
            {
                // Give the menu a moment to finish opening.
                if (menuSeenAt == 0f) menuSeenAt = Time.realtimeSinceStartup;
                if (Time.realtimeSinceStartup - menuSeenAt < 2f) return;
            }
            else
            {
                // Out of a running game it goes straight to the loading screen, the way "Reload Last Phase" does.
                menuSeenAt = 0f;
                // Right after a screen has changed the game may still go on to the next one by itself. Loading in that moment never ends.
                flow = game == null ? null : FlowManager.Instance;
                if (flow is { IsTransitioning: true } && Find<Il2CppDRS.Presentation.UI.LoadingScreens.PressToContinueLoadingScreen>() is { } card) card.m_continuePressed = true; // nobody presses the button of a map that is over
                if (flow == null || flow.IsTransitioning || flow.m_queuedTriggers is { Count: > 0 }) { flowStill = 0f; return; }
                if (flowStill == 0f) flowStill = Time.realtimeSinceStartup;
                if (Time.realtimeSinceStartup - flowStill < 1f) return;
                flowStill = 0f;
            }

            RemoveCopiedWorld();
            string dir = LocalSaveFolder();
            int slot = FirstSlot;
            while (File.Exists(SlotFile(dir, slot))) if (++slot > LastSlot) throw new InvalidDataException("no free local save slot");
            File.WriteAllText(Path.Combine(dir, Marker), slot.ToString());
            File.WriteAllBytes(SlotFile(dir, slot), pendingWorld);
            pendingWorld = null;
            loading = true;
            var before = game;
            game = null;
            Status = "Online co-op: loading the host's " + (trip ? "trip" : "shelter");
            CoopMod.Log.Msg($"Loading world {worldId} from local slot {slot}.");
            hadWorld = true; wasThere = false;
            if (flow == null) { menu.LoadGameDirect((ushort)slot, false); return; }
            restartSlot = slot;
            restartAt = Time.realtimeSinceStartup;
            restartOld = goneWorld = before; worldGone = true; goneAt = restartAt;
            flow.Cast<IRestartFlowHandler>().SetRestartFlow(new Il2CppDRS.FlowContext.SaveFlowContext((ushort)slot, false, false).Cast<Il2CppDRS.Utils.Saves.ISaveSlotInfo>());
            flow.Restart();
        }

        static string LocalSaveFolder()
        {
            string s = null;
            try { s = StandaloneUserStorageService.s_localSavePath; } catch (Exception e) { CoopMod.Log.Warning("Local save folder: " + e.Message); }
            return string.IsNullOrEmpty(s) ? Application.persistentDataPath : s;
        }

        static string SlotFile(string dir, int slot) => Path.Combine(dir, SaveUtils.GetGameSaveNameOnlyWithExtension((ushort)slot));

        /// Deletes only the slot this mod wrote, which the marker file names.
        static void RemoveCopiedWorld()
        {
            try
            {
                string dir = Application.persistentDataPath, marker = Path.Combine(dir, Marker);
                if (!File.Exists(marker)) { dir = LocalSaveFolder(); marker = Path.Combine(dir, Marker); }
                if (!File.Exists(marker)) return;
                if (int.TryParse(File.ReadAllText(marker), out int slot) && slot >= FirstSlot && slot <= LastSlot)
                {
                    File.Delete(SlotFile(dir, slot));
                    File.Delete(SlotFile(dir, slot) + ".bak");
                }
                File.Delete(marker);
            }
            catch (Exception e) { CoopMod.Log.Warning("Removing the copied world: " + e.Message); }
        }

        // ---------- messages ----------

        static void Receive()
        {
            var l = link;
            if (l == null) return;
            ReadEarlyMail();
            ReadHeldMail();
            for (int i = 0; i < 200 && link == l && l.TryReceive(out var type, out var b); i++) Read(type, b);
        }

        static void Read(Msg type, byte[] b)
        {
            var part = PartOf(type);
            if (part != null && part.Off) return;
            if (WaitsForMap(type)) { if (heldMail.Count == 0) heldSince = Time.realtimeSinceStartup; heldMail.Enqueue((type, b)); return; }
            if (IsEarly(type, b)) { earlyMail.Add((type, b)); return; }
            try { if (role == Role.Host) FromGuest(type, b); else FromHost(type, b); }
            catch (Exception e) when (part != null && IsGone(e)) { TurnOff(part, Deepest(e)); }
        }

        static void FromGuest(Msg type, byte[] b)
        {
            if (!greeted)
            {
                if (type == Msg.RoomKey) { theirKey = b.Length == 4 ? Code4(System.Text.Encoding.UTF8.GetString(b)) : "-"; return; }
                string no = type == Msg.Hello ? Hello.Check(b, build) : "This is not the co-op mod.";
                if (knocking != 0 && type != Msg.Hello) return;
                if (no == null) { if (!Knock(b)) Greet(); return; }
                CoopMod.Say("Player 2 was turned away: " + no);
                link.Send(Msg.Reject, System.Text.Encoding.UTF8.GetBytes(no));
                return;
            }
            switch (type)
            {
                case Msg.WorldLoaded:
                    if (b.Length == 4 && BitConverter.ToInt32(b, 0) == worldId && loading)
                    {
                        loading = false; worldLive = true;
                        Status = "Online co-op: playing";
                        CoopMod.Say("Player 2 is in the shelter.");
                    }
                    break;
                case Msg.State: OnState(b); break;
                case Msg.Sleep:
                    if (b.Length != 16) throw new InvalidDataException("bad bed message");
                    PutGuestToBed(FromBytes(b));
                    break;
                case Msg.Wake:
                    if (b.Length != 16) throw new InvalidDataException("bad wake message");
                    WakeForGuest(FromBytes(b));
                    break;
                case Msg.StockAsk: HearStockAsk(b); break;
                case Msg.Pick:
                    if (b.Length != 32) throw new InvalidDataException("bad map pick");
                    if (greeted && worldLive) GuestPicked(FromBytes(b[..16]), FromBytes(b[16..]));
                    break;
                case Msg.TripReady: if (held != null && b.Length == 4 && BitConverter.ToInt32(b, 0) == worldId) tripReady = true; break;
                case Msg.Bye: DropGuest(""); break;
                default: FromOther(type, b); break;
            }
        }

        static void FromHost(Msg type, byte[] b)
        {
            switch (type)
            {
                case Msg.Knock: Status = "Online co-op: the host is asked if you may come in"; break;
                case Msg.Welcome: KeepRoom(); Status = "Online co-op: waiting until the host is in the shelter"; TellName(); Do(ModsPart, TellMods); break;
                case Msg.Reject: { string why = System.Text.Encoding.UTF8.GetString(b); Stop(why.StartsWith("!") ? why[1..] : "The host said no: " + why); break; } // !: the room itself says no
                case Msg.WorldBegin: ResetHands(); ResetClothes(); ResetBarks(); ResetFlying(); receiver = new WorldReceiver(); receiver.Start(b); break;
                case Msg.WorldPart:
                    if (receiver == null) throw new InvalidDataException("unexpected world part");
                    var world = receiver.Add(b);
                    if (world == null) break;
                    ReleasePuppet();
                    worldLive = loading = remoteKnown = false;
                    worldId = receiver.WorldId;
                    ResetReady();
                    if (trip) tripId = worldId;
                    guestSurvivor = FromBytes(receiver.SurvivorId);
                    receiver = null;
                    pendingWorld = world;
                    menuSeenAt = 0f;
                    break;
                case Msg.State: OnState(b); break;
                case Msg.Roster:
                    if (b.Length % 16 != 1 || b.Length > 1 + 16 * 64 || b[0] > b.Length / 16) throw new InvalidDataException("bad survivor list");
                    roster.Clear(); asleep.Clear();
                    for (int i = 0; i < b.Length / 16; i++) (i < b[0] ? roster : asleep).Add(FromBytes(b[(1 + i * 16)..(17 + i * 16)]));
                    StartChoosing(); break;
                case Msg.Assign:
                    if (b.Length != 16) throw new InvalidDataException("bad survivor");
                    if (!worldLive || !InShelter()) break;
                    ReleasePuppetOnly();
                    TakeOrWatch(FromBytes(b));
                    CoopMod.Say("That survivor is busy, so you are back on your last one.");
                    break;
                case Msg.Sleep: BedAnswer(b); break;
                case Msg.Wake: WakeAnswer(b); break;
                case Msg.Jobs: ReadJobs(b); break;
                case Msg.Grows: HearGrows(b); break;
                case Msg.Plans: ReadPlans(b); break;
                case Msg.Places: ReadPlaces(b); break;
                case Msg.Stock: HearStock(b); break;
                case Msg.Trip: HearTrip(b); break;
                case Msg.HostAway:
                    ReleasePuppet();
                    ResetTrip();
                    worldLive = loading = false;
                    pendingWorld = null;
                    Status = "Online co-op: the host left the shelter. The next world loads by itself";
                    CoopMod.Say("Waiting for the host's next day.");
                    break;
                case Msg.Choice: HearChoice(b); break;
                case Msg.Bye: Stop("The host stopped online co-op."); break;
                default: FromOther(type, b); break;
            }
        }

        /// Messages about scavenging. Both PCs can send them, some only while they decide about the zombies on the map.
        static void FromOther(Msg type, byte[] b)
        {
            switch (type)
            {
                case Msg.Npcs: if (!leads) HearNpcs(b); break;
                case Msg.NpcPath: case Msg.NpcEmote: case Msg.NpcAlert: case Msg.NpcGrab: case Msg.NpcMode: case Msg.NpcLook: if (!leads) HearInfo(type, b); break;
                case Msg.Hit: case Msg.Damage: case Msg.Execute: case Msg.Grab: case Msg.GrabEnd: HearFight(type, b); break;
                case Msg.GrabAsk: if (!leads) HearFight(type, b); break;
                case Msg.Bag: HearBag(b); break;
                case Msg.Trade: HearTrade(b); break;
                case Msg.Down: HearDown(b); break;
                case Msg.Pause: HearPause(b); break;
                case Msg.Help: HearHelp(b); break;
                case Msg.Rules: HearRules(b); break;
                case Msg.Heal: HearHeal(b); break;
                case Msg.Chat: HearChat(b); break;
                case Msg.Bark: HearBark(b); break;
                case Msg.Thrown: HearThrown(b); break;
                case Msg.Knowledge: HearKnowledge(b); break;
                case Msg.Left: HearLeft(b); break;
                case Msg.Shape: HearShape(b); break;
                case Msg.Dog: HearDog(b); break;
                case Msg.LootAsk: if (leads) HearLootAsk(b); break;
                case Msg.LootAnswer: if (!leads) HearLootAnswer(b); break;
                case Msg.UseAsk: if (leads) HearUseAsk(b); break;
                case Msg.Talk: HearTalk(b); break;
                case Msg.Recruit: HearRecruit(b); break;
                case Msg.Skill: HearSkill(b); break;
                case Msg.BoxNames: HearBoxNames(b); break;
                case Msg.Layout: HearLayout(b); break;
                case Msg.UseAnswer: if (!leads) HearUseAnswer(b); break;
                case Msg.Name: HearName(b); break;
                case Msg.Mods: HearMods(b); break;
                case Msg.Clip: HearClip(b); break;
                case Msg.Noise: HearNoise(b); break;
                case Msg.Push: HearPush(b); break;
                case Msg.Events: HearEvents(b); break;
                case Msg.Map: HearMap(b); break;
                case Msg.Pose: HearPose(b); break;
                case Msg.PoseMask: HearPoseMask(b); break;
                case Msg.Focus: HearFocus(b); break;
                case Msg.Ready: HearReady(b); break;
                case Msg.Searched: HearSearched(b); break;
                case Msg.Hands: HearHands(b); break;
                case Msg.Decision: HearDecision(b); break;
                case Msg.BagOk: if (!leads) HearBagOk(b); break;
                case Msg.Use: HearUse(b); break;
                case Msg.ThingMove: HearThingMove(b); break;
                case Msg.Spot: HearSpot(b); break;
                case Msg.Scene: HearScene(b); break;
                case Msg.Chance: HearChance(b); break;
                case Msg.Rhythm: HearRhythms(b); break;
                case Msg.Stroll: HearStroll(b); break;
                case Msg.Watched: HearWatched(b); break;
                case Msg.Cams: HearCams(b); break;
                case Msg.Talker: HearTalker(b); break;
                case Msg.Steps: HearSteps(b); break;
                case Msg.PlanStep: HearPlan(b); break;
                case Msg.Prices: HearPrices(b); break;
                case Msg.Counted: HearCounted(b); break;
                case Msg.NpcAsk: HearNpcAsk(b); break;
                case Msg.NpcNew: HearNpcNew(b); break;
                case Msg.ThingState: HearThingState(b); break;
                case Msg.Died: HearDied(b); break;
                case Msg.TripOut: HearOut(b); break;
                case Msg.Moves: HearMoves(b); break;
                case Msg.Go: HearGo(b); break;
                case Msg.Come: HearCome(b); break;
                case Msg.Here: HearHere(b); break;
            }
        }

        static void HearFight(Msg type, byte[] b)
        {
            if (type == Msg.Execute || type == Msg.Grab || type == Msg.GrabAsk || type == Msg.GrabEnd) { if (PlayingTrip && fights.Count < 50) fights.Enqueue((type, b)); }
            else HearHit(type, b);
        }

        static void OnState(byte[] b)
        {
            var s = PlayerState.FromBytes(b);
            if (s.WorldId != worldId || !worldLive) return;
            remote = s;
            remoteEdges |= s.Edges & EdgeMask;
            if ((s.Edges & DodgeNow) != 0) theirDodge = s.Edges & (DodgeNow | DodgeForward | DodgeRight);
            remoteKnown = true;
        }

        // ---------- walking ----------

        static void SendMine()
        {
            if (trip && !together) return;
            var pcm = Pcm;
            var root = pcm?.m_selectedCharacterRootCache;
            if (root == null || root.m_isDisposed) return;
            var input = pcm.m_playerInputs;
            bool control = input != null && root.IsInputProviderUsed(input.Cast<ICharacterInputProvider>());
            byte* p = control ? (byte*)input.Pointer + 0x10 : null;
            uint now = control ? ReadButtons(p) : 0;
            myEdges |= now & EdgeMask;
            if (Time.realtimeSinceStartup < nextSend) return;
            nextSend = Time.realtimeSinceStartup + SendEvery;
            if (!pcm.m_characterRootsToSurvivorIds.TryGetValue(root, out var id)) return;
            if (watching || iAmDead) id = default;

            var pos = root.CharacterTransform.position;
            var s = new PlayerState
            {
                WorldId = worldId, Held = now & ~EdgeMask | (IsTraversing(root) ? Traversing : 0) | (FacesRight(root) ? FacingRight : 0) | (StanceOf(root) == Stance.Sneaking ? Crouching : 0) | (uint)MoveNumber(root) << MoveShift, Edges = myEdges & ~(SneakBit | DodgeBit) | TakeDodge(root),
                Axis = control ? *(float*)p : 0f,
                AimX = control ? *(float*)(p + 0x14) : 0f, AimY = control ? *(float*)(p + 0x18) : 0f,
                X = pos.x, Y = pos.y, Z = pos.z,
                Health = root.m_model.m_health.Value, Stamina = root.m_model.m_stamina.Value,
                Who1 = ((ulong*)&id)[0], Who2 = ((ulong*)&id)[1]
            };
            myEdges = 0;
            TellFocus(root);
            link.Send(Msg.State, s.ToBytes());
        }

        static void DrivePuppet()
        {
            if (!remoteKnown || !(trip ? InTrip() : InShelter())) return;
            var pcm = Pcm;
            SerializableGuid who;
            ((ulong*)&who)[0] = remote.Who1; ((ulong*)&who)[1] = remote.Who2;
            if (trip) { if (!together || partnerOut || partner.IsEmpty() || !Same(who, partner)) return; }
            else if (role == Role.Host && !LetGuestTake(who)) return;
            if (role == Role.Guest && !trip) { hostWho = who; if (HasJob(who)) return; } // the game's own AI does the work

            if (puppet != null && (puppet.m_isDisposed || !Same(who, puppetId))) ReleasePuppetOnly();
            if (puppet == null)
            {
                var r = RootOf(who);
                if (r == null || r.m_isDisposed || !watching && r.Pointer == pcm.m_selectedCharacterRootCache.Pointer) return;
                pcm.SetCharacterPlayerInputDriven(r); // stops its AI and frees its work spot
                puppetInputs = new CharacterInputsRef();
                puppetProvider = new AiCharacterInputProvider();
                puppetProvider.Initialize(puppetInputs);
                r.SetInputProvider(puppetProvider.Cast<ICharacterInputProvider>());
                puppet = r;
                puppetId = who;
                walk.Restart();
                if (trip && remote.Health > 0f) r.Motor.SetPosition(new Vector3(remote.X, remote.Y, remote.Z), true); // comes back into a map somewhere in the middle
                if (watching && looking.IsEmpty()) Follow(r);
            }

            {
                var model = puppet.m_model;
                if (trip && model.m_health.Value != remote.Health) model.m_health.Value = Math.Max(remote.Health, 1f);
                // At home too: a copy that is out of breath walks while the original runs.
                if (Math.Abs(model.m_stamina.Value - remote.Stamina) > 1f) model.m_stamina.Value = remote.Stamina;
            }
            byte* p = (byte*)puppetInputs.Pointer + 0x10;
            uint bits = ((remote.Held & ~EdgeMask) | remoteEdges) & (trip ? TripMask : ShelterMask) & ButtonMask & ~SneakBit;
            remoteEdges = 0;
            Crouch(puppet, (remote.Held & Crouching) != 0);
            float axis = remote.Axis;
            string theirs = TheirMove, mine = MoveName(puppet);
            CompareMoves(theirs, mine);
            QuickMoves(puppet, theirs, mine, ref bits);
            Search(puppet, theirs, mine, ref axis, ref bits);
            Peek(puppet, theirs, mine, ref axis, ref bits);
            walk.Hold = Kind(theirs) == Kind(mine) && Kind(mine) != "Walk" && !JustStands(puppet) || IsPeek(mine) && IsPeek(theirs);
            walk.CatchUp(puppet, new Vector3(remote.X, remote.Y, remote.Z), (remote.Held & Traversing) != 0, (remote.Held & FacingRight) != 0, false, ref axis, ref bits);
            JumpAfter(puppet, theirs, mine, ref axis, ref bits);
            if (quick == "Rush") bits |= SprintBit | (rushNow ? DodgeBit : 0);
            WriteInputs(p, axis, bits, trip ? remote.AimX : 0f, trip ? remote.AimY : 0f);
        }

        static Stance StanceOf(CharacterRoot r) => r.m_stateMachine?.m_motorControls?.DesiredStance ?? Stance.Standing;

        /// Crouches or stands up like the original, whatever this copy did before.
        static void Crouch(CharacterRoot r, bool down)
        {
            if (down == (StanceOf(r) == Stance.Sneaking) || r.m_stateMachine?.m_motorControls is not { } m) return;
            m.DesiredStance = down ? Stance.Sneaking : Stance.Standing;
        }

        /// True while a character vaults, climbs, takes stairs, jumps or lands.
        static bool IsTraversing(CharacterRoot r) => (MoveOf(r) & 1) != 0;

        /// True while a character hangs on a ledge or a window and waits for a button.
        static bool IsHanging(CharacterRoot r) => (MoveOf(r) & 4) != 0;

        static bool IsOnLadder(CharacterRoot r) => (MoveOf(r) & 16) != 0;

        /// True while something else decides where a character is: a grab, an execution, a knockdown.
        static bool IsHeld(CharacterRoot r) => (MoveOf(r) & 2) != 0;

        /// True while a hit staggers a character.
        static bool IsReeling(CharacterRoot r) => (MoveOf(r) & 32) != 0;

        /// True while a character is thrown back or gets up at the end of a grab.
        static bool LeavesGrab(CharacterRoot r) => (MoveOf(r) & 64) != 0;

        /// True while a grab holds a character in its place.
        static bool InGrab(CharacterRoot r) => (MoveOf(r) & 128) != 0;

        static int MoveOf(CharacterRoot r)
        {
            var leaf = r.m_stateMachine?.m_activeLeafState;
            if (leaf == null) return 0;
            var type = IL2CPP.il2cpp_object_get_class(leaf.Pointer);
            if (moves.TryGetValue(type, out int kind)) return kind;
            string space = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_namespace(type)) ?? "";
            string name = System.Runtime.InteropServices.Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(type)) ?? "";
            bool In(params string[] parts) => Array.Exists(parts, x => space.EndsWith("ConcreteStates." + x, StringComparison.Ordinal));
            if (name == "AirborneState" || In("Vaulting", "HopOnOff", "LadderClimbing", "LedgeClimbing", "Stairs", "Jumping", "Landing", "WindowHang")) kind = 1;
            else if (name == "AnchoringState" || name == "DeanchoringState") kind = 1;
            else if (name == "DeadState" || In("StruggleStates", "Execution", "SyncedAnimation", "KnockedOff", "DoorPeeking")) kind = 2;
            if (name == "LadderIdleState") kind |= 16;
            if (name == "LedgeIdleState" || name == "WindowHangIdleState") kind |= 4;
            if (name == "HalfTurningState" || name == "QuarterTurningState") kind |= 8;
            if (name == "HitReactionState") kind |= 32;
            if (name == "StruggleExitState") kind |= 64;
            if (name == "StruggleHoldingState" || name == "StruggleReactState") kind |= 128;
            CoopMod.Log.Msg($"Movement {name}: {((kind & 1) != 0 ? "vault or climb" : (kind & 2) != 0 ? "held" : "normal")}");
            return moves[type] = kind;
        }

        static void ReleasePuppet()
        {
            remoteKnown = false;
            remoteEdges = 0;
            myFocus = theirFocus = default;
            ReleasePuppetOnly();
        }

        static void ReleasePuppetOnly()
        {
            var r = puppet;
            puppet = null;
            if (r == null) return;
            if (puppetInputs != null) for (byte* p = (byte*)puppetInputs.Pointer + 0x10, end = p + InputSize; p < end; p++) *p = 0; // stand still
            try { if (!r.m_isDisposed && Pcm != null) Pcm.SetCharacterAiDriven(r); }
            catch (Exception e) { CoopMod.LogLimited("Releasing the other survivor: " + e); }
            puppetProvider = null; puppetInputs = null;
        }

        // ---------- helpers ----------

        static CharacterRoot RootOf(SerializableGuid id) =>
            Pcm.m_survivorIdToCharacterRoots.TryGetValue(id, out var r) ? r : null;

        static bool Same(SerializableGuid a, SerializableGuid b) =>
            ((ulong*)&a)[0] == ((ulong*)&b)[0] && ((ulong*)&a)[1] == ((ulong*)&b)[1];

        static byte[] Bytes(SerializableGuid id)
        {
            var b = new byte[16];
            fixed (byte* p = b) *(SerializableGuid*)p = id;
            return b;
        }

        static SerializableGuid FromBytes(byte[] b)
        {
            fixed (byte* p = b) return *(SerializableGuid*)p;
        }
    }
}
