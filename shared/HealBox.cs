using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Il2CppDRS.Database.Items;
using Il2CppDRS.Database.Visuals.Inventory;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Inventory;
using Il2CppDRS.Game.Survivor;
using Il2CppDRS.Model.Inventory;
using Il2CppDRS.Presentation.UI.Inventory;
using Il2CppDRS.Presentation.UI.Screens;
using Il2CppDRS.Presentation.UI.Survivor;
using Il2CppInterop.Runtime;
using Il2CppPikPok.UI;
using UnityEngine;
using UnityEngine.UI;
using SerializableGuid = Il2CppDRS.SerializableGuid.SerializableGuid;

namespace ITDShared
{
    /// <summary>
    /// A third box next to the two for weapons. It holds medicine or food from the bag; the item stays in the bag and is only marked, so nothing of this is
    /// in a save. It goes in and out with the game's own Equip button. Holding the key uses it, on somebody near or on oneself. When it is used up the next one moves in.
    /// </summary>
    static class HealBox
    {
        /// Who can get it. Use: gives them the item at this place of the bag. False: not possible now.
        internal sealed class Target { public CharacterRoot Body; public string Name; public Func<int, bool> Use; public Func<int, string> WhyNot; public float Health; }

        internal static bool On { get; private set; }  // this mod shows the box now. With both mods only one does
        static Survivor owner; static SerializableGuid kind; static bool takenOut; static string whose;
        static GameObject box; static Image icon, ghost; static SmartText count; static IntPtr shownFor; static string shownKind; static int shownCount = -1; static Vector2 at0; static Transform bullets;

        internal static void Patch(HarmonyLib.Harmony h)
        {
            HarmonyMethod Own(string n) => new(AccessTools.Method(typeof(HealBox), n));
            h.Patch(AccessTools.Method(typeof(AInventoryScreen), nameof(AInventoryScreen.UpdateItemInfo)), null, Own(nameof(ItemInfoPostfix)));
            h.Patch(AccessTools.Method(typeof(InventoryScreen), nameof(InventoryScreen.EquipSelected)), Own(nameof(EquipPrefix)));
            h.Patch(AccessTools.Method(typeof(InventoryManager), nameof(InventoryManager.CanUseItemAtIndex)), null, Own(nameof(CanUsePostfix)));
        }

        // ---------- what is in it ----------

        internal static bool Medicine(InventoryItemDefinition d) => d?.m_category?.name == "ItemCategory_Medical";
        internal static bool Fits(InventoryItemDefinition d) => d != null && (Medicine(d) || d.m_category?.name == "ItemCategory_Food") && (d.m_components ?? new(0)).Any(c => c?.TryCast<Il2CppDRS.Database.Items.ComponentData.ConsumeOnUseComponentData>() != null);

        static InventoryItemDefinition At(int i) => owner?.m_inventory?.m_contents is { } l && i >= 0 && i < l.Count ? l[i]?.m_itemDefinition : null;
        static int Place(SerializableGuid k) { var l = owner?.m_inventory?.m_contents; for (int i = 0; l != null && !k.IsEmpty() && i < l.Count; i++) if (l[i]?.m_itemDefinition is { } d && l[i].Count > 0 && d.Guid.Equals(k)) return i; return -1; }

        /// The place in the bag of what lies in the box, -1: empty.
        internal static int Now => Place(kind);

        /// The same kind first, then more of what it was, medicine before food.
        static void Next()
        {
            if (takenOut || Now >= 0) return; bool food = !kind.IsEmpty() && lastFood; int best = -1, points = 0; var l = owner?.m_inventory?.m_contents;
            for (int i = 0; l != null && i < l.Count; i++) if (l[i]?.m_itemDefinition is { } d && l[i].Count > 0 && Fits(d)) { int p = Medicine(d) != food ? 2 : 1; if (p > points) { points = p; best = i; } }
            Put(best < 0 ? default : l[best].m_itemDefinition.Guid);
        }
        static bool lastFood;
        static void Put(SerializableGuid k) { kind = k; int i = Place(k); if (i >= 0) lastFood = !Medicine(At(i)); }

