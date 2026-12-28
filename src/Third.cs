using System;
using System.IO;
using Il2CppDRS.Database.Items;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model.Inventory;
using Il2CppDRS.SerializableGuid;
using ITDCoop.Net;
using ITDShared;
using UnityEngine;

namespace ITDCoop
{
    /// <summary>
    /// A place for another mod: a third one who walks with the players, like the follower of "ITD Friend". That mod fills these in on both PCs.
    /// Without it nobody is there and nothing changes.
    /// </summary>
    static unsafe partial class Online
    {
        internal static Func<bool> thirdStands;            // on this map, alive and on their feet: they can help somebody up
        internal static Func<CharacterRoot> thirdBody;     // the same one, to give something to
        internal static Func<string> thirdName;
        internal static Func<float> thirdHealth;
        internal static Func<int, string> thirdWhyNot;     // why they have no use for what lies at this place of my bag
        internal static Func<int, bool> thirdUse;
        internal static Action<SerializableGuid, bool, string> thirdGave; // what the other player's PC said to something out of the third one's bag

        /// The third one gives the other player something out of its own bag.
        static bool offeredByThird;
        internal static bool ThirdOffers(SerializableGuid what) => offeredByThird = Offer(what);
        internal static Survivor OtherSurvivor() => PartnerThere ? Partner : null;
        internal static string WhyNotOther(InventoryItemDefinition d) => OtherSurvivor() is { } they ? WhyNotThem(they, d) : "";

        static float thirdFor, thirdAt; static bool thirdMine; static byte thirdHits;

        static bool ThirdStands { get { try { return PlayingTrip && thirdStands?.Invoke() == true; } catch (Exception e) { CoopMod.LogLimited("The third one: " + e); return false; } } }

        /// What the other mod wants to know: 1 my survivor is down, 2 and lies still; 4 the other player's is down on this map, 8 and lies still.
        internal static int WhoIsDown() => (myFall != null ? 1 | (myFall.Lay ? 2 : 0) : 0) | (theirFall != null && PartnerThere ? 4 | (theirFall.Lay ? 8 : 0) : 0);

        /// Every frame while the third one is next to somebody who is down. A hit starts it again.
        internal static void ThirdHelps(bool mine, float dt)
        {
            var f = mine ? myFall : theirFall; if (f == null || !f.Lay) return; float now = Time.realtimeSinceStartup;
            if (thirdMine != mine || thirdHits != f.Hits || now - thirdAt > .5f) thirdFor = 0f; thirdMine = mine; thirdHits = f.Hits; thirdAt = now; if (thirdFor < 0f) return;
            thirdFor += dt; float share = Mathf.Clamp01(thirdFor / Mathf.Max(.1f, rules.HelpSeconds)); if (share >= 1f) thirdFor = -1f;
            if (!mine) { f.Helped = Mathf.Min(share, 1f); f.HelpedAt = now; if (share >= 1f || now >= nextHelp) TellHelp(share, true); return; }
            f.Helped = share; f.HelpedAt = now; if (share >= 1f) HelpedUp(true);
        }

        /// Host: the third one died for good. The host decides, as for a player.
        internal static void ThirdDied(string name)
        {
            if (role != Role.Host || choosing || phase == null || !phase.RestartPhasePermitted()) return; choosing = true;
            void Tell(byte what) => link?.Send(Msg.Choice, With(tripId, new[] { what }));
            Ask(new Question
            {
                Head = name + " died", Yes = "Restart", No = "Continue", Body = $"Continue: you go on without {name}.\nRestart: both of you go back to the last checkpoint.",
                OnOpen = () => { StandStill(true); Tell(1); },
                OnYes = () => { choosing = false; StandStill(false); CoopMod.Log.Msg("The host restarts from the last checkpoint."); RestartPhase(Il2CppPikPok.TreeFlowManager.FlowManager.Instance); },
                OnNo = () => { choosing = false; StandStill(false); Tell(2); }
            });
        }

        /// Uses one item on a survivor of this PC. It never goes through a bag, which may be full.
        internal static bool GiveTo(Survivor s, SerializableGuid what)
        {
            var like = s.m_inventory; var small = game.m_inventoryManager.RequestNewInventory(like.m_owner, new InventoryModel(1, false), false, like.m_transferRule, false); bool was = lootMoving; lootMoving = true; // not taken from a box: the host is not asked
            try
            {
                small.TryAddItemFromData(what, 1); var d = small.m_contents.Count > 0 ? small.m_contents[0]?.m_itemDefinition : null;
                return HealBox.Fits(d) && HealBox.NoUse(s, d) == null && HealBox.Can(small, 0, s) && HealBox.Use(small, 0, s);
            }
            finally { lootMoving = was; game.m_inventoryManager.ReleaseInventory(small); }
        }
    }
}
