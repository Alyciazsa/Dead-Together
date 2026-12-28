using System;
using System.IO;
using System.Text;
using UnityEngine;
using ITDCoop.Net;
using Il2CppAnimancer;
using Il2CppDRS.Game.Character;
using Il2CppDRS.Game.Character.Visual.Animations;
using Il2CppDRS.SerializableGuid;
using Il2CppInterop.Runtime;

namespace ITDCoop
{
    /// <summary>
    /// New animations. The copy of the other survivor does the game's own moves by itself. What an update of the game or another mod adds is not in the list of moves,
    /// or is played past the game. Then the name of the animation is told, and the copy plays the animation of that name.
    /// </summary>
    static unsafe partial class Online
    {
        sealed class Playing { public SerializableGuid Who; public string Name; public float Length, Speed, At, Heard; }

        static float nextClip, clipSentAt, clipFrom;
        static string clipSent;          // null: nothing told, the copy does its own
        static string clipSeen;
        static Playing theirClip;
        static AnimancerState clipState; // what the copy plays because of it
        static float clipRetry;
        static readonly System.Collections.Generic.Dictionary<string, AnimationClip> clipsByName = new System.Collections.Generic.Dictionary<string, AnimationClip>();
        static float clipsListed;
        static CharacterAnimation animOf; static IntPtr animRoot, animOther; static CharacterAnimation animOfOther;

        static void ResetClips()
        {
            clipSent = clipSeen = null; theirClip = null; clipState = null; nextClip = clipSentAt = clipRetry = 0f;
            clipsByName.Clear(); clipsListed = 0f;
            animOf = animOfOther = null; animRoot = animOther = IntPtr.Zero;
        }

        static CharacterAnimation FindAnimation(CharacterRoot r)
        {
            var all = r?.m_sharedReferences?.CharacterManager?.m_characterAnimations;
            if (all != null) foreach (var kv in all) if (kv.Value?.m_characterRoot is { } x && x.Pointer == r.Pointer) return kv.Value;
            return null;
        }

        static CharacterAnimation AnimationOf(CharacterRoot r, bool own)
        {
            ref var kept = ref own ? ref animOf : ref animOfOther; ref var of = ref own ? ref animRoot : ref animOther;
            // The next trip can put a new character at the address of the old one.
            if (of != r.Pointer || kept == null || kept.m_animancerComponent == null || kept.m_characterRoot is not { } x || x.Pointer != r.Pointer) { kept = FindAnimation(r); of = kept == null ? IntPtr.Zero : r.Pointer; }
            return kept;
        }

        /// The one animation on the body, null while the game blends several.
        static AnimancerState OneClip(CharacterAnimation a)
        {
            var c = a?.m_animancerComponent;
            if (c == null || !c.IsPlayableInitialized || c.Layers.Count == 0) return null;
            var s = c.Layers[0].CurrentState;
            return s != null && s.TryCast<ClipState>() != null ? s : null;
        }

        /// Not one of the game's own moves: a kind of move this mod does not know, an emote, or an animation that was started past the game.
        static bool IsNewMove(CharacterRoot r, AnimancerState s)
        {
            string move = MoveName(r);
            return move is "?" or "Emoting" or "RootMotionEmoting" || s.Key?.TryCast<AnimationClip>() != null;
        }

