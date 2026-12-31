using System;

namespace Ddo.NetL2
{
    /// <summary>
    /// The whole L2 stack for several Dolphins on one PC, with no overlay and no rooms: one shared
    /// loopback port (DolphinHub), one frame switch per seat, joined by a LocalFrameBus. Every seat
    /// gets the same filter, DHCP answerer and start barrier a real player's app has, so the lab can
    /// try the game against the product's own switch before the internet is involved.
    ///
    /// Seats 0 .. players-1 form the "room". A Dolphin takes the seat of the adapter address it was
    /// started with (BBA_MAC = SlotAddress.MacText(seat)).
    ///
    /// With AutoRelease on, the start barrier opens for everyone in the same Tick() in which the
    /// last seat's game has asked for its address - the "all at once" start of DESIGN 1.3.
    /// </summary>
    public sealed class LocalHub : ITickable, IDisposable
    {
        private readonly IClock clock;
        private readonly ILog log;
        private readonly DolphinHub hub;
        private readonly LocalFrameBus bus = new LocalFrameBus();
        private readonly IFrameSwitch[] switches;
        private readonly int players;
        private bool released;
        private int lastShownReady = -1;
        private long lastOsdMs = -1;

        /// <summary>Open the barrier by itself once every seat's game is waiting for its address. Default true.</summary>
        public bool AutoRelease = true;
        /// <summary>Show "Waiting for the others... n/N" on every attached Dolphin while holding. Default true.</summary>
        public bool ShowWaitingText = true;

        public LocalHub(DolphinPortOptions portOptions, int players, SwitchOptions switchOptions, IClock clock, ILog log)
        {
            if (players < 1 || players > Proto.MaxPlayers) throw new ArgumentOutOfRangeException("players");
            this.players = players;
            this.clock = clock ?? new SystemClock();
            this.log = log ?? NullLog.Instance;
            hub = new DolphinHub(portOptions, this.clock, this.log);
            switches = new IFrameSwitch[players];
            int mask = (1 << players) - 1;
            for (int i = 0; i < players; i++)
            {
                FrameSwitch sw = new FrameSwitch(this.clock, this.log);
                sw.Attach(hub.GetPort(i), bus.GetCarrier(i));
                sw.SetOptions(switchOptions);
                sw.SetSlotTable(new SlotTable(i, mask));
                sw.Hold();
                switches[i] = sw;
            }
        }

        public int Players { get { return players; } }
        public LocalFrameBus Bus { get { return bus; } }
        public System.Net.IPEndPoint LocalEndPoint { get { return hub.LocalEndPoint; } }
        /// <summary>True once the barrier has been opened (by AutoRelease or ReleaseAll) and not re-armed.</summary>
        public bool Released { get { return released; } }
        public long UnroutableDatagrams { get { return hub.UnroutableDatagrams; } }

        public IFrameSwitch GetSwitch(int seat)
        {
            if (seat < 0 || seat >= players) throw new ArgumentOutOfRangeException("seat");
            return switches[seat];
        }

        public IDolphinPort GetPort(int seat)
        {
            if (seat < 0 || seat >= players) throw new ArgumentOutOfRangeException("seat");
            return hub.GetPort(seat);
        }

        /// <summary>Seats whose game has asked for its address (stage "waiting" or beyond).</summary>
        public int ReadyCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < players; i++)
                {
                    if (switches[i].Stage >= GameStage.AskedForAddress) n++;
                }
                return n;
            }
        }

        /// <summary>Binds the shared port. Call before any Dolphin is started. Throws PortBusyException.</summary>
        public void Start()
        {
            hub.Start();
        }

        public void Stop()
        {
            hub.Stop();
        }

        public void HoldAll()
        {
            released = false;
            lastShownReady = -1;
            for (int i = 0; i < players; i++) switches[i].Hold();
        }

        public void ReleaseAll()
        {
            released = true;
            for (int i = 0; i < players; i++) switches[i].Release();
        }

        public void Tick()
        {
            for (int i = 0; i < players; i++) hub.GetPort(i).Tick();
            for (int i = 0; i < players; i++) switches[i].Tick();
            if (released) return;

            int ready = ReadyCount;
            if (AutoRelease && ready == players)
            {
                log.Online("l2", "Every game is ready. Start released.");
                ReleaseAll();
                return;
            }

            long now = clock.NowMs;
            if (ShowWaitingText && ready != lastShownReady && (lastOsdMs < 0 || now - lastOsdMs >= Proto.DolphinOsdMinIntervalMs))
            {
                lastShownReady = ready;
                lastOsdMs = now;
                string text = Texts.OsdWaiting(ready, players);
                for (int i = 0; i < players; i++)
                {
                    IDolphinPort port = hub.GetPort(i);
                    if (port.IsClientAttached) port.Osd(text);
                }
            }
        }

        public void Dispose()
        {
            hub.Dispose();
            for (int i = 0; i < players; i++) switches[i].Dispose();
        }
    }
}
