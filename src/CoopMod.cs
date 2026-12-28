using System;
using System.Text.RegularExpressions;
using System.Reflection;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Users;
using Il2CppDRS.Game;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Environment.Interactable;
using Il2CppDRS.Game.GamePhase;
using Il2CppDRS.Game.Input;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Input;
using Il2CppDRS.Presentation.Camera;
using Il2CppDRS.Static;
using DrsInputManager = Il2CppDRS.Input.InputManager;
using ReadOnlySurvivors = Il2CppSystem.Collections.Generic.IReadOnlyList<Il2CppDRS.Game.Survivor.Survivor>;
using SurvivorList = Il2CppSystem.Collections.Generic.List<Il2CppDRS.Game.Survivor.Survivor>;

[assembly: MelonInfo(typeof(ITDCoop.CoopMod), "Dead Together", "2.0.1", "AlyciaX")]
[assembly: MelonGame("PikPok", "IntoTheDeadOurDarkestDays")]
[assembly: HarmonyDontPatchAll]

namespace ITDCoop
{
    /// <summary>
    /// Two-player, shared-screen co-op for scavenging trips.
    /// Nothing in the game is patched until co-op is switched on with the toggle key.
    /// </summary>
    public class CoopMod : MelonMod
    {
        internal static SafeLog Log;

        // settings (UserData/ITDCoop.cfg)
        static MelonPreferences_Entry<string> cfgToggle, cfgCycle, cfgRegroup;
        static MelonPreferences_Entry<int> cfgPad;
        static MelonPreferences_Entry<bool> cfgSharedVision, cfgOverlay;
        static MelonPreferences_Entry<float> cfgMaxZoom;

        static bool patched;
        static bool enabled;
        static int cycle;
        static string notice = "";
        static float noticeUntil;
        static bool guiBroken;
        static float nextErrorLog;
        static int errorsLeftOut;

        // chosen when a trip starts
        static PlayableCharacterManager pcm;
        static Survivor p2Survivor;
        static float bindDeadline;

        // live while player 2 is in the level
        static CharacterRoot p1Root, p2Root;
        static PlayerInputProvider p2Input;
        static DrsInputActions p2Actions;
        static InputUser p2User;
        static Gamepad p2Pad;
        static InputDevice p1Device;
        static bool p2MapsOn, p2AimMapOn;

        // camera
        static GameObject camTarget;
        static float zoom, baseDistance, zoomSampleAt;
        static bool visionChanged;

        static bool Bound => p2Root != null;

        public override void OnInitializeMelon()
        {
            Log = new SafeLog(LoggerInstance);
            var c = MelonPreferences.CreateCategory("ITDCoop");
            // Own file, so nothing here can affect the settings of other mods.
            c.SetFilePath("UserData/ITDCoop.cfg", true, false);
            cfgToggle = c.CreateEntry("ToggleKey", "F8", description: "Turns co-op on or off. Turn it on in the shelter, before the trip starts.");
            cfgCycle = c.CreateEntry("CycleSurvivorKey", "F9", description: "Picks which survivor player 2 gets on the next trip.");
            cfgRegroup = c.CreateEntry("RegroupKey", "F7", description: "Moves player 2 next to player 1.");
            cfgPad = c.CreateEntry("Player2Gamepad", -1, description: "Gamepad number for player 2, counting from 0. -1 picks one automatically.");
            cfgSharedVision = c.CreateEntry("SharedVision", true, description: "Turns off the line-of-sight shading in co-op, so both players can see.");
            cfgMaxZoom = c.CreateEntry("MaxZoomOut", 12f, description: "How far the camera may pull back when the players split up.");
            cfgOverlay = c.CreateEntry("ShowOverlay", true, description: "Shows player 2's health and stamina.");
            Online.Init(c);
            Online.StartCheck();
            c.SaveToFile(false);
            ITDShared.Tools.Log = s => Log.Msg(s); ITDShared.Tools.Complain = s => LogLimited(s);
            ITDShared.Tongue.Start(System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.ModsDirectory, "Dead Together"));
            Log.Msg($"Dead Together {Info.Version}, protocol {Net.Hello.Version}, game {Application.version}: {Online.Keys}");
        }