        static void WatchClips()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= nextClip)
            {
                nextClip = now + 0.05f;
                var me = watching ? null : Mine;
                var root = me == null ? null : Pcm?.m_selectedCharacterRootCache;
                var s = root == null || root.m_isDisposed ? null : OneClip(AnimationOf(root, true));
                string name = s != null && IsNewMove(root, s) ? s.Clip?.name : null;
                if (name != clipSeen) { clipSeen = name; clipFrom = now; }
                // A new one counts when it stays a moment. The same one is told again, for its place in time.
                if (name != clipSent ? now - clipFrom >= 0.05f || name == null : name != null && now - clipSentAt > 1f) TellClip(name, s);
            }
            ShowClip(now);
        }

        static void TellClip(string name, AnimancerState s)
        {
            clipSent = name; clipSentAt = Time.realtimeSinceStartup;
            var o = new MemoryStream(); var w = new BinaryWriter(o, Encoding.UTF8);
            w.Write(worldId); w.Write(Bytes(Selected())); w.Write(OneLine(name, 100));
            w.Write(name == null ? 0f : s.Length); w.Write(name == null ? 0f : s.Speed); w.Write(name == null ? 0f : s.Time);
            w.Flush();
            link.Send(Msg.Clip, o.ToArray());
        }

        static void HearClip(byte[] b)
        {
            if (b.Length < 33 || b.Length > 500) throw new InvalidDataException("bad animation");
            var r = new BinaryReader(new MemoryStream(b), Encoding.UTF8);
            if (r.ReadInt32() != worldId) return;
            var p = new Playing { Who = FromBytes(r.ReadBytes(16)), Heard = Time.realtimeSinceStartup };
            try { p.Name = r.ReadString(); p.Length = r.ReadSingle(); p.Speed = r.ReadSingle(); p.At = r.ReadSingle(); }
            catch (EndOfStreamException) { throw new InvalidDataException("bad animation"); }
            if (!float.IsFinite(p.Length) || !float.IsFinite(p.Speed) || !float.IsFinite(p.At)) throw new InvalidDataException("bad animation");
            p.Speed = Mathf.Clamp(p.Speed, -5f, 5f);
            if (p.Name.Length == 0) p = null;
            if (p?.Name != theirClip?.Name) clipRetry = 0f;
            theirClip = p;
        }

        static AnimationClip ClipBy(string name, float length)
        {
            if (clipsByName.TryGetValue(name, out var c) && c != null) return c;
            float now = Time.realtimeSinceStartup;
            if (now < clipsListed) return null;
            clipsListed = now + 5f; // looking through all of them takes a moment
            clipsByName.Clear();
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.Of<AnimationClip>()))
                if (o?.TryCast<AnimationClip>() is { } x && (!clipsByName.TryGetValue(x.name, out var had) || x.name == name && Mathf.Abs(x.length - length) < Mathf.Abs(had.length - length))) clipsByName[x.name] = x;
            if (clipsByName.TryGetValue(name, out c)) return c;
            CoopMod.Log.Msg($"The other survivor plays an animation this game does not have: {name}");
            return null;
        }

        static void ShowClip(float now)
        {
            var r = puppet;
            if (r == null || r.m_isDisposed) { clipState = null; return; }
            var want = theirClip;
            if (want != null && (!Same(want.Who, puppetId) || now - want.Heard > 4f)) want = null;
            if (want == null)
            {
                if (clipState == null) return;
                var a = AnimationOf(r, false);
                var on = OneClip(a);
                if (on != null && on.Pointer == clipState.Pointer) a.PlayIdle(); // else the game went on already
                clipState = null;
                return;
            }
            if (now < clipRetry) return;
            clipRetry = now + 0.1f;
            var anim = AnimationOf(r, false);
            if (anim?.m_animancerComponent == null) return;
            var cur = OneClip(anim);
            float at = want.At + (now - want.Heard) * want.Speed;
            if (cur != null && cur.Clip?.name == want.Name)
            {
                if (clipState == null || cur.Pointer != clipState.Pointer) return; // the copy did it by itself
                if (now - want.Heard < 0.15f && !cur.IsLooping && Mathf.Abs(cur.Time - at) > 0.3f) cur.Time = Mathf.Clamp(at, 0f, cur.Length);
                return;
            }
            if (now - want.Heard < 0.1f && clipState == null) return; // it may still do it by itself
            var clip = ClipBy(want.Name, want.Length);
            if (clip == null || !clip.isLooping && at > clip.length) return;
            clipState = anim.m_animancerComponent.Play(clip, 0.15f, default);
            if (clipState == null) return;
            clipState.Speed = want.Speed;
            clipState.Time = clip.isLooping ? at : Mathf.Clamp(at, 0f, clip.length);
            CoopMod.Log.Msg($"The other survivor's animation {want.Name} is shown by its name.");
        }
    }
}