        /// Every frame on a trip. you: the survivor this player walks.
        internal static void Update(Survivor you)
        {
            string w = you?.m_guid.ToString(); On = you != null; owner = you; if (!On) { Hide(); return; }
            if (w != whose) { whose = w; kind = default; takenOut = false; } Next(); Draw();
        }
        internal static void Reset() { whose = null; kind = default; takenOut = false; lastFood = false; Hide(); On = false; holding = 0f; }

        // ---------- the game's screens ----------

        static void ItemInfoPostfix(AInventoryScreen __instance, int __0, InventoryModel __1)
        {
            try
            {
                if (!On || owner?.m_inventory?.m_model == null || __1 == null || __1.Pointer != owner.m_inventory.m_model.Pointer || !Fits(At(__0)) || __instance.m_equipButtonObj == null || __instance.TryCast<InventoryScreen>() == null) return;
                __instance.m_equipButtonObj.SetActive(true); bool inside = Now >= 0 && At(__0).Guid.Equals(kind);
                __instance.m_equipButtonText?.SetText(inside ? AInventoryScreen.s_unequipString : AInventoryScreen.s_equipString);
            }
            catch (Exception e) { Tools.Complain("The Equip button: " + e); }
        }

        static bool EquipPrefix(InventoryScreen __instance)
        {
            try
            {
                if (!On || owner?.m_inventory?.m_model == null || __instance.m_model == null || __instance.m_model.Pointer != owner.m_inventory.m_model.Pointer) return true;
                int i = __instance.m_selectedModelStackIndex; var d = At(i); if (!Fits(d)) return true;
                if (Now >= 0 && d.Guid.Equals(kind)) { kind = default; takenOut = true; } else { takenOut = false; Put(d.Guid); }
                Draw(); __instance.SelectItem(i); Tools.Log($"The third box: {(takenOut ? "empty" : d.name)}"); return false;
            }
            catch (Exception e) { Tools.Complain("Putting it into the box: " + e); return true; }
        }

        // ---------- the box ----------

        static void Hide() { if (box != null) UnityEngine.Object.Destroy(box); box = null; shownFor = IntPtr.Zero; shownKind = null; shownCount = -1; }

        static void Draw()
        {
            var like = Hud(); if (like == null) { if (box != null) Hide(); return; }
            if (box == null || shownFor != like.Pointer) { Hide(); Build(like); shownFor = like.Pointer; }
            box.transform.Cast<RectTransform>().anchoredPosition = at0 + (bullets != null && bullets.gameObject.activeInHierarchy ? new Vector2(98f, 0f) : Vector2.zero); // the bullets of a gun stand next to its box
            int i = Now; var d = At(i); string k = d == null ? "" : d.name; int n = 0; var l = owner.m_inventory.m_contents;
            for (int j = 0; d != null && j < l.Count; j++) if (l[j]?.m_itemDefinition is { } x && x.Pointer == d.Pointer) n += l[j].Count;
            if (k == shownKind && n == shownCount) return; shownKind = k; shownCount = n;
            icon.gameObject.SetActive(d != null); ghost.gameObject.SetActive(d == null); if (d != null) icon.sprite = Picture(d); count.transform.parent.gameObject.SetActive(n > 1); if (n > 1) count.text = n + "";
        }

        static float nextLook; static WeaponHUDSlotUI melee;
        static WeaponHUDSlotUI Hud()
        {
            if (melee != null && melee.gameObject != null) return melee; if (Time.unscaledTime < nextLook) return null; nextLook = Time.unscaledTime + 1f; melee = null;
            foreach (var x in Tools.All<WeaponHUDSlotUI>()) if (x.name == "MeleeSlot" && x.gameObject.scene.IsValid() && x.gameObject.activeInHierarchy) melee = x;
            return melee;
        }