        // ---------- patches ----------

        static bool ApplyPatches(HarmonyLib.Harmony h)
        {
            if (patched) return true;
            try
            {
                Patch(h, typeof(PlayableCharacterManager), nameof(PlayableCharacterManager.SpawnSurvivors), nameof(SpawnPrefix), null);
                Patch(h, typeof(PlayerInputProvider), nameof(PlayerInputProvider.GatherDeviceInputs), null, nameof(GatherPostfix));
                Patch(h, typeof(GamePhaseScavenge), nameof(GamePhaseScavenge.ProgressPhase), nameof(ProgressPrefix), null);
                Patch(h, typeof(DrsInputManager), nameof(DrsInputManager.OnActiveDeviceChanged), nameof(DevicePrefix), null);
                Patch(h, typeof(Interactable), nameof(Interactable.CharacterEnterFocus), nameof(FocusPrefix), nameof(FocusPostfix));
                Patch(h, typeof(Interactable), nameof(Interactable.CharacterRefreshFocus), nameof(FocusPrefix), nameof(FocusPostfix));
                Patch(h, typeof(Interactable), nameof(Interactable.CharacterExitFocus), nameof(FocusPrefix), nameof(FocusPostfix));
                patched = true;
            }
            catch (Exception e)
            {
                Log.Error("Could not hook the game, co-op stays off: " + e);
                h.UnpatchSelf();
            }
            return patched;
        }

        static void Patch(HarmonyLib.Harmony h, Type type, string method, string prefix, string postfix)
        {
            var target = AccessTools.DeclaredMethod(type, method) ?? throw new MissingMethodException(type.FullName, method);
            h.Patch(target, Hook(prefix), Hook(postfix));
        }

