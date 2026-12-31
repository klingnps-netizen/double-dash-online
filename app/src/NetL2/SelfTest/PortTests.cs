using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// The Dolphin port over real loopback UDP sockets, driven by a scripted fake Dolphin.
    /// Every port here listens on an OS-chosen port (never 34523), so these tests can run while
    /// the real app, the real XLink Kai, or another builder's tests are using the machine.
    /// </summary>
    internal static class PortTests
    {
        private const int WaitMs = 3000;

        public static void Register(TestRunner r)
        {
            r.Add("port.connect_frames_osd_disconnect", ConnectFramesOsdDisconnect);
            r.Add("port.keepalive_and_15s_silence", KeepaliveAndSilence);
            r.Add("port.picks_up_a_running_game", PicksUpARunningGame);
            r.Add("port.loopback_only", LoopbackOnly);
            r.Add("port.busy_stop_restart", BusyStopRestart);
            r.Add("port.malformed_datagrams", MalformedDatagrams);
            r.Add("port.osd_text_and_ids", OsdTextAndIds);
            r.Add("port.handler_that_throws", HandlerThatThrows);
        }

        /// <summary>A started port with its event recorder.</summary>
        internal sealed class Bench : IDisposable
        {
            public readonly FakeClock Clock = new FakeClock(100000);
            public readonly MemoryLog Log = new MemoryLog();
            public readonly DolphinPort Port;
            private readonly object gate = new object();
            private readonly List<byte[]> frames = new List<byte[]>();
            private readonly List<string> lost = new List<string>();
            private int attached;

            public Bench(string bindAddress)
            {
                DolphinPortOptions o = new DolphinPortOptions();
                o.BindAddress = bindAddress;
                o.Port = 0;
                Port = (DolphinPort)L2Factory.CreateDolphinPort(o, Clock, Log);
                Port.FrameFromGame += delegate(byte[] f) { lock (gate) { frames.Add(f); } };
                Port.ClientAttached += delegate { lock (gate) { attached++; } };
                Port.ClientLost += delegate(string why) { lock (gate) { lost.Add(why); } };
                Port.Start();
            }

            public int Attached { get { lock (gate) { return attached; } } }
            public int FrameCount { get { lock (gate) { return frames.Count; } } }
            public int LostCount { get { lock (gate) { return lost.Count; } } }
            public string LastLost { get { lock (gate) { return lost.Count == 0 ? null : lost[lost.Count - 1]; } } }
            public byte[] Frame(int i) { lock (gate) { return frames[i]; } }

            public bool WaitFrames(int n) { return Wait.Until(delegate { return FrameCount >= n; }, WaitMs); }
            public bool WaitAttached(int n) { return Wait.Until(delegate { return Attached >= n; }, WaitMs); }
            public bool WaitLost(int n) { return Wait.Until(delegate { return LostCount >= n; }, WaitMs); }
            public bool WaitHeardNow()
            {
                return Wait.Until(delegate { return Port.GetStats().LastHeardMs == Clock.NowMs; }, WaitMs);
            }

            public void Dispose()
            {
                Port.Dispose();
            }
        }

        private static void ConnectFramesOsdDisconnect()
        {
            using (Bench bench = new Bench("127.0.0.1"))
            using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
            {
                Check.True(bench.Port.IsRunning, "running");
                Check.True(IPAddress.IsLoopback(bench.Port.LocalEndPoint.Address), "listening on loopback");
                Check.True(bench.Port.LocalEndPoint.Port != 0, "has a port");
                Check.False(bench.Port.IsClientAttached, "nobody attached yet");
                Check.IsNull(bench.Port.LearnedMac, "no address learned yet");
                Check.False(bench.Port.Deliver(Frames.GameData(1, 0, 20, 1)), "Deliver with no game is false");
                Check.False(bench.Port.Osd("hello"), "Osd with no game is false");
                Check.Equal(-1L, bench.Port.GetStats().LastHeardMs, "never heard");

                // connect; -> connected;
                dolphin.Connect("00:09:bf:77:01:03");
                Check.True(dolphin.WaitText("connected;", 1, WaitMs), "got a reply to connect");
                Check.Equal("connected;dolphin00:09:bf:77:01:03;", dolphin.LastText("connected;"), "the exact reply");
                Check.True(bench.WaitAttached(1), "ClientAttached raised");
                Check.True(bench.Port.IsClientAttached, "attached");
                Check.BytesEqual(Frames.Mac(2), bench.Port.LearnedMac, "address learned from the connect line");
                Check.Equal(bench.Clock.NowMs, bench.Port.GetStats().LastHeardMs, "heard now");

                // From the game, byte for byte.
                byte[] fromGame = Frames.GameData(2, 0, 333, 7);
                dolphin.SendFrame(fromGame);
                Check.True(bench.WaitFrames(1), "FrameFromGame raised");
                Check.BytesEqual(fromGame, bench.Frame(0), "frame from the game, byte for byte");

                // To the game, byte for byte.
                byte[] toGame = Frames.GameData(0, 2, 100, 9);
                Check.True(bench.Port.Deliver(toGame), "Deliver");
                byte[] got = dolphin.WaitFrame(delegate(byte[] f) { return f.Length == toGame.Length; }, WaitMs);
                Check.NotNull(got, "the game received the frame");
                Check.BytesEqual(toGame, got, "frame to the game, byte for byte");

                // Size limits of the link: 2047 bytes passes both ways, 2048 does not.
                byte[] biggest = new byte[Proto.DolphinMaxFrameBytes];
                for (int i = 0; i < biggest.Length; i++) biggest[i] = (byte)(i * 7);
                Check.True(bench.Port.Deliver(biggest), "2047 bytes to the game");
                Check.NotNull(dolphin.WaitFrame(delegate(byte[] f) { return f.Length == 2047; }, WaitMs), "2047 bytes arrived");
                Check.False(bench.Port.Deliver(new byte[Proto.DolphinMaxFrameBytes + 1]), "2048 bytes to the game is refused");
                Check.False(bench.Port.Deliver(null), "null is refused");
                dolphin.SendFrame(biggest);
                Check.True(bench.WaitFrames(2), "2047 bytes from the game");
                Check.BytesEqual(biggest, bench.Frame(1), "2047 bytes, byte for byte");
                dolphin.SendFrame(new byte[Proto.DolphinMaxFrameBytes + 1]);
                Check.True(Wait.Until(delegate { return bench.Port.GetStats().FramesTooBig >= 2; }, WaitMs), "2048 bytes from the game is counted");
                Check.Equal(2, bench.FrameCount, "and not passed on");
                // A datagram bigger than anything Dolphin can send.
                dolphin.SendBytes(new byte[9000]);
                Check.True(Wait.Until(delegate { return bench.Port.GetStats().FramesTooBig + bench.Port.GetStats().UnknownDatagrams >= 3; }, WaitMs), "a 9000-byte datagram is counted");
                Check.Equal(2, bench.FrameCount, "and not passed on");

                // On-screen text.
                Check.True(bench.Port.Osd("Waiting for the others... 2/8"), "Osd");
                Check.True(dolphin.WaitText("message;", 1, WaitMs), "OSD text arrived");
                Check.Equal("message;Waiting for the others... 2/8", dolphin.LastText("message;"), "exact text, no trailing ';'");

                // Chatter Dolphin may send is tolerated.
                dolphin.SendText("setting;chat;true;");
                dolphin.SendText("keepalive;");
                Check.True(Wait.Until(delegate { return bench.Port.GetStats().UnknownDatagrams >= 1; }, WaitMs), "unknown text counted");
                Check.True(bench.Port.IsClientAttached, "still attached");

                DolphinPortStats stats = bench.Port.GetStats();
                Check.Equal(2L, stats.FramesFromGame, "frames from the game");
                Check.Equal(2L, stats.FramesToGame, "frames to the game");
                Check.Equal(0L, stats.DatagramsFromNonLoopback, "nothing from outside");

                // disconnect;
                dolphin.Disconnect("00:09:bf:77:01:03");
                Check.True(bench.WaitLost(1), "ClientLost raised");
                Check.Equal("disconnect", bench.LastLost, "reason");
                Check.False(bench.Port.IsClientAttached, "detached");
                Check.IsNull(bench.Port.LearnedMac, "address forgotten");
                Check.False(bench.Port.Deliver(toGame), "Deliver after disconnect is false");
                Check.False(bench.Port.Osd("x"), "Osd after disconnect is false");

                // A second attachment raises the event again.
                dolphin.Connect("00:09:bf:77:01:03");
                Check.True(bench.WaitAttached(2), "attached again");
                Check.Equal(1, bench.LostCount, "lost once");

                Check.False(dolphin.SawDisconnected, "the port never says 'disconnected'");
                Check.True(bench.Log.Contains("The game connected to the link."), "logged");
                AssertNoAddresses(bench.Log);
            }
        }

        private static void KeepaliveAndSilence()
        {
            using (Bench bench = new Bench("127.0.0.1"))
            using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
            {
                dolphin.Connect("00:09:bf:77:01:01");
                Check.True(bench.WaitAttached(1), "attached");

                // No keepalive before 5 s.
                bench.Clock.Advance(Proto.DolphinKeepaliveMs - 1);
                bench.Port.Tick();
                bench.Clock.Advance(1);
                bench.Port.Tick();
                Check.True(dolphin.WaitText("keepalive;", 1, WaitMs), "keepalive at 5 s");
                Check.Equal("keepalive;", dolphin.LastText("keepalive"), "exact text");
                Check.True(bench.WaitHeardNow(), "the game's echo counts as heard");
                Check.Equal(1, dolphin.CountTexts("keepalive"), "exactly one");

                // A whole minute of an idle game: one keepalive every 5 s, each echoed, never lost.
                for (int i = 0; i < 12; i++)
                {
                    for (int step = 0; step < 5; step++)
                    {
                        bench.Clock.Advance(1000);
                        bench.Port.Tick();
                    }
                    Check.True(dolphin.WaitText("keepalive;", 2 + i, WaitMs), "keepalive " + (2 + i));
                    Check.True(bench.WaitHeardNow(), "echo " + (2 + i));
                }
                Check.Equal(13, dolphin.CountTexts("keepalive"), "13 keepalives in 65 s");
                Check.True(bench.Port.IsClientAttached, "an idle game that echoes stays attached");
                Check.Equal(0, bench.LostCount, "never lost");

                // The game freezes (or was closed without a word): no echo any more.
                dolphin.EchoKeepalive = false;
                long silentSince = bench.Clock.NowMs;
                while (bench.Clock.NowMs - silentSince < Proto.DolphinLostMs - 1)
                {
                    bench.Clock.Advance(1);
                    bench.Port.Tick();
                }
                Check.True(bench.Port.IsClientAttached, "still attached 1 ms before the limit");
                Check.Equal(0, bench.LostCount, "not lost yet");
                bench.Clock.Advance(1);
                bench.Port.Tick();
                Check.Equal(1, bench.LostCount, "lost at 15 s of silence");
                Check.Equal("silent", bench.LastLost, "reason");
                Check.False(bench.Port.IsClientAttached, "detached");
                Check.True(dolphin.WaitText("keepalive;", 15, WaitMs), "two more keepalives went out during the silence");

                // Nothing more is sent to a game that has gone.
                int before = dolphin.CountTexts("keepalive");
                for (int i = 0; i < 30; i++)
                {
                    bench.Clock.Advance(1000);
                    bench.Port.Tick();
                }
                System.Threading.Thread.Sleep(100);
                Check.Equal(before, dolphin.CountTexts("keepalive"), "no keepalives without a game");
                Check.Equal(1, bench.LostCount, "lost is raised once");

                // Frames count as "heard" too: a busy game is never lost even if it echoes nothing.
                dolphin.Connect("00:09:bf:77:01:01");
                Check.True(bench.WaitAttached(2), "attached again");
                for (int i = 0; i < 40; i++)
                {
                    bench.Clock.Advance(1000);
                    dolphin.SendFrame(Frames.GameData(0, 1, 20, i));
                    Check.True(bench.WaitFrames(i + 1), "frame " + i);
                    bench.Port.Tick();
                }
                Check.True(bench.Port.IsClientAttached, "a game that sends frames stays attached");
                Check.False(dolphin.SawDisconnected, "the port never says 'disconnected'");
            }
        }

        private static void PicksUpARunningGame()
        {
            using (Bench bench = new Bench("127.0.0.1"))
            using (FakeDolphin first = new FakeDolphin(bench.Port.LocalEndPoint))
            using (FakeDolphin second = new FakeDolphin(bench.Port.LocalEndPoint))
            {
                // The app was restarted while the game kept running: no "connect;", only frames.
                byte[] frame = Frames.GameData(4, 0, 50, 1);
                first.SendFrame(frame);
                Check.True(bench.WaitFrames(1), "the frame is passed on");
                Check.Equal(1, bench.Attached, "attached from traffic");
                Check.True(bench.Port.IsClientAttached, "attached");
                Check.BytesEqual(Frames.Mac(4), bench.Port.LearnedMac, "address learned from the frame's source");
                Check.True(bench.Log.Contains("picked up from its network traffic"), "logged");
                Check.True(bench.Port.Deliver(Frames.GameData(0, 4, 20, 1)), "frames reach it");
                Check.NotNull(first.WaitFrame(delegate(byte[] f) { return true; }, WaitMs), "arrived");
                first.SendFrame(frame);
                Check.True(bench.WaitFrames(2), "second frame");
                Check.Equal(1, bench.Attached, "attached once, not per frame");

                // A second program cannot push aside a game that is alive.
                second.SendFrame(Frames.GameData(5, 0, 50, 1));
                second.SendText("keepalive;");
                second.Disconnect("00:09:bf:77:01:05");
                second.SendText("message;hello");
                Check.True(Wait.Until(delegate { return bench.Port.GetStats().UnknownDatagrams >= 4; }, WaitMs), "all four counted as unknown");
                Check.Equal(2, bench.FrameCount, "its frame is not passed on");
                Check.Equal(1, bench.Attached, "no new attachment");
                Check.Equal(0, bench.LostCount, "its 'disconnect' does not detach the real game");
                Check.BytesEqual(Frames.Mac(4), bench.Port.LearnedMac, "address unchanged");
                bench.Port.Deliver(Frames.GameData(0, 4, 21, 2));
                Check.NotNull(first.WaitFrame(delegate(byte[] f) { return f.Length == 42 + 21; }, WaitMs), "frames still go to the first game");
                Check.Equal(0L, second.FramesReceived, "and none to the second sender");

                // One millisecond short of 2 s of silence: still refused.
                bench.Clock.Advance(DolphinPort.AdoptAfterSilenceMs - 1);
                long unknown = bench.Port.GetStats().UnknownDatagrams;
                second.SendFrame(Frames.GameData(5, 0, 50, 2));
                Check.True(Wait.Until(delegate { return bench.Port.GetStats().UnknownDatagrams == unknown + 1; }, WaitMs), "refused at 1999 ms");

                // The first game has been silent for 2 s (Dolphin restarted on a new port): the new sender is adopted.
                bench.Clock.Advance(1);
                byte[] fromSecond = Frames.GameData(5, 0, 50, 3);
                second.SendFrame(fromSecond);
                Check.True(bench.WaitFrames(3), "the new sender's frame is passed on");
                Check.BytesEqual(fromSecond, bench.Frame(2), "byte for byte");
                Check.Equal(2, bench.Attached, "a new attachment");
                Check.BytesEqual(Frames.Mac(5), bench.Port.LearnedMac, "new address learned");
                bench.Port.Deliver(Frames.GameData(0, 5, 22, 3));
                Check.NotNull(second.WaitFrame(delegate(byte[] f) { return f.Length == 42 + 22; }, WaitMs), "frames now go to the new sender");

                // A "connect;" is always honoured at once (a Dolphin that was restarted says it first).
                first.Connect("00:09:bf:77:01:05");
                Check.True(first.WaitText("connected;", 1, WaitMs), "connect is answered");
                Check.True(bench.WaitAttached(3), "attached again");
                Check.False(first.SawDisconnected || second.SawDisconnected, "the port never says 'disconnected'");
            }
        }

        private static void LoopbackOnly()
        {
            // 1. It will not listen anywhere but on this PC.
            string[] bad = { "0.0.0.0", "192.168.1.10", "10.77.1.1", "::1", "::", "localhost", "", "not an address" };
            for (int i = 0; i < bad.Length; i++)
            {
                DolphinPortOptions o = new DolphinPortOptions();
                o.BindAddress = bad[i];
                o.Port = 0;
                IDolphinPort port = L2Factory.CreateDolphinPort(o, new FakeClock(), new MemoryLog());
                Check.Throws<ArgumentException>(delegate { port.Start(); }, "bind address '" + bad[i] + "' is refused");
                Check.False(port.IsRunning, "not running after a refused start");
                Check.IsNull(port.LocalEndPoint, "no endpoint after a refused start");
                port.Dispose();
            }
            DolphinPortOptions badPort = new DolphinPortOptions();
            badPort.Port = 70000;
            IDolphinPort p2 = L2Factory.CreateDolphinPort(badPort, new FakeClock(), new MemoryLog());
            Check.Throws<ArgumentException>(delegate { p2.Start(); }, "port 70000 is refused");
            Check.Throws<ArgumentException>(delegate
            {
                DolphinPortOptions h = new DolphinPortOptions();
                h.BindAddress = "0.0.0.0";
                h.Port = 0;
                L2Factory.CreateDolphinHub(h, new FakeClock(), new MemoryLog()).Start();
            }, "the hub refuses it too");

            // The defaults are the contract's.
            DolphinPortOptions defaults = new DolphinPortOptions();
            Check.Equal("127.0.0.1", defaults.BindAddress, "default address");
            Check.Equal(34523, defaults.Port, "default port");

            // 2. A datagram that claims to come from another machine is counted and ignored,
            //    whatever it says. (Injected: nothing here touches a real network.)
            using (Bench bench = new Bench("127.0.0.1"))
            {
                IPEndPoint outside = new IPEndPoint(IPAddress.Parse("192.168.1.77"), 40000);
                IPEndPoint outside2 = new IPEndPoint(IPAddress.Parse("10.77.1.2"), 34523);
                byte[] connect = Encoding.ASCII.GetBytes("connect;dolphin00:09:bf:77:01:01;dolphin;" + new string('0', 42));
                byte[] frame = Encoding.ASCII.GetBytes("e;e;0123456789012345678901234567890123456789");
                bench.Port.HandleDatagram(connect, connect.Length, outside);
                bench.Port.HandleDatagram(frame, frame.Length, outside);
                bench.Port.HandleDatagram(frame, frame.Length, outside2);
                bench.Port.HandleDatagram(frame, frame.Length, null);
                Check.Equal(4L, bench.Port.GetStats().DatagramsFromNonLoopback, "counted");
                Check.False(bench.Port.IsClientAttached, "not attached");
                Check.Equal(0, bench.FrameCount, "no frame passed on");
                Check.Equal(0, bench.Attached, "no event");
                Check.Equal(-1L, bench.Port.GetStats().LastHeardMs, "does not count as heard");

                // The same bytes from this PC are accepted.
                using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
                {
                    bench.Port.HandleDatagram(connect, connect.Length, dolphin.LocalEndPoint);
                    Check.True(bench.Port.IsClientAttached, "attached from loopback");
                    Check.True(dolphin.WaitText("connected;", 1, WaitMs), "answered");
                    // And an outsider cannot detach it or take it over.
                    byte[] bye = Encoding.ASCII.GetBytes("disconnect;dolphin00:09:bf:77:01:01;" + new string('0', 43));
                    bench.Port.HandleDatagram(bye, bye.Length, outside);
                    bench.Clock.Advance(5000);
                    bench.Port.HandleDatagram(connect, connect.Length, outside);
                    Check.True(bench.Port.IsClientAttached, "still attached");
                    Check.True(bench.Port.ClientEndPoint.Equals(dolphin.LocalEndPoint), "still the same game");
                }
                AssertNoAddresses(bench.Log);
            }
        }

        private static void BusyStopRestart()
        {
            using (Bench bench = new Bench("127.0.0.1"))
            {
                int port = bench.Port.LocalEndPoint.Port;

                // Somebody else (the real XLink Kai, a second copy of the app) already has the port.
                DolphinPortOptions same = new DolphinPortOptions();
                same.BindAddress = "127.0.0.1";
                same.Port = port;
                MemoryLog log = new MemoryLog();
                IDolphinPort second = L2Factory.CreateDolphinPort(same, new FakeClock(), log);
                PortBusyException busy = null;
                try
                {
                    second.Start();
                }
                catch (PortBusyException e)
                {
                    busy = e;
                }
                Check.NotNull(busy, "PortBusyException when the port is taken");
                Check.False(busy.Message.Contains("127.") || busy.Message.Contains(port.ToString()), "no address or port in the message");
                Check.False(second.IsRunning, "not running");
                DolphinHub hub = L2Factory.CreateDolphinHub(same, new FakeClock(), log);
                Check.Throws<PortBusyException>(delegate { hub.Start(); }, "the hub reports it the same way");
                Check.False(hub.IsRunning, "hub not running");

                // Start() twice is harmless.
                bench.Port.Start();
                Check.Equal(port, bench.Port.LocalEndPoint.Port, "same socket");

                using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
                {
                    dolphin.Connect("00:09:bf:77:01:01");
                    Check.True(bench.WaitAttached(1), "attached");

                    // Stop: no "disconnected" goes out, the game is simply forgotten.
                    bench.Port.Stop();
                    Check.False(bench.Port.IsRunning, "stopped");
                    Check.False(bench.Port.IsClientAttached, "no client after Stop");
                    Check.False(bench.Port.Deliver(Frames.GameData(1, 0, 20, 1)), "Deliver after Stop is false");
                    Check.False(bench.Port.Osd("x"), "Osd after Stop is false");
                    bench.Port.Tick();
                    bench.Port.Stop();
                    System.Threading.Thread.Sleep(50);
                    Check.False(dolphin.SawDisconnected, "Stop sends no 'disconnected'");
                    Check.Equal(0, bench.LostCount, "Stop raises no ClientLost");
                }

                // Once the port is free the second one can take it, and a game can attach to it.
                second.Start();
                Check.True(second.IsRunning, "started after the port became free");
                Check.Equal(port, second.LocalEndPoint.Port, "on the same port");
                using (FakeDolphin dolphin = new FakeDolphin(second.LocalEndPoint))
                {
                    dolphin.Connect("00:09:bf:77:01:02");
                    Check.True(dolphin.WaitText("connected;", 1, WaitMs), "answered");
                    Check.True(Wait.Until(delegate { return second.IsClientAttached; }, WaitMs), "attached");
                }
                second.Dispose();
                second.Dispose();

                // The first one can start again as well.
                bench.Port.Start();
                Check.True(bench.Port.IsRunning, "restarted");
                using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
                {
                    dolphin.Connect("00:09:bf:77:01:01");
                    Check.True(bench.WaitAttached(2), "attached after a restart");
                    byte[] f = Frames.GameData(0, 1, 30, 1);
                    dolphin.SendFrame(f);
                    Check.True(bench.WaitFrames(1), "frames flow after a restart");
                }
            }
        }

        private static void MalformedDatagrams()
        {
            using (Bench bench = new Bench("127.0.0.1"))
            using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
            {
                IPEndPoint from = dolphin.LocalEndPoint;
                string[] junk = {
                    "", ";", "connect", "connect;", "connect;;", "connect;;dolphin;", "connect; ;x;",
                    "connect;" + new string('a', 65) + ";dolphin;", "connect;\u0001\u0002;", "connected;dolphinx;",
                    "disconnect;", "disconnected;x;", "keepalive", "keepalive;", "message;hi", "e;", "e;e", "E;E;xxxxxxxxxxxxxxxx",
                    "setting;chat;true;", "info;", "\0\0\0\0", "connect\0;dolphin;" };
                for (int i = 0; i < junk.Length; i++)
                {
                    byte[] b = Encoding.GetEncoding(28591).GetBytes(junk[i]);
                    bench.Port.HandleDatagram(b, b.Length, from);
                }
                Check.False(bench.Port.IsClientAttached, "none of that attaches a game");
                Check.Equal(0, bench.FrameCount, "none of that is a frame");
                Check.Equal((long)junk.Length, bench.Port.GetStats().UnknownDatagrams, "each one counted");
                System.Threading.Thread.Sleep(50);
                Check.Equal(0L, dolphin.DatagramsReceived, "nothing was answered");

                // Bad arguments from a caller.
                bench.Port.HandleDatagram(null, 0, from);
                bench.Port.HandleDatagram(new byte[4], -1, from);
                bench.Port.HandleDatagram(new byte[4], 5, from);
                Check.Equal((long)junk.Length, bench.Port.GetStats().UnknownDatagrams, "bad arguments are ignored");

                // A connect line with an id that is not an adapter address still attaches (the
                // address is then learned from the first frame).
                byte[] odd = Encoding.ASCII.GetBytes("connect;somethingelse;dolphin;");
                bench.Port.HandleDatagram(odd, odd.Length, from);
                Check.True(bench.Port.IsClientAttached, "attached");
                Check.IsNull(bench.Port.LearnedMac, "no address in the id");
                Check.True(dolphin.WaitText("connected;somethingelse;", 1, WaitMs), "the id is echoed");
                dolphin.SendFrame(Frames.GameData(6, 0, 20, 1));
                Check.True(bench.WaitFrames(1), "frame");
                Check.BytesEqual(Frames.Mac(6), bench.Port.LearnedMac, "address learned from the frame");

                // Frames shorter than an Ethernet header are still passed on (the switch counts them).
                dolphin.SendBytes(Encoding.ASCII.GetBytes("e;e;"));
                dolphin.SendBytes(Encoding.ASCII.GetBytes("e;e;abc"));
                Check.True(bench.WaitFrames(3), "short frames passed on");
                Check.Equal(0, bench.Frame(1).Length, "empty frame");
                Check.Equal(3, bench.Frame(2).Length, "3-byte frame");
                Check.BytesEqual(Frames.Mac(6), bench.Port.LearnedMac, "address unchanged by short frames");

                // Before Start and after Stop nothing is handled.
                DolphinPortOptions o = new DolphinPortOptions();
                o.Port = 0;
                DolphinPort idle = (DolphinPort)L2Factory.CreateDolphinPort(o, new FakeClock(), new MemoryLog());
                byte[] connect = Encoding.ASCII.GetBytes("connect;dolphin00:09:bf:77:01:01;dolphin;");
                idle.HandleDatagram(connect, connect.Length, from);
                Check.False(idle.IsClientAttached, "a port that was never started attaches nobody");
                Check.False(idle.IsRunning, "not running");
                idle.Tick();
                idle.Stop();
                idle.Dispose();
            }
        }

        private static void OsdTextAndIds()
        {
            Check.Equal("", DolphinPort.CleanOsdText(null), "null");
            Check.Equal("", DolphinPort.CleanOsdText(""), "empty");
            Check.Equal("Waiting for the others... 3/8", DolphinPort.CleanOsdText("Waiting for the others... 3/8"), "plain text unchanged");
            Check.Equal("caf? ?? a?b?c", DolphinPort.CleanOsdText("caf\u00e9 \u2192\u2190 a\nb\tc"), "anything not printable ASCII becomes '?'");
            Check.Equal(120, DolphinPort.CleanOsdText(new string('x', 500)).Length, "cut to 120 characters");
            Check.Equal("a;b", DolphinPort.CleanOsdText("a;b"), "';' is allowed in the text");

            Check.BytesEqual(Frames.Mac(2), DolphinPort.ParseDolphinId("dolphin00:09:bf:77:01:03"), "lower case");
            Check.BytesEqual(Frames.Mac(2), DolphinPort.ParseDolphinId("dolphin00:09:BF:77:01:03"), "upper case");
            Check.BytesEqual(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }, DolphinPort.ParseDolphinId("dolphinaa:bb:cc:dd:ee:ff"), "any address");
            string[] bad = { null, "", "dolphin", "dolphin00:09:bf:77:01", "dolphin00:09:bf:77:01:0", "dolphin00-09-bf-77-01-03",
                "Dolphin00:09:bf:77:01:03", "xolphin00:09:bf:77:01:03", "dolphin0g:09:bf:77:01:03", "dolphin00:09:bf:77:01;03" };
            for (int i = 0; i < bad.Length; i++)
            {
                Check.IsNull(DolphinPort.ParseDolphinId(bad[i]), "not an id: " + (bad[i] ?? "null"));
            }

            using (Bench bench = new Bench("127.0.0.1"))
            using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
            {
                dolphin.Connect("00:09:bf:77:01:01");
                Check.True(bench.WaitAttached(1), "attached");
                Check.True(bench.Port.Osd(null), "null text is sent as an empty message");
                Check.True(bench.Port.Osd("Player 2\u2019s game is ready\r\n" + new string('y', 300)), "long text with odd characters");
                Check.True(dolphin.WaitText("message;", 2, WaitMs), "both arrived");
                string last = dolphin.LastText("message;Player");
                Check.NotNull(last, "the long one");
                Check.Equal(8 + 120, last.Length, "prefix + 120 characters");
                Check.True(last.StartsWith("message;Player 2?s game is ready??yyy", StringComparison.Ordinal), "cleaned: " + last.Substring(0, 40));
            }
        }

        private static void HandlerThatThrows()
        {
            using (Bench bench = new Bench("127.0.0.1"))
            using (FakeDolphin dolphin = new FakeDolphin(bench.Port.LocalEndPoint))
            {
                bench.Port.FrameFromGame += delegate(byte[] f) { throw new InvalidOperationException("handler bug 10.77.1.1"); };
                bench.Port.ClientAttached += delegate { throw new InvalidOperationException("handler bug"); };
                bench.Port.ClientLost += delegate(string why) { throw new InvalidOperationException("handler bug"); };

                dolphin.Connect("00:09:bf:77:01:01");
                Check.True(dolphin.WaitText("connected;", 1, WaitMs), "still answered");
                for (int i = 0; i < 5; i++) dolphin.SendFrame(Frames.GameData(0, 1, 20, i));
                Check.True(bench.WaitFrames(5), "the receive thread survives a handler that throws");
                dolphin.Disconnect("00:09:bf:77:01:01");
                Check.True(bench.WaitLost(1), "lost still raised");
                dolphin.Connect("00:09:bf:77:01:01");
                Check.True(bench.WaitAttached(2), "and the port still works");

                int lines = 0;
                string[] all = bench.Log.Snapshot();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Contains("A problem while handling game traffic")) lines++;
                }
                Check.Equal(1, lines, "logged once, not per frame");
                AssertNoAddresses(bench.Log);
            }
        }

        internal static void AssertNoAddresses(MemoryLog log)
        {
            string[] lines = log.Snapshot();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                Check.False(line.Contains("127.0.") || line.Contains("10.77.") || line.Contains("192.168.") || line.Contains("00:09:bf") || line.Contains("169.254"),
                    "no address in log line: " + line);
            }
        }
    }
}