        static void Build(WeaponHUDSlotUI like)
        {
            var off = new GameObject("Co-op off"); off.SetActive(false); // a copy that never wakes up as a weapon box
            box = UnityEngine.Object.Instantiate(like.gameObject.Cast<UnityEngine.Object>(), off.transform, false).Cast<GameObject>(); box.name = "Co-op HealSlot";
            foreach (var c in box.GetComponentsInChildren(Il2CppType.Of<MonoBehaviour>(), true)) { var m = c.TryCast<MonoBehaviour>(); if (m != null && m.TryCast<Graphic>() == null && m.TryCast<LayoutGroup>() == null && m.TryCast<ContentSizeFitter>() == null && Tools.Kind(m) != "UIGradient" && Tools.Kind(m) != "Shadow") UnityEngine.Object.DestroyImmediate(m.Cast<UnityEngine.Object>()); }
            Transform Part(string way) => box.transform.Find(way); void Off(string way) { if (Part(way) is { } t && t != null) t.gameObject.SetActive(false); }
            foreach (var w in new[] { "SwapState", "LMB", "BG - equippedState/MeleeDurabilityFill", "BG - equippedState/Darkenator", "BG - equippedState/CriticalState", "BG - equippedState/DamagedState", "LayoutGroup/iconBullets" }) Off(w);
            icon = Part("BG - equippedState/ItemIcon").GetComponent(Il2CppType.Of<Image>()).Cast<Image>(); ghost = Part("BG - equippedState/EmptyState").GetComponent(Il2CppType.Of<Image>()).Cast<Image>(); if (Pictures.Kit != null) ghost.sprite = Pictures.Kit; icon.preserveAspect = ghost.preserveAspect = true;
            count = Part("LayoutGroup/QuantityNumber").GetComponent(Il2CppType.Of<SmartText>()).Cast<SmartText>(); count.gameObject.SetActive(true);
            var r = box.transform.Cast<RectTransform>(); var from = like.transform.Cast<RectTransform>(); r.SetParent(from.parent, false); UnityEngine.Object.Destroy(off);
            box.AddComponent(Il2CppType.Of<LayoutElement>()).Cast<LayoutElement>().ignoreLayout = true;
            r.anchorMin = from.anchorMin; r.anchorMax = from.anchorMax; r.pivot = from.pivot; r.sizeDelta = from.sizeDelta; r.anchoredPosition = from.anchoredPosition + new Vector2(192f, 0f); at0 = r.anchoredPosition;
            var number = count.transform.parent.Cast<RectTransform>(); number.anchorMin = number.anchorMax = number.pivot = new Vector2(1f, 0f); number.anchoredPosition = new Vector2(-7f, 5f); if (number.GetComponent(Il2CppType.Of<HorizontalOrVerticalLayoutGroup>())?.TryCast<HorizontalOrVerticalLayoutGroup>() is { } side) side.childAlignment = TextAnchor.LowerRight;
            bullets = from.parent.Find("RangedSlot/BG - equippedState/ItemIcon"); box.SetActive(true);
        }

        static readonly Dictionary<IntPtr, Sprite> pictures = new();
        internal static Sprite Picture(InventoryItemDefinition d)
        {
            if (pictures.TryGetValue(d.Pointer, out var known) && known != null) return known;
            var id = d.Guid;
            foreach (var all in Tools.All<InventoryItemVisualDatabase>())
                try
                {
                    if (all.m_uiData is { } looks && looks.TryGetValue(id, out var look) && look?.m_icon is { } p && p != null) return pictures[d.Pointer] = p;
                }
                catch (Exception e) { Tools.Complain("Picture of an item: " + e); }
            return Pictures.Kit;
        }


        // ---------- holding the key ----------

        const float Near = 2f, Still = .3f;
        static float holding, healthYou, healthThem; static bool done; static IntPtr on;

