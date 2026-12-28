// How a zombie attacks and where it looks. Both are picked by its AI, which only runs on the host's PC: without this the same
// zombie would swing in another way and look at nobody on player 2's PC.
using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using ITDCoop.Net;
using Il2CppDRS.Game.AI.HeadLook;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.Equipment;
using Il2CppDRS.Game.Character.Equipment.Weaponry;
using Il2CppDRS.SerializableGuid;

namespace ITDCoop
{
    static unsafe partial class Online
    {
        sealed class Arm
        {
            public SerializableGuid Slot;
            public Weapon Weapon;
            public IntPtr SentMode, SentProvider;
        }

        static readonly Dictionary<IntPtr, int> modeOf = new Dictionary<IntPtr, int>(); // player 2: weapon of a zombie -> the way it hits, as the host's AI picked it

        static void PatchHabits(HarmonyLib.Harmony h) => Patch(h, typeof(Weapon), "DRS_Game_Character_Equipment_Weaponry_IWeapon_EvaluateWeaponMode", nameof(ModePrefix));

        static List<Arm> FindArms(Npc n)
        {
            var all = n.Root.m_equipment?.TryCast<CharacterEquipment>()?.m_equipmentTypeToRuntimeEquipment;
            var arms = new List<Arm>();
            if (all != null) foreach (var kv in all) if (kv.Value?.TryCast<Weapon>() is { } w) arms.Add(n.Arms?.Find(x => x.Weapon.Pointer == w.Pointer) ?? new Arm { Slot = kv.Key, Weapon = w });
            return n.Arms = arms;
        }

        // ---------- host ----------

        static void TellHabits(Npc n, bool look)
        {
            if (look || n.Arms == null) FindArms(n);
            foreach (var a in n.Arms)
            {
                var mode = a.Weapon.m_currentMode; var by = a.Weapon.m_currentModeProvider;
                IntPtr m = mode == null ? IntPtr.Zero : mode.Pointer, p = by == null ? IntPtr.Zero : by.Pointer;
                if (m == a.SentMode && p == a.SentProvider) continue;
                a.SentMode = m; a.SentProvider = p;
                int index = -1; var modes = a.Weapon.m_weaponModes;
                for (int i = 0; modes != null && i < modes.Count; i++) if (modes[i].Pointer == m) index = i;
                SerializableGuid provider = default;
                if (by != null) foreach (var kv in a.Weapon.m_weaponModeProviders) if (kv.Value != null && kv.Value.Pointer == p) provider = kv.Key;
                var b = new byte[33];
                Bytes(a.Slot).CopyTo(b, 0); Bytes(provider).CopyTo(b, 16); b[32] = (byte)(index < 0 ? 255 : index);
                SendInfo(Msg.NpcMode, n.Id, b);
            }
            if (!look || HeadLook(n) is not { } h) return;
            var o = new MemoryStream(); var w = new BinaryWriter(o);
            var at = h.m_hasLookAtTransform ? h.m_lookAtTransform : null;
            byte whose = 0;
            if (at != null) whose = Mine is { } me && !me.m_isDisposed && at.IsChildOf(me.CharacterTransform) ? (byte)1 : puppet is { m_isDisposed: false } other && at.IsChildOf(other.CharacterTransform) ? (byte)2 : (byte)0;
            w.Write((byte)((h.m_enabled ? 1 : 0) | (h.m_characterHeadLookEnabled ? 2 : 0) | (whose != 0 ? 4 : 0) | (h.m_hasLookAtPosition || at != null && whose == 0 ? 8 : 0)));
            w.Write(h.m_targetPriority); w.Write(Bytes(h.m_targetHeadLookType));
            var to = at != null && whose == 0 ? at.position : h.m_lookAtPosition; // somebody else: the place is close enough
            if (whose != 0) { w.Write(whose); w.Write(at.name); }
            else foreach (float v in new[] { to.x, to.y, to.z }) w.Write(Mathf.Round(v * 5f) / 5f);
            var now = o.ToArray();
            if (n.SentLook != null && now.AsSpan().SequenceEqual(n.SentLook)) return;
            n.SentLook = now;
            SendInfo(Msg.NpcLook, n.Id, now);
        }

        static AiHeadLookSystem HeadLook(Npc n) => n.Ai?.m_headLookSystem?.TryCast<AiHeadLookSystem>();

        // ---------- player 2 ----------

        static bool SetMode(Npc n, byte[] b)
        {
            var slot = FromBytes(b);
            var arm = n.Arms?.Find(x => Same(x.Slot, slot)) ?? FindArms(n).Find(x => Same(x.Slot, slot));
            if (arm == null) return false; // it gets this weapon in a moment
            var provider = FromBytes(b.AsSpan(16, 16).ToArray());
            var weapon = arm.Weapon;
            if (!provider.IsEmpty()) weapon.DRS_Game_Character_Equipment_Weaponry_IWeapon_TrySetModeProvider(provider);
            var modes = weapon.m_weaponModes;
            if (b[32] == 255 || modes == null || b[32] >= modes.Count) { modeOf.Remove(weapon.Pointer); return true; }
            modeOf[weapon.Pointer] = b[32];
            KeepMode(weapon, b[32]);
            return true;
        }

        /// The weapon also keeps a list of the parts that work now, those of the way it hits among them.
        static void KeepMode(Weapon weapon, int index)
        {
            var modes = weapon.m_weaponModes;
            if (modes == null || index >= modes.Count) return;
            var now = weapon.m_currentMode; var want = modes[index];
            if (now != null && now.Pointer == want.Pointer) return;
            if (now != null) weapon.UpdateComponentListForMode(now, false);
            weapon.m_currentMode = want;
            weapon.UpdateComponentListForMode(want, true);
        }

        /// Every picture on player 2's PC: after a swing the game here goes on to the next way by itself.
        static void KeepModes(Npc n)
        {
            if (n.Arms != null) foreach (var a in n.Arms) if (modeOf.TryGetValue(a.Weapon.Pointer, out int index)) KeepMode(a.Weapon, index);
        }

        /// The game picks again before a swing. On player 2's PC it stays what the host's AI picked.
        static bool ModePrefix(Weapon __instance)
        {
            if (leads || modeOf.Count == 0 || !modeOf.TryGetValue(__instance.Pointer, out int index)) return true;
            KeepMode(__instance, index);
            return false;
        }

        static void SetLook(Npc n, byte[] b)
        {
            if (HeadLook(n) is not { } h) return;
            var r = new BinaryReader(new MemoryStream(b));
            int bits = r.ReadByte();
            h.m_enabled = (bits & 1) != 0; h.m_characterHeadLookEnabled = (bits & 2) != 0;
            h.m_targetPriority = r.ReadInt32(); h.m_targetHeadLookType = FromBytes(r.ReadBytes(16));
            Transform at = null;
            if ((bits & 4) != 0)
            {
                var who = r.ReadByte() == 1 ? puppet : Mine; string name = r.ReadString();
                if (who is { m_isDisposed: false })
                {
                    if (who.CharacterTransform.name == name) at = who.CharacterTransform;
                    else foreach (var t in who.CharacterTransform.GetComponentsInChildren<Transform>(true)) if (t.name == name) { at = t; break; }
                    if (at == null) at = who.CharacterTransform;
                }
            }
            else h.m_lookAtPosition = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            h.m_lookAtTransform = at; h.m_hasLookAtTransform = at != null; h.m_hasLookAtPosition = (bits & 8) != 0;
        }
    }
}
