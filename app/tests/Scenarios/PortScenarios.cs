using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.Tests
{
    /// <summary>
    /// The Dolphin port against Dolphin's side of the XLink protocol, byte for byte, over real
    /// loopback UDP (CONTRACTS.md section 3, DESIGN 4.3). The clock is a fake one, so the 5 s
    /// keepalive and the 15 s silence rule are tested without waiting.
    /// </summary>
    public static class PortScenarios
    {
        private sealed class RawClient : IDisposable
        {
            private readonly UdpLoopbackTransport socket;
            private readonly List<byte[]> received = new List<byte[]>();
            private readonly IPEndPoint port;

            public RawClient(IPAddress address, IPEndPoint port)
            {
                this.port = port;
                socket = new UdpLoopbackTransport(new IPEndPoint(address, 0));
                socket.Received += delegate(byte[] d, IPEndPoint from) { lock (received) { received.Add(d); } };
                socket.Start();
            }

            public void SendText(string text)
            {
                byte[] b = Encoding.ASCII.GetBytes(text);
                socket.Send(b, 0, b.Length, port);
            }

            public void SendFrame(byte[] frame)
            {
                byte[] d = new byte[4 + frame.Length];
                d[0] = (byte)'e'; d[1] = (byte)';'; d[2] = (byte)'e'; d[3] = (byte)';';
                Buffer.BlockCopy(frame, 0, d, 4, frame.Length);
                socket.Send(d, 0, d.Length, port);
            }

            public int Count { get { lock (received) { return received.Count; } } }
            public byte[] Last { get { lock (received) { return received.Count == 0 ? null : received[received.Count - 1]; } } }
            public byte[][] All { get { lock (received) { return received.ToArray(); } } }

            public string LastText
            {
                get
                {
                    byte[] b = Last;
                    return b == null ? null : Encoding.ASCII.GetString(b);
                }
            }

            public void Dispose() { socket.Dispose(); }
        }

        private static bool Wait(Func<bool> condition, int timeoutMs)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Thread.Sleep(1);
            }
            return condition();
        }

        public static void Conformance(Scn s)
        {
            if (s.Options.NoSockets)
            {
                s.Info("skipped: -no-sockets");
                return;
            }
            IPackageFactory factory = PackageRegistry.Current;
            FakeClock clock = new FakeClock(5000);
            MemoryLog log = new MemoryLog(s.Options.EchoLogs);
            IPAddress address = RigAddress.Loopback(0, RigWorld.NextLoopbackOffset());
            DolphinPortOptions options = new DolphinPortOptions();
            options.BindAddress = address.ToString();
            options.Port = Proto.DolphinPort;

            List<byte[]> frames = new List<byte[]>();
            List<string> lost = new List<string>();
            int attached = 0;
            object gate = new object();
            IDolphinPort port = factory.CreateDolphinPort(options, clock, log);
            port.FrameFromGame += delegate(byte[] f) { lock (gate) { frames.Add(f); } };
            port.ClientAttached += delegate { lock (gate) { attached++; } };
            port.ClientLost += delegate(string why) { lock (gate) { lost.Add(why); } };
            List<RawClient> clients = new List<RawClient>();
            try
            {
                port.Start();
                IPEndPoint ep = port.LocalEndPoint;
                s.Check("starts_on_loopback", port.IsRunning && ep != null && ep.Port == Proto.DolphinPort && IPAddress.IsLoopback(ep.Address) && !port.IsClientAttached && port.LearnedMac == null,
                    "running " + port.IsRunning + ", port " + (ep == null ? -1 : ep.Port) + ", client attached " + port.IsClientAttached);

                bool busy = false;
                string busyKind = "nothing thrown";
                IDolphinPort second = factory.CreateDolphinPort(options, clock, log);
                try { second.Start(); }
                catch (PortBusyException) { busy = true; busyKind = "PortBusyException"; }
                catch (Exception e) { busyKind = e.GetType().Name; }
                finally { second.Dispose(); }
                s.Check("second_program_on_the_port_is_reported", busy, busyKind);

                // connect
                RawClient a = new RawClient(address, ep);
                clients.Add(a);
                string id = "dolphin00:09:bf:77:01:04";
                a.SendText("connect;" + id + ";dolphin;" + new string('0', 42));
                Wait(delegate { return a.Count >= 1; }, 2000);
                s.Check("connect_is_answered_exactly", a.LastText == "connected;" + id + ";", "got \"" + (a.LastText ?? "(nothing)") + "\"");
                byte[] learned = port.LearnedMac;
                s.Check("adapter_address_learned_from_connect", port.IsClientAttached && attached == 1 && learned != null && Bytes.Same(learned, 0, SlotAddress.Mac(3), 0, 6),
                    "attached " + port.IsClientAttached + ", ClientAttached raised " + attached + " time(s), learned " + (learned == null ? "nothing" : FrameKit.MacText(learned)));

                // frames both ways, byte for byte
                a.SendText("setting;chat;true;");
                byte[] frame = FrameKit.UdpFrame(SlotAddress.Mac(1), SlotAddress.Mac(3), SlotAddress.Ip(3), SlotAddress.Ip(1), 26512, 26512, AttackSet.Marker(64));
                for (int i = 0; i < 50; i++)
                {
                    frame[frame.Length - 1] = (byte)i;
                    a.SendFrame(frame);
                }
                Wait(delegate { lock (gate) { return frames.Count >= 50; } }, 2000);
                bool same;
                int got;
                lock (gate)
                {
                    got = frames.Count;
                    same = got == 50;
                    for (int i = 0; same && i < 50; i++)
                    {
                        frame[frame.Length - 1] = (byte)i;
                        if (frames[i].Length != frame.Length || !Bytes.Same(frames[i], 0, frame, 0, frame.Length)) same = false;
                    }
                }
                DolphinPortStats st = port.GetStats();
                s.Check("frames_from_the_game_byte_exact", same && st.FramesFromGame == 50, got + " of 50 frames raised, identical and in order: " + same + "; counted " + st.FramesFromGame);
                s.Check("other_messages_ignored_and_counted", st.UnknownDatagrams == 1 && a.Count == 1, "unknown datagrams counted " + st.UnknownDatagrams + ", replies sent " + (a.Count - 1));

                int before = a.Count;
                bool delivered = port.Deliver(frame);
                Wait(delegate { return a.Count > before; }, 2000);
                byte[] back = a.Last;
                bool exact = back != null && back.Length == frame.Length + 4 && back[0] == (byte)'e' && back[1] == (byte)';' && back[2] == (byte)'e' && back[3] == (byte)';' && Bytes.Same(back, 4, frame, 0, frame.Length);
                s.Check("frames_to_the_game_byte_exact", delivered && exact && a.Count == before + 1, "Deliver returned " + delivered + ", datagram " + (back == null ? 0 : back.Length) + " bytes, exact " + exact);

                before = a.Count;
                bool bigOk = port.Deliver(new byte[Proto.DolphinMaxFrameBytes]);
                Wait(delegate { return a.Count > before; }, 2000);
                int bigSize = a.Count > before ? a.Last.Length : 0;
                before = a.Count;
                bool tooBig = port.Deliver(new byte[Proto.DolphinMaxFrameBytes + 1]);
                Thread.Sleep(150);
                s.Check("size_limit_2047", bigOk && bigSize == Proto.DolphinMaxFrameBytes + 4 && !tooBig && a.Count == before && port.GetStats().FramesTooBig == 1,
                    "2047 bytes: accepted " + bigOk + " (" + bigSize + " on the wire); 2048 bytes: accepted " + tooBig + ", sent " + (a.Count - before) + ", counted " + port.GetStats().FramesTooBig);

                // on-screen text
                clock.Advance(Proto.DolphinOsdMinIntervalMs + 1);
                before = a.Count;
                bool osd = port.Osd("Waiting for players: 2 of 4");
                Wait(delegate { return a.Count > before; }, 2000);
                s.Check("screen_text_exact", osd && a.LastText == "message;Waiting for players: 2 of 4", "got \"" + (a.Count > before ? a.LastText : "(nothing)") + "\"");
                clock.Advance(Proto.DolphinOsdMinIntervalMs + 1);
                before = a.Count;
                port.Osd("Caf\u00e9 \u2603 " + new string('x', 300));
                Wait(delegate { return a.Count > before; }, 2000);
                byte[] text = a.Count > before ? a.Last : new byte[0];
                bool ascii = text.Length > 8;
                for (int i = 0; i < text.Length; i++) if (text[i] < 0x20 || text[i] > 0x7E) ascii = false;
                s.Check("screen_text_ascii_and_short", ascii && text.Length <= 8 + 120, (text.Length - 8) + " characters after \"message;\", all plain ASCII: " + ascii);

                // keepalive every 5 s
                before = a.Count;
                clock.Advance(Proto.DolphinKeepaliveMs + 1);
                port.Tick();
                Wait(delegate { return a.Count > before; }, 2000);
                string keep = a.Count > before ? a.LastText : null;
                s.Check("keepalive_every_5_s", keep != null && keep.StartsWith("keepalive", StringComparison.Ordinal), "got \"" + (keep ?? "(nothing)") + "\"");
                a.SendText("keepalive;");
                Thread.Sleep(100);
                long unknownNow = port.GetStats().UnknownDatagrams;
                s.Equal("keepalive_echo_is_not_counted_as_unknown", 1, unknownNow);

                // 15 s of silence
                for (int i = 0; i < 16; i++)
                {
                    clock.Advance(1000);
                    port.Tick();
                }
                Thread.Sleep(50);
                int lostCount;
                string lostWhy;
                lock (gate) { lostCount = lost.Count; lostWhy = lostCount == 0 ? "" : lost[0]; }
                s.Check("silence_for_15_s_means_lost", lostCount == 1 && lostWhy == "silent" && !port.IsClientAttached, "ClientLost raised " + lostCount + " time(s): \"" + lostWhy + "\"; still attached " + port.IsClientAttached);

                // a Dolphin that was already running: no connect, just frames
                RawClient b = new RawClient(address, ep);
                clients.Add(b);
                int attachedBefore = attached;
                b.SendFrame(frame);
                Wait(delegate { return port.IsClientAttached; }, 2000);
                Thread.Sleep(50);
                before = b.Count;
                port.Deliver(frame);
                Wait(delegate { return b.Count > before; }, 2000);
                s.Check("running_dolphin_is_adopted_without_connected", port.IsClientAttached && attached == attachedBefore + 1 && before == 0 && b.Count == 1,
                    "attached " + port.IsClientAttached + ", ClientAttached raised " + (attached - attachedBefore) + ", datagrams sent to it before the first frame " + before + ", frame delivered " + (b.Count - before));

                // a second sender must not steal the port while the first is alive
                RawClient c = new RawClient(address, ep);
                clients.Add(c);
                c.SendFrame(frame);
                Thread.Sleep(100);
                before = b.Count;
                int cBefore = c.Count;
                port.Deliver(frame);
                Wait(delegate { return b.Count > before; }, 1000);
                s.Check("live_client_is_not_replaced", b.Count == before + 1 && c.Count == cBefore, "frame went to the first client " + (b.Count - before) + " time(s), to the newcomer " + (c.Count - cBefore));
                clock.Advance(2001);
                c.SendFrame(frame);
                Thread.Sleep(100);
                before = c.Count;
                port.Deliver(frame);
                Wait(delegate { return c.Count > before; }, 1000);
                s.Check("silent_client_is_replaced_after_2_s", c.Count == before + 1, "frame went to the newcomer " + (c.Count - before) + " time(s)");

                // disconnect
                lock (gate) { lost.Clear(); }
                before = c.Count;
                c.SendText("disconnect;" + id + ";" + new string('0', 43));
                Wait(delegate { lock (gate) { return lost.Count > 0; } }, 2000);
                Thread.Sleep(50);
                lock (gate) { lostCount = lost.Count; lostWhy = lostCount == 0 ? "" : lost[0]; }
                s.Check("disconnect_forgets_the_client_quietly", lostCount == 1 && lostWhy == "disconnect" && !port.IsClientAttached && c.Count == before && !port.Deliver(frame),
                    "ClientLost raised " + lostCount + " time(s): \"" + lostWhy + "\"; datagrams sent in answer " + (c.Count - before));

                // the one message that must never be sent
                int forbidden = 0;
                for (int k = 0; k < clients.Count; k++)
                {
                    byte[][] all = clients[k].All;
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i].Length >= 12 && Encoding.ASCII.GetString(all[i], 0, 12) == "disconnected") forbidden++;
                    }
                }
                s.Equal("never_sent_disconnected", 0, forbidden);

                // the rig's own fake Dolphin against this port
                FakeGameOptions go = new FakeGameOptions();
                go.Slot = 2;
                Stopwatch watch = Stopwatch.StartNew();
                using (FakeDolphin fake = new FakeDolphin(new UdpLoopbackTransport(new IPEndPoint(address, 0)), ep, go, delegate { return watch.ElapsedTicks * 1000000L / Stopwatch.Frequency; }))
                {
                    bool early = fake.Inject(frame);
                    fake.Boot();
                    bool up = Wait(delegate { return fake.LinkUp; }, 2000);
                    learned = port.LearnedMac;
                    s.Check("fake_dolphin_connects", up && !early && port.IsClientAttached, "link up " + up + ", frame before 'connected' was sent " + early);
                    clock.Advance(Proto.DolphinKeepaliveMs + 1);
                    port.Tick();
                    Wait(delegate { return fake.KeepalivesEchoed > 0; }, 2000);
                    s.Check("fake_dolphin_echoes_keepalive", fake.KeepalivesEchoed == 1 && !fake.SawDisconnected, "echoed " + fake.KeepalivesEchoed);
                }

                port.Stop();
                bool rebound = false;
                IDolphinPort third = factory.CreateDolphinPort(options, clock, log);
                try
                {
                    third.Start();
                    rebound = third.IsRunning;
                }
                catch (PortBusyException) { }
                finally { third.Dispose(); }
                s.Check("stop_frees_the_port", !port.IsRunning && rebound, "running after Stop " + port.IsRunning + ", another port could bind " + rebound);
                s.Info("not tested: a datagram from a non-loopback address (the rig never sends from one); the port must drop and count it");
            }
            finally
            {
                for (int i = 0; i < clients.Count; i++) clients[i].Dispose();
                port.Dispose();
            }
            string[] faults = RigFaults.Take();
            s.Check("no_exceptions_escaped", faults.Length == 0, faults.Length == 0 ? "0" : faults.Length + ", first: " + faults[0]);
            int leaks = 0;
            string[] lines = log.Snapshot();
            for (int i = 0; i < lines.Length; i++) if (lines[i].IndexOf(address.ToString(), StringComparison.Ordinal) >= 0) leaks++;
            s.Equal("log_lines_with_an_address", 0, leaks);
        }
    }
}
