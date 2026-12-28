using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace ITDCoop.Net
{
    /// <summary>One connection to the other player, over TCP or over Steam. The game thread calls Send and TryReceive; reading and writing run on their own threads.</summary>
    public sealed class TcpLink : IDisposable
    {
        const int MaxMessage = 4 * 1024 * 1024;
        const int MaxWaiting = 4096;

        readonly Stream stream;
        readonly Action hangUp;
        readonly BlockingCollection<(Msg, byte[])> outbox = new BlockingCollection<(Msg, byte[])>(MaxWaiting);
        readonly ConcurrentQueue<(Msg, byte[])> inbox = new ConcurrentQueue<(Msg, byte[])>();
        int closed;

        public string Peer { get; }
        public string CloseReason { get; private set; }
        public bool HasMail => !inbox.IsEmpty;
        public bool Open => Volatile.Read(ref closed) == 0;

        public TcpLink(TcpClient c) : this(Prepare(c), c.Client.RemoteEndPoint.ToString(), c.Close) { }

        static Stream Prepare(TcpClient c)
        {
            c.NoDelay = true;
            c.SendTimeout = 10000;
            c.ReceiveTimeout = 15000; // both sides ping every second
            return c.GetStream();
        }

        /// <summary>The stream has to give up by itself when nothing arrives for a while.</summary>
        public TcpLink(Stream s, string peer, Action close)
        {
            (stream, Peer, hangUp) = (s, peer, close);
            new Thread(ReadLoop) { IsBackground = true, Name = "ITDCoop read" }.Start();
            new Thread(WriteLoop) { IsBackground = true, Name = "ITDCoop write" }.Start();
        }

        public static async Task<TcpClient> Connect(string host, int port, int timeoutMs)
        {
            var c = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                var t = c.ConnectAsync(host, port);
                if (await Task.WhenAny(t, Task.Delay(timeoutMs)) != t)
                {
                    _ = t.ContinueWith(x => x.Exception);
                    throw new TimeoutException("no answer");
                }
                await t;
                return c;
            }
            catch { c.Dispose(); throw; }
        }

        public void Send(Msg type, byte[] payload)
        {
            if (!Open) return;
            try { if (!outbox.TryAdd((type, payload))) Close("The connection is too slow."); }
            catch (InvalidOperationException) { }
        }

        /// <summary>Messages that arrived before a disconnect are still delivered.</summary>
        public bool TryReceive(out Msg type, out byte[] payload)
        {
            bool ok = inbox.TryDequeue(out var m);
            (type, payload) = m;
            return ok;
        }

        /// <summary>Looks for a message that has arrived but was not read yet, and leaves it there.</summary>
        public byte[] Waiting(Msg type, Predicate<byte[]> ok)
        {
            foreach (var (t, b) in inbox) if (t == type && ok(b)) return b;
            return null;
        }

        void ReadLoop()
        {
            var head = new byte[5];
            try
            {
                while (Open)
                {
                    Fill(head);
                    int size = BitConverter.ToInt32(head, 0);
                    if (size < 0 || size > MaxMessage) throw new InvalidDataException("bad message size");
                    var body = new byte[size];
                    Fill(body);
                    if (head[4] == 0) continue; // ping
                    if (inbox.Count > MaxWaiting) throw new InvalidDataException("too many messages");
                    inbox.Enqueue(((Msg)head[4], body));
                }
            }
            catch (Exception e) { Close(Explain(e)); }
        }

        void Fill(byte[] b)
        {
            for (int n = 0; n < b.Length;)
            {
                int r = stream.Read(b, n, b.Length - n);
                if (r == 0) throw new EndOfStreamException();
                n += r;
            }
        }

        void WriteLoop()
        {
            try
            {
                while (Open || outbox.Count > 0)
                {
                    if (!outbox.TryTake(out var m, 1000))
                    {
                        if (outbox.IsCompleted) break;
                        m = (0, Array.Empty<byte>());
                    }
                    var b = new byte[5 + m.Item2.Length];
                    BitConverter.TryWriteBytes(b, m.Item2.Length);
                    b[4] = (byte)m.Item1;
                    m.Item2.CopyTo(b, 5);
                    stream.Write(b, 0, b.Length);
                    if (m.Item1 == Msg.Bye || m.Item1 == Msg.Reject) { Close("Disconnected."); break; }
                }
            }
            catch (Exception e) { Close(Explain(e)); }
        }

        static string Explain(Exception e)
        {
            if (e is LostException) return e.Message;
            if (e is EndOfStreamException) return "The other player disconnected.";
            if (e is IOException { InnerException: SocketException { SocketErrorCode: SocketError.TimedOut } }) return "The other player stopped responding.";
            return "Connection lost: " + e.Message;
        }

        void Close(string reason)
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            CloseReason = reason;
            outbox.CompleteAdding();
            hangUp();
        }

        public void Dispose() => Close("Disconnected.");
    }

    /// <summary>Waits for one player on the home network. Addresses from the internet are refused.</summary>
    public sealed class TcpHost : IDisposable
    {
        readonly TcpListener listener;
        readonly ConcurrentQueue<TcpClient> waiting = new ConcurrentQueue<TcpClient>();
        volatile bool stopped;

        public TcpHost(int port)
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(4);
            new Thread(Loop) { IsBackground = true, Name = "ITDCoop listen" }.Start();
        }

        void Loop()
        {
            while (!stopped)
            {
                try
                {
                    var c = listener.AcceptTcpClient();
                    if (waiting.Count < 4 && IsPrivate(((IPEndPoint)c.Client.RemoteEndPoint).Address)) waiting.Enqueue(c);
                    else c.Close();
                }
                catch (Exception) { if (!stopped) Thread.Sleep(200); }
            }
        }

        public bool TryAccept(out TcpClient c) => waiting.TryDequeue(out c);

        /// <summary>Home network ranges, this PC, and Tailscale (100.64.0.0/10).</summary>
        public static bool IsPrivate(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (IPAddress.IsLoopback(a)) return true;
            if (a.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] >= 64 && b[1] < 128);
        }

        public void Dispose()
        {
            stopped = true;
            listener.Stop();
            while (waiting.TryDequeue(out var c)) c.Close();
        }
    }
}
