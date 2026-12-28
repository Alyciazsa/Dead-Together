using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2CppDRS.Game.Environment.NpcConversation;
using ITDCoop.Net;
using Unity.Cinemachine;
using UnityEngine;
using SerializableGuid = Il2CppDRS.SerializableGuid.SerializableGuid;

namespace ITDCoop
{
    /// While a survivor comes along in somebody else's story, the player sees it through the same cameras of the level as the other one.
    /// The cameras of the game itself, which follow a survivor, stay out of it.
    static partial class Online
    {
        static readonly Dictionary<uint, CinemachineVirtualCameraBase> levelCams = new Dictionary<uint, CinemachineVirtualCameraBase>();
        static readonly List<NpcConversationObject> levelTalks = new List<NpcConversationObject>();
        static int levelCamsWorld = -1; static float levelCamsAt, nextCams; static byte[] camsSent;
        static readonly HashSet<uint> camsTold = new HashSet<uint>();
        static readonly List<(SerializableGuid Talk, Vector3 One, Vector3 Other)> talksTold = new List<(SerializableGuid, Vector3, Vector3)>();
        static readonly Dictionary<uint, Action> camsOn = new Dictionary<uint, Action>();
        static readonly List<NpcConversationObject> talksOn = new List<NpcConversationObject>();

        static void ResetCams() { CamsOff(); camsTold.Clear(); talksTold.Clear(); levelCams.Clear(); levelTalks.Clear(); levelCamsWorld = -1; camsSent = null; }

        static void FindLevelCams()
        {
            float now = Time.realtimeSinceStartup;
            if (levelCamsWorld == worldId && now < levelCamsAt) return;
            levelCamsWorld = worldId; levelCamsAt = now + 30f; levelCams.Clear(); levelTalks.Clear();
            foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<CinemachineVirtualCameraBase>()))
            {
                var cam = x.Cast<CinemachineVirtualCameraBase>(); if (!cam.gameObject.scene.IsValid()) continue;
                string path = cam.transform.GetSiblingIndex().ToString(); Transform top = null;
                for (var t = cam.transform; t != null; t = t.parent) { path += "/" + t.name; top = t; }
                if (!top.name.StartsWith("GameCameraRig")) levelCams[HashOf(path)] = cam;
            }
            foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<NpcConversationObject>()))
                if (x.Cast<NpcConversationObject>() is { } talk && talk.gameObject.scene.IsValid() && talk.m_cameraObject != null) levelTalks.Add(talk);
        }

        static void UpdateCams()
        {
            float now = Time.realtimeSinceStartup; if (now < nextCams) return; nextCams = now + .1f;
            if (link == null || !PlayingTrip || !together || partnerOut || watching || MapOpens) { if (camsOn.Count + talksOn.Count > 0) CamsOff(); camsSent = null; return; }
            FindLevelCams();
            if (guided) CamsLikeTheirs(); else { if (camsOn.Count + talksOn.Count > 0) CamsOff(); TellCams(); }
        }

        /// World id, how many cameras are on, which ones, then the talks with a camera of their own: which one and where the two stand.
        static void TellCams()
        {
            var m = new MemoryStream(); var w = new BinaryWriter(m); w.Write(worldId);
            var on = levelCams.Where(x => x.Value != null && x.Value.isActiveAndEnabled).Select(x => x.Key).OrderBy(x => x).Take(64).ToList();
            w.Write((byte)on.Count); foreach (uint id in on) w.Write(id);
            var talks = levelTalks.Where(x => x != null && x.m_cameraObject.activeInHierarchy && x.m_playerImposterTransform != null && x.m_npcImposterTransform != null).Take(8).ToList();
            w.Write((byte)talks.Count);
            foreach (var x in talks) { w.Write(Bytes(x.m_conversationId)); foreach (var at in new[] { x.m_playerImposterTransform.position, x.m_npcImposterTransform.position }) { w.Write(at.x); w.Write(at.y); w.Write(at.z); } }
            var b = m.ToArray(); if (camsSent == null && on.Count + talks.Count == 0 || camsSent != null && b.AsSpan().SequenceEqual(camsSent)) { camsSent = b; return; }
            camsSent = b; link.Send(Msg.Cams, b);
        }

        static void HearCams(byte[] b)
        {
            var r = new BinaryReader(new MemoryStream(b));
            if (b.Length < 6 || b.Length > 700) throw new InvalidDataException("bad cameras");
            if (!PlayingTrip || r.ReadInt32() != worldId) return;
            camsTold.Clear(); talksTold.Clear();
            for (int i = r.ReadByte(); i > 0; i--) camsTold.Add(r.ReadUInt32());
            Vector3 At() => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            for (int i = r.ReadByte(); i > 0; i--) talksTold.Add((FromBytes(r.ReadBytes(16)), At(), At()));
        }

        static void CamsLikeTheirs()
        {
            foreach (var x in talksOn.ToArray()) if (x == null || !talksTold.Any(t => Same(t.Talk, x.m_conversationId))) { talksOn.Remove(x); if (x != null) x.OnConversationEnded(); }
            foreach (var (talk, one, other) in talksTold)
                if (!talksOn.Any(x => Same(x.m_conversationId, talk)) && levelTalks.FirstOrDefault(x => x != null && Same(x.m_conversationId, talk)) is { } it) { talksOn.Add(it); it.OnConversationStarted(one, other, true); }
            foreach (uint id in camsOn.Keys.ToArray()) if (!camsTold.Contains(id)) { var undo = camsOn[id]; camsOn.Remove(id); undo(); }
            foreach (uint id in camsTold)
            {
                if (camsOn.ContainsKey(id) || !levelCams.TryGetValue(id, out var cam) || cam == null || cam.isActiveAndEnabled) continue;
                var turned = new List<GameObject>(); bool was = cam.enabled; cam.enabled = true;
                for (var t = cam.transform; t != null && !cam.gameObject.activeInHierarchy; t = t.parent) if (!t.gameObject.activeSelf) { t.gameObject.SetActive(true); turned.Add(t.gameObject); }
                camsOn[id] = () => { if (cam != null) cam.enabled = was; foreach (var g in turned) if (g != null) g.SetActive(false); };
                CoopMod.Log.Msg($"The camera {cam.name} is on here too.");
            }
        }

        static void CamsOff()
        {
            foreach (var x in talksOn) if (x != null) x.OnConversationEnded(); talksOn.Clear();
            var all = camsOn.Values.ToArray(); camsOn.Clear(); foreach (var undo in all) undo();
        }
    }
}