        /// held: the key is down. Whoever stands nearest and needs it gets it, with nobody like that near it is for yourself.
        internal static void Hold(bool held, bool may, float dt, float seconds, CharacterRoot me, Target self, IEnumerable<Target> others, Action<string> say, Action<CharacterRoot, float> sign)
        {
            if (!held) { holding = 0f; done = false; on = IntPtr.Zero; return; }
            if (done || !may || !On || me == null || Now < 0 || Cursor.visible || Tools.Speed(me) > Still || Tools.Moves(me).Contains("Struggle")) { holding = 0f; return; }
            float Far(CharacterRoot r) => Vector3.Distance(r.Motor._transientPosition, me.Motor._transientPosition);
            int at = Now; var all = others.Where(x => x?.Body != null && !x.Body.m_isDisposed && Far(x.Body) <= Near).OrderBy(x => Far(x.Body)).Append(self).ToList();
            var t = all.FirstOrDefault(x => x.WhyNot(at) == null); // somebody near who has no use for it does not keep you from using it yourself
            if (t == null) { if (holding == 0f) say(all[0].WhyNot(at)); holding = 0f; done = true; return; }
            if (t.Body.Pointer != on) { on = t.Body.Pointer; holding = 0f; }
            if (holding > 0f && (self.Health < healthYou - .01f || t.Health < healthThem - .01f)) { holding = 0f; done = true; return; } // somebody was hit
            healthYou = self.Health; healthThem = t.Health;
            holding += dt; sign(t.Body, Mathf.Clamp01(holding / Mathf.Max(.1f, seconds))); if (holding < seconds) return;
            holding = 0f; done = true; string what = At(at)?.name; bool did = t.Use(at); Tools.Log($"{what} for {t.Name}: {did}"); if (!did) say(t.Name + " can't use it now.");
        }

        /// Why the game would not let somebody use what lies at this place of the bag.
        internal static string WhyNot(Survivor who, int at)
        {
            var d = At(at); return d == null ? "" : NoUse(who, d) ?? (Can(owner.m_inventory, at, who) ? null : Tools.NameOf(who) + " can't use it now.");
        }

        /// What the bag screen asks before it shows its Use button. The bag's own check says yes too often.
        internal static bool Can(Il2CppDRS.Game.Inventory.Inventory bag, int at, Survivor who)
        {
            var all = Tools.Items; return all != null && all.CanItemUserUseItems(who.m_guid) && all.CanUseItemAtIndex(new Il2CppDRS.Game.Public.PresentationCallbackHandlers.InventoryCanUseItemCallbackContext(bag.m_model.Guid, at, who.m_guid));
        }

        internal static bool Use(Il2CppDRS.Game.Inventory.Inventory bag, int at, Survivor who)
        {
            var id = bag.m_model.Guid; return Tools.Items.OnUseItem(new Il2CppDRS.Game.Public.PresentationCallbackHandlers.InventoryUseItemCallbackContext(id, at, who.m_guid, id));
        }

        internal static bool IsKit(InventoryItemDefinition d) => d.name is "HealingKit" or "ImprovedHealingKit";

        /// At full health no medicine is used.
        internal static bool Whole(Survivor who) => who?.m_model?.m_health is { } h && h.Value > h.MaxValue - 1f;
        internal const string FullHealth = " has full health.";

        /// The Use button of the bag asks the game, and the game says yes to a kit at full health. Medicine that cures a state (a bandage for a wound) stays possible there.
        static void CanUsePostfix(Il2CppDRS.Game.Public.PresentationCallbackHandlers.InventoryCanUseItemCallbackContext __0, ref bool __result)
        {
            try
            {
                if (!__result || Tools.Items?.m_allInventories is not { } bags || !bags.TryGetValue(__0.InventoryId, out var bag) || bag?.m_contents is not { } l || __0.StackIndex < 0 || __0.StackIndex >= l.Count || l[__0.StackIndex]?.m_itemDefinition is not { } d || !IsKit(d)) return;
                if (Whole(Tools.People?.GetSurvivorById(__0.UserId))) __result = false;
            }
            catch (Exception e) { Tools.Complain("The Use button: " + e); }
        }

        /// The game would let somebody waste a second kit while the first one still works, or eat with a full stomach.
        internal static string NoUse(Survivor who, InventoryItemDefinition d)
        {
            var m = who.m_model; string n = Tools.NameOf(who); float missing = m.m_health.MaxValue - m.m_health.Value;
            if (Medicine(d) && missing < 1f) return n + FullHealth;
            if (IsKit(d)) return Kits.Healing(who) ? n + " is healing already." : null;
            if (Regen.Filling(d) is > 0f and var fills && missing - Regen.FoodLeft(who) < 5f && m.m_hunger is { } h && h.Value + fills * .5f > h.MaxValue) return n + " is not hungry.";
            return null;
        }

    }
}
