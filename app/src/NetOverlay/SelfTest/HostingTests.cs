using System;
using System.Net;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>
    /// Can friends get in? What the connection test promises a host, checked against what really happens to a
    /// friend behind another home router (review finding of 2026-12-31: "Probably fine" for a closed router).
    /// </summary>
    internal static class HostingTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("hosting_a_closed_router_promises_nothing", ClosedRouter);
            t.Add("hosting_the_advice_works_on_every_router", AdviceWorks);
            t.Add("hosting_an_open_room_keeps_the_way_in_open", KeepsOpen);
        }

        private static IPEndPoint Ep(string text)
        {
            return EndPointText.FromWire(text);
        }

        /// <summary>A host and a friend, each behind a home router, and two servers for the connection test.</summary>
        private sealed class TwoHomes
        {
            public const string HostOutside = "203.0.113.30";

            public readonly Sim Sim;
            public readonly FakeStunServer[] Servers;
            public readonly FakeNatRouter Router;
            public readonly MeshTests.CapturingEnvironment HostEnv;
            public readonly SimNode Host;
            public readonly SimNode Friend;
            public MiniRoom Room;

            public TwoHomes(int seed, FakeNatKind kind, IPortMapper mapper)
            {
                Sim = new Sim(seed);
                LinkImpairment imp = new LinkImpairment();
                imp.DelayMs = 10;
                Sim.Net.SetDefault(imp);
                Servers = new FakeStunServer[]
                {
                    new FakeStunServer(Sim.Net, Ep("198.51.100.1:19302"), true),
                    new FakeStunServer(Sim.Net, Ep("198.51.100.2:3478"), true)
                };
                IPEndPoint[] servers = { Servers[0].EndPoint, Servers[1].EndPoint };
                Router = new FakeNatRouter(Sim.Net, IPAddress.Parse(HostOutside), kind, false);
                HostEnv = new MeshTests.CapturingEnvironment(Router.CreateEnvironment(IPAddress.Parse("192.168.3.10"), new StunClient(Sim.Clock), mapper, servers));
                Host = Sim.AddNode("host", HostEnv);
                FakeNatRouter other = new FakeNatRouter(Sim.Net, IPAddress.Parse("203.0.113.20"), FakeNatKind.PortRestricted, false);
                Friend = Sim.AddNode("friend", other.CreateEnvironment(IPAddress.Parse("192.168.2.20"), null, null, null));
            }

            public int Asked { get { return Servers[0].Requests + Servers[1].Requests; } }

            public ConnectionReport Test()
            {
                int before = Host.Reports.Count;
                Host.Overlay.BeginConnectionTest();
                DateTime limit = DateTime.UtcNow.AddSeconds(10);
                while (Host.Reports.Count == before && DateTime.UtcNow < limit)
                {
                    Sim.Run(25);
                    System.Threading.Thread.Sleep(1);
                }
                Check.Equal(before + 1, Host.Reports.Count, "the connection test completes");
                return Host.Reports[before];
            }

            /// <summary>The friend types the room code made from this report (null: there was none to make).</summary>
            public JoinOutcome TypesTheCode(ConnectionReport report)
            {
                Check.True(RoomCode.CanEncode(report.PublicEndPoint), "a room code can be made");
                JoinTarget target;
                Check.True(RoomCode.TryDecode(RoomCode.Encode(report.PublicEndPoint, Room.RoomBits), out target), "and read");
                int before = Friend.Joins.Count;
                Friend.Overlay.BeginJoin(target, MiniRoom.HelloJson(Friend));
                Check.True(Sim.RunUntil(delegate { return Friend.Joins.Count > before; }, 12000), "the friend gets an answer or gives up");
                return Friend.Joins[before].Outcome;
            }

            public void Close()
            {
                Sim.CheckNoHandlerFaults();
                Sim.CloseAll();
            }
        }

        private static string All(ConnectionReport r)
        {
            return r.Headline + " " + string.Join(" ", r.Details);
        }

        private static void PromisesNothing(ConnectionReport r, string what)
        {
            Check.Equal(HostAbility.Unlikely, r.CanHost, what + ": no promise");
            Check.False(r.UpnpMapped, what + ": not mapped");
            Check.Contains(r.Headline, "orward UDP port 47820 to this PC", what + ": the headline says what to do");
            Check.Contains(r.Headline, "et a friend host", what + ": and what else is possible");
            Check.True(All(r).IndexOf("Probably fine", StringComparison.Ordinal) < 0, what + ": nothing is called fine");
        }

        private static void ClosedRouter()
        {
            // The usual home router, without UPnP: it lets nobody in whom this PC has not asked first.
            TwoHomes w = new TwoHomes(71, FakeNatKind.PortRestricted, new FakePortMapper(false, null));
            ConnectionReport r = w.Test();
            w.Room = new MiniRoom(w.Sim, w.Host);
            Check.Equal(JoinOutcome.NoAnswer, w.TypesTheCode(r), "a friend does not get in");
            Check.Equal(0, w.Room.HellosSeen, "the router threw everything away");
            Check.Equal(NatKind.Easy, r.Nat, "both servers saw the same");
            PromisesNothing(r, "closed router");
            Check.Contains(r.Headline, "did not open the port", "and why");
            Check.Contains(All(r), "yourself", "somebody who has forwarded the port is told that the test cannot see it");

            // The host does what the headline says; the same code works now.
            w.Router.Forward(47820, w.HostEnv.Transport);
            Check.Equal(JoinOutcome.Joined, w.TypesTheCode(r), "with the port forwarded the friend gets in");
            w.Close();
        }

        private static void AdviceWorks()
        {
            FakeNatKind[] kinds = { FakeNatKind.PortRestricted, FakeNatKind.FullCone, FakeNatKind.Symmetric };
            for (int i = 0; i < kinds.Length; i++)
            {
                string what = kinds[i].ToString();
                TwoHomes w = new TwoHomes(72 + i, kinds[i], new FakePortMapper(false, null));
                w.Router.Forward(47820, w.HostEnv.Transport);
                ConnectionReport r = w.Test();
                Check.Equal(kinds[i] == FakeNatKind.Symmetric ? NatKind.Difficult : NatKind.Easy, r.Nat, what + ": kind");
                PromisesNothing(r, what);
                Check.Equal(TwoHomes.HostOutside + ":47820", r.PublicEndPoint.ToString(), what + ": friends are sent to the port that the headline names");
                w.Room = new MiniRoom(w.Sim, w.Host);
                Check.Equal(JoinOutcome.Joined, w.TypesTheCode(r), what + ": the friend gets in");
                w.Close();
            }
        }

        private static void KeepsOpen()
        {
            // A router that lets everybody in, but forgets a port that has been silent for 30 s, as many do.
            TwoHomes w = new TwoHomes(75, FakeNatKind.FullCone, new FakePortMapper(false, null));
            w.Router.Clock = w.Sim.Clock;
            w.Router.ForgetAfterMs = 30000;
            ConnectionReport r = w.Test();
            PromisesNothing(r, "no test can tell such a router from a closed one");
            int asked = w.Asked;
            w.Sim.Run(25000);
            Check.Equal(asked, w.Asked, "no room, nothing sent");
            w.Room = new MiniRoom(w.Sim, w.Host);
            w.Sim.Run(100000);
            Check.True(w.Router.MappingCount == 1, "the router still knows this PC");
            Check.True(w.Asked - asked >= 4 && w.Asked - asked <= 7, "one small question about every 20 s: " + (w.Asked - asked) + " in 100 s");
            Check.Equal(0L, w.Host.Overlay.GetCounters().BadMagicOrSize, "the answers are not counted as garbage");
            Check.Equal(JoinOutcome.Joined, w.TypesTheCode(r), "a friend who comes minutes later gets in");
            Check.Equal(1, w.Host.Reports.Count, "all this is no new connection test");
            w.Host.Overlay.LeaveSession();
            asked = w.Asked;
            w.Sim.Run(60000);
            Check.Equal(asked, w.Asked, "the room is closed: nothing more is sent");
            w.Close();

            // Where the router opened the port there is nothing to keep open.
            TwoHomes m = new TwoHomes(76, FakeNatKind.PortRestricted, new FakePortMapper(true, IPAddress.Parse(TwoHomes.HostOutside)));
            r = m.Test();
            Check.Equal(HostAbility.Yes, r.CanHost, "mapped");
            asked = m.Asked;
            m.Room = new MiniRoom(m.Sim, m.Host);
            m.Sim.Run(60000);
            Check.Equal(asked, m.Asked, "an open port: nobody is asked again");
            m.Close();
        }
    }
}
