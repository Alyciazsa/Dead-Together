using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace ITDCoop.Net
{
    /// <summary>How SteamStream reaches Steam. The tests put a stand-in here.</summary>
    public interface ISteamMail
    {
        /// <summary>Steam's result: 1 = fine, 25 = too much is waiting, try again.</summary>
        int Send(ulong to, byte[] data, int size, bool first);
        bool TryReceive(ulong from, out byte[] data);
        void Close(ulong peer);
    }

    /// <summary>The connection is gone, and the text says why in plain words.</summary>
    public sealed class LostException : IOException { public LostException(string why) : base(why) { } }

    /// <summary>
    /// A two-way stream over Steam's messages, for a player who is not in the same home network. Steam keeps the pieces complete and in order.
    /// Every piece starts with a number the joining player made up and a mark on the very first one, so leftovers of an earlier
    /// connection are not mixed in.
    /// </summary>
    public sealed class SteamStream : Stream
    {
        const int Piece = 60 * 1024, Head = 5;
        const int Silence = 15000, Patience = 15000;
        static readonly Dictionary<ulong, int> newest = new Dictionary<ulong, int>();
        static int count;

        readonly ISteamMail mail;
        readonly ulong peer;
        readonly int number;
        readonly bool joining;
        int id;
        bool first = true;
        byte[] rest;
        int at;
        volatile string broken;
        volatile bool closed;

        /// <summary>id 0: the other player starts, their number is taken over.</summary>
        public SteamStream(ISteamMail mail, ulong peer, int id)
        {
            this.mail = mail; this.peer = peer; this.id = id; joining = id != 0;
            lock (newest) newest[peer] = number = ++count;
        }

        /// <summary>Steam said that the connection failed.</summary>
        public void Break(string why) => broken = why;

        public override int Read(byte[] buffer, int offset, int size)
        {
            long quiet = Environment.TickCount64;
            while (rest == null)
            {
                if (closed) return 0;
                if (broken != null) throw new LostException(broken);
                if (mail.TryReceive(peer, out var data))
                {
                    if (data.Length <= Head) continue;
                    int from = BitConverter.ToInt32(data, 0);
                    if (Volatile.Read(ref id) == 0 && data[4] == 1) Volatile.Write(ref id, from);
                    if (from != id) continue;
                    rest = data; at = Head;
                }
                else if (Environment.TickCount64 - quiet > Silence) throw new IOException("quiet", new SocketException((int)SocketError.TimedOut));
                else Thread.Sleep(3);
            }
            int n = Math.Min(size, rest.Length - at);
            Buffer.BlockCopy(rest, at, buffer, offset, n);
            at += n;
            if (at == rest.Length) rest = null;
            return n;
        }

        public override void Write(byte[] buffer, int offset, int size)
        {
            if (Volatile.Read(ref id) == 0) return; // only pings come before the other player said hello
            var b = new byte[Head + Math.Min(size, Piece)];
            BitConverter.TryWriteBytes(b, id);
            b[4] = first && joining ? (byte)1 : (byte)0;
            while (size > 0)
            {
                int n = Math.Min(size, Piece);
                Buffer.BlockCopy(buffer, offset, b, Head, n);
                long since = Environment.TickCount64;
                for (int r; (r = mail.Send(peer, b, Head + n, first)) != 1;)
                {
                    if (closed) return;
                    if (broken != null) throw new LostException(broken);
                    if (r != 25) throw new LostException($"Steam could not reach the other player (result {r}).");
                    if (Environment.TickCount64 - since > Patience) throw new LostException("The connection is too slow.");
                    Thread.Sleep(10);
                }
                first = false; b[4] = 0;
                offset += n; size -= n;
            }
        }

        /// <summary>The goodbye may still be on its way, so Steam hangs up a little later, unless the same player is back by then.</summary>
        public override void Close()
        {
            if (closed) return;
            closed = true;
            Task.Delay(3000).ContinueWith(_ =>
            {
                lock (newest)
                {
                    if (newest[peer] != number) return;
                    mail.Close(peer);
                }
            });
        }

        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
