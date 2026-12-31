using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Ddo.NetL2.SelfTest
{
    internal static class Wait
    {
        /// <summary>Polls until the condition holds or the time is up. Returns the condition's last value.</summary>
        public static bool Until(Func<bool> condition, int timeoutMs)
        {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                if (condition()) return true;
                if (watch.ElapsedMilliseconds >= timeoutMs) return condition();
                Thread.Sleep(1);
            }
        }
    }

    /// <summary>An in-memory Dolphin port: the test plays the game by calling GameSends.</summary>
    internal sealed class FakePort : IDolphinPort
    {
        private readonly object gate = new object();
        private bool attached;
        private bool running;
        private long deliveredCount;

        /// <summary>Frames given to the "game", newest last. Only filled while KeepDelivered is true.</summary>
        public readonly List<byte[]> Delivered = new List<byte[]>();
        public readonly List<string> OsdTexts = new List<string>();
        public bool KeepDelivered = true;
        /// <summary>Called for every delivered frame, on the delivering thread.</summary>
        public Action<byte[]> OnDeliver;

        public event FrameHandler FrameFromGame;
        public event Action ClientAttached;
        public event Action<string> ClientLost;

        public long DeliveredCount { get { lock (gate) { return deliveredCount; } } }

        public void AttachGame()
        {
            lock (gate) { attached = true; }
            Action h = ClientAttached;
            if (h != null) h();
        }

        public void LoseGame(string why)
        {
            lock (gate) { attached = false; }
            Action<string> h = ClientLost;
            if (h != null) h(why);
        }

        /// <summary>Attached without telling anyone (an event the switch missed).</summary>
        public void AttachSilently()
        {
            lock (gate) { attached = true; }
        }

        public void DetachSilently()
        {
            lock (gate) { attached = false; }
        }

        public void GameSends(byte[] frame)
        {
            FrameHandler h = FrameFromGame;
            if (h != null) h(frame);
        }

        public byte[] LastDelivered
        {
            get
            {
                lock (gate)
                {
                    return Delivered.Count == 0 ? null : Delivered[Delivered.Count - 1];
                }
            }
        }

        public void ClearDelivered()
        {
            lock (gate) { Delivered.Clear(); }
        }

        public void Start() { running = true; }
        public void Stop() { running = false; }
        public bool IsRunning { get { return running; } }
        public IPEndPoint LocalEndPoint { get { return new IPEndPoint(IPAddress.Loopback, 0); } }
        public bool IsClientAttached { get { lock (gate) { return attached; } } }
        public byte[] LearnedMac { get { return null; } }

        public bool Deliver(byte[] frame)
        {
            lock (gate)
            {
                if (!attached || frame == null) return false;
                deliveredCount++;
                if (KeepDelivered) Delivered.Add(frame);
            }
            Action<byte[]> h = OnDeliver;
            if (h != null) h(frame);
            return true;
        }

        public bool Osd(string text)
        {
            lock (gate)
            {
                if (!attached) return false;
                OsdTexts.Add(text);
            }
            return true;
        }

        public DolphinPortStats GetStats() { return new DolphinPortStats(); }
        public void Tick() { }
        public void Dispose() { }
    }

    /// <summary>Records what a switch asked the overlay to send.</summary>
    internal sealed class RecordingCarrier : IFrameCarrier
    {
        public sealed class Sent
        {
            public int Mask;
            public byte[] Frame;
            public bool Duplicate;
        }

        public readonly List<Sent> Sends = new List<Sent>();
        public bool Throw;

        public event PeerFrameHandler FrameReceived;

        public void SendFrame(int targetMask, byte[] frame, bool duplicate)
        {
            if (Throw) throw new InvalidOperationException("carrier down");
            Sent s = new Sent();
            s.Mask = targetMask;
            s.Frame = frame;
            s.Duplicate = duplicate;
            lock (Sends) { Sends.Add(s); }
        }

        public void PeerSends(int fromSlot, byte[] frame)
        {
            PeerFrameHandler h = FrameReceived;
            if (h != null) h(fromSlot, frame);
        }

        public Sent Last
        {
            get { lock (Sends) { return Sends.Count == 0 ? null : Sends[Sends.Count - 1]; } }
        }

        public int Count { get { lock (Sends) { return Sends.Count; } } }
    }

    /// <summary>
    /// A scripted stand-in for Dolphin's XLink Kai adapter over a real loopback UDP socket. It
    /// says what Dolphin says ("connect;", "e;e;" + frame, the 10-byte keepalive echo,
    /// "disconnect;") and records everything it is sent.
    /// </summary>
    internal sealed class FakeDolphin : IDisposable
    {
        private readonly object gate = new object();
        private readonly Socket socket;
        private readonly Thread thread;
        private readonly IPEndPoint engine;
        private volatile bool running = true;
        private readonly List<byte[]> frames = new List<byte[]>();
        private readonly List<string> texts = new List<string>();
        private long framesReceived;
        private long datagramsReceived;
        private bool sawDisconnected;

        public bool EchoKeepalive = true;
        public bool KeepFrames = true;
        /// <summary>Called on the receive thread for every frame.</summary>
        public Action<byte[]> OnFrame;

        public FakeDolphin(IPEndPoint engineEndPoint)
        {
            engine = engineEndPoint;
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { socket.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
            socket.ReceiveBufferSize = 1024 * 1024;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Start();
        }

        public IPEndPoint LocalEndPoint { get { return (IPEndPoint)socket.LocalEndPoint; } }
        public long FramesReceived { get { lock (gate) { return framesReceived; } } }
        public long DatagramsReceived { get { lock (gate) { return datagramsReceived; } } }
        /// <summary>True if anything beginning "disconnected" ever arrived. Must stay false.</summary>
        public bool SawDisconnected { get { lock (gate) { return sawDisconnected; } } }

        public void Connect(string macText)
        {
            SendText("connect;dolphin" + macText + ";dolphin;" + new string('0', 42));
        }

        public void Disconnect(string macText)
        {
            SendText("disconnect;dolphin" + macText + ";" + new string('0', 43));
        }

        public void SendText(string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            socket.SendTo(b, engine);
        }

        public void SendBytes(byte[] datagram)
        {
            socket.SendTo(datagram, engine);
        }

        public void SendFrame(byte[] frame)
        {
            byte[] d = new byte[4 + frame.Length];
            d[0] = (byte)'e'; d[1] = (byte)';'; d[2] = (byte)'e'; d[3] = (byte)';';
            Buffer.BlockCopy(frame, 0, d, 4, frame.Length);
            socket.SendTo(d, engine);
        }

        public int CountTexts(string prefix)
        {
            int n = 0;
            lock (gate)
            {
                for (int i = 0; i < texts.Count; i++)
                {
                    if (texts[i].StartsWith(prefix, StringComparison.Ordinal)) n++;
                }
            }
            return n;
        }

        public string LastText(string prefix)
        {
            lock (gate)
            {
                for (int i = texts.Count - 1; i >= 0; i--)
                {
                    if (texts[i].StartsWith(prefix, StringComparison.Ordinal)) return texts[i];
                }
            }
            return null;
        }

        /// <summary>Waits for a frame the predicate accepts, removes it from the list and returns it. Null on timeout.</summary>
        public byte[] WaitFrame(Func<byte[], bool> match, int timeoutMs)
        {
            byte[] found = null;
            Wait.Until(delegate
            {
                lock (gate)
                {
                    for (int i = 0; i < frames.Count; i++)
                    {
                        if (match(frames[i]))
                        {
                            found = frames[i];
                            frames.RemoveAt(i);
                            return true;
                        }
                    }
                }
                return false;
            }, timeoutMs);
            return found;
        }

        public bool WaitText(string prefix, int count, int timeoutMs)
        {
            return Wait.Until(delegate { return CountTexts(prefix) >= count; }, timeoutMs);
        }

        private void Loop()
        {
            byte[] buffer = new byte[65536];
            while (running)
            {
                int n;
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                try
                {
                    n = socket.ReceiveFrom(buffer, ref from);
                }
                catch (Exception)
                {
                    if (!running) return;
                    continue;
                }
                bool isFrame = n >= 4 && buffer[2] == (byte)'e' && buffer[3] == (byte)';';
                byte[] frame = null;
                lock (gate)
                {
                    datagramsReceived++;
                    if (isFrame)
                    {
                        framesReceived++;
                        frame = new byte[n - 4];
                        Buffer.BlockCopy(buffer, 4, frame, 0, n - 4);
                        if (KeepFrames) frames.Add(frame);
                    }
                    else
                    {
                        string text = Encoding.ASCII.GetString(buffer, 0, n);
                        texts.Add(text);
                        if (text.StartsWith("disconnected", StringComparison.Ordinal)) sawDisconnected = true;
                    }
                }
                if (frame != null)
                {
                    Action<byte[]> h = OnFrame;
                    if (h != null) h(frame);
                }
                else if (EchoKeepalive && n >= 9 && Encoding.ASCII.GetString(buffer, 0, 9) == "keepalive")
                {
                    // Dolphin answers with the first 10 bytes of what it received.
                    try { socket.SendTo(buffer, 0, Math.Min(n, 10), SocketFlags.None, engine); } catch (Exception) { }
                }
            }
        }

        public void Dispose()
        {
            running = false;
            try { socket.Close(); } catch (Exception) { }
            try { thread.Join(1000); } catch (Exception) { }
        }
    }
}
