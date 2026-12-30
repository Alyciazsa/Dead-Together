using System;
using System.IO;
using System.Text;

namespace ITDCoop.Net
{
    public enum Msg : byte
    {
        Hello = 1,      // guest -> host: protocol, game build
        Welcome = 2,    // host -> guest
        Reject = 3,     // host -> guest: reason
        WorldBegin = 4, // host -> guest: world id, size, survivor for the guest
        WorldPart = 5,
        WorldLoaded = 6,// guest -> host: world id, now playable
        HostAway = 7,   // host -> guest: the shelter day ended
        State = 8,      // both ways: own survivor, ~30 per second
        Bye = 9,
        Roster = 10,    // host -> guest: survivors player 2 may take, 16 bytes each
        Assign = 11,    // host -> guest: go back to this survivor
        Sleep = 12,     // guest -> host: may my survivor sleep in this bed? host -> guest: the bed for yes, empty for no
        Wake = 14,      // guest -> host: wake this survivor I sent to bed. host -> guest: the survivor for yes, empty for no
        Jobs = 15,      // host -> guest: who works where (survivor, station, slot, place), sent on every change
        Trip = 16,      // host -> guest: a scavenging phase starts: 1 = the host plays, 2 = both on the same map; the host's runs left, first survivor and map; then survivor and map of each run of player 2. The world follows
        TripReady = 17, // guest -> host: world id, the trip can start
        TripOut = 18,   // both ways: trip id, 1 = dead, runs left, survivor, map, how the survivor is (guest), how the map is now (when alone there)
        Pick = 19,      // guest -> host: my survivor wants to scavenge at this location, empty to stay home
        Plans = 20,     // host -> guest: how many survivors player 2 sends and how many more they may, survivor and location of each, then of each of the host's trips
        Npcs = 21,      // host -> guest: world id, then every zombie that changed (NpcState)
        NpcPath = 22,   // host -> guest: world id, zombie, the points it walks along from the background (empty: none)
        NpcEmote = 23,  // host -> guest: world id, zombie, the game's emote settings and the emote's name
        NpcAlert = 24,  // host -> guest: world id, zombie, alert level (data object id), name of its set of levels
        NpcMode = 60,   // host -> guest: world id, zombie, slot of its weapon, who picks the way it hits (two ids), number of the way
        NpcLook = 61,   // host -> guest: world id, zombie, how and where it turns its head
        Spot = 62,      // both: world id, place where my survivor walked in or out and that starts something, 1 = in
        Scene = 65,     // from the PC that leads, to a player who just came: world id, then each thing that events change: which, state, time
        Chance = 66,    // from the PC that leads: world id, something that happens again and again after a pause of chance (steam of a pipe)
        ThingMove = 68, // world id, thing, name of the movement (hash): a chair is taken away from a door
        Rhythm = 67,    // from the PC that leads, every two seconds: world id, then for each danger that comes and goes: which, state, where in its loop
        NpcAsk = 63,    // to the PC that leads: world id, a zombie I hear of and do not have
        NpcNew = 64,    // from the PC that leads: world id, zombie, size of the first part, how it appears and who it is, the way the game saves them
        Hit = 25,       // guest -> host: my survivor hit a zombie
        Damage = 26,    // both ways: a hit this PC decided on, to play it on the other one too
        Execute = 27,   // both ways: world id, who executes whom, how (two data object ids)
        Grab = 28,      // both ways: world id, who grabs whom, how
        GrabEnd = 29,   // both ways: world id, grabber, victim, 0 canceled, 1 the grabber won, 2 the victim won
        NpcGrab = 30,    // host -> guest: world id, zombie, how it would grab somebody (data object id, empty: not at all)
        GrabAsk = 31,   // host -> guest: like Grab, a zombie of the host wants to grab the survivor of player 2
        Bag = 32,       // both: world id, bag or container, its contents
        BagOk = 33,     // host -> guest: world id, bag: the contents from player 2 arrived
        Died = 34,      // both: trip id, the bag of the sender's survivor, who just died
        Choice = 35,    // host -> guest: trip id, 1 = the host picks between continue and restart, 0 = continue
        Use = 36,       // both: world id, thing, its state, who uses it, how (number of the way to use it, or unlock, start, stop)
        ThingState = 37,// both: world id, thing, new state, who, 1 = by using it. from the PC that leads, shorter: thing, state, health, locked
        Go = 38,        // both: trip id, survivor (empty: only watch), 1 = straight from my map: I want to come to your map
        Come = 39,      // both: trip id, new world id, survivor who plays there, map, the map and the survivor as they are now. Only the trip id: not possible
        Here = 40,      // both: trip id, world id, 1 = on your map, my survivor, my map, and when on your map how my survivor is
        Moves = 41,     // both: trip id, 1 = to your map, runs left after this one, survivor (empty: only watch), next map, last map (and how it is now)
        Places = 43,    // host: threat and supplies of the open places on the map
        StockAsk = 44,  // guest -> host: world id, number, then what my survivor did with the bag and the store (use, move, open or cancel packing)
        Stock = 45,     // host -> guest: world id, number of the last thing done, every bag that changed: id, size, whose, what they hold, contents
        LootAsk = 46,   // to the PC that leads: world id, number, box, what I see in it: may I move something in or out?
        LootAnswer = 47,// from the PC that leads: world id, number, box, 1 = yes, 0 = no, and what is in it now
        Ready = 50,     // both: world id, 1 = player 2 is ready for the next phase
        Hands = 51,     // both: world id, a survivor, what it holds and wears in each slot
        Decision = 52,  // both: world id, 0 player 2 clicked / 1 the host picked / 2 player 2 may pick, the choice of a story event
        Trade = 53,     // both: world id, TradeWork, trade number, number of my offer, number of the offer I saw, my offer
        Bark = 54,      // both: world id, number of the bubble, BubbleWork (a line, hide, over), for a line: its sequence, the character who says it, key of the text
        Left = 57,      // host, at home: world id, the survivor that is gone, why
        Dog = 59,       // host, at home: world id, dog, health, hunger
        Shape = 58,     // host, at home: world id, survivor, how it is now (health, needs, level, traits) the way the game saves it
        Knowledge = 56, // both: world id, what a survivor found out, the same for the place where it was found
        Pause = 94,     // both: 1 = my menu is open, 0 = closed. It stops the game for both when they are in the same place
        Thrown = 55,    // both: world id, number of the throw, its age, place, speed, spin, turn: where a thrown thing of the own survivor flies
        Searched = 49,  // both: world id, a box or body that somebody searched
        UseAsk = 69,    // to the PC that leads: world id, thing, its state: may my survivor take what lies there?
        Talk = 71,      // both: world id, conversation, the part of it my survivor has reached (empty: over); what that part does happens on both PCs
        Recruit = 73,   // player 2 -> host: world id, who joins the shelter, with what (data object id)
        BoxNames = 75,  // from the PC that leads: world id, per thing that holds items: the thing, its bag
        Skill = 74,     // player 2 -> host, at home: world id, my survivor, the skill to learn
        UseAnswer = 70, // from the PC that leads: world id, thing, its state, 1 = yes
        Focus = 48,     // both: world id, the thing my survivor stands at
        Mods = 76,      // both, after the greeting: the other mods of this PC (name, version), from the host also the survivors, items and traits its game knows (kind, data object id, gender or category, name, name on the screen)
        Layout = 85,    // player who leads, while the map loads: world id, map, what lies there with everything mods changed
        Map = 84,       // player who leads: world id, (thing)...: what is in this map
        Pose = 82,      // both: (bone, turn, place)...: how a mod bends my survivor's body, empty: no more
        PoseMask = 83,  // both: (bone)...: what mods here bend on the copy of the other player too
        Events = 80,    // host: day, when, shown there, count, (event, about whom)...: the events at home this day
        Push = 79,      // player who does not lead: world id, zombie, direction: a mod pushed it
        Noise = 78,     // both: world id, my survivor, the game's noise it is made from, range, duration: a noise another mod made
        Clip = 77,      // both: world id, my survivor, name of the new animation it plays (empty: none), its length, speed, time
        Down = 86,      // both: world id, temporary health left and in full of my survivor who is down (0: up again), hits so far, 1 = lies still
        Help = 87,      // both: world id, how far I am with helping your survivor up, 1 = done
        Knock = 91,     // host -> guest: the host is asked whether you may come in
        RoomKey = 93,   // guest -> host, before Hello: the 4 digits of the room
        Chat = 90,      // both: a line of text
        Heal = 89,      // both: world id, offer or answer, item: medicine or food for the other survivor
        Steps = 97,     // from the PC that plays a quest's survivor: world id, which quest, 1 done 2 failed, then how far each step is
        Talker = 99,    // somebody of the map can be talked to or not: world id, who, 1 or 0, which conversation
        Grows = 103,    // host -> guest, at home: world id, then what grows or brews: station, slot, recipe, exchange
        Prices = 102,   // host -> guest: what one of the game's traders asks and pays: trader, how many asked, then item and price each
        Counted = 101,  // for achievements: 1 and the name of one that was unlocked, or 2, which long-term count, what was added to it
        PlanStep = 100, // a step of an escape plan went on: world id, plan, which step, from, to, 1 done 2 failed
        Cams = 98,      // the cameras of the level that are on for the one who plays a quest: world id, how many, which ones, talks with a camera of their own
        Watched = 96,   // a talk of a quest, to the other player on the map: world id, 1 begins 2 step 3 over, which talk, node, next node, option
        Stroll = 95,    // host -> guest: world id, then for each survivor nobody plays in the shelter: who, which place, how often one was picked, where they are
        Rules = 88,     // host -> guest: the host's numbers for going down, helping and healing
        Name = 42       // both: the player's name, to show above the survivor
    }