        static HarmonyMethod Hook(string name) =>
            name == null ? null : new HarmonyMethod(typeof(CoopMod).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));

        /// Adds player 2's survivor to the list the game is about to spawn for a trip.
        static void SpawnPrefix(PlayableCharacterManager __instance, ReadOnlySurvivors __0)
        {
            try
            {
                Release("new level");
                p2Survivor = null;
                pcm = __instance;
                if (!enabled || !__instance.m_sceneInitializer.m_isScavengeLevel) return;

                var list = __0?.TryCast<SurvivorList>();
                if (list == null || list.Count == 0) { Say("Co-op: the survivor list was not usable, playing solo."); return; }
                if (FindPad() == null) { Say("Co-op: no gamepad found for player 2, playing solo."); return; }

                var p1 = list[0];
                var second = list.Count > 1 ? list[1] : PickSurvivor(__instance, p1);
                if (second == null) { Say("Co-op: no other healthy survivor to send, playing solo."); return; }

                // The game picks a random survivor when the selected one is not in the list.
                __instance.m_gameModel.SelectedSurvivorId = p1.Guid;
                if (list.Count == 1) list.Add(second);
                p2Survivor = second;
                bindDeadline = Time.realtimeSinceStartup + 90f;
                Log.Msg("Player 2's survivor added to the trip.");
            }
            catch (Exception e) { p2Survivor = null; Log.Error("Adding player 2 failed: " + e); }
        }

        /// Reads player 2's gamepad right after the game has read player 1's controls.
        static void GatherPostfix(PlayerInputProvider __instance)
        {
            if (!Bound || p2Input == null || __instance.Pointer == p2Input.Pointer) return;
            try
            {
                UpdatePlayer2Maps(__instance);
                p2Input.GatherDeviceInputs();
                if (!p2MapsOn) return;
                var quick = p2Root.QuickEquipHandler;
                if (quick == null) return;
                if (p2Input.QuickEquipMelee) quick.QuickEquip(QuickEquipType.Melee);
                else if (p2Input.QuickEquipFirearm) quick.QuickEquip(QuickEquipType.Firearm);
                else if (p2Input.QuickEquipThrowable) quick.QuickEquip(QuickEquipType.Throwable);
                else if (p2Input.QuickUnequip) quick.QuickUnequip();
            }
            catch (Exception e) { LogLimited("Player 2 input: " + e); }
        }

        /// Leaving the level: player 2's loot goes to the shelter like player 1's.
        static void ProgressPrefix(GamePhaseScavenge __instance)
        {
            if (!Bound || p2Survivor == null) return;
            try
            {
                if (!p2Survivor.Model.IsDead)
                {
                    var shelter = __instance.m_locationsManager.CurrentShelterLocation;
                    bool all = p2Survivor.Inventory.TransferAllToOther(shelter.Inventory, false);
                    Log.Msg("Player 2's loot moved to the shelter" + (all ? "." : ", some items may have stayed in the backpack."));
                }
            }
            catch (Exception e) { Log.Error("Moving player 2's loot failed, it stays in their backpack: " + e); }
            Release("trip over");
        }

        /// The game follows whichever device was used last. During play that must stay player 1's.
        static bool DevicePrefix(DrsInputManager __instance, InputDevice __0, InputDevice __1)
        {
            if (!Bound || p2Pad == null || __1 == null) return true;
            try
            {
                if (__1.deviceId != p2Pad.deviceId) { p1Device = __1; return true; }
                if (!Player1InPlay()) return true; // menus, loot screens and struggles take either player
                __instance.m_activeDeviceDetector.m_lastActiveDevice = __0;
                return false;
            }
            catch (Exception e) { LogLimited("Device switch: " + e); return true; }
        }

        /// Lets interaction prompts appear for player 2 as well.
        static void FocusPrefix(CharacterRoot __0, out bool __state)
        {
            __state = false;
            if (!Bound || pcm == null || __0 == null || p1Root == null || __0.Pointer != p2Root.Pointer) return;
            pcm.m_selectedCharacterRootCache = p2Root;
            __state = true;
        }

        static void FocusPostfix(bool __state)
        {
            if (__state) pcm.m_selectedCharacterRootCache = p1Root;
        }

        // ---------- per-frame work ----------


        public override void OnUpdate()
        {
            Online.Update(HarmonyInstance);
            UpdateLines();
            if (Pressed(cfgToggle)) { if (Online.Active) Say("Shared-screen co-op can't run during online co-op."); else Toggle(); }
            if (!enabled && !Bound) return;
            try
            {
                if (Pressed(cfgCycle) && !Bound) { cycle++; Say("Co-op: player 2 will get the next survivor in line."); }
                if (p2Survivor != null && !Bound) TryBind();
                if (!Bound) return;
                if (StillValid()) { if (Pressed(cfgRegroup)) Regroup(); }
            }
            catch (Exception e) { LogLimited("Update: " + e); }
        }

        public override void OnLateUpdate()
        {
            if (Bound)
                try { UpdateCamera(); }
                catch (Exception e) { LogLimited("Camera: " + e); }
            try { Online.Tags(); }
            catch (Exception e) { LogLimited("Names: " + e); }
        }

        public override void OnApplicationQuit() => Online.Quit();

        internal static bool SharedScreenOn => enabled;

        void Toggle()
        {
            if (!enabled)
            {
                if (!ApplyPatches(HarmonyInstance)) { Say("Co-op could not start, see the MelonLoader log."); return; }
                enabled = true;
                Say(FindPad() == null
                    ? "Co-op ON. Connect a gamepad for player 2, then start a trip."
                    : $"Co-op ON. Player 2: {FindPad().displayName}. Start a trip.");
            }
            else
            {
                enabled = false;
                p2Survivor = null;
                Release("switched off");
                Say("Co-op OFF.");
            }
        }

        static void TryBind()
        {
            if (Time.realtimeSinceStartup > bindDeadline) { p2Survivor = null; Say("Co-op: player 2 did not appear, playing solo."); return; }
            var selected = pcm.m_selectedCharacterRootCache;
            var main = pcm.m_playerInputs;
            if (selected == null || main == null || !selected.IsInputProviderUsed(main.Cast<ICharacterInputProvider>())) return;

            var roots = pcm.m_characterRoots;
            CharacterRoot found = null;
            for (int i = 0; i < roots.Count; i++)
            {
                var r = roots[i];
                if (r == null || r.Pointer == selected.Pointer) continue;
                if (pcm.m_characterRootsToSurvivorIds.TryGetValue(r, out var id) && id == p2Survivor.Guid) { found = r; break; }
            }
            if (found == null) return;

            var pad = FindPad();
            if (pad == null) { p2Survivor = null; Say("Co-op: player 2's gamepad is gone, playing solo."); return; }

            var im = DrsInputManager.Instance;
            var last = im.LastActiveInputDevice;
            p1Device = last != null && last.deviceId != pad.deviceId ? last : Keyboard.current;
            p2Pad = pad;

            p2Actions = new DrsInputActions();
            p2User = InputUser.PerformPairingWithDevice(pad);
            p2User.AssociateActionsWithUser(p2Actions.asset.Cast<IInputActionCollection>());
            p2Input = new PlayerInputProvider();
            p2Input.m_inputActions = p2Actions;
            p2MapsOn = p2AimMapOn = false;

            p1Root = selected;
            p2Root = found;
            found.SetInputProvider(p2Input.Cast<ICharacterInputProvider>());
            StartCamera();
            Say("Co-op: player 2 has joined.");
        }

        static bool StillValid()
        {
            if (!enabled || pcm == null || !pcm.m_sceneInitializer.m_isScavengeLevel || p1Root.m_isDisposed || p2Root.m_isDisposed)
            { Release("level closed"); return false; }
            var selected = pcm.m_selectedCharacterRootCache;
            if (selected == null || selected.Pointer != p1Root.Pointer) { Release("player 1 changed"); return false; }
            if (!p2Pad.added) { Say("Co-op: player 2's gamepad disconnected."); Release("gamepad gone"); return false; }
            return true;
        }

        static void Release(string why)
        {
            if (!Bound) return;
            Log.Msg("Player 2 released: " + why);
            var root = p2Root;
            p2Root = null;
            try { SetMaps(false, false); } catch (Exception e) { LogLimited("Release controls: " + e); }
            try { if (!root.m_isDisposed && pcm != null) pcm.SetCharacterAiDriven(root); } catch (Exception e) { LogLimited("Release character: " + e); }
            try { if (p2User.valid) p2User.UnpairDevicesAndRemoveUser(); } catch (Exception e) { LogLimited("Release gamepad: " + e); }
            try { StopCamera(); } catch (Exception e) { LogLimited("Release camera: " + e); }
            p1Root = null; p2Input = null; p2Pad = null; p1Device = null; p2Survivor = null;
            // The action set is kept referenced until the next trip, so its finalizer never runs with maps enabled.
        }

        // ---------- controls ----------

        /// True while player 1 has normal control: no menu, loot screen, struggle or cutscene.
        static bool Player1InPlay() =>
            DrsInputManager.Instance.InputActions.m_GameplayCommon.enabled
            && p1Root.IsInputProviderUsed(pcm.m_playerInputs.Cast<ICharacterInputProvider>());

        static void UpdatePlayer2Maps(PlayerInputProvider main)
        {
            bool play = !p1Root.m_isDisposed && !p2Root.m_isDisposed && Player1InPlay();
            if (play && !p2MapsOn) GiveDeviceBackToPlayer1();
            SetMaps(play, play && p2Input.IsAimingEnabled());
        }

        static void SetMaps(bool play, bool aim)
        {
            if (p2Actions == null || (play == p2MapsOn && aim == p2AimMapOn)) return;
            Set(p2Actions.m_GameplayCommon, play);
            Set(p2Actions.m_Scavenge, play);
            Set(p2Actions.m_ScavengeAiming, play && aim);
            Set(p2Actions.m_ScavengeNotAiming, play && !aim);
            p2MapsOn = play;
            p2AimMapOn = aim;
        }

        static void Set(InputActionMap map, bool on)
        {
            if (map.enabled == on) return;
            if (on) map.Enable(); else map.Disable();
        }

        /// After player 2 used a menu, the game still listens to their gamepad. Hand it back.
        static void GiveDeviceBackToPlayer1()
        {
            var im = DrsInputManager.Instance;
            var last = im.LastActiveInputDevice;
            if (last == null || p1Device == null || last.deviceId != p2Pad.deviceId) return;
            im.m_activeDeviceDetector.m_lastActiveDevice = p1Device;
            im.OnActiveDeviceChanged(last, p1Device);
        }

        static Gamepad FindPad()
        {
            var pads = Gamepad.all;
            int n = pads.Count;
            if (n == 0) return null;
            if (cfgPad.Value >= 0) return cfgPad.Value < n ? pads[cfgPad.Value] : null;
            if (n == 1) return pads[0];
            var last = DrsInputManager.Instance?.LastActiveInputDevice;
            for (int i = n - 1; i >= 0; i--)
                if (last == null || pads[i].deviceId != last.deviceId) return pads[i];
            return pads[n - 1];
        }

        static Survivor PickSurvivor(PlayableCharacterManager manager, Survivor p1)
        {
            var survivors = manager.m_sceneInitializer.m_gameMain.m_survivorManager;
            var ids = manager.m_gameModel.m_survivorIds;
            var fit = new System.Collections.Generic.List<Survivor>();
            for (int i = 0; i < ids.Count; i++)
            {
                var s = survivors.GetSurvivorById(ids[i]);
                if (s == null || s.Pointer == p1.Pointer || s.Model.IsDead || s.Model.Left) continue;
                fit.Add(s);
            }
            if (fit.Count == 0) return null;
            fit.Sort((a, b) => b.Model.Health.Value.CompareTo(a.Model.Health.Value));
            return fit[cycle % fit.Count];
        }

        static void Regroup()
        {
            if (!Player1InPlay() || p2Survivor.Model.IsDead) return;
            p2Root.Motor.SetPosition(p1Root.CharacterTransform.position, true);
            Say("Co-op: player 2 moved to player 1.");
        }

        // ---------- camera ----------

        static void StartCamera()
        {
            var rig = GameCameraRig.Instance;
            if (rig == null) return;
            camTarget = new GameObject("ITDCoop camera target");
            camTarget.transform.position = p1Root.CharacterTransform.position;
            zoom = 0f; baseDistance = 0f;
            zoomSampleAt = Time.time + 1.5f;
            rig.DRS_Game_Public_Camera_ICameraRig_FollowTransform(camTarget.transform, Il2CppDRS.Static.CameraType.Character);
            var los = rig.m_lineOfSightSystem;
            if (los != null) los.LineOfSightOrigin = p1Root.CharacterTransform;
            visionChanged = cfgSharedVision.Value && rig.Cast<Il2CppDRS.Game.Public.Camera.ICameraRig>().EnableLineOfSight;
            if (visionChanged) rig.Cast<Il2CppDRS.Game.Public.Camera.ICameraRig>().EnableLineOfSight = false;
        }

        static void StopCamera()
        {
            var rig = GameCameraRig.Instance;
            if (rig != null)
            {
                if (visionChanged) rig.Cast<Il2CppDRS.Game.Public.Camera.ICameraRig>().EnableLineOfSight = true;
                if (p1Root != null && !p1Root.m_isDisposed && p1Root.CharacterTransform != null)
                    rig.DRS_Game_Public_Camera_ICameraRig_FollowTransform(p1Root.CharacterTransform, Il2CppDRS.Static.CameraType.Character);
            }
            visionChanged = false;
            if (camTarget != null) UnityEngine.Object.Destroy(camTarget);
            camTarget = null;
        }

        static void UpdateCamera()
        {
            if (camTarget == null || p1Root.m_isDisposed || p2Root.m_isDisposed) return;
            Vector3 a = p1Root.CharacterTransform.position;
            // A dead player 2 no longer pulls the camera.
            Vector3 b = p2Survivor.Model.IsDead ? a : p2Root.CharacterTransform.position;
            Vector3 mid = (a + b) * 0.5f;

            var cam = GameCameraRig.Instance?.m_camera;
            if (cam == null) { camTarget.transform.position = mid; return; }
            Vector3 fwd = cam.transform.forward;
            if (baseDistance <= 0f && Time.time > zoomSampleAt)
                baseDistance = Mathf.Max(1f, Vector3.Dot(mid - cam.transform.position, fwd) - zoom);

            float want = 0f;
            if (baseDistance > 0f)
            {
                float tanV = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
                float width = Mathf.Abs(Vector3.Dot(a - b, cam.transform.right)) + 5f;
                float height = Mathf.Abs(Vector3.Dot(a - b, cam.transform.up)) + 5f;
                float need = Mathf.Max(width / (2f * tanV * cam.aspect), height / (2f * tanV));
                want = Mathf.Clamp(need - baseDistance, 0f, cfgMaxZoom.Value);
            }
            zoom = Mathf.Lerp(zoom, want, 1f - Mathf.Exp(-3f * Time.deltaTime));
            // The camera keeps its distance to this point, so moving the point back zooms out.
            camTarget.transform.position = mid - fwd * zoom;
        }

        // ---------- overlay and helpers ----------

        public override void OnGUI()
        {
            if (guiBroken) return;
            try
            {
                if (!linesDrawn)
                {
                    float y = Banner(ShownStatus, 20f);
                    Banner(ShownNotice, y);
                }
                if (!Bound || !cfgOverlay.Value || p2Survivor == null) return;
                var m = p2Survivor.Model;
                string text = m.IsDead
                    ? "Player 2: dead"
                    : $"Player 2   health {m.Health.Value:0}/{m.Health.MaxValue:0}   stamina {m.Stamina.Value:0}/{m.Stamina.MaxValue:0}";
                Banner(text, 90f);
            }
            catch (Exception e) { guiBroken = true; Log.Warning("On-screen text is off: " + e.Message); }
        }

        const float ShowFor = 10f;
        static bool linesDrawn;
        static string statusSeen = "";
        static float statusUntil;

        static string ShownNotice => ITDShared.Tongue.T(Online.PausedBy ?? (Online.MenuTells || Time.realtimeSinceStartup >= noticeUntil || Online.Ending ? "" : notice));
        static string ShownStatus => Online.MenuTells || !Online.Active || Time.realtimeSinceStartup >= statusUntil && !Online.HoldsGame || Online.Ending ? "" : ITDShared.Tongue.T(Online.Status);

        /// Every message goes away by itself. A countdown is one message, not a new one every second.
        static void UpdateLines()
        {
            string s = Online.Active ? Regex.Replace(Online.Status ?? "", "[0-9]+ s\\.", "") : "";
            if (s != statusSeen) { statusSeen = s; statusUntil = Time.realtimeSinceStartup + ShowFor; }
            try { linesDrawn = Online.Lines(ShownStatus, ShownNotice); }
            catch (Exception e) { linesDrawn = false; LogLimited("Messages: " + e); }
        }

        static GUIStyle style;

        /// One line of large text on a dark box at the top of the screen. Returns where the next line goes.
        static float Banner(string text, float y)
        {
            if (string.IsNullOrEmpty(text)) return y;
            float scale = Mathf.Max(1f, Screen.height / 1080f), h = 44f * scale, w = Mathf.Min(Screen.width - 40f, 1300f * scale);
            if (style == null) style = new GUIStyle { alignment = TextAnchor.MiddleCenter };
            style.fontSize = (int)(24f * scale);
            style.normal.textColor = Color.white;
            var r = new Rect((Screen.width - w) / 2f, y, w, h);
            GUI.Box(r, "");
            GUI.Label(r, text, style);
            return y + h + 6f;
        }

        internal static void Say(string text)
        {
            notice = text;
            noticeUntil = Time.realtimeSinceStartup + ShowFor;
            Log.Msg(text);
        }

        internal static void Hush() => noticeUntil = 0f;

        internal static void LogLimited(string text)
        {
            if (Time.realtimeSinceStartup < nextErrorLog) { errorsLeftOut++; return; }
            nextErrorLog = Time.realtimeSinceStartup + 5f;
            Log.Error(text + (errorsLeftOut > 0 ? $"\n({errorsLeftOut} more errors since the last one are not shown)" : ""));
            errorsLeftOut = 0;
        }

        internal static bool Held(MelonPreferences_Entry<string> entry)
        {
            var kb = Keyboard.current;
            return kb != null && !Online.Typing && Enum.TryParse<Key>(entry.Value, true, out var key) && key != Key.None && kb[key].isPressed;
        }

        internal static bool Pressed(MelonPreferences_Entry<string> entry)
        {
            var kb = Keyboard.current;
            return kb != null && !Online.Typing && Enum.TryParse<Key>(entry.Value, true, out var key) && key != Key.None && kb[key].wasPressedThisFrame;
        }
    }
}
