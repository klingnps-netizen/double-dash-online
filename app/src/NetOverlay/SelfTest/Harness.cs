using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>One overlay in a simulation, with everything it raised written down.</summary>
    internal sealed class SimNode
    {
        public string Name;
        public OverlayNode Overlay;
        public INetworkEnvironment Env;
        public readonly List<KeyValuePair<int, byte[]>> Frames = new List<KeyValuePair<int, byte[]>>();
        public readonly List<KeyValuePair<int, string>> Controls = new List<KeyValuePair<int, string>>();
        public readonly List<string> Lost = new List<string>();
        public readonly List<string> Paths = new List<string>();
        public readonly List<JoinResult> Joins = new List<JoinResult>();
        public readonly List<HelloRequest> Hellos = new List<HelloRequest>();
        public readonly List<LanRoom> LanRooms = new List<LanRoom>();
        public readonly List<ConnectionReport> Reports = new List<ConnectionReport>();
        /// <summary>If set, frames go here instead of into Frames (for tests with very many frames).</summary>
        public PeerFrameHandler FrameSink;
        public bool KeepFrames = true;

        public void Hook()
        {
            Overlay.FrameReceived += delegate(int slot, byte[] frame)
            {
                if (FrameSink != null) FrameSink(slot, frame);
                else if (KeepFrames) lock (Frames) Frames.Add(new KeyValuePair<int, byte[]>(slot, frame));
            };
            Overlay.ControlReceived += delegate(int slot, string json) { lock (Controls) Controls.Add(new KeyValuePair<int, string>(slot, json)); };
            Overlay.PeerLost += delegate(int slot, string why) { lock (Lost) Lost.Add(slot + ":" + why); };
            Overlay.PathChanged += delegate(int slot, LinkPath path) { lock (Paths) Paths.Add(slot + ":" + LinkPathText.ToWire(path)); };
            Overlay.JoinCompleted += delegate(JoinResult r) { lock (Joins) Joins.Add(r); };
            Overlay.HelloReceived += delegate(HelloRequest r) { lock (Hellos) Hellos.Add(r); };
            Overlay.LanRoomFound += delegate(LanRoom r) { lock (LanRooms) LanRooms.Add(r); };
            Overlay.ConnectionTestCompleted += delegate(ConnectionReport r) { lock (Reports) Reports.Add(r); };
        }

        public LinkPath PathTo(int slot)
        {
            LinkStats s = Overlay.GetLinkStats(slot);
            return s == null ? LinkPath.None : s.Path;
        }

        public JoinResult LastJoin { get { lock (Joins) { return Joins.Count == 0 ? null : Joins[Joins.Count - 1]; } } }
    }

    /// <summary>A fake clock, the in-memory network and some overlays, stepped one millisecond at a time.</summary>
    internal sealed class Sim
    {
        public readonly FakeClock Clock = new FakeClock(1000);
        public readonly ImpairedNetwork Net;
        public readonly MemoryLog Log = new MemoryLog();
        public readonly List<SimNode> Nodes = new List<SimNode>();
        /// <summary>Called once per simulated millisecond, before the ticks.</summary>
        public Action PerMs;

        public Sim(int seed)
        {
            Net = new ImpairedNetwork(Clock, seed);
        }

        public SimNode AddNode(string name, string address)
        {
            return AddNode(name, new TestEnvironment(Net, IPAddress.Parse(address), null, null));
        }

        public SimNode AddNode(string name, INetworkEnvironment env)
        {
            SimNode n = new SimNode();
            n.Name = name;
            n.Env = env;
            n.Overlay = new OverlayNode(env, Clock, Log);
            n.Hook();
            n.Overlay.Open(new OverlayOptions());
            Nodes.Add(n);
            return n;
        }

        public SimNode Find(string name)
        {
            for (int i = 0; i < Nodes.Count; i++) if (Nodes[i].Name == name) return Nodes[i];
            return null;
        }

        public void Run(int ms)
        {
            for (int i = 0; i < ms; i++)
            {
                Clock.Advance(1);
                if (PerMs != null) PerMs();
                Net.Tick();
                for (int k = 0; k < Nodes.Count; k++) Nodes[k].Overlay.Tick();
            }
        }

        /// <summary>Steps until done() is true; false if maxMs passed first.</summary>
        public bool RunUntil(Func<bool> done, int maxMs)
        {
            for (int i = 0; i < maxMs; i++)
            {
                if (done()) return true;
                Run(1);
            }
            return done();
        }

        public void CloseAll()
        {
            for (int i = 0; i < Nodes.Count; i++) Nodes[i].Overlay.Close();
        }

        /// <summary>No test may leave a swallowed handler failure behind.</summary>
        public void CheckNoHandlerFaults()
        {
            Check.False(Log.Contains("handler failed"), "no event handler threw");
        }
    }

    /// <summary>
    /// The smallest possible room logic for tests: the host accepts every HELLO into the lowest free
    /// slot with a fresh epoch, and SyncPeers() tells every member about every other member (what the
    /// real room does with snapshots).
    /// </summary>
    internal sealed class MiniRoom
    {
        public readonly Sim Sim;
        public readonly SimNode Host;
        public readonly SimNode[] Members = new SimNode[Proto.MaxPlayers];
        public readonly int[] Epochs = new int[Proto.MaxPlayers];
        public int RoomBits = 0xABC;
        public byte[] Secret;
        public int EpochCounter = 1;
        /// <summary>Non-null: refuse every HELLO with this code.</summary>
        public string RefuseCode;
        public int HellosSeen;
        /// <summary>False: members are told only the endpoint the host observed, not their home-network endpoint.</summary>
        public bool ShareLanEndPoints = true;

        public MiniRoom(Sim sim, SimNode host)
        {
            Sim = sim;
            Host = host;
            Secret = new byte[32];
            for (int i = 0; i < 32; i++) Secret[i] = (byte)(i * 7 + 3);
            Members[0] = host;
            Epochs[0] = 1;
            HostingInfo info = new HostingInfo();
            info.RoomBits = RoomBits;
            info.RoomSecret = Secret;
            info.HostEpoch = 1;
            host.Overlay.StartHosting(info);
            host.Overlay.HelloReceived += OnHello;
        }

        private void OnHello(HelloRequest request)
        {
            HellosSeen++;
            if (RefuseCode != null)
            {
                Host.Overlay.RefuseHello(request, RefuseCode, null);
                return;
            }
            JsonObject o;
            string name = Json.TryParseObject(request.Json, out o) ? o.GetString("name", "") : "";
            SimNode node = Sim.Find(name);
            int slot = -1;
            for (int i = 1; i < Proto.MaxPlayers; i++)
            {
                if (Members[i] == null) { slot = i; break; }
            }
            if (slot < 0 || node == null)
            {
                Host.Overlay.RefuseHello(request, Ddo.RefuseCode.Full, null);
                return;
            }
            int epoch = ++EpochCounter;
            Members[slot] = node;
            Epochs[slot] = epoch;
            Host.Overlay.AcceptHello(request, slot, epoch, "{\"code\":\"\",\"host_name\":\"" + Host.Name + "\"}");
        }

        public static string HelloJson(SimNode node)
        {
            return "{\"proto\":1,\"name\":\"" + node.Name + "\"}";
        }

        public JoinTarget Target(params IPEndPoint[] endPoints)
        {
            JoinTarget t = new JoinTarget();
            t.RoomBits = RoomBits;
            t.EndPoints = endPoints;
            return t;
        }

        /// <summary>Joins through the host's own local endpoint and tells everyone. Returns the slot.</summary>
        public int Join(SimNode guest)
        {
            return Join(guest, Host.Overlay.LocalEndPoint);
        }

        public int Join(SimNode guest, params IPEndPoint[] hostEndPoints)
        {
            int before = guest.Joins.Count;
            guest.Overlay.BeginJoin(Target(hostEndPoints), HelloJson(guest));
            bool done = Sim.RunUntil(delegate { return guest.Joins.Count > before; }, 12000);
            Check.True(done, guest.Name + " got an answer to its join");
            JoinResult r = guest.LastJoin;
            Check.Equal(JoinOutcome.Joined, r.Outcome, guest.Name + " joined");
            SyncPeers();
            return r.Slot;
        }

        public void SyncPeers()
        {
            for (int me = 0; me < Proto.MaxPlayers; me++)
            {
                if (Members[me] == null) continue;
                List<PeerInfo> list = new List<PeerInfo>();
                for (int other = 0; other < Proto.MaxPlayers; other++)
                {
                    if (other == me || Members[other] == null) continue;
                    PeerInfo info = new PeerInfo();
                    info.Slot = other;
                    info.Epoch = Epochs[other];
                    if (other != 0)
                    {
                        List<IPEndPoint> eps = new List<IPEndPoint>();
                        IPEndPoint observed = Host.Overlay.GetObservedEndPoint(other);
                        if (observed != null) eps.Add(observed);
                        IPEndPoint own = Members[other].Overlay.LocalEndPoint;
                        if (ShareLanEndPoints && own != null && NetText.IsPrivate(own.Address) && (observed == null || !observed.Equals(own))) eps.Add(own);
                        info.EndPoints = eps.ToArray();
                    }
                    list.Add(info);
                }
                Members[me].Overlay.SetPeers(list.ToArray());
            }
        }

        public void Forget(int slot)
        {
            Members[slot] = null;
            SyncPeers();
        }

        public int MemberCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < Proto.MaxPlayers; i++) if (Members[i] != null) n++;
                return n;
            }
        }

        /// <summary>True when every member has a verified path to every other member.</summary>
        public bool AllPairsVerified()
        {
            for (int a = 0; a < Proto.MaxPlayers; a++)
            {
                if (Members[a] == null) continue;
                for (int b = 0; b < Proto.MaxPlayers; b++)
                {
                    if (b == a || Members[b] == null) continue;
                    if (Members[a].PathTo(b) == LinkPath.None) return false;
                }
            }
            return true;
        }
    }

    internal static class TestBytes
    {
        public static byte[] Hex(string hex)
        {
            return Bytes.FromHex(hex);
        }

        /// <summary>A frame of the given size whose content says who sent it, for whom, and which number it is.</summary>
        public static byte[] Frame(int sender, int target, uint counter, int size)
        {
            if (size < 20) size = 20;
            byte[] f = new byte[size];
            for (int i = 0; i < size; i++) f[i] = (byte)(i * 31 + counter);
            f[14] = (byte)sender;
            f[15] = (byte)target;
            Bytes.WriteU32(f, 16, counter);
            return f;
        }

        public static string Ascii(byte[] b, int offset, int count)
        {
            return Encoding.ASCII.GetString(b, offset, count);
        }
    }
}