    /// <summary>What one player's survivor is doing. Buttons that fire once travel in <see cref="Edges"/>.</summary>
    public struct PlayerState
    {
        public int WorldId;
        public uint Held;   // bit n = byte n of the game's input block is held
        public uint Edges;  // same, pressed or released since the last message
        public float Axis, AimX, AimY;
        public float X, Y, Z;
        public float Health, Stamina;
        public ulong Who1, Who2; // the survivor this player is walking

        public const int Size = 60;

        public byte[] ToBytes()
        {
            var b = new byte[Size];
            BitConverter.TryWriteBytes(b.AsSpan(0), WorldId);
            BitConverter.TryWriteBytes(b.AsSpan(4), Held);
            BitConverter.TryWriteBytes(b.AsSpan(8), Edges);
            BitConverter.TryWriteBytes(b.AsSpan(12), Axis);
            BitConverter.TryWriteBytes(b.AsSpan(16), AimX);
            BitConverter.TryWriteBytes(b.AsSpan(20), AimY);
            BitConverter.TryWriteBytes(b.AsSpan(24), X);
            BitConverter.TryWriteBytes(b.AsSpan(28), Y);
            BitConverter.TryWriteBytes(b.AsSpan(32), Z);
            BitConverter.TryWriteBytes(b.AsSpan(36), Who1);
            BitConverter.TryWriteBytes(b.AsSpan(44), Who2);
            BitConverter.TryWriteBytes(b.AsSpan(52), Health);
            BitConverter.TryWriteBytes(b.AsSpan(56), Stamina);
            return b;
        }

