using System;
using System.IO;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Database.Visuals.Traders;
using Il2CppDRS.Game.Actions.Traders;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Public.PresentationCallbackHandlers;
using Il2CppDRS.Model.Traders;
using Il2CppDRS.Presentation.UI.Inventory;
using Il2CppDRS.Presentation.UI.Screens;
using Il2CppDRS.SerializableGuid;
using FlowManager = Il2CppPikPok.TreeFlowManager.FlowManager;
using ASmartText = Il2CppPikPok.UI.ASmartText;

namespace ITDCoop
{
    /// <summary>
    /// Trading between the two players on a trip, in the game's own trade screen. The other player stands where the game puts a trader.
    /// Each player only moves their own items into their own offer. Every change takes both "yes" back. The host's PC decides the swap:
    /// it happens on both PCs or on none. A player 2 who said yes therefore waits for the host's answer before the offer goes back into the bag.
    /// </summary>
    static unsafe partial class Online
    {
        const float TradeNear = 2.5f, TradeFar = 4f, TradeHold = 0.6f, TradeAskFor = 10f, TradeOpenFor = 5f, TradeAnswerFor = 5f;

        enum TradeWork : byte { Ask, Accept, Open, Offer, Yes, TakeBack, TakenBack, Swap, Cancel }

        sealed class Trade
        {
            public uint Id, MyRev, TheirRev;
            public bool Shown, IAgree, TheyAgree;
            public bool Asked;            // player 2: waits for the host to take the "yes" back
            public bool Held;             // player 2: closed after saying yes, the host's answer decides where the offer goes
            public float Since, HeldAt, Health;
            public byte[] Offer;          // what the other PC knows of my offer
            public string Note;           // shown for a moment under the offers
            public float NoteUntil;
        }

        static Trade trade;
        static uint lastTrade;
        static float askedUntil, askedMeUntil, tradeKeySince;
        static bool tradeKeyDone, tradeMoving, hideTrade;
        static TradingScreen tradeScreen;
        static TriggerTraderFlow tradeOpener; // the game's own way to open that screen
        static readonly System.Collections.Generic.Dictionary<string, (ASmartText Text, string Game)> tradeWords = new System.Collections.Generic.Dictionary<string, (ASmartText, string)>(); // what the game had there
        static float nextTradeWords;

        static Inventory MyOffer => game?.m_traderManager?.m_playerOfferingsInventory;
        static Inventory TheirOffer => game?.m_traderManager?.m_traderOfferingsInventory;
        static bool IsOffer(Inventory inv) => inv != null && (SameBag(inv, MyOffer) || SameBag(inv, TheirOffer));
        static string Them => NameFor(false);

        static void PatchTrade(HarmonyLib.Harmony h)
        {
            Patch(h, typeof(TradingScreen), nameof(TradingScreen.Trade), nameof(TradePrefix));
            Patch(h, typeof(TradingScreen), nameof(TradingScreen.ClearAllOfferings), nameof(TradeClearPrefix));
            Patch(h, typeof(TradingScreen), nameof(TradingScreen.UpdateTraderSprite), nameof(TraderSpritePrefix));
            Patch(h, typeof(InventoryStackTrading), nameof(InventoryStackTrading.SetValue), nameof(TradeValuePrefix));
            h.Patch(Target(typeof(TradingScreen), nameof(TradingScreen.UpdateTradeStatus)), null, Hook(nameof(TradeStatusPostfix)));
            h.Patch(Target(typeof(TradingScreen), nameof(TradingScreen.GetTraderItemIds)), null, Hook(nameof(TraderGoodsPostfix)));
        }

        // ---------- asking ----------

        static string WhyNoTrade(float reach)
        {
            var me = Mine; var they = puppet;
            if (!PlayingTrip || !together || partnerOut || partnerDead || iAmDead || watching || me == null || me.m_isDisposed || they == null || they.m_isDisposed) return "The other player is not here.";
            if (Vector3.Distance(me.Motor._transientPosition, they.Motor._transientPosition) > reach) return "You are too far away to trade.";
            var held = game.m_characterStruggleManager?.m_characterToActiveStruggle;
            if (held != null && (held.ContainsKey(me) || held.ContainsKey(they))) return "No trading while a zombie holds one of you.";
            if (Lies(true) || Lies(false)) return "No trading while one of you is down.";
            return null;
        }

