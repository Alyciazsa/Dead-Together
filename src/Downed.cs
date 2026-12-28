using System;
using System.IO;
using HarmonyLib;
using ITDCoop.Net;
using ITDShared;
using MelonLoader;
using UnityEngine;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model;

namespace ITDCoop
{
    /// <summary>
    /// Nobody dies at once while the other player is on the same map. The survivor goes down with temporary health that runs out;
    /// hits take from it too. The other player stands next to them and holds a key, then they get up with some health and an injury.
    /// Each PC decides for the survivor its own player walks. The numbers are the host's.
    /// </summary>
    static unsafe partial class Online
    {
        const float HelpNear = 1.7f, StillSpeed = 0.3f, AloneFor = 3f;
        const int InteractHeld = 0x5; // the game's interact button, held

        sealed class Fallen
        {
            public float Left, Full, Helped, HelpedAt;
            public byte Hits;       // a hit starts the helping again
            public bool Lay;        // lies still
            /// For the circle. Between two messages it goes on by itself.
            internal float Circle { get { float ago = Time.realtimeSinceStartup - HelpedAt; return Helped <= 0f || ago > .9f ? 0f : Mathf.Clamp01(Helped + Mathf.Min(ago, .5f) / Mathf.Max(.1f, rules.HelpSeconds)); } }
        }

        static Fallen myFall, theirFall;
        static float nextDown, nextHelp, helpFor, aloneSince;
        static byte helpHits;
        static bool helpDone;
        static readonly Sign keySign = new Sign(), downSign = new Sign(), theirSign = new Sign();
        static int keySignAt;       // the frame in which a held key wanted a sign

        static MelonPreferences_Entry<string> cfgHelpKey;

        static void PatchDown(HarmonyLib.Harmony h)
        {
            h.Patch(Target(typeof(Survivor), nameof(Survivor.DRS_Game_Damage_IDamageReceiver_Damage)), Hook(nameof(HitWhileDownPrefix)));
            h.Patch(Target(typeof(InventoryManager), nameof(InventoryManager.OnUseItem)), Hook(nameof(UseWhileDownPrefix)));
        }

        static Survivor Own => tripOwn.IsEmpty() ? null : game?.m_survivorManager?.GetSurvivorById(tripOwn);
        static bool PartnerThere => together && !partnerOut && !partnerDead && !partner.IsEmpty();
        static bool Lies(bool mine) => (mine ? myFall : theirFall) != null;

        static void ResetDown()
        {
            Falling.LetGoAll(); RedLook.Off(); keySign.Hide(); downSign.Hide(); theirSign.Hide();
            var f = myFall; myFall = theirFall = null; helpFor = aloneSince = 0f; helpDone = false;
            if (f == null || iAmDead) return;
            try // co-op ended while they lay there: they get up with the least health
            {
                if (Mine is not { } me || me.m_model?.m_health is not { } life) return;
                Falling.GetUp(me); life.Value = life.MaxValue * rules.Least / 100f;
            }
            catch (Exception e) { CoopMod.LogLimited("Getting up: " + e); }
        }

        /// Every frame on a map.
        static void UpdateDown()
        {
            bool still = Time.timeScale == 0f; float dt = still ? 0f : Time.deltaTime;
            var me = PlayingTrip && !watching && !iAmDead ? Mine : null; var life = me?.m_model?.m_health;
            if (life != null) MineDown(me, life, dt); else if (myFall != null) { myFall = null; downSign.Hide(); }
            RedLook.Show(myFall != null); TheirsDown(me, dt);
            bool key = keySignAt >= Time.frameCount - 1; if (!key) keySign.Hide();
            // Whoever still stands sees how much time is left. The key takes its place while it is held.
            if (theirFall is { Full: > 0f } f && puppet != null && !puppet.m_isDisposed && !key) theirSign.Show(puppet, Pictures.Kit, f.Circle, Mathf.CeilToInt(f.Left), Mathf.RoundToInt(f.Full)); else theirSign.Hide();
        }

        static void KeySign(CharacterRoot at, MelonPreferences_Entry<string> key, float share, int left = -1, int full = 0)
        {
            keySignAt = Time.frameCount; keySign.Show(at, Pictures.Of(Enum.TryParse<UnityEngine.InputSystem.Key>(key.Value, true, out var k) ? k : UnityEngine.InputSystem.Key.None), share, left, full);
        }

        // ---------- my survivor ----------

