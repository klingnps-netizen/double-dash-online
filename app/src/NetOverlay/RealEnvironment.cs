using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

namespace Ddo.NetOverlay
{
    /// <summary>The real PC and network: UDP sockets, DNS for the two STUN servers, the network adapters, the router's UPnP service.</summary>
    public sealed class RealEnvironment : INetworkEnvironment
    {
        private readonly ILog log;
        private readonly IClock clock = new SystemClock();
        private readonly IPortMapper mapper;

        public RealEnvironment(ILog log)
        {
            this.log = log ?? NullLog.Instance;
            mapper = new UpnpPortMapper(this.log);
        }

        public IPortMapper PortMapper { get { return mapper; } }

        public ITransport OpenTransport(string bindAddress, int preferredPort, int portCount)
        {
            IPAddress address;
            if (string.IsNullOrEmpty(bindAddress) || !IPAddress.TryParse(bindAddress, out address)) address = IPAddress.Any;
            if (portCount < 1) portCount = 1;
            for (int i = 0; i < portCount; i++)
            {
                int port = preferredPort + i;
                if (port < 1 || port > 65535) break;
                try
                {
                    return new UdpTransport(address, port, log);
                }
                catch (SocketException)
                {
                    // busy or not allowed: try the next one
                }
            }
            throw new IOException("No free network port was found for " + Proto.AppName + ".");
        }

