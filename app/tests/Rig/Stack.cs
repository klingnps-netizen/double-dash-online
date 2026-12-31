using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.Tests
{
    /// <summary>Lets several fake consoles, one after the other, use one end of a cable without closing it.</summary>
    internal sealed class SharedEnd : ITransport
    {
        private readonly ITransport inner;
        private bool closed;

        public SharedEnd(ITransport inner)
        {
            this.inner = inner;
            inner.Received += OnInner;
        }

        public IPEndPoint LocalEndPoint { get { return inner.LocalEndPoint; } }
        public event DatagramHandler Received;

        public void Start() { inner.Start(); }

        public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
        {
            if (!closed) inner.Send(datagram, offset, count, to);
        }

        private void OnInner(byte[] datagram, IPEndPoint from)
        {
            DatagramHandler h = Received;
            if (h != null && !closed) h(datagram, from);
        }

        public void Dispose()
        {
            closed = true;
            inner.Received -= OnInner;
        }
    }

    /// <summary>
    /// One player's whole PC as the rig sees it: the overlay, the room host and client, the frame
    /// switch, the Dolphin port and a fake Dolphin, wired together the way CONTRACTS.md section 13
    /// says the integrator wires them (steps 6 to 10). The packages come from the composition seam.
    /// </summary>
    public sealed class RigStack : IDisposable
    {
        private readonly object gate = new object();
        private readonly RigWorld world;
        private readonly IPackageFactory factory;
        private readonly MemoryCable cable;
        private readonly List<RoomNotice> notices = new List<RoomNotice>();
        private readonly List<SwitchWarning> warnings = new List<SwitchWarning>();
        private readonly List<string> closedReasons = new List<string>();
        private readonly List<LanRoom> lanRooms = new List<LanRoom>();
        private IRoomSession session;
        private bool entered;
        private RoomPhase lastPhase;
        private long lastReportMs = -1;
        private string lastOsd;
        private volatile bool frozen;
        private volatile bool killed;
        private bool disposed;
        private FakeDolphin game;
        private JoinFinished lastJoin;
        private RoomClosedInfo lastClosed;
        private RoomCreated created;
        private int goCount;
        private int lastGoMatch = -1;
        private long lastGoAtUs = -1;
        private long snapshotCount;
        private long gamesStarted;

        public readonly int Index;
        public readonly string Name;
        /// <summary>The address the overlay socket lives on (simulated internet address, or 127.x.y.z).</summary>
        public readonly IPAddress Address;
        /// <summary>The loopback address of this player's Dolphin port.</summary>
        public readonly IPAddress GameAddress;
        public readonly RigEnvironment Env;
        public readonly MemoryLog Log;
        public readonly IOverlay Overlay;
        public readonly IRoomHost Host;
        public readonly IRoomClient Client;
        public readonly IFrameSwitch Switch;
        public readonly IDolphinPort Port;

        /// <summary>What this player's app says about its build when it creates or joins.</summary>
        public BuildFingerprint Build = RigBuild.Default();
        /// <summary>Start the fake emulator as soon as a room is entered (what the app does). Default true.</summary>
        public bool AutoBootGame = true;
        /// <summary>Changes the next fake console before it starts (wrong adapter address, no description fetch...).</summary>
        public Action<FakeGameOptions> TuneGame;

        internal RigStack(RigWorld world, int index, string name, IPackageFactory factory, IPAddress address, IPAddress gameAddress)
        {
            this.world = world;
            this.factory = factory;
            Index = index;
            Name = name;
            Address = address;
            GameAddress = gameAddress;
            Env = new RigEnvironment(world.Network, address, world.Clock);
            Log = new MemoryLog(world.Options.EchoLogs);

            Overlay = factory.CreateOverlay(Env, world.Clock, Log);
            if (world.Options.Mode == RigMode.Sim)
            {
                // Fake time cannot drive a real socket, so in simulated runs the game cable is in memory
                // and the port is the rig's own. The registered package's port is used in the live modes.
                cable = new MemoryCable(new IPEndPoint(gameAddress, Proto.DolphinPort), new IPEndPoint(gameAddress, 50000 + index));
                MemoryCable c = cable;
                Port = new Reference.RefDolphinPort(delegate { return c.AppSide; }, world.Clock, Log);
            }
            else
            {
                DolphinPortOptions o = new DolphinPortOptions();
                o.BindAddress = gameAddress.ToString();
                o.Port = Proto.DolphinPort;
                Port = factory.CreateDolphinPort(o, world.Clock, Log);
            }
            Switch = factory.CreateSwitch(world.Clock, Log);
            Switch.Attach(Port, Overlay);
            Host = factory.CreateHost(Overlay, world.Clock, Log);
            Client = factory.CreateClient(Overlay, world.Clock, Log);

            Host.SnapshotChanged += delegate(RoomSnapshot s) { OnSnapshot(Host, s); };
            Client.SnapshotChanged += delegate(RoomSnapshot s) { OnSnapshot(Client, s); };
            Host.Notice += OnNotice;
            Client.Notice += OnNotice;
            Host.Go += OnGo;
            Client.Go += OnGo;
            Host.Closed += delegate(RoomClosedInfo i) { OnClosed(Host, i); };
            Client.Closed += delegate(RoomClosedInfo i) { OnClosed(Client, i); };
            Client.JoinCompleted += OnJoinCompleted;
            Switch.StageChanged += delegate(GameStage s) { ReportStage(); };
            Switch.Warning += delegate(SwitchWarning w) { lock (gate) { if (warnings.Count < 200) warnings.Add(w); } };
            Overlay.LanRoomFound += delegate(LanRoom r) { lock (gate) { if (lanRooms.Count < 100) lanRooms.Add(r); } };

            OverlayOptions options = new OverlayOptions();
            options.BindAddress = address.ToString();
            Overlay.Open(options);
        }

        // ---- what scenarios read ---------------------------------------------------------------------

        public IPackageFactory Factory { get { return factory; } }
        public IRoomSession Session { get { lock (gate) { return session; } } }
        public bool InRoom { get { IRoomSession s = Session; return s != null && s.InRoom; } }
        public bool IsHost { get { IRoomSession s = Session; return s != null && s.IsHost && s.InRoom; } }
        public int Slot { get { IRoomSession s = Session; return s == null ? -1 : s.MySlot; } }
        public RoomSnapshot Snapshot { get { IRoomSession s = Session; return s == null ? null : s.Snapshot; } }
        /// <summary>The current fake console (or the last one, powered off, after the room ended). Null before the first room.</summary>
        public FakeDolphin Game { get { lock (gate) { return game; } } }
        public RoomCreated Created { get { lock (gate) { return created; } } }
        /// <summary>Null while a join is still running.</summary>
        public JoinFinished LastJoin { get { lock (gate) { return lastJoin; } } }
        public RoomClosedInfo LastClosed { get { lock (gate) { return lastClosed; } } }
        public int ClosedCount { get { lock (gate) { return closedReasons.Count; } } }
        public int GoCount { get { lock (gate) { return goCount; } } }
        public int LastGoMatch { get { lock (gate) { return lastGoMatch; } } }
        public long LastGoAtUs { get { lock (gate) { return lastGoAtUs; } } }
        public long SnapshotCount { get { lock (gate) { return snapshotCount; } } }
        public long GamesStarted { get { lock (gate) { return gamesStarted; } } }
        public bool IsFrozen { get { return frozen; } }
        public bool IsKilled { get { return killed; } }
        public bool IsAlive { get { return !killed && !disposed; } }
        public RoomNotice[] Notices { get { lock (gate) { return notices.ToArray(); } } }
        public SwitchWarning[] Warnings { get { lock (gate) { return warnings.ToArray(); } } }

        /// <summary>Rooms that answered a home-network search started with Overlay.BeginLanSearch().</summary>
        public LanRoom[] LanRooms { get { lock (gate) { return lanRooms.ToArray(); } } }

        public bool HasNotice(string kind)
        {
            lock (gate)
            {
                for (int i = 0; i < notices.Count; i++) if (notices[i].Kind == kind) return true;
                return false;
            }
        }

        public bool HasWarning(SwitchWarningKind kind)
        {
            lock (gate)
            {
                for (int i = 0; i < warnings.Count; i++) if (warnings[i].Kind == kind) return true;
                return false;
            }
        }

        public void ClearNotices()
        {
            lock (gate) { notices.Clear(); }
        }

        // ---- what a player does ----------------------------------------------------------------------

        /// <summary>Create a room. The public address comes from the (scripted) connection test, as in the app.</summary>
        public RoomCreated CreateRoom(RoomSettings settings)
        {
            CreateRoomRequest request = new CreateRoomRequest();
            request.PlayerName = Name;
            request.Build = Build;
            if (world.Options.Mode == RigMode.Sockets)
            {
                // Everybody is on this PC. A loopback address is not an internet address, so there is
                // no room code (the product refuses to make one, rightly): the room is reached through
                // its invite, which may carry addresses on the host's own network.
                request.PublicEndPoint = null;
                request.LanEndPoints = new IPEndPoint[] { Overlay.LocalEndPoint };
            }
            else
            {
                if (Overlay.LastConnectionReport == null)
                {
                    Overlay.BeginConnectionTest();
                    world.WaitUntil(delegate { return Overlay.LastConnectionReport != null; }, 9000);
                }
                ConnectionReport report = Overlay.LastConnectionReport;
                request.PublicEndPoint = report != null ? report.PublicEndPoint : Overlay.LocalEndPoint;
                request.LanEndPoints = report != null && report.LanEndPoints != null ? report.LanEndPoints : new IPEndPoint[0];
            }
            request.Settings = settings ?? new RoomSettings();
            lock (gate)
            {
                session = Host;
                lastClosed = null;
            }
            RoomCreated c = Host.Create(request);
            lock (gate) { created = c; }
            EnterRoom(Proto.HostSlot);
            return c;
        }

        /// <summary>Type a room code or paste an invite. False (with the words the window would show) if the text is not a code or an invite.</summary>
        /// <summary>What a friend would be sent to get into this player's room: the code, or the invite when the room has no code.</summary>
        public string JoinWords
        {
            get
            {
                RoomCreated c = Created;
                if (c == null) return null;
                return c.Code ?? c.Invite;
            }
        }

        public bool BeginJoin(string codeOrInvite, out string problem)
        {
            JoinTarget target;
            if (!JoinText.TryParse(codeOrInvite, out target, out problem)) return false;
            BeginJoin(target);
            return true;
        }

        public void BeginJoin(JoinTarget target)
        {
            JoinRequest request = new JoinRequest();
            request.Target = target;
            request.PlayerName = Name;
            request.Build = Build;
            request.LanEndPoints = new IPEndPoint[0];
            lock (gate)
            {
                session = Client;
                lastJoin = null;
                lastClosed = null;
            }
            Client.Join(request);
        }

        public void Leave()
        {
            IRoomSession s = Session;
            if (s != null) s.Leave();
        }

        /// <summary>The whole PC stops for a while (the lid is closed, the disk stalls): nothing runs, datagrams pile up.</summary>
        public void Freeze()
        {
            frozen = true;
            GateTransport g = Env.Gate;
            if (g != null) g.Freeze();
            FakeDolphin d = Game;
            if (d != null) d.Freeze();
        }

        public void Thaw()
        {
            FakeDolphin d = Game;
            if (d != null) d.Thaw();
            GateTransport g = Env.Gate;
            if (g != null) g.Thaw();
            frozen = false;
        }

        /// <summary>The PC loses power: no goodbye from the app, none from the emulator.</summary>
        public void Kill()
        {
            killed = true;
            GateTransport g = Env.Gate;
            if (g != null) g.Kill();
            FakeDolphin d = Game;
            if (d != null) d.Kill();
        }

        // ---- the integrator's wiring (CONTRACTS.md 13, steps 6-10) --------------------------------------

        private void EnterRoom(int slot)
        {
            FakeDolphin old;
            lock (gate)
            {
                if (entered) return;
                entered = true;
                lastPhase = RoomPhase.Lobby;
                old = game;
                game = null;
            }
            if (old != null) old.Dispose();
            if (!Port.IsRunning) Port.Start();
            Switch.SetSlotTable(new SlotTable(slot, 1 << slot));
            Switch.Hold();

            FakeGameOptions o = new FakeGameOptions();
            o.Slot = slot;
            Action<FakeGameOptions> tune = TuneGame;
            if (tune != null) tune(o);
            ITransport end;
            if (cable != null) end = new SharedEnd(cable.GameSide);
            else end = new UdpLoopbackTransport(new IPEndPoint(GameAddress, 0));
            FakeDolphin d = new FakeDolphin(end, Port.LocalEndPoint ?? new IPEndPoint(GameAddress, Proto.DolphinPort), o, world.NowUs);
            lock (gate)
            {
                game = d;
                gamesStarted++;
            }
            world.NoteGame(d);
            if (AutoBootGame) d.Boot();
            ReportStage();
        }

        private void OnJoinCompleted(JoinFinished f)
        {
            lock (gate) { lastJoin = f; }
            if (f != null && f.Joined) EnterRoom(f.Slot);
        }

        private void OnSnapshot(IRoomSession from, RoomSnapshot s)
        {
            if (s == null || killed) return;
            bool toLobby;
            lock (gate)
            {
                if (!ReferenceEquals(from, session)) return;
                snapshotCount++;
            }
            if (!from.InRoom) return;
            EnterRoom(s.MySlot);
            lock (gate)
            {
                toLobby = s.Phase == RoomPhase.Lobby && lastPhase != RoomPhase.Lobby;
                lastPhase = s.Phase;
            }
            Switch.SetSlotTable(new SlotTable(s.MySlot, s.MemberMask));
            SwitchOptions o = new SwitchOptions();
            o.Barrier = s.Settings.Barrier;
            o.Filter = new FilterOptions();
            o.Filter.StrictPorts = s.Settings.StrictPorts;
            o.Filter.DuplicateUnicast = s.Settings.DuplicateSend;
            Switch.SetOptions(o);
            Overlay.SetLobby(s.Phase == RoomPhase.Lobby);
            if (toLobby) Switch.Hold();
        }

        private void OnNotice(RoomNotice n)
        {
            lock (gate) { if (notices.Count < 2000) notices.Add(n); }
        }

        private void OnGo(int match)
        {
            lock (gate)
            {
                goCount++;
                lastGoMatch = match;
                lastGoAtUs = world.NowUs();
            }
            Switch.Release();
        }

        private void OnClosed(IRoomSession from, RoomClosedInfo info)
        {
            FakeDolphin d;
            lock (gate)
            {
                if (!ReferenceEquals(from, session)) return;
                lastClosed = info;
                closedReasons.Add(info == null ? "?" : info.Reason.ToString());
                entered = false;
                d = game;
            }
            if (d != null && !killed) d.PowerOff();
            Switch.SetSlotTable(null);
            if (ReferenceEquals(from, Host))
            {
                Overlay.ReleasePortMapping();
                Overlay.SetLanAnnouncement(null);
            }
        }

        private void ReportStage()
        {
            if (killed || frozen) return;
            IRoomSession s = Session;
            if (s == null || !s.InRoom) return;
            GameStage stage = Switch.Stage;
            FakeDolphin d = Game;
            if (stage == GameStage.NotRunning && d != null && d.State != FakeGameState.Off && !d.IsKilled) stage = GameStage.Booted;
            s.ReportLocalStage(stage, Switch.WaitingMs);
        }

        /// <summary>One turn of the app's tick thread, in the contract's order.</summary>
        public void Tick()
        {
            if (frozen || killed || disposed) return;
            Overlay.Tick();
            Host.Tick();
            Client.Tick();
            Switch.Tick();
            Port.Tick();

            long now = world.Clock.NowMs;
            if (lastReportMs >= 0 && now - lastReportMs < 1000) return;
            lastReportMs = now;
            ReportStage();
            IRoomSession s = Session;
            if (s == null || !s.InRoom) return;
            s.ReportLocalGameSpeed(100);
            RoomSnapshot snap = s.Snapshot;
            if (snap == null || !Switch.Barrier.IsHolding || !Port.IsClientAttached) return;
            int ready = 0;
            for (int i = 0; i < snap.Members.Length; i++) if (snap.Members[i].Stage >= GameStage.AskedForAddress) ready++;
            string text = Texts.OsdWaiting(ready, snap.Members.Length);
            if (text != lastOsd)
            {
                lastOsd = text;
                Port.Osd(text);
            }
        }

        /// <summary>Simulated runs only: moves what is queued on the game cable.</summary>
        internal void PumpCable()
        {
            if (cable != null) cable.Pump();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            FakeDolphin d;
            lock (gate) { d = game; }
            try
            {
                if (!killed)
                {
                    Host.Dispose();
                    Client.Dispose();
                }
                Switch.Dispose();
                Port.Dispose();
                Overlay.Dispose();
            }
            catch (Exception e)
            {
                RigFaults.Record("stack dispose", e);
            }
            if (d != null) d.Dispose();
        }
    }
}