        static void MineDown(CharacterRoot me, ClampedObservableFloat life, float dt)
        {
            float now = Time.realtimeSinceStartup;
            if (myFall == null)
            {
                if (link != null && (PartnerThere && theirFall == null || ThirdStands)) Falling.Keep(life); else Falling.LetGo(life);
                if (!Falling.AtTheEnd(life)) return;
                CloseTrade(null, true);
                life.Value = Falling.Low; float full = life.MaxValue * rules.Times;
                myFall = new Fallen { Left = full, Full = full }; aloneSince = 0f;
                CoopMod.Log.Msg($"Your survivor is down, temporary health {full:0}.");
                Falling.Knock(me); TellDown(); return;
            }
            var f = myFall; f.Left -= dt * rules.Loss; f.Lay = Falling.StayDown(me);
            if (life.Value != Falling.Low) life.Value = Falling.Low;
            if (now - f.HelpedAt > 1f) f.Helped = 0f;
            if (theirFall != null && !ThirdStands) f.Left = 0f; // nobody is left to help: both die
            // Without a connection they lie there until the time is over: the other player may come back.
            if (link == null || PartnerThere || ThirdStands) aloneSince = 0f; else { if (aloneSince == 0f) aloneSince = now; if (now - aloneSince > AloneFor) f.Left = 0f; }
            if (f.Left <= 0f)
            {
                myFall = null; downSign.Hide(); CoopMod.Log.Msg("Nobody helped your survivor in time.");
                Falling.LetGo(life); life.Value = 0f; return; // from here it is a death like any other, see DepartedPrefix
            }
            downSign.Show(me, Pictures.Kit, f.Circle, Mathf.CeilToInt(f.Left), Mathf.RoundToInt(f.Full));
            if (now >= nextDown) TellDown();
        }

        /// World id, what is left and the whole of the temporary health (0: up again), hits so far, lies still.
        static void TellDown()
        {
            if (link == null) return; var f = myFall; nextDown = Time.realtimeSinceStartup + (f?.Helped > 0f ? .2f : .5f);
            var m = new MemoryStream(); var w = new BinaryWriter(m);
            w.Write(worldId); w.Write(f?.Left ?? 0f); w.Write(f?.Full ?? 0f); w.Write(f?.Hits ?? (byte)0); w.Write(f?.Lay ?? false); w.Write(f?.Helped ?? 0f);
            link.Send(Msg.Down, m.ToArray());
        }

        static bool HitWhileDownPrefix(Survivor __instance, Il2CppDRS.Game.Damage.Damage __0)
        {
            if (myFall == null || __0 == null || __instance?.m_model == null || !Same(__instance.m_model.m_guid, tripOwn)) return true;
            myFall.Left -= Falling.Amount(__instance, __0.m_damageAmount); myFall.Hits++; myFall.Helped = 0f; TellDown(); return false;
        }

        /// Nobody eats or takes medicine while they lie there.
        static bool UseWhileDownPrefix(ref bool __result) { if (myFall == null || !PlayingTrip) return true; return __result = false; }

        static void HearHelp(byte[] b)
        {
            if (b.Length != 9) throw new InvalidDataException("bad message about helping");
            if (BitConverter.ToInt32(b, 0) != worldId || !PlayingTrip) return;
            float share = BitConverter.ToSingle(b, 4); if (!float.IsFinite(share)) throw new InvalidDataException("bad number");
            if (myFall == null) { TellDown(); return; }
            myFall.Helped = Mathf.Clamp01(share); myFall.HelpedAt = Time.realtimeSinceStartup;
            if (share >= 1f) HelpedUp(b[8] != 0);
        }

        static void HelpedUp(bool byThird)
        {
            var f = myFall; myFall = null; downSign.Hide();
            float share = Mathf.Clamp01(f.Left / f.Full); var me = Mine; var s = Own; if (me == null || s == null) return;
            var life = s.m_model.m_health; life.Value = life.MaxValue * UnityEngine.Random.Range(Mathf.Min(rules.Least, rules.Most), rules.Most) / 100f;
            Falling.GetUp(me); string injury = Falling.Injure(s, share); TellDown();
            CoopMod.Log.Msg($"Your survivor is up again with {life.Value:0} health, {share:P0} of the temporary health was left. Injury: {injury}");
            CoopMod.Say($"{(byThird ? thirdName?.Invoke() ?? Them : Them)} helped you up.");
        }

        // ---------- the other player's survivor ----------

