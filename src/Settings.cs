using System;
using System.Collections.Generic;
using ITDShared;
using MelonLoader;

namespace ITDCoop
{
    /// <summary>The Coop tab of the settings popup: hosting, the keys of this PC and the numbers of the host.</summary>
    static unsafe partial class Online
    {
        static bool tabAdded;

        static void UpdateOptions()
        {
            if (!tabAdded) { tabAdded = true; OtherPage.Watch(cfgZombies.Category, () => Do(DownPart, TellRules)); Panel.Add("Coop", 0, CoopRows); Panel.GoesOn(() => Active && link != null); }
            OtherPage.Update(); Panel.Update();
        }

        static void HostOrStop()
        {
            if (role == Role.Host) Stop("Online co-op stopped."); else if (role == Role.Guest) Stop("You left online co-op."); else if (InMenu) { Panel.Hide(); Show(Page.Coop); } else StartHost(patcher);
        }

        static bool InMenu => ui != null && mainPage != null;

        static string HostNote() => role switch
        {
            Role.Host => (link != null ? "Player 2 is with you. " : "Waiting for player 2. ") + (room == Room.Private ? "Private: friends and " + MyAddress() : room == Room.Open ? "Open: in the list of games" : room == Room.Code ? "Hidden: found with the passcode" : "In the list, with a password"),
            Role.Guest => link != null ? "You are player 2. The numbers of the host count." : "Joining...",
            _ => InMenu ? "Host a saved game, join a friend or find a game." : InShelter() ? "Another player can join you here in the shelter." : "Hosting starts in the shelter."
        };

        static List<object[]> CoopRows()
        {
            void Changed() { if (cfgHelpMost.Value < cfgHelpLeast.Value) cfgHelpMost.Value = cfgHelpLeast.Value; Do(DownPart, TellRules); }
            string Percent(float v) => $"{v:0}%"; string Number(float v) => $"{v:0}"; string OrOff(float v) => v == 0f ? "Off" : $"{v:0}"; const string Counts = " The number of the host counts for both.";
            return new()
            {
                Panel.Head("Your game"),
                Panel.Do("Play together", "Start or stop playing online with a second player.", () => role == Role.Host ? "Stop hosting" : role == Role.Guest ? "Leave" : InMenu ? "Co-op menu" : "Host this game", HostOrStop),
                Panel.Note(HostNote),
                Panel.Num(cfgZombies, "Zombies when two play", "How many zombies are on a trip that both of you go on." + Counts, 1f, 3f, .25f, v => $"{v:0.##}x", Changed),
                Panel.Tick(cfgFriendlyFire, "Friendly fire", "On: bullets and bombs hurt the other player too. Knives and clubs never do. The setting of the host counts for both.", Changed),
                Panel.Head("When somebody goes down"),
                Panel.Num(cfgDownTimes, "Temporary health", "How many times the full health you have while you lie on the ground." + Counts, 1f, 5f, .5f, v => $"{v:0.#}x", Changed),
                Panel.Num(cfgDownLoss, "Lost per second", "How fast the temporary health runs out." + Counts, .5f, 5f, .5f, v => $"{v:0.#}", Changed),
                Panel.Num(cfgHelpSeconds, "Seconds to help up", "How long the key has to be held next to the other one." + Counts, 1f, 10f, 1f, Number, Changed),
                Panel.Num(cfgHelpLeast, "Health after help, least", "Who gets up again has at least this much of the full health." + Counts, 10f, 100f, 5f, Percent, Changed),
                Panel.Num(cfgHelpMost, "Health after help, most", "Who gets up again has at most this much of the full health." + Counts, 10f, 100f, 5f, Percent, Changed),
                Panel.Head("Chat"),
                Panel.Tick(cfgChatHides, "Hide the chat box by itself", "Off: the box stays on the screen. All messages are there again when you open the chat."),
                Panel.Num(cfgChatSeconds, "Seconds a message is shown", "In the box and in the bubble above the survivor. Only for this PC.", 2f, 20f, 1f, Number),
                Panel.Head("Healing on a trip"),
                Panel.Num(cfgHealSeconds, "Seconds to use an item", "How long the key has to be held to use medicine or food." + Counts, 1f, 10f, 1f, Number, Changed),
                Panel.Num(cfgFoodMost, "Health from the best food", "Food heals 1 health per second. Less filling food gives less." + Counts, 0f, 100f, 5f, OrOff, Changed),
                Panel.Num(cfgHealEvery, "Slow healing: seconds for 1 health", "On a trip you slowly heal by yourself." + Counts, 0f, 15f, 1f, OrOff, Changed),
                Panel.Num(cfgHealPerFood, "Slow healing: health for 1 hunger", "How much slow healing one point of the hunger bar pays for." + Counts, 5f, 50f, 5f, Number, Changed),
                Panel.Num(cfgHungerKept, "Slow healing stops at hunger", "Below this nobody heals by themselves, so you don't come home starving." + Counts, 1f, 9f, 1f, Number, Changed),
                Panel.Head("Keys of this PC"),
                Panel.Key(cfgTradeKey, "Trade", "Hold it next to the other player to trade."), Panel.Key(cfgHelpKey, "Help up", "Hold it next to the other player when they are down."), Panel.Key(cfgHealKey, "Use medicine or food", "Hold it to use what is in the third box."),
                Panel.Key(cfgChatKey, "Write to the other player", "Opens the line to type in. Enter sends it."), Panel.Key(cfgTakeKey, "Play the survivor you see", "While you watch: takes the survivor on the screen."),
                Panel.Reset(new MelonPreferences_Entry[] { cfgZombies, cfgFriendlyFire, cfgDownTimes, cfgDownLoss, cfgHelpSeconds, cfgHelpLeast, cfgHelpMost, cfgHealSeconds, cfgFoodMost, cfgHealEvery, cfgHealPerFood, cfgHungerKept, cfgChatHides, cfgChatSeconds, cfgTradeKey, cfgHelpKey, cfgHealKey, cfgChatKey, cfgTakeKey }, Changed)
            };
        }
    }
}
