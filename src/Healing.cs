using System;
using System.Linq;
using System.IO;
using HarmonyLib;
using ITDCoop.Net;
using ITDShared;
using MelonLoader;
using UnityEngine;
using Il2CppDRS.Database.Items;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Inventory.ItemUser;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model.Inventory;
using SerializableGuid = Il2CppDRS.SerializableGuid.SerializableGuid;

namespace ITDCoop
{
    /// <summary>
    /// Healing on a trip: a third box for medicine and food, a key that uses it on the other player's survivor or on your own, food that heals,
    /// and health that comes back slowly for hunger. Each PC changes only its own survivor: an item for the other one is asked for there and only taken from the bag when it worked.
    /// </summary>
    static unsafe partial class Online
    {
        enum Gift : byte { Offer, Took, NotHurt, HealsAlready, NoUse, Down }

        static readonly Regen.Numbers feed = new();
        static MelonPreferences_Entry<string> cfgHealKey;
        static float refusedAt, offeredAt; static SerializableGuid refused, offered; static Gift refusedWhy;

        static void PatchHeal(HarmonyLib.Harmony h)
        {
            Kits.Patch(h); HealBox.Patch(h); Regen.Patch(h);
            Regen.PatchEating(h, s => PlayingTrip && Own is { } own && s.Pointer == own.Pointer ? feed : null);
        }

        static void ResetHeal() { HealBox.Reset(); Regen.Reset(); offered = refused = default; }

        /// Every frame, on a map and at home.
        static void UpdateHeal()
        {
            Tools.Items = game?.m_inventoryManager; Tools.People = game?.m_survivorManager; if (Time.frameCount % 30 == 0) Kits.Halve(game?.m_survivorManager);
            if (!PlayingTrip) { if (HealBox.On) HealBox.Reset(); Regen.AtHome(AtHomeNow); return; }
            feed.FoodMost = rules.FoodMost; feed.Seconds = rules.HealEvery; feed.PerFood = rules.HealPerFood; feed.Keep = rules.HungerKept;
            var own = !watching && !iAmDead && Mine is { m_isDisposed: false } ? Own : null; HealBox.Update(own); if (own == null) return;
            float dt = Time.timeScale == 0f ? 0f : Time.deltaTime; Regen.Tick(own, myFall == null, dt, feed);
            if (Partner is { } they && PartnerThere) Regen.Tick(they, false, dt, feed); // only noted: they may come home hungry too
            HoldToHeal(own, dt);
        }

        /// My survivor leaves this map, for home or for the other player's map. For healing that is a phase.
        static void GoesOn() { if (Own is { } own && !iAmDead && myFall == null) { Regen.Finish(own); Kits.Rest(own); } }

        static Survivor Partner => partner.IsEmpty() ? null : game?.m_survivorManager?.GetSurvivorById(partner);
        static bool AtHomeNow => game?.m_gameCycleManager?.m_currentCycle?.m_currentPhase is { } p && TypeName(p) == "GamePhaseShelterTask";

        static void HoldToHeal(Survivor own, float dt)
        {
            if (!CoopMod.Held(cfgHealKey)) { HealBox.Hold(false, false, 0f, 1f, null, null, null, null, null); return; }
            var me = Mine; var bag = own.m_inventory;
            var self = new HealBox.Target { Body = me, Name = Tools.NameOf(own), Health = own.m_model.m_health.Value, WhyNot = at => HealBox.WhyNot(own, at), Use = at => HealBox.Use(bag, at, own) };
            var near = PartnerThere && puppet is { m_isDisposed: false } && Partner is { } they
                ? new[] { new HealBox.Target { Body = puppet, Name = Tools.NameOf(they), Health = they.m_model.m_health.Value, WhyNot = at => WhyNotThem(they, bag.m_contents[at].m_itemDefinition), Use = at => Offer(bag.m_contents[at].m_itemDefinition.Guid) } } : Array.Empty<HealBox.Target>();
            if (ThirdStands && thirdBody?.Invoke() is { m_isDisposed: false } third)
                near = near.Append(new HealBox.Target { Body = third, Name = thirdName(), Health = thirdHealth(), WhyNot = at => thirdWhyNot(at), Use = at => thirdUse(at) }).ToArray();
            HealBox.Hold(true, myFall == null && !IsHeld(me) && trade == null, dt, rules.HealSeconds, me, self, near, CoopMod.Say, (at, part) => KeySign(at, cfgHealKey, part));
        }