        static void HearDown(byte[] b)
        {
            if (b.Length != 18) throw new InvalidDataException("bad message about somebody who is down");
            if (BitConverter.ToInt32(b, 0) != worldId || !PlayingTrip || !PartnerThere) return;
            float left = BitConverter.ToSingle(b, 4), full = BitConverter.ToSingle(b, 8), helped = BitConverter.ToSingle(b, 14);
            if (!float.IsFinite(left) || !float.IsFinite(full) || !float.IsFinite(helped)) throw new InvalidDataException("bad number");
            if (full <= 0f)
            {
                if (theirFall == null) return; theirFall = null; helpFor = 0f; helpDone = false;
                if (puppet != null && !puppet.m_isDisposed) Falling.GetUp(puppet);
                CoopMod.Log.Msg("The other player's survivor is up again."); return;
            }
            if (theirFall == null)
            {
                theirFall = new Fallen(); helpFor = 0f; helpDone = false; CloseTrade(null, true);
                if (puppet != null && !puppet.m_isDisposed) Falling.Knock(puppet);
                CoopMod.Log.Msg("The other player's survivor is down.");
                if (!watching) CoopMod.Say($"{Them} is down. Stand next to them and hold {cfgHelpKey.Value} to help.");
            }
            theirFall.Left = left; theirFall.Full = full; theirFall.Hits = b[12]; theirFall.Lay = b[13] != 0; float now = Time.realtimeSinceStartup;
            if (thirdMine || thirdFor <= 0f || now - thirdAt > .5f) { theirFall.Helped = Mathf.Clamp01(helped); theirFall.HelpedAt = now; } // helped from here: this PC knows better
        }

        static void TheirsDown(CharacterRoot me, float dt)
        {
            if (theirFall == null) return;
            if (!PlayingTrip || !PartnerThere) { theirFall = null; helpFor = 0f; return; }
            if (puppet == null || puppet.m_isDisposed) return;
            theirFall.Left = Mathf.Max(0f, theirFall.Left - dt * rules.Loss); bool lies = Falling.StayDown(puppet);
            bool helping = me != null && lies && theirFall.Lay && MayHelp(me);
            if (helpHits != theirFall.Hits) { helpHits = theirFall.Hits; helpFor = 0f; }
            float now = Time.realtimeSinceStartup;
            if (!helping) { if (helpFor > 0f) { helpFor = 0f; TellHelp(0f); } helpDone = false; return; }
            helpFor += dt; float share = helpFor / Mathf.Max(0.1f, rules.HelpSeconds);
            KeySign(puppet, cfgHelpKey, share, Mathf.CeilToInt(theirFall.Left), Mathf.RoundToInt(theirFall.Full));
            if (share >= 1f && !helpDone) { helpDone = true; TellHelp(1f); CoopMod.Log.Msg("You helped the other player's survivor up."); }
            else if (share < 1f && now >= nextHelp) TellHelp(share);
        }

        static void TellHelp(float share, bool byThird = false)
        {
            nextHelp = Time.realtimeSinceStartup + 0.2f; if (link == null) return;
            var b = new byte[9]; BitConverter.TryWriteBytes(b, worldId); BitConverter.TryWriteBytes(b.AsSpan(4), share); b[8] = (byte)(byThird ? 1 : 0); link.Send(Msg.Help, b);
        }

        /// I stand still next to them and hold the key. The game's own interact button counts too as long as nobody changed the key.
        static bool MayHelp(CharacterRoot me)
        {
            if (myFall != null || Cursor.visible || Tools.Speed(me) > StillSpeed || Apart(me, puppet) > HelpNear || IsHeld(me)) return false;
            if (CoopMod.Held(cfgHelpKey)) return true;
            var pad = Pcm?.m_playerInputs;
            return pad != null && cfgHelpKey.Value.Equals("E", StringComparison.OrdinalIgnoreCase) && *((byte*)pad.Pointer + 0x10 + InteractHeld) != 0;
        }

        static float Apart(CharacterRoot a, CharacterRoot b) => Vector3.Distance(a.Motor._transientPosition, b.Motor._transientPosition);

        // ---------- the host's numbers ----------

        sealed class Rules
        {
            public float Times = 2f, Loss = 1f, HelpSeconds = 3f, Least = 30f, Most = 60f, HealSeconds = 5f, FoodMost = 40f, HealEvery = 3f, HealPerFood = 30f, HungerKept = 4f; public bool FriendlyFire;
            static readonly (float From, float To)[] Range = { (0.5f, 5f), (0f, 10f), (0.5f, 15f), (5f, 100f), (5f, 100f), (0.5f, 15f), (0f, 100f), (0f, 60f), (0f, 100f), (1f, 10f), (0f, 1f) };
            public float[] All { get => new[] { Times, Loss, HelpSeconds, Least, Most, HealSeconds, FoodMost, HealEvery, HealPerFood, HungerKept, FriendlyFire ? 1f : 0f }; set { Times = value[0]; Loss = value[1]; HelpSeconds = value[2]; Least = value[3]; Most = value[4]; HealSeconds = value[5]; FoodMost = value[6]; HealEvery = value[7]; HealPerFood = value[8]; HungerKept = value[9]; FriendlyFire = value[10] > .5f; } }
            public byte[] ToBytes() { var b = new byte[Range.Length * 4]; var all = All; for (int i = 0; i < all.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 4), all[i]); return b; }
            public static Rules From(byte[] b)
            {
                if (b.Length != Range.Length * 4) throw new InvalidDataException("bad numbers from the host"); var all = new float[Range.Length];
                for (int i = 0; i < all.Length; i++) { all[i] = BitConverter.ToSingle(b, i * 4); if (!float.IsFinite(all[i])) throw new InvalidDataException("bad number"); all[i] = Math.Clamp(all[i], Range[i].From, Range[i].To); }
                return new Rules { All = all };
            }
        }