        static void HoldToTrade(float now)
        {
            if (!CoopMod.Held(cfgTradeKey)) { tradeKeySince = 0f; tradeKeyDone = false; return; }
            if (tradeKeyDone) return;
            if (tradeKeySince == 0f) tradeKeySince = now;
            if (trade == null && !watching && trip && WhyNoTrade(TradeNear) == null) Do(DownPart, () => KeySign(puppet, cfgTradeKey, (now - tradeKeySince) / TradeHold));
            if (now - tradeKeySince < TradeHold) return;
            tradeKeyDone = true;
            if (trade != null || watching) return;
            if (!trip) { if (InShelter()) CoopMod.Say("Trading works on a trip. At home you share the storage."); return; }
            if (WhyNoTrade(TradeNear) is { } why) { CoopMod.Say(why); return; }
            if (now < askedMeUntil)
            {
                askedMeUntil = 0f;
                if (role == Role.Host) BeginTrade(++lastTrade); else SendTrade(TradeWork.Accept, 0);
                return;
            }
            askedUntil = now + TradeAskFor;
            SendTrade(TradeWork.Ask, 0);
            CoopMod.Say($"You asked {Them} to trade.");
        }

        static void SendTrade(TradeWork what, uint id, byte[] more = null)
        {
            if (link == null) return;
            var b = new byte[17 + (more?.Length ?? 0)];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId);
            b[4] = (byte)what;
            BitConverter.TryWriteBytes(b.AsSpan(5), id);
            BitConverter.TryWriteBytes(b.AsSpan(9), trade?.MyRev ?? 0);
            BitConverter.TryWriteBytes(b.AsSpan(13), trade?.TheirRev ?? 0);
            more?.CopyTo(b, 17);
            link.Send(Msg.Trade, b);
        }

        static void BeginTrade(uint id)
        {
            askedUntil = askedMeUntil = 0f;
            trade = new Trade { Id = id, Since = Time.realtimeSinceStartup, Health = Mine?.m_model.m_health.Value ?? 0f };
            if (role == Role.Host) SendTrade(TradeWork.Open, id);
        }

        // ---------- every frame ----------