        /// Their own PC has the last word; what it said is believed for a while.
        static string WhyNotThem(Survivor they, InventoryItemDefinition d)
        {
            string n = Tools.NameOf(they); if (theirFall != null) return n + " is down.";
            if (Same(refused, d.Guid) && Time.realtimeSinceStartup - refusedAt < 8f) return Words(n, refusedWhy);
            if (HealBox.Medicine(d) && HealBox.Whole(they)) return Words(n, Gift.NotHurt);
            if (HealBox.IsKit(d) && Kits.Healing(they)) return Words(n, Gift.HealsAlready);
            return null;
        }

        static string Words(string n, Gift why) => n + why switch { Gift.NotHurt => HealBox.FullHealth, Gift.HealsAlready => " is healing already.", Gift.Down => " is down.", _ => " doesn't need it now." };

        static bool Offer(SerializableGuid what)
        {
            if (link == null || !offered.IsEmpty() && Time.realtimeSinceStartup - offeredAt < 3f) return false;
            offeredByThird = false; offered = what; offeredAt = Time.realtimeSinceStartup; Send(Gift.Offer, what); return true;
        }

        static void Send(Gift kind, SerializableGuid what)
        {
            var b = new byte[21]; BitConverter.TryWriteBytes(b, worldId); b[4] = (byte)kind; var g = *(Guid*)&what; g.TryWriteBytes(b.AsSpan(5)); link?.Send(Msg.Heal, b);
        }

        static void HearHeal(byte[] b)
        {
            if (b.Length != 21) throw new InvalidDataException("bad healing"); if (BitConverter.ToInt32(b, 0) != worldId || !PlayingTrip) return;
            var kind = (Gift)b[4]; var g = new Guid(b.AsSpan(5, 16)); var what = *(SerializableGuid*)&g;
            if (kind == Gift.Offer) { Send(Receive(what), what); return; }
            if (!Same(offered, what)) return; offered = default; string n = Tools.NameOf(Partner);
            if (offeredByThird) { bool took = kind == Gift.Took; if (!took) { refused = what; refusedWhy = kind; refusedAt = Time.realtimeSinceStartup; } thirdGave?.Invoke(what, took, took ? null : Words(n, kind)); return; }
            if (kind != Gift.Took) { refused = what; refusedWhy = kind; refusedAt = Time.realtimeSinceStartup; CoopMod.Say(Words(n, kind)); return; }
            var l = Own?.m_inventory?.m_contents; for (int i = 0; l != null && i < l.Count; i++) if (l[i]?.m_itemDefinition is { } d && Same(d.Guid, what) && l[i].Count > 0) { CoopMod.Log.Msg($"{n} got {d.name}."); l[i].RemoveCount(1); break; }
        }

        /// The other player gives my survivor something. It never goes through my bag, which may be full.
        static Gift Receive(SerializableGuid what)
        {
            var own = Own; if (own == null || iAmDead || watching) return Gift.NoUse; if (myFall != null) return Gift.Down;
            var d = Tools.All<InventoryItemDefinition>().FirstOrDefault(x => Same(x.Guid, what)); if (!HealBox.Fits(d)) return Gift.NoUse; var life = own.m_model.m_health; float had = life.Value;
            bool healing = HealBox.IsKit(d) && Kits.Healing(own), whole = HealBox.Medicine(d) && had > life.MaxValue - 1f; bool did = GiveTo(own, what);
            CoopMod.Log.Msg($"The other player gave me {d.name}: {did}, health {had:0.#} -> {life.Value:0.#}"); return did ? Gift.Took : whole ? Gift.NotHurt : healing ? Gift.HealsAlready : Gift.NoUse;
        }
    }
}