        static Rules rules = new Rules();
        static MelonPreferences_Entry<float> cfgDownTimes, cfgDownLoss, cfgHelpSeconds, cfgHelpLeast, cfgHelpMost, cfgHealSeconds, cfgFoodMost, cfgHealEvery, cfgHealPerFood, cfgHungerKept; static MelonPreferences_Entry<bool> cfgFriendlyFire;

        static void InitRules(MelonPreferences_Category c)
        {
            cfgHelpKey = c.CreateEntry("HelpUpKey", "E", description: "Online co-op, on a trip: hold it next to the other player's survivor who is down to help them up.");
            cfgZombies = c.CreateEntry("Zombies", 1f, description: "Host: how many zombies stand on a map when two play, as a multiple of the usual number. 1 to 3, at most 40 more.", validator: new ITDShared.Steps(1f, 3f, .25f));
            cfgFriendlyFire = c.CreateEntry("FriendlyFire", false, description: "Host: your bullets and bombs can hurt the other player, and theirs you. Knives and clubs never do.");
            cfgDownTimes = c.CreateEntry("DownHealthTimes", 2f, description: "Host: the temporary health of a survivor who is down, as a multiple of the full health.", validator: new ITDShared.Steps(1f, 5f, .5f));
            cfgDownLoss = c.CreateEntry("DownLossPerSecond", 1f, description: "Host: how much of the temporary health is lost each second.", validator: new ITDShared.Steps(.5f, 5f, .5f));
            cfgHelpSeconds = c.CreateEntry("HelpUpSeconds", 3f, description: "Host: how long the key has to be held to help somebody up.", validator: new ITDShared.Steps(1f, 10f, 1f));
            cfgHelpLeast = c.CreateEntry("HelpUpHealthLeast", 30f, description: "Host: the least health in percent after being helped up.", validator: new ITDShared.Steps(10f, 100f, 5f));
            cfgHelpMost = c.CreateEntry("HelpUpHealthMost", 60f, description: "Host: the most health in percent after being helped up.", validator: new ITDShared.Steps(10f, 100f, 5f));
            cfgHealSeconds = c.CreateEntry("HealSeconds", 5f, description: "Host: how long the key has to be held to heal somebody.", validator: new ITDShared.Steps(1f, 10f, 1f));
            cfgHealKey = c.CreateEntry("HealKey", "H", description: "Online co-op, on a trip: hold it to use what is in the third box, on the other player's survivor next to you or on yours.");
            cfgFoodMost = c.CreateEntry("FoodHealsMost", 40f, description: "Host: health from the most filling food on a trip, 1 per second. Other food gives less. 0 = food does not heal.", validator: new ITDShared.Steps(0f, 100f, 5f));
            cfgHealEvery = c.CreateEntry("SecondsPerHealth", 3f, description: "Host: on a trip everybody slowly heals, 1 health in this many seconds. 0 = off.", validator: new ITDShared.Steps(0f, 15f, 1f));
            cfgHealPerFood = c.CreateEntry("HealthPerHunger", 30f, description: "Host: how much slow healing one point of the hunger bar pays for.", validator: new ITDShared.Steps(5f, 50f, 5f));
            cfgHungerKept = c.CreateEntry("HungerKept", 4f, description: "Host: slow healing stops at this much hunger.", validator: new ITDShared.Steps(1f, 9f, 1f));
        }

        static Rules OwnRules => Rules.From(new Rules { All = new[] { cfgDownTimes.Value, cfgDownLoss.Value, cfgHelpSeconds.Value, cfgHelpLeast.Value, cfgHelpMost.Value, cfgHealSeconds.Value, cfgFoodMost.Value, cfgHealEvery.Value, cfgHealPerFood.Value, cfgHungerKept.Value, cfgFriendlyFire.Value ? 1f : 0f } }.ToBytes());

        /// The host's numbers count for both.
        static void TellRules() { if (role != Role.Host) return; rules = OwnRules; link?.Send(Msg.Rules, rules.ToBytes()); }
        static void HearRules(byte[] b) { if (role == Role.Guest) rules = Rules.From(b); }
    }
}
