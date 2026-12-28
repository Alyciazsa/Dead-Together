// The few Steam functions co-op needs, called straight in the steam_api64.dll the game already loaded and started.
// The game's own Steam code stays untouched: this only listens in on the messages Steam hands to it.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ITDCoop.Net;
using MelonLoader.NativeUtils;

namespace ITDCoop
{
    static unsafe class SteamApi
    {
        /// The library the game loaded. Never loads one itself.
        internal static bool Find()
        {
            if (lib == IntPtr.Zero)
                foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
                    if (m.ModuleName.Equals("steam_api64.dll", StringComparison.OrdinalIgnoreCase)) lib = m.BaseAddress;
            return lib != IntPtr.Zero && User != IntPtr.Zero;
        }

        internal static string MyName() => Find() ? Marshal.PtrToStringUTF8(((delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Fn("SteamAPI_ISteamFriends_GetPersonaName"))(Friends)) : "";

        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        struct CallbackMsg { public int User, Id; public byte* Data; public int Size; }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate byte NextCallback(int pipe, CallbackMsg* msg);

        static IntPtr lib;
        static NativeHook<NextCallback> hook;
        static readonly NextCallback mine = Listen; // kept, so that it is not cleaned up
        static delegate* unmanaged[Cdecl]<int, CallbackMsg*, byte> next;
        static delegate* unmanaged[Cdecl]<int, ulong, void*, int, int, byte*, byte> callResult;
        static readonly Dictionary<ulong, Action<byte[]>> waiting = new();
        static readonly Queue<(int Id, byte[] Data)> heard = new();

        internal const int LobbyCreated = 513, LobbyEnter = 504, LobbyChatUpdate = 506, LobbyJoinRequested = 333, PresenceJoinRequested = 337, SessionRequest = 1251, SessionFailed = 1252;

        internal static IntPtr Fn(string name) => NativeLibrary.GetExport(lib, name);
        static IntPtr Get(string name) => ((delegate* unmanaged[Cdecl]<IntPtr>)Fn(name))();

        internal static IntPtr Lobbies => Get("SteamAPI_SteamMatchmaking_v009");
        internal static IntPtr Friends => Get("SteamAPI_SteamFriends_v017");
        internal static IntPtr User => Get("SteamAPI_SteamUser_v023");
        internal static IntPtr Utils => Get("SteamAPI_SteamUtils_v010");

        /// False when the game runs without Steam.
        internal static bool Start()
        {
            if (hook != null) return User != IntPtr.Zero;
            if (!Find()) return false;
            callResult = (delegate* unmanaged[Cdecl]<int, ulong, void*, int, int, byte*, byte>)Fn("SteamAPI_ManualDispatch_GetAPICallResult");
            hook = new NativeHook<NextCallback>(Fn("SteamAPI_ManualDispatch_GetNextCallback"), Marshal.GetFunctionPointerForDelegate(mine));
            hook.Attach();
            next = (delegate* unmanaged[Cdecl]<int, CallbackMsg*, byte>)hook.TrampolineHandle;
            return true;
        }

        static byte Listen(int pipe, CallbackMsg* msg)
        {
            byte got = next(pipe, msg);
            if (got == 0) return got;
            try
            {
                if (msg->Id == 703 && msg->Size >= 16) // an answer to a question; ours or the game's
                {
                    ulong call = *(ulong*)msg->Data; int id = *(int*)(msg->Data + 8), size = *(int*)(msg->Data + 12);
                    lock (heard)
                        if (waiting.ContainsKey(call) && size is >= 0 and < 65536)
                        {
                            var data = new byte[size]; byte failed = 1;
                            fixed (byte* p = data) if (callResult(pipe, call, p, size, id, &failed) == 0 || failed != 0) data = null;
                            answers.Enqueue((call, data));
                        }
                }
                else if (msg->Id is LobbyEnter or LobbyChatUpdate or LobbyJoinRequested or PresenceJoinRequested or SessionRequest or SessionFailed)
                    lock (heard) heard.Enqueue((msg->Id, new ReadOnlySpan<byte>(msg->Data, msg->Size).ToArray()));
            }
            catch { } // never into the game's Steam code
            return got;
        }
        static readonly Queue<(ulong Call, byte[] Data)> answers = new();

        /// Waits for the answer of a question to Steam. The answer is null when it failed.
        internal static void Await(ulong call, Action<byte[]> then) { lock (heard) waiting[call] = then; }

        /// Once per frame: hands over what Steam said.
        internal static void Update(Action<int, byte[]> on)
        {
            while (true)
            {
                Action<byte[]> then = null; byte[] data = null; int id = 0;
                lock (heard)
                {
                    if (answers.Count > 0) { var a = answers.Dequeue(); data = a.Data; waiting.Remove(a.Call, out then); }
                    else if (heard.Count > 0) (id, data) = heard.Dequeue();
                    else return;
                }
                if (id == 0) then?.Invoke(data); else on?.Invoke(id, data);
            }
        }

        // ---------- questions ----------

        internal static uint AppId => ((delegate* unmanaged[Cdecl]<IntPtr, uint>)Fn("SteamAPI_ISteamUtils_GetAppID"))(Utils);
        internal static bool Overlay => ((delegate* unmanaged[Cdecl]<IntPtr, byte>)Fn("SteamAPI_ISteamUtils_IsOverlayEnabled"))(Utils) != 0;
        internal static bool LoggedOn => ((delegate* unmanaged[Cdecl]<IntPtr, byte>)Fn("SteamAPI_ISteamUser_BLoggedOn"))(User) != 0;
        /// 0 = private (invited people only), 1 = friends can join.
        internal static ulong CreateLobby(int type, int players) => ((delegate* unmanaged[Cdecl]<IntPtr, int, int, ulong>)Fn("SteamAPI_ISteamMatchmaking_CreateLobby"))(Lobbies, type, players);
        internal static void SetLobbyType(ulong lobby, int type) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, int, byte>)Fn("SteamAPI_ISteamMatchmaking_SetLobbyType"))(Lobbies, lobby, type);
        internal static bool IsFriend(ulong user) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, int, byte>)Fn("SteamAPI_ISteamFriends_HasFriend"))(Friends, user, 4) != 0;

        /// Public lobbies anywhere in the world where this value is the same and a place is free. The answer says how many.
        internal static ulong FindLobbies(string version, string key, string value, int most)
        {
            var l = Lobbies; var text = (delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, int, void>)Fn("SteamAPI_ISteamMatchmaking_AddRequestLobbyListStringFilter"); text(l, Z("itdcoop"), Z(version), 0); text(l, Z(key), Z(value), 0);
            ((delegate* unmanaged[Cdecl]<IntPtr, int, void>)Fn("SteamAPI_ISteamMatchmaking_AddRequestLobbyListFilterSlotsAvailable"))(l, 1);
            ((delegate* unmanaged[Cdecl]<IntPtr, int, void>)Fn("SteamAPI_ISteamMatchmaking_AddRequestLobbyListDistanceFilter"))(l, 3);
            ((delegate* unmanaged[Cdecl]<IntPtr, int, void>)Fn("SteamAPI_ISteamMatchmaking_AddRequestLobbyListResultCountFilter"))(l, most);
            return ((delegate* unmanaged[Cdecl]<IntPtr, ulong>)Fn("SteamAPI_ISteamMatchmaking_RequestLobbyList"))(l);
        }
        internal static ulong FoundLobby(int n) => ((delegate* unmanaged[Cdecl]<IntPtr, int, ulong>)Fn("SteamAPI_ISteamMatchmaking_GetLobbyByIndex"))(Lobbies, n);

        internal static void LeaveLobby(ulong lobby) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, void>)Fn("SteamAPI_ISteamMatchmaking_LeaveLobby"))(Lobbies, lobby);
        internal static bool SetLobbyData(ulong lobby, string key, string value) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, byte*, byte*, byte>)Fn("SteamAPI_ISteamMatchmaking_SetLobbyData"))(Lobbies, lobby, Z(key), Z(value)) != 0;
        internal static string LobbyData(ulong lobby, string key) => Marshal.PtrToStringUTF8(((delegate* unmanaged[Cdecl]<IntPtr, ulong, byte*, IntPtr>)Fn("SteamAPI_ISteamMatchmaking_GetLobbyData"))(Lobbies, lobby, Z(key)));

        internal static ulong JoinLobby(ulong lobby) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, ulong>)Fn("SteamAPI_ISteamMatchmaking_JoinLobby"))(Lobbies, lobby);
        internal static ulong LobbyOwner(ulong lobby) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, ulong>)Fn("SteamAPI_ISteamMatchmaking_GetLobbyOwner"))(Lobbies, lobby);
        internal static void SetLobbyJoinable(ulong lobby, bool on) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, byte, byte>)Fn("SteamAPI_ISteamMatchmaking_SetLobbyJoinable"))(Lobbies, lobby, on ? (byte)1 : (byte)0);
        /// The other player in a lobby, or 0.
        internal static ulong OtherIn(ulong lobby)
        {
            var member = (delegate* unmanaged[Cdecl]<IntPtr, ulong, int, ulong>)Fn("SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex");
            int n = ((delegate* unmanaged[Cdecl]<IntPtr, ulong, int>)Fn("SteamAPI_ISteamMatchmaking_GetNumLobbyMembers"))(Lobbies, lobby);
            ulong me = Me;
            for (int i = 0; i < n; i++) { ulong m = member(Lobbies, lobby, i); if (m != me) return m; }
            return 0;
        }
        /// Steam looks for the best way between two PCs early, so that joining is quick.
        internal static void WarmUp() => ((delegate* unmanaged[Cdecl]<IntPtr, void>)Fn("SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess"))(Ways);
        static IntPtr Ways => Get("SteamAPI_SteamNetworkingUtils_SteamAPI_v004");

        internal static string Land => Marshal.PtrToStringUTF8(((delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Fn("SteamAPI_ISteamUtils_GetIPCountry"))(Utils)) ?? "";

        /// How far this PC is from Steam's own servers, as text. Empty until Steam has measured it.
        internal static string Place()
        {
            var p = stackalloc byte[512]; if (((delegate* unmanaged[Cdecl]<IntPtr, byte*, float>)Fn("SteamAPI_ISteamNetworkingUtils_GetLocalPingLocation"))(Ways, p) < 0f) return "";
            var text = stackalloc byte[1024]; text[0] = 0; ((delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, int, void>)Fn("SteamAPI_ISteamNetworkingUtils_ConvertPingLocationToString"))(Ways, p, text, 1024); return Marshal.PtrToStringUTF8((IntPtr)text) ?? "";
        }

        /// Milliseconds there and back to a PC at that place, -1 when it can't be told.
        internal static int PingTo(string place)
        {
            if (place.Length is 0 or > 1000) return -1; var p = stackalloc byte[512]; if (((delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, byte>)Fn("SteamAPI_ISteamNetworkingUtils_ParsePingLocationString"))(Ways, Z(place), p) == 0) return -1;
            return Math.Max(-1, ((delegate* unmanaged[Cdecl]<IntPtr, byte*, int>)Fn("SteamAPI_ISteamNetworkingUtils_EstimatePingTimeFromLocalHost"))(Ways, p));
        }
        /// False once the game has shut Steam down.
        internal static bool Alive => lib != IntPtr.Zero && User != IntPtr.Zero;
        internal static ulong Me => ((delegate* unmanaged[Cdecl]<IntPtr, ulong>)Fn("SteamAPI_ISteamUser_GetSteamID"))(User);
        /// Steam's own window for inviting friends.
        internal static void InviteWindow(ulong lobby) => ((delegate* unmanaged[Cdecl]<IntPtr, ulong, void>)Fn("SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog"))(Friends, lobby);
        internal static void SetPresence(string key, string value) => ((delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, byte>)Fn("SteamAPI_ISteamFriends_SetRichPresence"))(Friends, Z(key), Z(value));
        internal static string FriendName(ulong friend) => Marshal.PtrToStringUTF8(((delegate* unmanaged[Cdecl]<IntPtr, ulong, IntPtr>)Fn("SteamAPI_ISteamFriends_GetFriendPersonaName"))(Friends, friend));

        /// The friends who play this game right now, with the lobby they are in (0 = none).
        internal static List<(ulong Friend, ulong Lobby)> FriendsHere()
        {
            const int Immediate = 4;
            var all = new List<(ulong, ulong)>();
            var byIndex = (delegate* unmanaged[Cdecl]<IntPtr, int, int, ulong>)Fn("SteamAPI_ISteamFriends_GetFriendByIndex");
            var plays = (delegate* unmanaged[Cdecl]<IntPtr, ulong, ulong*, byte>)Fn("SteamAPI_ISteamFriends_GetFriendGamePlayed");
            int n = ((delegate* unmanaged[Cdecl]<IntPtr, int, int>)Fn("SteamAPI_ISteamFriends_GetFriendCount"))(Friends, Immediate);
            uint app = AppId;
            var info = stackalloc ulong[4]; // game, address and ports, lobby
            for (int i = 0; i < n; i++)
            {
                ulong f = byIndex(Friends, i, Immediate);
                if (plays(Friends, f, info) != 0 && (info[0] & 0xFFFFFF) == app) all.Add((f, info[2]));
            }
            return all;
        }

        /// What Steam started the game with, for example after accepting an invite while the game was closed.
        internal static string LaunchLine()
        {
            var b = stackalloc byte[1024];
            int n = ((delegate* unmanaged[Cdecl]<IntPtr, byte*, int, int>)Fn("SteamAPI_ISteamApps_GetLaunchCommandLine"))(Get("SteamAPI_SteamApps_v008"), b, 1024);
            return (n > 0 ? Marshal.PtrToStringUTF8((IntPtr)b) : "") + " " + string.Join(" ", Environment.GetCommandLineArgs());
        }

        // ---------- messages from player to player ----------

        internal sealed class Mail : ISteamMail
        {
            const int Channel = 7777, Reliable = 8, NoDelay = 1, Restart = 32;
            readonly IntPtr mail = Get("SteamAPI_SteamNetworkingMessages_SteamAPI_v002");
            readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, uint, int, int, int> send = (delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, uint, int, int, int>)Fn("SteamAPI_ISteamNetworkingMessages_SendMessageToUser");
            readonly delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr*, int, int> receive = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr*, int, int>)Fn("SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel");
            readonly delegate* unmanaged[Cdecl]<IntPtr, void> release = (delegate* unmanaged[Cdecl]<IntPtr, void>)Fn("SteamAPI_SteamNetworkingMessage_t_Release");
            readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, byte> accept = (delegate* unmanaged[Cdecl]<IntPtr, byte*, byte>)Fn("SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser");
            readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, byte> close = (delegate* unmanaged[Cdecl]<IntPtr, byte*, byte>)Fn("SteamAPI_ISteamNetworkingMessages_CloseSessionWithUser");

            /// SteamNetworkingIdentity: kind (16 = a Steam user), size, the user, 136 bytes in all.
            static void Who(byte* identity, ulong user)
            {
                new Span<byte>(identity, 136).Clear();
                *(int*)identity = 16; *(int*)(identity + 4) = 8; *(ulong*)(identity + 8) = user;
            }

            public int Send(ulong to, byte[] data, int size, bool first)
            {
                var who = stackalloc byte[136];
                Who(who, to);
                fixed (byte* p = data) return send(mail, who, p, (uint)size, Reliable | NoDelay | (first ? Restart : 0), Channel);
            }

            public bool TryReceive(ulong from, out byte[] data)
            {
                data = null;
                IntPtr m;
                if (receive(mail, Channel, &m, 1) != 1) return false;
                byte* p = (byte*)m;
                int size = *(int*)(p + 8); // SteamNetworkingMessage_t: data, size, connection, who sent it, ...
                if (*(int*)(p + 16) == 16 && *(ulong*)(p + 24) == from && size is > 0 and <= 512 * 1024) data = new ReadOnlySpan<byte>(*(byte**)p, size).ToArray();
                release(m);
                return data != null;
            }

            internal void Accept(ulong user) { var who = stackalloc byte[136]; Who(who, user); accept(mail, who); }
            public void Close(ulong user) { var who = stackalloc byte[136]; Who(who, user); close(mail, who); }
        }

        /// The user in a message about a session: an identity at the given place, or 0.
        internal static ulong UserIn(byte[] b, int at) => b.Length >= at + 16 && BitConverter.ToInt32(b, at) == 16 ? BitConverter.ToUInt64(b, at + 8) : 0;

        /// Text for Steam. Kept in a small ring, Steam copies it during the call.
        static byte* Z(string s)
        {
            Marshal.FreeCoTaskMem(ring[at]);
            var p = ring[at] = Marshal.StringToCoTaskMemUTF8(s);
            at = (at + 1) % ring.Length;
            return (byte*)p;
        }
        static readonly IntPtr[] ring = new IntPtr[8];
        static int at;
    }
}
