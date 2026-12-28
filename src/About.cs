using System;
using System.Linq;
using Il2CppDRS.Presentation.UI.Components;
using Il2CppInterop.Runtime;
using Il2CppPikPok.UI;
using ITDShared;
using UnityEngine;
using UnityEngine.UI;

namespace ITDCoop
{
    /// The name of the mod in the main menu, left of the game's version. A click opens its page on Nexus Mods in the browser.
    static unsafe partial class Online
    {
        const string NexusPage = "https://www.nexusmods.com/intothedeadourdarkestdays/mods/71";
        static Button aboutLine;

        static void BuildAbout()
        {
            try
            {
                var game = Tools.All<BuildVersionText>().FirstOrDefault(x => x.gameObject.scene.IsValid() && x.gameObject.activeInHierarchy); var words = game?.GetComponentInChildren(Il2CppType.Of<ASmartText>(), true)?.TryCast<ASmartText>();
                if (words == null || !Ui.Letters()) { CoopMod.Log.Msg("The game's version is not in the menu, so the line of the mod is not either."); return; }
                var its = words.rectTransform; string text = $"Dead Together V{MelonLoader.Melon<CoopMod>.Instance.Info.Version} - by AlyciaX"; int size = Math.Max(20, words.fontSize); float high = size + 14f;
                var r = Ui.Place(its.parent, "ITDCoop about", 0f, 0f, 600f, high); r.localScale = its.localScale; Ui.Fill(r, Color.clear, null, true);
                var line = Ui.Words(r, 0f, 0f, 600f, high, size, TextAnchor.MiddleCenter, Color.white, text); float wide = line.preferredWidth + 20f; r.sizeDelta = new Vector2(wide, high); line.rectTransform.sizeDelta = new Vector2(wide, high);
                var corners = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3>(4); its.GetWorldCorners(corners); bool right = words.alignment is TextAnchor.LowerRight or TextAnchor.MiddleRight or TextAnchor.UpperRight; float unit = its.lossyScale.x;
                r.anchorMin = r.anchorMax = its.anchorMax; r.pivot = new Vector2(1f, .5f); r.position = new Vector3((right ? corners[3].x - words.preferredWidth * unit : corners[0].x) - 14f * unit, (corners[0].y + corners[1].y) / 2f, corners[0].z);
                aboutLine = r.gameObject.AddComponent(Il2CppType.Of<Button>()).Cast<Button>(); aboutLine.targetGraphic = line.Cast<Graphic>(); Ui.Tint(aboutLine, new Color(.75f, .72f, .67f, .9f), Ui.Gold); aboutLine.navigation = new Navigation { mode = Navigation.Mode.None };
                aboutLine.onClick.AddListener((Action)(() => OpenPage(NexusPage)));
            }
            catch (Exception e) { CoopMod.Log.Warning("The line of the mod in the main menu: " + e); }
        }

        static void OpenPage(string page)
        {
            Application.OpenURL(page);
            if (UnityEngine.EventSystems.EventSystem.current is { } at) at.SetSelectedGameObject(null);
        }
    }
}
