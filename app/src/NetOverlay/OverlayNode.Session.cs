using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.NetOverlay
{
    // The live session: peers, session datagrams, relay, game frames, control channel, leaving.
    public sealed partial class OverlayNode
    {
        private sealed class ByeItem
        {
            public byte[] Datagram;
            public IPEndPoint To;
            public long DueMs;
        }

        private readonly List<ByeItem> byeTail = new List<ByeItem>();

        // =====================================================================================
        //  peers
        // =====================================================================================

        // gate held
        private PeerLink NewPeer(int slot, int epoch, bool star, long now)
        {
            PeerLink p = new PeerLink();
            p.Slot = slot;
            p.Epoch = epoch & 0xFFFF;
            p.Star = star;
            p.Tx = new PairCipher(OverlayCrypto.DerivePairKeys(roomSecret, mySlot, slot, myEpoch, epoch));
            p.Rx = new PairCipher(OverlayCrypto.DerivePairKeys(roomSecret, slot, mySlot, epoch, myEpoch));
            p.BornMs = now;
            p.NextProbeMs = now;
            p.PunchUntilMs = now + Proto.PunchDurationMs;
            p.NextPunchRetryMs = now + Proto.PunchRetryMs;
            p.NoPathSinceMs = star ? now : -1;
            if (star) p.Control = new ControlChannel();
            return p;
        }

        private static Candidate FindCandidate(PeerLink p, IPEndPoint ep)
        {
            if (ep == null) return null;
            for (int i = 0; i < p.Cands.Count; i++)
            {
                if (SameEp(p.Cands[i].Ep, ep)) return p.Cands[i];
            }
            return null;
        }

        // gate held. Null if the endpoint is unusable.
        private Candidate AddCandidate(PeerLink p, IPEndPoint ep, bool learned)
        {
            if (ep == null || ep.Port <= 0 || ep.Port > 65535) return null;
            uint value = AddressValue(ep.Address);
            if (value == 0 || value == 0xFFFFFFFFu || (value >> 28) == 0xE) return null;    // any, broadcast, multicast
            Candidate existing = FindCandidate(p, ep);
            if (existing != null) return existing;
            if (p.Cands.Count >= MaxCandidates)
            {
                // Make room: drop the oldest learned endpoint that is neither verified nor in use.
                int drop = -1;
                for (int i = 0; i < p.Cands.Count; i++)
                {
                    Candidate old = p.Cands[i];
                    if (old.Learned && !old.Verified && !SameEp(old.Ep, p.ActiveEp)) { drop = i; break; }
                }
                if (drop < 0) return null;
                p.Cands.RemoveAt(drop);
            }
            Candidate c = new Candidate();
            c.Ep = ep;
            c.Learned = learned;
            p.Cands.Add(c);
            return c;
        }

        // gate held
        private void RemovePeerLocked(int slot)
        {
            PeerLink p = peers[slot];
            if (p == null) return;
            peers[slot] = null;
            p.DisposeKeys();
        }

        private IPEndPoint HostEndPoint()
        {
            if (isHost) return null;
            PeerLink host = peers[Proto.HostSlot];
            return host == null ? null : host.ActiveEp;
        }

        private IPEndPoint PathEndPoint(PeerLink p)
        {
            switch (p.Path)
            {
                case LinkPath.Lan:
                case LinkPath.Direct:
                    return p.ActiveEp;
                case LinkPath.ViaHost:
                    return HostEndPoint();
                default:
                    return null;
            }
        }

        public void SetPeers(PeerInfo[] list)
        {
            lock (gate)
            {
                if (mySlot < 0 || transport == null) return;
                long now = clock.NowMs;
                bool[] listed = new bool[Proto.MaxPlayers];
                if (list != null)
                {
                    for (int i = 0; i < list.Length; i++)
                    {
                        PeerInfo info = list[i];
                        if (info == null || info.Slot < 0 || info.Slot >= Proto.MaxPlayers || info.Slot == mySlot) continue;
                        if (listed[info.Slot]) continue;
                        listed[info.Slot] = true;
                        bool star = isHost || info.Slot == Proto.HostSlot;
                        PeerLink p = peers[info.Slot];
                        if (p != null && p.Epoch != (info.Epoch & 0xFFFF))
                        {
                            // Same slot, new member: new keys, new counters, new channel.
                            IPEndPoint keep = p.Star ? p.ActiveEp : null;
                            RemovePeerLocked(info.Slot);
                            p = null;
                            if (star && keep != null && !isHost)
                            {
                                p = NewPeer(info.Slot, info.Epoch, true, now);
                                p.ActiveEp = keep;
                                AddCandidate(p, keep, false);
                                peers[info.Slot] = p;
                            }
                        }
                        bool created = false;
                        if (p == null)
                        {
                            p = NewPeer(info.Slot, info.Epoch, star, now);
                            peers[info.Slot] = p;
                            created = true;
                        }
                        bool added = false;
                        if (info.EndPoints != null && !(p.Star && p.ActiveEp != null))
                        {
                            for (int k = 0; k < info.EndPoints.Length && k < 6; k++)
                            {
                                IPEndPoint ep = info.EndPoints[k];
                                if (ep == null || SameEp(ep, localEndPoint)) continue;
                                if (FindCandidate(p, ep) != null) continue;
                                if (AddCandidate(p, ep, false) != null) added = true;
                            }
                        }
                        if (p.Star && p.ActiveEp == null && p.Cands.Count > 0) p.ActiveEp = p.Cands[0].Ep;
                        if (created)
                        {
                            if (!p.Star) log.Online("overlay", "Connecting " + PairWords(mySlot, p.Slot) + ".");
                            TickPath(p, now);
                        }
                        else if (added && p.State != PeerLink.Dead && p.Path != LinkPath.Lan && p.Path != LinkPath.Direct)
                        {
                            // A new place to try: punch again now.
                            p.PunchUntilMs = now + Proto.PunchDurationMs;
                            p.NextPunchRetryMs = now + Proto.PunchRetryMs;
                            p.NextProbeMs = now;
                        }
                    }
                }
                for (int slot = 0; slot < Proto.MaxPlayers; slot++)
                {
                    if (peers[slot] == null || listed[slot]) continue;
                    if (!isHost && slot == Proto.HostSlot) continue;     // a guest never forgets the host this way
                    RemovePeerLocked(slot);
                }
            }
            Flush();
        }

        public void SetMatch(int newMatch)
        {
            lock (gate)
            {
                match = newMatch;
            }
        }

        /// <summary>
        /// The integrator's word on the room phase (CONTRACTS.md 6.4 rule 4). Until it has been
        /// called once, "no game frame for IdleForRetryMs" stands in for "in the lobby".
        /// </summary>
        public void SetLobby(bool inLobby)
        {
            lock (gate)
            {
                lobbyState = inLobby ? 1 : 0;
            }
        }

        public void LeaveSession()
        {
            lock (gate)
            {
                if (joining != null) CancelJoinLocked();
                LeaveSessionLocked(false);
            }
            Flush();
        }

        // gate held. BYE goes out once now and twice more a little later (all at once when closing).
        private void LeaveSessionLocked(bool closing)
        {
            if (mySlot < 0) return;
            long now = clock.NowMs;
            if (transport != null)
            {
                IPEndPoint hostEp = HostEndPoint();
                // The host last: a BYE for a pair that goes through the host has to pass the host
                // before the host hears that this member is gone.
                for (int slot = Proto.MaxPlayers - 1; slot >= 0; slot--)
                {
                    PeerLink p = peers[slot];
                    if (p == null || p.State == PeerLink.Dead || p.Tx == null) continue;
                    IPEndPoint to = p.Star ? p.ActiveEp : (PathEndPoint(p) ?? hostEp);
                    if (to == null) continue;
                    byte[] bye = SealFor(p, Wire.TypeBye, null, 0, 0);
                    SendRaw(bye, to);
                    for (int i = 1; i < Proto.ByeRepeat; i++)
                    {
                        ByeItem item = new ByeItem();
                        item.Datagram = bye;
                        item.To = to;
                        item.DueMs = now + (i == 1 ? 20 : 20 + 40 * (i - 1));
                        byeTail.Add(item);
                    }
                }
            }
            for (int slot = 0; slot < Proto.MaxPlayers; slot++) RemovePeerLocked(slot);
            if (roomSecret != null) Array.Clear(roomSecret, 0, roomSecret.Length);
            roomSecret = null;
            mySlot = -1;
            lobbyState = -1;
            myEpoch = 0;
            isHost = false;
            match = 0;
            hostJoinKeys = null;
            hellosByNonce.Clear();
            hellosById.Clear();
            sources.Clear();
            lanAnnouncementBytes = null;
            log.Online("overlay", "Left the room.");
            if (closing) FlushByeTail();
        }

        private void TickByeTail(long now)
        {
            if (byeTail.Count == 0) return;
            for (int i = byeTail.Count - 1; i >= 0; i--)
            {
                if (now < byeTail[i].DueMs) continue;
                SendRaw(byeTail[i].Datagram, byeTail[i].To);
                byeTail.RemoveAt(i);
            }
        }

        private void FlushByeTail()
        {
            for (int i = 0; i < byeTail.Count; i++) SendRaw(byeTail[i].Datagram, byeTail[i].To);
            byeTail.Clear();
        }

        // =====================================================================================
        //  sending
        // =====================================================================================

        // gate held
        private byte[] SealFor(PeerLink p, byte type, byte[] payload, int offset, int count)
        {
            p.SendSeq++;
            return p.Tx.Seal(type, mySlot, p.Slot, myEpoch, match, p.SendSeq, payload, offset, count);
        }

        public void SendFrame(int targetMask, byte[] frame, bool duplicate)
        {
            if (frame == null) return;
            lock (gate)
            {
                if (mySlot < 0 || transport == null) return;
                if (frame.Length > Proto.MaxGameFrameBytes || frame.Length < Proto.MinGameFrameBytes)
                {
                    framesTooBig++;
                    if (!tooBigLogged)
                    {
                        tooBigLogged = true;
                        log.App("overlay", "A game frame of " + frame.Length + " bytes was dropped (the limit is " + Proto.MaxGameFrameBytes + ").");
                    }
                    return;
                }
                long now = clock.NowMs;
                for (int slot = 0; slot < Proto.MaxPlayers; slot++)
                {
                    if ((targetMask & (1 << slot)) == 0 || slot == mySlot) continue;
                    PeerLink p = peers[slot];
                    if (p == null || p.State == PeerLink.Dead) continue;
                    IPEndPoint to = PathEndPoint(p);
                    if (to == null)
                    {
                        framesNoPath++;
                        continue;
                    }
                    byte[] d = SealFor(p, Wire.TypeFrame, frame, 0, frame.Length);
                    SendRaw(d, to);
                    if (duplicate) SendRaw(d, to);
                    p.FramesSent++;
                    lastFrameMs = now;
                }
            }
        }

        public bool SendControl(int toSlot, string json)
        {
            bool ok;
            lock (gate)
            {
                if (mySlot < 0 || transport == null || toSlot < 0 || toSlot >= Proto.MaxPlayers || toSlot == mySlot) return false;
                if (!isHost && toSlot != Proto.HostSlot) return false;
                PeerLink p = peers[toSlot];
                if (p == null || p.Control == null || p.State == PeerLink.Dead) return false;
                ok = p.Control.Enqueue(json);
                if (ok) PumpControl(p, clock.NowMs);
            }
            return ok;
        }

        // gate held: send whatever the control channel says is due.
        private void PumpControl(PeerLink p, long now)
        {
            if (p.Control == null || !p.Control.HasWork) return;
            scratchUnits.Clear();
            p.Control.CollectDue(now, scratchUnits);
            for (int i = 0; i < scratchUnits.Count; i++)
            {
                byte[] unit = scratchUnits[i];
                SendRaw(SealFor(p, Wire.TypeControl, unit, 0, unit.Length), p.ActiveEp);
            }
            scratchUnits.Clear();
        }

        // =====================================================================================
        //  receiving session datagrams
        // =====================================================================================

        // gate held
        private void OnSession(byte[] d, IPEndPoint from, ref byte[] frameOut, ref int frameSlot)
        {
            if (d.Length < Wire.HeaderBytes + Wire.TagBytes)
            {
                counters.BadMagicOrSize++;
                return;
            }
            if (mySlot < 0)
            {
                counters.UnknownSenderOrEpoch++;
                return;
            }
            byte type = d[Wire.OffType];
            int sender = d[Wire.OffSender];
            int receiver = d[Wire.OffReceiver];
            if (receiver != mySlot)
            {
                Relay(d, from, sender, receiver);
                return;
            }
            PeerLink p = sender < Proto.MaxPlayers ? peers[sender] : null;
            if (p == null || p.Rx == null || Bytes.ReadU16(d, Wire.OffEpoch) != p.Epoch)
            {
                counters.UnknownSenderOrEpoch++;
                return;
            }
            ulong sequence = Bytes.ReadU64(d, Wire.OffSequence);
            // CONTRACTS.md 4.3: the tag first, then the replay check. Nothing unauthenticated touches the window.
            if (!p.Rx.VerifyTag(d))
            {
                counters.FailedAuthentication++;
                return;
            }
            if (!p.Replay.IsFresh(sequence))
            {
                counters.Replayed++;
                p.RepeatsDropped++;
                return;
            }
            p.Replay.Mark(sequence);
            if (p.State == PeerLink.Dead) return;
            byte[] payload = p.Rx.Decrypt(d);

            long now = clock.NowMs;
            p.LastHeardMs = now;
            if (p.State == PeerLink.LostSilent)
            {
                p.State = PeerLink.Alive;
                log.Online("overlay", LogFormat.Player(p.Slot) + " is answering again.");
            }

            IPEndPoint hostEp = HostEndPoint();
            bool viaHost = !p.Star && SameEp(from, hostEp);
            if (p.Star)
            {
                if (!SameEp(from, p.ActiveEp))
                {
                    // The star link follows the source of the latest authenticated datagram.
                    p.ActiveEp = from;
                    p.Cands.Clear();
                    AddCandidate(p, from, true);
                }
                if (!p.Confirmed)
                {
                    p.Confirmed = true;
                    if (p.Path == LinkPath.None)
                    {
                        p.LastPathPongMs = now;
                        SetPath(p, NetText.IsPrivate(from.Address) ? LinkPath.Lan : LinkPath.Direct);
                    }
                }
            }
            else if (!viaHost)
            {
                // It came straight from the peer: that is where the peer is (rule 3). Verify it.
                bool directNow = p.Path == LinkPath.Lan || p.Path == LinkPath.Direct;
                Candidate c = FindCandidate(p, from);
                bool hint = false;
                if (c == null)
                {
                    c = AddCandidate(p, from, true);
                    hint = c != null;
                }
                else if (!c.Verified && !directNow)
                {
                    hint = true;
                }
                if (hint && now - p.LastHintMs >= 5000)
                {
                    p.LastHintMs = now;
                    if (p.PunchUntilMs < now + 2000) p.PunchUntilMs = now + 2000;
                    p.NextProbeMs = now;
                }
            }

            switch (type)
            {
                case Wire.TypeFrame:
                    if (payload.Length < Proto.MinGameFrameBytes || payload.Length > Proto.MaxGameFrameBytes)
                    {
                        malformedPayloads++;
                        return;
                    }
                    if (Bytes.ReadU16(d, Wire.OffMatch) != (match & 0xFFFF))
                    {
                        counters.WrongMatch++;
                        return;
                    }
                    p.FramesReceived++;
                    lastFrameMs = now;
                    frameOut = payload;
                    frameSlot = sender;
                    return;

                case Wire.TypePing:
                    if (payload.Length != 12)
                    {
                        malformedPayloads++;
                        return;
                    }
                    // Back to where it came from (through the host if it came through the host).
                    SendRaw(SealFor(p, Wire.TypePong, payload, 0, 12), from);
                    return;

                case Wire.TypePong:
                    if (payload.Length != 12)
                    {
                        malformedPayloads++;
                        return;
                    }
                    OnPong(p, payload, from, viaHost, now);
                    return;

                case Wire.TypeControl:
                    OnControl(p, payload, now);
                    return;

                case Wire.TypeAck:
                    if (p.Control == null || !p.Control.OnAck(payload))
                    {
                        malformedPayloads++;
                        return;
                    }
                    PumpControl(p, now);
                    return;

                case Wire.TypeBye:
                    {
                        int slot = p.Slot;
                        p.State = PeerLink.Dead;
                        if (p.Control != null) p.Control.DiscardOutgoing();
                        SetPath(p, LinkPath.None);
                        log.Online("overlay", LogFormat.Player(slot) + " left.");
                        Post(delegate
                        {
                            Action<int, string> handler = PeerLost;
                            if (handler != null) handler(slot, "bye");
                        });
                        return;
                    }

                default:
                    malformedPayloads++;
                    return;
            }
        }

        // gate held
        private void OnControl(PeerLink p, byte[] payload, long now)
        {
            if (p.Control == null)
            {
                malformedPayloads++;      // control only travels between the host and a guest
                return;
            }
            List<string> delivered = new List<string>();
            long brokenBefore = p.Control.BrokenMessages;
            byte[] ack = p.Control.OnControl(payload, delivered);
            if (ack == null)
            {
                malformedPayloads++;
                return;
            }
            if (p.Control.BrokenMessages != brokenBefore) malformedPayloads++;
            SendRaw(SealFor(p, Wire.TypeAck, ack, 0, ack.Length), p.ActiveEp);
            if (delivered.Count == 0) return;
            int slot = p.Slot;
            for (int i = 0; i < delivered.Count; i++)
            {
                string json = delivered[i];
                Post(delegate
                {
                    ControlHandler handler = ControlReceived;
                    if (handler != null) handler(slot, json);
                });
            }
        }

        // gate held. The host forwards, unchanged and unread, between two members of its own room.
        private void Relay(byte[] d, IPEndPoint from, int sender, int receiver)
        {
            if (!isHost || sender >= Proto.MaxPlayers || receiver >= Proto.MaxPlayers || sender == receiver)
            {
                if (isHost) counters.RelayRefused++;
                else counters.UnknownSenderOrEpoch++;
                return;
            }
            PeerLink s = peers[sender];
            PeerLink r = peers[receiver];
            // A sender that said BYE to the host stays a member until the room forgets it (SetPeers):
            // its BYE to the other members may still be on its way through here.
            if (s == null || r == null || r.State == PeerLink.Dead
                || r.ActiveEp == null || !SameEp(from, s.ActiveEp) || d.Length > Proto.MaxDatagramBytes)
            {
                counters.RelayRefused++;
                return;
            }
            counters.RelayedForOthers++;
            SendRaw(d, r.ActiveEp);
        }

        // =====================================================================================
        //  stats
        // =====================================================================================

        public LinkStats GetLinkStats(int slot)
        {
            lock (gate)
            {
                if (slot < 0 || slot >= Proto.MaxPlayers) return null;
                PeerLink p = peers[slot];
                return p == null ? null : StatsOf(p);
            }
        }

        public LinkStats[] GetAllLinkStats()
        {
            lock (gate)
            {
                List<LinkStats> list = new List<LinkStats>();
                for (int slot = 0; slot < Proto.MaxPlayers; slot++)
                {
                    if (peers[slot] != null) list.Add(StatsOf(peers[slot]));
                }
                return list.ToArray();
            }
        }

        private static LinkStats StatsOf(PeerLink p)
        {
            LinkStats s = new LinkStats();
            s.Slot = p.Slot;
            s.Path = p.Path;
            s.Verified = p.Path != LinkPath.None;
            s.RttMs = p.Rtt < 0 ? -1 : (int)Math.Round(p.Rtt);
            s.JitterMs = (int)Math.Round(p.Jitter);
            s.LossPercent = p.Loss.Percent;
            s.LastHeardMs = p.LastHeardMs;
            s.FramesSent = p.FramesSent;
            s.FramesReceived = p.FramesReceived;
            s.RepeatsDropped = p.RepeatsDropped;
            return s;
        }

        public IPEndPoint GetObservedEndPoint(int slot)
        {
            lock (gate)
            {
                if (slot < 0 || slot >= Proto.MaxPlayers) return null;
                PeerLink p = peers[slot];
                if (p == null) return null;
                if (p.Star) return p.ActiveEp;
                return (p.Path == LinkPath.Lan || p.Path == LinkPath.Direct) ? p.ActiveEp : null;
            }
        }
    }
}