        static void UpdateTrade()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                HoldToTrade(now);
                var t = trade;
                if (t == null) return;
                if (t.Held) { if (now - t.HeldAt > TradeAnswerFor) CloseTrade(null, true); return; }
                if (WhyNoTrade(TradeFar) is { } why) { CloseTrade(why); return; }
                float health = Mine.m_model.m_health.Value;
                if (health <= 0f || Lies(true) || Lies(false) || health < t.Health - 1.5f) { CloseTrade("You were attacked, the trade is off."); return; }
                t.Health = health;
                var flow = FlowManager.Instance;
                bool there = flow.ActiveState?.name == "Trade";
                if (!t.Shown)
                {
                    if (there && !flow.IsTransitioning) { t.Shown = true; tradeScreen = Find<TradingScreen>(); CoopMod.Hush(); ShowTrade(); }
                    else if (now - t.Since > TradeOpenFor) CloseTrade("The trade could not be opened.");
                    else if (!there && !flow.IsTransitioning && flow.ActiveState?.name == "ScavengeHud") OpenTradeScreen();
                    return;
                }
                if (!there) { CloseTrade("You left the trade."); return; }
                TellOffer();
                KeepMark();
                if (now >= nextTradeWords) { nextTradeWords = now + 0.1f; TradeWords(); }
            }
            catch (Exception e) { CoopMod.LogLimited("Trading: " + e); CloseTrade("The trade was stopped.", true); }
        }

        static void TellOffer()
        {
            var t = trade;
            var now = Pack(MyOffer.m_model);
            if (t.Offer != null && now.AsSpan().SequenceEqual(t.Offer)) return;
            t.Offer = now;
            t.MyRev++;
            t.IAgree = t.TheyAgree = false;
            if (BagOf(tripOwn) is { } bag) WatchBag(bag); // the bag and the offer change together on the other PC
            SendTrade(TradeWork.Offer, t.Id, now);
            ShowTrade();
        }

        static void HearTrade(byte[] b)
        {
            if (b.Length < 17) throw new InvalidDataException("bad trade message");
            if (BitConverter.ToInt32(b, 0) != worldId) return;
            var what = (TradeWork)b[4];
            uint id = BitConverter.ToUInt32(b, 5), theirs = BitConverter.ToUInt32(b, 9), seen = BitConverter.ToUInt32(b, 13);
            float now = Time.realtimeSinceStartup;
            var t = trade;
            if (what == TradeWork.Ask)
            {
                if (t != null || !PlayingTrip) return;
                askedMeUntil = now + TradeAskFor;
                if (now >= askedUntil) CoopMod.Say($"{Them} wants to trade. Hold {cfgTradeKey.Value} to open the trade.");
                else if (role == Role.Host) BeginTrade(++lastTrade); // both asked at the same moment
                return;
            }
            if (what == TradeWork.Accept)
            {
                if (role != Role.Host || t != null) return;
                if (now < askedUntil + 2f && WhyNoTrade(TradeFar) == null) BeginTrade(++lastTrade);
                else SendTrade(TradeWork.Cancel, 0);
                return;
            }
            if (what == TradeWork.Open)
            {
                if (role != Role.Guest) return;
                if (t != null || !PlayingTrip) { SendTrade(TradeWork.Cancel, id); return; }
                BeginTrade(id);
                return;
            }
            if (t == null || t.Id != id)
            {
                if (what != TradeWork.Cancel) return;
                if (role == Role.Host) SendTrade(TradeWork.Cancel, id); // player 2 may wait for this
                else if (id == 0) CoopMod.Say("The trade could not be opened.");
                return;
            }
            switch (what)
            {
                case TradeWork.Offer:
                    Unpack(TheirOffer, b[17..]);
                    t.TheirRev = theirs;
                    t.IAgree = t.TheyAgree = t.Asked = false;
                    if (t.Shown && !t.Held) RefreshTrade();
                    break;
                case TradeWork.Yes:
                    if (theirs != t.TheirRev || seen != t.MyRev) break; // something changed on the way
                    t.TheyAgree = true;
                    if (role == Role.Host && t.IAgree) { SwapNow(); return; }
                    ShowTrade();
                    break;
                case TradeWork.TakeBack:
                    t.TheyAgree = false;
                    if (role == Role.Host) SendTrade(TradeWork.TakenBack, id);
                    ShowTrade();
                    break;
                case TradeWork.TakenBack:
                    t.IAgree = t.Asked = false;
                    ShowTrade();
                    break;
                case TradeWork.Swap:
                    if (role == Role.Guest) Swap();
                    break;
                case TradeWork.Cancel:
                    if (role == Role.Host) SendTrade(TradeWork.Cancel, id);
                    bool quiet = t.Held;
                    EndTrade();
                    if (!quiet) CoopMod.Say($"{Them} ended the trade. Everybody keeps their own items.");
                    break;
                default: throw new InvalidDataException("unknown trade message");
            }
        }

        // ---------- yes, swap, end ----------

        static bool NothingOffered => MyOffer.m_model.m_contents == null || Empty(MyOffer) && Empty(TheirOffer);

        static bool Empty(Inventory inv)
        {
            var all = inv?.m_model?.m_contents;
            for (int i = 0; all != null && i < all.Count; i++) if (all[i] != null && !all[i].IsEmpty()) return false;
            return true;
        }

        static bool RoomForOffer()
        {
            var bag = BagOf(tripOwn);
            return bag?.m_model != null && (Empty(TheirOffer) || game.m_inventoryManager.InventoryHasSpaceToTransferAll(new InventoryTransferAllCallbackContext(TheirOffer.m_model.m_guid, bag.m_model.m_guid)));
        }

        /// The game's Trade button: says yes, or takes it back.
        static bool TradePrefix()
        {
            var t = trade;
            if (t == null || tradeMoving) return true;
            try
            {
                if (!t.Shown || t.Held || t.Asked) return false;
                if (t.IAgree)
                {
                    if (role == Role.Host) t.IAgree = false; else t.Asked = true;
                    SendTrade(TradeWork.TakeBack, t.Id);
                    ShowTrade();
                    return false;
                }
                TellOffer();
                if (NothingOffered || !RoomForOffer()) return false;
                t.IAgree = true;
                SendTrade(TradeWork.Yes, t.Id);
                if (role == Role.Host && t.TheyAgree) SwapNow(); else ShowTrade();
            }
            catch (Exception e) { CoopMod.LogLimited("Agreeing to a trade: " + e); }
            return false;
        }

        static void SwapNow()
        {
            SendTrade(TradeWork.Swap, trade.Id);
            Swap();
        }

        static void Swap()
        {
            var t = trade;
            var mine = BagOf(tripOwn); var theirs = BagOf(partner);
            MoveAll(TheirOffer, mine);
            MoveAll(MyOffer, theirs);
            if (!Empty(MyOffer) || !Empty(TheirOffer)) CoopMod.Log.Warning("Trade: something did not fit.");
            t.IAgree = t.TheyAgree = t.Asked = false;
            t.Offer = null; // tells the empty offer
            if (t.Shown && !t.Held) { TellOffer(); tradeScreen.m_playerPair.m_audio?.AllTransferred(); RefreshTrade(); }
            else WatchBag(mine);
            TradeSay("Trade done.");
        }

        static void MoveAll(Inventory from, Inventory to)
        {
            if (from?.m_model == null || to?.m_model == null || Empty(from)) return;
            bool was = tradeMoving;
            tradeMoving = true;
            try { game.m_inventoryManager.OnTransferAll(new InventoryTransferAllCallbackContext(from.m_model.m_guid, to.m_model.m_guid)); }
            catch (Exception e) { CoopMod.LogLimited("Moving traded items: " + e); }
            finally { tradeMoving = was; }
        }

        /// Ends the trade, everybody keeps their own items. now: does not wait for the host's answer.
        static void CloseTrade(string why, bool now = false)
        {
            var t = trade;
            if (t == null) return;
            if (role == Role.Guest && t.IAgree && !now && link != null)
            {
                if (t.Held) return;
                t.Held = true; t.HeldAt = Time.realtimeSinceStartup;
                SendTrade(TradeWork.Cancel, t.Id);
                hideTrade = true;
            }
            else
            {
                if (link != null && !t.Held) SendTrade(TradeWork.Cancel, t.Id);
                EndTrade();
            }
            if (why != null) CoopMod.Say(why);
        }

        static void EndTrade()
        {
            trade = null;
            hideTrade = true;
            askedUntil = askedMeUntil = 0f;
            try
            {
                if (game?.m_inventoryManager == null) return;
                MoveAll(MyOffer, BagOf(tripOwn));
                MoveAll(TheirOffer, partner.IsEmpty() ? null : BagOf(partner));
                if (together && link != null && !iAmDead && BagOf(tripOwn) is { m_model: { } } bag) WatchBag(bag);
            }
            catch (Exception e) { CoopMod.LogLimited("Ending a trade: " + e); }
        }

        /// Every frame, also when the other player is gone.
        static void HideTradeScreen()
        {
            if (!hideTrade) return;
            var flow = FlowManager.Instance;
            if (flow == null || flow.IsTransitioning) return;
            if (flow.ActiveState?.name == "Trade") { flow.Trigger("Back"); return; }
            hideTrade = false;
            GameWords();
            tradeScreen = null;
        }

        // ---------- the screen ----------

        static void OpenTradeScreen()
        {
            var traders = game.m_traderManager; var models = traders.m_tradersModel.m_traderModels;
            var data = Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppDRS.Database.Traders.TraderData>())[0].Cast<Il2CppDRS.Database.Traders.TraderData>();
            var id = data.m_guid;
            var was = models.ContainsKey(id) ? models[id] : null;
            var stand = new TraderModel(id, BagOf(partner).m_model);
            if (was != null) { stand.m_stockPrices = was.m_stockPrices; stand.m_wantPrices = was.m_wantPrices; }
            models[id] = stand;
            try
            {
                if (tradeOpener == null)
                {
                    tradeOpener = ScriptableObject.CreateInstance(Il2CppInterop.Runtime.Il2CppType.Of<TriggerTraderFlow>()).Cast<TriggerTraderFlow>();
                    tradeOpener.hideFlags = HideFlags.HideAndDontSave;
                }
                tradeOpener.m_traderID = id;
                tradeOpener.Initialise(game);
                tradeOpener.RunInternal(null);
            }
            finally { if (was != null) models[id] = was; else models.Remove(id); }
        }

        /// The picture of the other player's survivor instead of the trader's.
        static bool TraderSpritePrefix(TradingScreen __instance)
        {
            if (trade == null) return true;
            try
            {
                var own = __instance.m_playerImage;
                __instance.m_playerImage = __instance.m_traderImage;
                try { __instance.UpdateSurvivorSprite(partner, game.m_visualsData.SurvivorsPresentationDatabase); }
                finally { __instance.m_playerImage = own; }
                return false;
            }
            catch (Exception e) { CoopMod.LogLimited("The picture in the trade: " + e); return true; }
        }

        /// A trader's backpack shows only the goods that trader deals in. Between two players it shows everything.
        static void TraderGoodsPostfix(TradingScreen __instance)
        {
            if (trade == null) return;
            try
            {
                var goods = __instance.m_traderFilter;
                foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Il2CppDRS.Database.Items.InventoryItemDefinition>()))
                    goods.Add(o.Cast<Il2CppDRS.Database.Items.InventoryItemDefinition>().Guid);
            }
            catch (Exception e) { CoopMod.LogLimited("The goods in the trade: " + e); }
        }

        /// Prices mean nothing between two players.
        static bool TradeValuePrefix(InventoryStackTrading __instance)
        {
            bool prices = trade == null;
            try { if (__instance.m_valueTextContainer != null && __instance.m_valueTextContainer.activeSelf != prices) __instance.m_valueTextContainer.SetActive(prices); }
            catch (Exception e) { CoopMod.LogLimited("Prices in the trade: " + e); }
            return prices;
        }

        static bool TradeClearPrefix(TradingScreen __instance)
        {
            var t = trade;
            if (t == null) return true;
            try
            {
                var flow = FlowManager.Instance;
                if (t.Shown && !flow.IsTransitioning && flow.ActiveState?.name == "Trade") // the Clear All button
                {
                    if (t.Held) return false;
                    if (t.IAgree) { TradeSay("You agreed already. Take that back first."); return false; }
                    MoveAll(MyOffer, BagOf(tripOwn));
                    TellOffer();
                    RefreshTrade();
                }
                else if (!t.Held) CloseTrade("You left the trade."); // the screen closes
            }
            catch (Exception e) { CoopMod.LogLimited("Clearing the trade: " + e); }
            return false;
        }

        // Drawing the lists again makes the game mark another item, also one in a list of the other player. With arrow keys or a
        // controller the marker is the hand of the player, so it goes back to where it was.
        static AInventoryUI markList;
        static int markAt, markUntil;
        static SerializableGuid markItem;

        static AInventoryUI ListOf(GameObject marked, out InventoryStackUI stack)
        {
            stack = null;
            if (marked == null || tradeScreen == null) return null;
            foreach (var pair in new[] { tradeScreen.m_playerPair, tradeScreen.m_traderPair })
                foreach (var list in new[] { pair?.m_leftInventoryUI, pair?.m_rightInventoryUI })
                {
                    var all = list?.m_stackUis;
                    for (int i = 0; all != null && i < all.Count; i++)
                        if (all[i] is { } s && marked.transform.IsChildOf(s.transform)) { stack = s; return list; }
                }
            return null;
        }

        static void RefreshTrade()
        {
            var list = ListOf(UnityEngine.EventSystems.EventSystem.current?.currentSelectedGameObject, out var stack);
            if (list != null)
            {
                markList = list; markAt = stack.UiIndex; markItem = stack.HasContent ? stack.Guid : default;
                markUntil = Time.frameCount + 4; // some of it is drawn a moment later
            }
            tradeScreen.RefreshTradeUI();
            KeepMark();
        }

        static void KeepMark()
        {
            if (markList == null) return;
            if (Time.frameCount > markUntil || trade is not { Shown: true, Held: false } || tradeScreen == null) { markList = null; return; }
            var all = markList.m_stackUis;
            int at = -1;
            for (int i = 0; all != null && i < all.Count; i++) // the same item, the closest one when there are several
                if (all[i] is { } s && (markItem.IsEmpty() ? s.UiIndex == markAt : s.HasContent && Same(s.Guid, markItem)) && (at < 0 || Math.Abs(s.UiIndex - markAt) < Math.Abs(at - markAt))) at = s.UiIndex;
            var list = ListOf(UnityEngine.EventSystems.EventSystem.current?.currentSelectedGameObject, out var now);
            if (list != null && list.Pointer == markList.Pointer && (at < 0 || now.UiIndex == at)) return;
            if (at >= 0) markList.SelectButtonAtIndex(at);
            else if (!markList.TrySelectFirstContentButton(markAt)) markList = null; // nothing left in this list: the game's choice stands
        }

        static void ShowTrade()
        {
            if (trade is { Shown: true, Held: false } && tradeScreen != null) tradeScreen.UpdateTradeStatus();
        }

        static void TradeStatusPostfix(TradingScreen __instance)
        {
            try
            {
                var t = trade;
                foreach (var text in new[] { __instance.m_playerValueText, __instance.m_traderValueText })
                {
                    var box = text == null ? null : text.transform.parent?.gameObject;
                    if (box != null && box.activeSelf != (t == null)) box.SetActive(t == null);
                }
                if (__instance.m_traderNeedsMoreText != null) __instance.m_traderNeedsMoreText.enabled = t == null; // else it writes the game's own text again
                if (t == null) return;
                bool room = RoomForOffer();
                var button = __instance.m_tradeButton;
                if (button != null) button.interactable = !t.Asked && (t.IAgree || room && !NothingOffered);
                if (__instance.m_inventoryFullPrompt != null) __instance.m_inventoryFullPrompt.SetActive(!room);
                if (__instance == tradeScreen) TradeWords();
            }
            catch (Exception e) { CoopMod.LogLimited("The trade screen: " + e); }
        }

        static void TradeSay(string text)
        {
            if (trade is not { Shown: true, Held: false } t) { CoopMod.Say(text); return; }
            t.Note = text; t.NoteUntil = Time.realtimeSinceStartup + 4f;
            TradeWords();
        }

        /// The game's screen speaks of a trader and prices.
        static void TradeWords()
        {
            var t = trade; var screen = tradeScreen;
            if (t == null || screen == null) return;
            const string Area = "TradingScreenLayoutParent/TradingArea/";
            Word("TradingScreenLayoutParent/InventoryUI_TraderBackpack/TitleText", _ => $"{Them}'s backpack");
            Word(Area + "TradeTableHeader/ValueLabel", _ => "You give");
            Word(Area + "TradeTableHeader/ValueLabel_01", _ => $"{Them} gives");
            Word(Area + "ButtonWithBorderAndGlyph/Text", game => game.Substring(0, game.LastIndexOf('>') + 1) + " " + ITDShared.Tongue.T(t.IAgree ? "Take back" : "Agree")); // keeps the picture of the button
            var line = screen.m_traderNeedsMoreText;
            if (line == null) return;
            string say = Time.realtimeSinceStartup < t.NoteUntil ? t.Note : t.IAgree ? $"You agree. Waiting for {Them}." : t.TheyAgree ? $"{Them} agrees." : "";
            var words = line.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<ASmartText>())?.TryCast<ASmartText>();
            say = ITDShared.Tongue.T(say); if (words != null && words.text != say) words.text = say;
            if (line.gameObject.activeSelf != (say != "")) line.gameObject.SetActive(say != "");
        }

        static void Word(string path, Func<string, string> want)
        {
            if (!tradeWords.TryGetValue(path, out var w) || w.Text == null)
            {
                w.Text = tradeScreen.transform.Find(path)?.GetComponent(Il2CppInterop.Runtime.Il2CppType.Of<ASmartText>())?.TryCast<ASmartText>();
                if (w.Text == null) return;
                w.Game = w.Text.text;
                tradeWords[path] = w;
            }
            string text = ITDShared.Tongue.T(want(w.Game));
            if (w.Text.text != text) w.Text.text = text;
        }

        static void GameWords()
        {
            foreach (var w in tradeWords.Values) if (w.Text != null) w.Text.text = w.Game;
            tradeWords.Clear();
        }

        /// null: not about this trade.
        static bool? TradeMove(SerializableGuid from, SerializableGuid to)
        {
            if (tradeMoving) return true;
            var t = trade;
            if (t == null || !t.Shown) return null;
            Inventory myOffer = MyOffer, theirOffer = TheirOffer, bag = BagOf(tripOwn), theirs = BagOf(partner);
            bool At(Inventory inv, SerializableGuid id) => inv?.m_model != null && Same(inv.m_model.m_guid, id);
            if (At(theirOffer, from) || At(theirOffer, to) || At(theirs, from) || At(theirs, to)) { TradeSay($"Only {Them} can pick what they give."); return false; }
            if (!At(myOffer, from) && !At(myOffer, to)) return null;
            if (t.Held) return false;
            if (t.IAgree) { TradeSay("You agreed already. Take that back first."); return false; }
            return At(bag, from) || At(bag, to);
        }
    }
}