        public static PlayerState FromBytes(byte[] b)
        {
            if (b.Length != Size) throw new InvalidDataException("bad state size");
            var s = new PlayerState
            {
                WorldId = BitConverter.ToInt32(b, 0), Held = BitConverter.ToUInt32(b, 4), Edges = BitConverter.ToUInt32(b, 8),
                Axis = BitConverter.ToSingle(b, 12), AimX = BitConverter.ToSingle(b, 16), AimY = BitConverter.ToSingle(b, 20),
                X = BitConverter.ToSingle(b, 24), Y = BitConverter.ToSingle(b, 28), Z = BitConverter.ToSingle(b, 32),
                Who1 = BitConverter.ToUInt64(b, 36), Who2 = BitConverter.ToUInt64(b, 44),
                Health = BitConverter.ToSingle(b, 52), Stamina = BitConverter.ToSingle(b, 56)
            };
            if (!float.IsFinite(s.Axis) || !float.IsFinite(s.AimX) || !float.IsFinite(s.AimY)
                || !float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.Z) || !float.IsFinite(s.Health) || !float.IsFinite(s.Stamina)) throw new InvalidDataException("bad number");
            s.Axis = Math.Clamp(s.Axis, -1f, 1f);
            return s;
        }
    }

    /// <summary>One zombie as the host sees it. Held and Edges work like <see cref="PlayerState"/>.</summary>
    public struct NpcState
    {
        public uint Id, Held, Edges;
        public float Axis, AimX, AimY, X, Y, Z, Health;

        public const int Size = 40;

        /// <summary>False when the other PC can go on with what it already knows.</summary>
        public bool Differs(in NpcState o) => Held != o.Held || Math.Abs(Axis - o.Axis) > 0.01f || Health != o.Health
            || Math.Abs(X - o.X) + Math.Abs(Y - o.Y) + Math.Abs(Z - o.Z) > 0.01f || Math.Abs(AimX - o.AimX) + Math.Abs(AimY - o.AimY) > 0.01f;

        public byte[] ToBytes()
        {
            var b = new byte[Size];
            BitConverter.TryWriteBytes(b.AsSpan(0), Id);
            BitConverter.TryWriteBytes(b.AsSpan(4), Held);
            BitConverter.TryWriteBytes(b.AsSpan(8), Edges);
            float[] f = { Axis, AimX, AimY, X, Y, Z, Health };
            for (int i = 0; i < f.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(12 + i * 4), f[i]);
            return b;
        }

        public static NpcState FromBytes(byte[] b, int at)
        {
            float F(int i)
            {
                float f = BitConverter.ToSingle(b, at + 12 + i * 4);
                return float.IsFinite(f) ? f : throw new InvalidDataException("bad number");
            }
            return new NpcState
            {
                Id = BitConverter.ToUInt32(b, at), Held = BitConverter.ToUInt32(b, at + 4), Edges = BitConverter.ToUInt32(b, at + 8),
                Axis = Math.Clamp(F(0), -1f, 1f), AimX = F(1), AimY = F(2), X = F(3), Y = F(4), Z = F(5), Health = F(6)
            };
        }
    }

    public static class Hello
    {
        public const int Version = 40;
        const uint Magic = 0x4F435449; // "ITCO"

        public static byte[] Make(string build)
        {
            var text = Encoding.UTF8.GetBytes(build);
            var b = new byte[8 + text.Length];
            BitConverter.TryWriteBytes(b.AsSpan(0), Magic);
            BitConverter.TryWriteBytes(b.AsSpan(4), Version);
            text.CopyTo(b, 8);
            return b;
        }

        /// <summary>Returns null when the guest matches, otherwise the reason to show.</summary>
        public static string Check(byte[] b, string build)
        {
            if (b.Length < 8 || b.Length > 300 || BitConverter.ToUInt32(b, 0) != Magic) return "This is not the co-op mod.";
            if (BitConverter.ToInt32(b, 4) != Version) return "The two PCs have different versions of the co-op mod.";
            if (Encoding.UTF8.GetString(b, 8, b.Length - 8) != build) return "The two PCs have different versions of the game.";
            return null;
        }
    }

    /// <summary>Puts a world back together and checks it arrived whole.</summary>
    public sealed class WorldReceiver
    {
        public const int MaxSize = 32 * 1024 * 1024;
        public const int PartSize = 64 * 1024;
        public int WorldId { get; private set; }
        public byte[] SurvivorId { get; private set; }
        byte[] data, hash;
        int got;

        public static byte[] Begin(int worldId, byte[] survivorId, byte[] world)
        {
            if (survivorId.Length != 16) throw new ArgumentException("survivor id");
            var b = new byte[56];
            BitConverter.TryWriteBytes(b.AsSpan(0), worldId);
            BitConverter.TryWriteBytes(b.AsSpan(4), world.Length);
            survivorId.CopyTo(b, 8);
            using (var sha = System.Security.Cryptography.SHA256.Create()) sha.ComputeHash(world).CopyTo(b, 24);
            return b;
        }

        public void Start(byte[] b)
        {
            if (b.Length != 56) throw new InvalidDataException("bad world header");
            int size = BitConverter.ToInt32(b, 4);
            if (size <= 0 || size > MaxSize) throw new InvalidDataException("bad world size");
            WorldId = BitConverter.ToInt32(b, 0);
            SurvivorId = b[8..24];
            hash = b[24..56];
            data = new byte[size];
            got = 0;
        }

        /// <summary>Returns the finished world, or null while parts are missing.</summary>
        public byte[] Add(byte[] part)
        {
            if (data == null || part.Length == 0 || part.Length > data.Length - got) throw new InvalidDataException("unexpected world part");
            part.CopyTo(data, got);
            got += part.Length;
            if (got < data.Length) return null;
            var done = data;
            data = null;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                if (!sha.ComputeHash(done).AsSpan().SequenceEqual(hash)) throw new InvalidDataException("world arrived damaged");
            return done;
        }
    }
}