        public IPEndPoint[] ResolveStunServers()
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            string[] names = { Proto.StunServer1, Proto.StunServer2 };
            IAsyncResult[] pending = new IAsyncResult[names.Length];
            int[] ports = new int[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    int colon = names[i].LastIndexOf(':');
                    string host = colon > 0 ? names[i].Substring(0, colon) : names[i];
                    ports[i] = 3478;
                    if (colon > 0) int.TryParse(names[i].Substring(colon + 1), out ports[i]);
                    pending[i] = Dns.BeginGetHostAddresses(host, null, null);
                }
                catch (Exception)
                {
                    pending[i] = null;
                }
            }
            long deadline = clock.NowMs + Proto.StunTimeoutMs;
            for (int i = 0; i < names.Length; i++)
            {
                if (pending[i] == null) continue;
                try
                {
                    long left = deadline - clock.NowMs;
                    if (left < 0) left = 0;
                    if (!pending[i].AsyncWaitHandle.WaitOne((int)left)) continue;
                    IPAddress[] found = Dns.EndGetHostAddresses(pending[i]);
                    for (int k = 0; k < found.Length; k++)
                    {
                        if (found[k].AddressFamily == AddressFamily.InterNetwork)
                        {
                            list.Add(new IPEndPoint(found[k], ports[i]));
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    // no name service: that server simply does not answer
                }
            }
            return list.ToArray();
        }

        public IPAddress[] GetLanAddresses()
        {
            List<IPAddress> withGateway = new List<IPAddress>();
            List<IPAddress> without = new List<IPAddress>();
            ForEachAddress(delegate(UnicastIPAddressInformation info, bool hasGateway)
            {
                (hasGateway ? withGateway : without).Add(info.Address);
            });
            withGateway.AddRange(without);
            return withGateway.ToArray();
        }

        public IPAddress[] GetBroadcastAddresses()
        {
            List<IPAddress> list = new List<IPAddress>();
            ForEachAddress(delegate(UnicastIPAddressInformation info, bool hasGateway)
            {
                IPAddress mask = null;
                try { mask = info.IPv4Mask; }
                catch (Exception) { }
                if (mask == null) return;
                byte[] a = info.Address.GetAddressBytes();
                byte[] m = mask.GetAddressBytes();
                if (a.Length != 4 || m.Length != 4) return;
                if (m[0] == 0 && m[1] == 0 && m[2] == 0 && m[3] == 0) return;
                byte[] b = new byte[4];
                for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
                IPAddress broadcast = new IPAddress(b);
                if (!list.Contains(broadcast)) list.Add(broadcast);
            });
            if (list.Count == 0) list.Add(IPAddress.Broadcast);
            return list.ToArray();
        }

        public IStun CreateStun()
        {
            return new StunClient(clock);
        }

        private delegate void AddressVisitor(UnicastIPAddressInformation info, bool hasGateway);

        private static void ForEachAddress(AddressVisitor visit)
        {
            NetworkInterface[] all;
            try { all = NetworkInterface.GetAllNetworkInterfaces(); }
            catch (Exception) { return; }
            for (int i = 0; i < all.Length; i++)
            {
                try
                {
                    NetworkInterface nic = all[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties props = nic.GetIPProperties();
                    bool hasGateway = false;
                    foreach (GatewayIPAddressInformation g in props.GatewayAddresses)
                    {
                        if (g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork
                            && !g.Address.Equals(IPAddress.Any))
                        {
                            hasGateway = true;
                            break;
                        }
                    }
                    foreach (UnicastIPAddressInformation info in props.UnicastAddresses)
                    {
                        IPAddress a = info.Address;
                        if (a == null || a.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(a)) continue;
                        byte[] b = a.GetAddressBytes();
                        if (b[0] == 169 && b[1] == 254) continue;
                        if (b[0] == 0) continue;
                        visit(info, hasGateway);
                    }
                }
                catch (Exception)
                {
                    // an adapter that cannot be read is skipped
                }
            }
        }

        /// <summary>The home-network address of the adapter that has a gateway (the one a router would forward to), or null.</summary>
        internal static IPAddress FindRoutedAddress()
        {
            IPAddress best = null;
            ForEachAddress(delegate(UnicastIPAddressInformation info, bool hasGateway)
            {
                if (hasGateway && best == null) best = info.Address;
            });
            return best;
        }
    }

    /// <summary>
    /// Router port mapping through the Windows COM object HNetCfg.NATUPnP, late-bound (no reference
    /// needed). Every call runs on its own thread and is abandoned after the timeout, because the COM
    /// object can take several seconds to find (or not find) the router.
    /// NOT exercised by any automated test: tests may not talk to a router.
    /// </summary>
    public sealed class UpnpPortMapper : IPortMapper
    {
        private readonly ILog log;

        public UpnpPortMapper(ILog log)
        {
            this.log = log ?? NullLog.Instance;
        }

        public PortMapResult TryMapUdp(int internalPort, int externalPort, string description, int timeoutMs)
        {
            PortMapResult result = new PortMapResult();
            result.Problem = "The router did not answer in time.";
            PortMapResult worked = null;
            Thread worker = new Thread(delegate()
            {
                PortMapResult r = new PortMapResult();
                try
                {
                    IPAddress local = RealEnvironment.FindRoutedAddress();
                    if (local == null)
                    {
                        r.Problem = "This PC has no home-network connection with a router.";
                    }
                    else
                    {
                        object mappings = GetMappings();
                        if (mappings == null)
                        {
                            r.Problem = "The router does not offer automatic port opening (UPnP is off or missing).";
                        }
                        else
                        {
                            object mapping = mappings.GetType().InvokeMember("Add", BindingFlags.InvokeMethod, null, mappings,
                                new object[] { externalPort, "UDP", internalPort, local.ToString(), true, description ?? Proto.UpnpDescription });
                            r.Mapped = true;
                            r.ExternalPort = externalPort;
                            try
                            {
                                string text = mapping == null ? null
                                    : mapping.GetType().InvokeMember("ExternalIPAddress", BindingFlags.GetProperty, null, mapping, null) as string;
                                IPAddress outside;
                                if (text != null && IPAddress.TryParse(text, out outside)) r.ExternalAddress = outside;
                            }
                            catch (Exception)
                            {
                                // the mapping exists; the router just would not say its address
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    r.Mapped = false;
                    r.Problem = "The router refused to open the port.";
                }
                worked = r;
            });
            worker.IsBackground = true;
            worker.Name = "ddo-upnp";
            try { worker.SetApartmentState(ApartmentState.STA); }
            catch (Exception) { }
            worker.Start();
            if (worker.Join(timeoutMs < 1 ? 1 : timeoutMs) && worked != null) result = worked;
            log.App("overlay", result.Mapped ? "The router opened the port automatically." : "Automatic port opening did not work: " + result.Problem);
            return result;
        }

        public void Unmap(int externalPort)
        {
            Thread worker = new Thread(delegate()
            {
                try
                {
                    object mappings = GetMappings();
                    if (mappings != null)
                    {
                        mappings.GetType().InvokeMember("Remove", BindingFlags.InvokeMethod, null, mappings, new object[] { externalPort, "UDP" });
                    }
                }
                catch (Exception)
                {
                    // nothing mapped, or the router is gone: both are fine
                }
            });
            worker.IsBackground = true;
            worker.Name = "ddo-upnp";
            try { worker.SetApartmentState(ApartmentState.STA); }
            catch (Exception) { }
            worker.Start();
            worker.Join(Proto.UpnpTimeoutMs);
        }

        private static object GetMappings()
        {
            Type type = Type.GetTypeFromProgID("HNetCfg.NATUPnP");
            if (type == null) return null;
            object nat = Activator.CreateInstance(type);
            if (nat == null) return null;
            return type.InvokeMember("StaticPortMappingCollection", BindingFlags.GetProperty, null, nat, null);
        }
    }
}
