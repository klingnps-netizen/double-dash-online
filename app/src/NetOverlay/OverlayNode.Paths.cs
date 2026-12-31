using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.NetOverlay
{
    // Paths between members (CONTRACTS.md 6.4): punch, then via the host; pings, round trip, loss; peers going silent.
    //
    // One "probe" is one sealed PING (one sequence number) sent as the same bytes to every place it
    // is worth trying: the path in use, every candidate endpoint while punching, and the host for
    // relaying when that path is allowed. The peer answers the first copy it gets (the others are
    // repeats and are dropped), and the place the PONG comes back from is the place that works.
    // So trying extra places never shows up as loss on a link that is already working.
    public sealed partial class OverlayNode
    {
        // gate held
        private void SetPath(PeerLink p, LinkPath path)
        {
            if (p.Path == path) return;
            p.Path = path;
            int slot = p.Slot;
            string pair = PairWords(mySlot, slot);
            string rtt = p.Rtt >= 0 ? " (round trip " + (int)Math.Round(p.Rtt) + " ms)" : "";
            switch (path)
            {
                case LinkPath.Lan:
                    log.Online("overlay", pair + " are connected on the home network" + rtt + ".");
                    break;
                case LinkPath.Direct:
                    log.Online("overlay", pair + " are connected directly" + rtt + ".");
                    break;
                case LinkPath.ViaHost:
                    log.Online("overlay", pair + " are connected through the host" + rtt + ".");
                    break;
                default:
                    log.Online("overlay", pair + " are not connected at the moment.");
                    break;
            }
            Post(delegate
            {
                Action<int, LinkPath> handler = PathChanged;
                if (handler != null) handler(slot, path);
            });
        }

        // gate held
        private void TickPeers(long now)
        {
            if (mySlot < 0) return;
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                PeerLink p = peers[slot];
                if (p == null || p.State == PeerLink.Dead) continue;

                // The host forgets an accepted guest that never says anything authenticated.
                if (isHost && !p.Confirmed && p.AcceptedMs >= 0 && now - p.AcceptedMs >= Proto.JoinConfirmMs)
                {
                    RemovePeerLocked(slot);
                    log.Online("overlay", LogFormat.Player(slot) + " never finished joining.");
                    PostPeerLost(slot, "silent");
                    continue;
                }

                long heard = p.LastHeardMs > p.BornMs ? p.LastHeardMs : p.BornMs;
                if (p.State == PeerLink.Alive && now - heard >= Proto.PeerSilenceMs)
                {
                    p.State = PeerLink.LostSilent;
                    p.NoPathSinceMs = now;
                    SetPath(p, LinkPath.None);
                    log.Online("overlay", LogFormat.Player(slot) + " lost connection (no data for " + (Proto.PeerSilenceMs / 1000) + " seconds).");
                    PostPeerLost(slot, "silent");
                }

                if (p.Control != null)
                {
                    if (p.Control.HasGivenUp(now))
                    {
                        bool report = p.State == PeerLink.Alive;
                        p.Control.DiscardOutgoing();
                        p.State = PeerLink.Dead;
                        SetPath(p, LinkPath.None);
                        if (report)
                        {
                            log.Online("overlay", LogFormat.Player(slot) + " lost connection (room messages were not acknowledged for "
                                + (Proto.ControlGiveUpMs / 1000) + " seconds).");
                            PostPeerLost(slot, "control");
                        }
                        continue;
                    }
                    PumpControl(p, now);
                }

                p.Loss.Tick(now, p.Replay);
                TickPath(p, now);
            }
        }

        private void PostPeerLost(int slot, string reason)
        {
            Post(delegate
            {
                Action<int, string> handler = PeerLost;
                if (handler != null) handler(slot, reason);
            });
        }

        // gate held
        private void TickPath(PeerLink p, long now)
        {
            bool direct = p.Path == LinkPath.Lan || p.Path == LinkPath.Direct;

            // ---- a verified path that stopped answering falls back ----
            if (direct && now - p.LastPathPongMs >= PathDeadMs)
            {
                Candidate active = FindCandidate(p, p.ActiveEp);
                if (active != null) active.Verified = false;
                direct = false;
                p.Rtt = -1;
                p.Jitter = 0;
                if (!p.Star && p.ViaHostPongMs >= 0 && now - p.ViaHostPongMs <= StandbyFreshMs)
                {
                    p.LastPathPongMs = p.ViaHostPongMs;
                    p.NoPathSinceMs = now;
                    SetPath(p, LinkPath.ViaHost);
                }
                else
                {
                    p.NoPathSinceMs = now;
                    SetPath(p, LinkPath.None);
                }
            }
            else if (p.Path == LinkPath.ViaHost && now - p.LastPathPongMs >= PathDeadMs)
            {
                p.Rtt = -1;
                p.Jitter = 0;
                p.NoPathSinceMs = now;
                SetPath(p, LinkPath.None);
            }

            bool punching = now < p.PunchUntilMs;

            // ---- the first punch is over and nothing answered: the via-host path may be tried now ----
            if (!p.Star && !direct && !punching && p.NoPathSinceMs < 0)
            {
                p.NoPathSinceMs = now;
                p.NextProbeMs = now;
            }

            // ---- a pair without a direct path tries again every 30 s (only while no game is running, unless it has no path at all) ----
            if (!p.Star && !direct && !punching && p.Cands.Count > 0 && now >= p.NextPunchRetryMs)
            {
                // lobbyState: -1 = the integrator never said (fall back to "no game frame for a while"),
                // 0 = a match is on (never punch for a pair that has a working path), 1 = in the lobby.
                bool idle = lobbyState < 0 ? now - lastFrameMs >= IdleForRetryMs : lobbyState == 1;
                if (p.Path == LinkPath.None || idle)
                {
                    p.PunchUntilMs = now + Proto.PunchDurationMs;
                    p.NextProbeMs = now;
                    punching = true;
                }
                p.NextPunchRetryMs = now + Proto.PunchRetryMs;
            }

            if (now < p.NextProbeMs) return;

            scratchDests.Clear();
            bool via = false;
            int interval = Proto.PingIntervalMs;

            if (p.Star)
            {
                if (p.Path != LinkPath.None)
                {
                    scratchDests.Add(p.ActiveEp);
                }
                else
                {
                    AddCandidateDests(p);
                    long since = p.NoPathSinceMs > p.BornMs ? p.NoPathSinceMs : p.BornMs;
                    if (now - since < Proto.PunchDurationMs) interval = Proto.PunchIntervalMs;
                }
            }
            else if (direct)
            {
                scratchDests.Add(p.ActiveEp);
                if (punching)
                {
                    AddCandidateDests(p);
                    interval = Proto.PunchIntervalMs;
                }
                if (now - p.LastPathPongMs >= StandbyAfterMs) via = true;
            }
            else if (p.Path == LinkPath.ViaHost)
            {
                via = true;
                if (punching)
                {
                    AddCandidateDests(p);
                    interval = Proto.PunchIntervalMs;
                }
            }
            else if (p.NoPathSinceMs < 0)
            {
                // first punch: direct only
                AddCandidateDests(p);
                interval = Proto.PunchIntervalMs;
            }
            else
            {
                via = true;
                if (punching) AddCandidateDests(p);
                if (punching || now - p.NoPathSinceMs < Proto.RelayVerifyMs) interval = Proto.PunchIntervalMs;
            }

            IPEndPoint hostEp = via ? HostEndPoint() : null;
            if (hostEp == null) via = false;
            p.NextProbeMs = now + interval;
            if (scratchDests.Count == 0 && !via) return;

            uint id = ++p.NextPingId;
            byte[] payload = new byte[12];
            Bytes.WriteU32(payload, 0, id);
            Bytes.WriteU64(payload, 4, (ulong)now);
            byte[] ping = SealFor(p, Wire.TypePing, payload, 0, 12);
            for (int i = 0; i < scratchDests.Count; i++) SendRaw(ping, scratchDests[i]);
            if (via) SendRaw(ping, hostEp);

            PingRecord record = new PingRecord();
            record.SentMs = now;
            record.Dests = scratchDests.ToArray();
            record.Via = via;
            if (p.Pings.Count >= 64) PrunePings(p, now);
            p.Pings[id] = record;
            scratchDests.Clear();
        }

        // Home-network candidates first, so that copy tends to arrive (and be answered) first.
        private void AddCandidateDests(PeerLink p)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < p.Cands.Count; i++)
                {
                    IPEndPoint ep = p.Cands[i].Ep;
                    bool isPrivate = NetText.IsPrivate(ep.Address);
                    if ((pass == 0) != isPrivate) continue;
                    bool have = false;
                    for (int k = 0; k < scratchDests.Count; k++)
                    {
                        if (SameEp(scratchDests[k], ep)) { have = true; break; }
                    }
                    if (!have) scratchDests.Add(ep);
                }
            }
        }

        private static void PrunePings(PeerLink p, long now)
        {
            List<uint> old = new List<uint>();
            foreach (KeyValuePair<uint, PingRecord> pair in p.Pings)
            {
                if (now - pair.Value.SentMs > 5000) old.Add(pair.Key);
            }
            for (int i = 0; i < old.Count; i++) p.Pings.Remove(old[i]);
            if (p.Pings.Count >= 256) p.Pings.Clear();
        }

        // gate held
        private void OnPong(PeerLink p, byte[] payload, IPEndPoint from, bool viaHost, long now)
        {
            uint id = Bytes.ReadU32(payload, 0);
            PingRecord record;
            if (!p.Pings.TryGetValue(id, out record)) return;
            if (Bytes.ReadU64(payload, 4) != (ulong)record.SentMs) return;
            p.Pings.Remove(id);
            double sample = now - record.SentMs;
            if (sample < 0) sample = 0;

            if (p.Star)
            {
                p.LastPathPongMs = now;
                Candidate c = FindCandidate(p, from);
                if (c != null) { c.Verified = true; c.LastPongMs = now; }
                if (p.Path == LinkPath.None)
                {
                    p.Rtt = -1;
                    UpdateRtt(p, sample);
                    SetPath(p, NetText.IsPrivate(from.Address) ? LinkPath.Lan : LinkPath.Direct);
                }
                else
                {
                    UpdateRtt(p, sample);
                }
                return;
            }

            bool direct = p.Path == LinkPath.Lan || p.Path == LinkPath.Direct;
            if (viaHost)
            {
                if (!record.Via) return;
                p.ViaHostPongMs = now;
                if (p.Path == LinkPath.ViaHost)
                {
                    p.LastPathPongMs = now;
                    UpdateRtt(p, sample);
                }
                else if (p.Path == LinkPath.None && p.NoPathSinceMs >= 0)
                {
                    p.LastPathPongMs = now;
                    p.Rtt = -1;
                    UpdateRtt(p, sample);
                    SetPath(p, LinkPath.ViaHost);
                }
                return;
            }

            bool sentThere = false;
            for (int i = 0; i < record.Dests.Length; i++)
            {
                if (SameEp(record.Dests[i], from)) { sentThere = true; break; }
            }
            if (!sentThere) return;
            Candidate cand = FindCandidate(p, from);
            if (cand == null) return;
            cand.Verified = true;
            cand.LastPongMs = now;

            if (direct && SameEp(p.ActiveEp, cand.Ep))
            {
                p.LastPathPongMs = now;
                UpdateRtt(p, sample);
            }
            else if (!direct)
            {
                p.ActiveEp = cand.Ep;
                p.LastPathPongMs = now;
                p.Rtt = -1;
                UpdateRtt(p, sample);
                SetPath(p, NetText.IsPrivate(cand.Ep.Address) ? LinkPath.Lan : LinkPath.Direct);
            }
            else if (p.Path == LinkPath.Direct && NetText.IsPrivate(cand.Ep.Address))
            {
                // Both an internet and a home-network endpoint answer: prefer the home network.
                p.ActiveEp = cand.Ep;
                p.LastPathPongMs = now;
                p.Rtt = -1;
                UpdateRtt(p, sample);
                SetPath(p, LinkPath.Lan);
            }
        }

        internal const int WarmUpSamples = 4;

        internal static void UpdateRtt(PeerLink p, double sample)
        {
            if (p.Rtt < 0)
            {
                p.Rtt = sample;
                p.Jitter = 0;
                p.RttSamples = 1;
                return;
            }
            if (p.RttSamples < WarmUpSamples)
            {
                // The first answers on a new path are slow for reasons that have nothing to do with
                // the path (first use of the cipher code, the router learning the mapping). Smoothing
                // would keep such a figure on screen for half a minute, so the best of the first few
                // answers wins instead.
                p.RttSamples++;
                if (sample < p.Rtt)
                {
                    p.Rtt = sample;
                    return;
                }
            }
            double deviation = Math.Abs(sample - p.Rtt);
            p.Rtt += (sample - p.Rtt) / 8.0;
            p.Jitter += (deviation - p.Jitter) / 4.0;
        }
    }
}
