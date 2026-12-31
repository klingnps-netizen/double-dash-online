using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.NetOverlay
{
    // The join handshake: HELLO / REFUSE / JOINED (CONTRACTS.md 6.1 - 6.3).
    public sealed partial class OverlayNode
    {
        private sealed class HelloEntry
        {
            public long Id;
            public ulong Nonce;
            public IPEndPoint From;
            public byte[] Answer;       // the JOINED or REFUSE bytes once answered
            public long CreatedMs;
        }

        private sealed class SourceRecord
        {
            public int Failures;
            public long WindowStartMs;
            public long BannedUntilMs = long.MinValue / 2;
            public long LastVersionRefuseMs = long.MinValue / 2;
            public long LastSeenMs;
        }

        private sealed class JoinAttempt
        {
            public byte[] Nonce;
            public byte[] Hello;
            public IPEndPoint[] Targets;
            public KeyPair Keys;
            public long StartedMs;
            public long NextSendMs;
        }

        private const int HelloAnswerKeepMs = 60000;
        private const int HelloPendingKeepMs = 15000;
        private const int MaxHelloEntries = 64;
        private const int MaxSourceRecords = 256;

        // ---- host ----
        private KeyPair hostJoinKeys;
        private readonly Dictionary<ulong, HelloEntry> hellosByNonce = new Dictionary<ulong, HelloEntry>();
        private readonly Dictionary<long, HelloEntry> hellosById = new Dictionary<long, HelloEntry>();
        private readonly Dictionary<uint, SourceRecord> sources = new Dictionary<uint, SourceRecord>();
        private long nextHelloId = 1;

        // ---- guest ----
        private JoinAttempt joining;

        // =====================================================================================
        //  host side
        // =====================================================================================

        public void StartHosting(HostingInfo info)
        {
            if (info == null) throw new ArgumentNullException("info");
            if (info.RoomSecret == null || info.RoomSecret.Length != 32) throw new ArgumentException("the room secret must be 32 bytes");
            if (info.RoomBits < 0 || info.RoomBits > 0xFFF) throw new ArgumentOutOfRangeException("info", "room bits must be 0-4095");
            lock (gate)
            {
                if (joining != null) CancelJoinLocked();
                if (mySlot >= 0) LeaveSessionLocked(false);
                mySlot = Proto.HostSlot;
                myEpoch = info.HostEpoch;
                isHost = true;
                roomSecret = (byte[])info.RoomSecret.Clone();
                match = 0;
                hostJoinKeys = OverlayCrypto.DeriveJoinKeys(info.RoomBits);
                hellosByNonce.Clear();
                hellosById.Clear();
                sources.Clear();
                log.Online("overlay", "A room is open on this PC.");
            }
            Flush();
        }

        // gate held
        private void OnHello(byte[] d, IPEndPoint from)
        {
            counters.HellosReceived++;
            if (d.Length < 32)
            {
                counters.HellosIgnored++;
                return;
            }
            int jsonLength = Bytes.ReadU16(d, 14);
            if (jsonLength > Proto.MaxHelloJsonBytes || 16 + jsonLength + Wire.TagBytes != d.Length)
            {
                counters.HellosIgnored++;
                return;
            }
            if (!isHost || mySlot != Proto.HostSlot || hostJoinKeys == null)
            {
                counters.HellosIgnored++;
                return;
            }
            long now = clock.NowMs;
            uint address = AddressValue(from.Address);
            SourceRecord src;
            if (!sources.TryGetValue(address, out src))
            {
                if (sources.Count >= MaxSourceRecords) PruneSources(now, true);
                src = new SourceRecord();
                src.WindowStartMs = now;
                sources[address] = src;
            }
            src.LastSeenMs = now;
            if (now < src.BannedUntilMs)
            {
                counters.HellosIgnored++;
                return;
            }
            int version = Bytes.ReadU16(d, 4);
            byte[] clientNonce = Bytes.Slice(d, 6, 8);
            if (version != Proto.ProtocolVersion)
            {
                // The tag is not checked: another version may derive its keys differently.
                if (now - src.LastVersionRefuseMs >= 1000)
                {
                    src.LastVersionRefuseMs = now;
                    SendRaw(BuildRefuse(clientNonce, RefuseCode.Version, Texts.ForRefusal(RefuseCode.Version)), from);
                }
                else
                {
                    counters.HellosIgnored++;
                }
                return;
            }
            byte[] tag = OverlayCrypto.Tag(hostJoinKeys.MacKey, d, 0, 16 + jsonLength);
            if (!Bytes.SameConstantTime(tag, 0, d, 16 + jsonLength, Wire.TagBytes))
            {
                if (now - src.WindowStartMs > Proto.HelloFailureWindowMs)
                {
                    src.WindowStartMs = now;
                    src.Failures = 0;
                }
                src.Failures++;
                if (src.Failures >= Proto.HelloFailuresPerWindow)
                {
                    src.Failures = 0;
                    src.BannedUntilMs = now + Proto.HelloBanMs;
                    SendRaw(BuildRefuse(clientNonce, RefuseCode.Rate, Texts.ForRefusal(RefuseCode.Rate)), from);
                    log.App("overlay", "Too many wrong room codes from one place. Ignoring it for 30 seconds.");
                }
                else
                {
                    SendRaw(BuildRefuse(clientNonce, RefuseCode.BadCode, Texts.ForRefusal(RefuseCode.BadCode)), from);
                }
                return;
            }

            ulong nonce = Bytes.ReadU64(d, 6);
            HelloEntry entry;
            if (hellosByNonce.TryGetValue(nonce, out entry))
            {
                // A repeat (or the same HELLO arriving by a second route): same answer, no second event.
                if (entry.Answer != null) SendRaw(entry.Answer, from);
                return;
            }
            if (hellosByNonce.Count >= MaxHelloEntries) PruneHellos(now, true);
            entry = new HelloEntry();
            entry.Id = nextHelloId++;
            entry.Nonce = nonce;
            entry.From = from;
            entry.CreatedMs = now;
            hellosByNonce[nonce] = entry;
            hellosById[entry.Id] = entry;

            HelloRequest request = new HelloRequest();
            request.Id = entry.Id;
            request.From = from;
            request.Json = Encoding.UTF8.GetString(d, 16, jsonLength);
            Post(delegate
            {
                Action<HelloRequest> handler = HelloReceived;
                if (handler != null) handler(request);
            });
        }

        public void AcceptHello(HelloRequest request, int slot, int epoch, string joinedJson)
        {
            if (request == null) throw new ArgumentNullException("request");
            if (slot < 1 || slot >= Proto.MaxPlayers) throw new ArgumentOutOfRangeException("slot");
            if (epoch < 1 || epoch > 0xFFFF) throw new ArgumentOutOfRangeException("epoch");
            byte[] json = Encoding.UTF8.GetBytes(joinedJson ?? "");
            if (22 + 39 + json.Length + Wire.TagBytes > Proto.MaxDatagramBytes) throw new ArgumentException("the joined JSON is too long for one datagram");
            lock (gate)
            {
                HelloEntry entry;
                if (transport == null || !isHost || !hellosById.TryGetValue(request.Id, out entry) || entry.Answer != null) return;
                long now = clock.NowMs;

                byte[] plain = new byte[39 + json.Length];
                plain[0] = (byte)slot;
                Bytes.WriteU16(plain, 1, epoch);
                Bytes.WriteU16(plain, 3, myEpoch);
                Buffer.BlockCopy(roomSecret, 0, plain, 5, 32);
                Bytes.WriteU16(plain, 37, json.Length);
                Buffer.BlockCopy(json, 0, plain, 39, json.Length);

                byte[] joined = new byte[22 + plain.Length + Wire.TagBytes];
                Encoding.ASCII.GetBytes(Wire.MagicJoined, 0, 4, joined, 0);
                Bytes.WriteU16(joined, 4, Proto.ProtocolVersion);
                Bytes.WriteU64(joined, 6, entry.Nonce);
                byte[] hostNonce = RandomBytes(8);
                Buffer.BlockCopy(hostNonce, 0, joined, 14, 8);
                Buffer.BlockCopy(plain, 0, joined, 22, plain.Length);
                OverlayCrypto.Ctr(hostJoinKeys.EncKey, joined, 14, joined, 22, plain.Length);
                byte[] tag = OverlayCrypto.Tag(hostJoinKeys.MacKey, joined, 0, 22 + plain.Length);
                Buffer.BlockCopy(tag, 0, joined, 22 + plain.Length, Wire.TagBytes);
                Array.Clear(plain, 0, plain.Length);

                entry.Answer = joined;
                entry.CreatedMs = now;
                SendRaw(joined, entry.From);

                RemovePeerLocked(slot);
                PeerLink p = NewPeer(slot, epoch, true, now);
                p.ActiveEp = entry.From;
                AddCandidate(p, entry.From, false);
                p.AcceptedMs = now;
                peers[slot] = p;
                log.Online("overlay", LogFormat.Player(slot) + " is joining (" + NetText.Describe(entry.From) + ").");
                TickPath(p, now);
            }
            Flush();
        }

        public void RefuseHello(HelloRequest request, string refuseCode, string text)
        {
            if (request == null) throw new ArgumentNullException("request");
            lock (gate)
            {
                HelloEntry entry;
                if (transport == null || !hellosById.TryGetValue(request.Id, out entry) || entry.Answer != null) return;
                string code = CleanCode(refuseCode);
                if (code.Length == 0) code = RefuseCode.Closed;
                byte[] nonce = new byte[8];
                Bytes.WriteU64(nonce, 0, entry.Nonce);
                entry.Answer = BuildRefuse(nonce, code, text ?? Texts.ForRefusal(code));
                entry.CreatedMs = clock.NowMs;
                SendRaw(entry.Answer, entry.From);
            }
            Flush();
        }

        private static byte[] BuildRefuse(byte[] clientNonce, string code, string text)
        {
            byte[] codeBytes = Encoding.ASCII.GetBytes(code ?? "");
            if (codeBytes.Length > 32) codeBytes = Bytes.Slice(codeBytes, 0, 32);
            byte[] textBytes = Encoding.UTF8.GetBytes(text ?? "");
            if (textBytes.Length > 600) textBytes = Encoding.UTF8.GetBytes("Couldn't join.");
            byte[] d = new byte[17 + codeBytes.Length + textBytes.Length];
            Encoding.ASCII.GetBytes(Wire.MagicRefuse, 0, 4, d, 0);
            Bytes.WriteU16(d, 4, Proto.ProtocolVersion);
            Buffer.BlockCopy(clientNonce, 0, d, 6, 8);
            d[14] = (byte)codeBytes.Length;
            Buffer.BlockCopy(codeBytes, 0, d, 15, codeBytes.Length);
            Bytes.WriteU16(d, 15 + codeBytes.Length, textBytes.Length);
            Buffer.BlockCopy(textBytes, 0, d, 17 + codeBytes.Length, textBytes.Length);
            return d;
        }

        private static string CleanCode(string code)
        {
            if (code == null) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < code.Length && sb.Length < 32; i++)
            {
                char c = code[i];
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_') sb.Append(c);
                else if (c >= 'A' && c <= 'Z') sb.Append((char)(c + 32));
            }
            return sb.ToString();
        }

        private static string CleanText(string text, int max)
        {
            if (text == null) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < text.Length && sb.Length < max; i++)
            {
                char c = text[i];
                sb.Append(c < ' ' || c == '\u007f' ? ' ' : c);
            }
            return sb.ToString().Trim();
        }

        // gate held; once a second
        private void TickHostingHousekeeping(long now)
        {
            TickKeepOpen(now);
            if (hellosByNonce.Count > 0) PruneHellos(now, false);
            if (sources.Count > 32) PruneSources(now, false);
        }

        private void PruneHellos(long now, bool makeRoom)
        {
            List<HelloEntry> remove = null;
            HelloEntry oldest = null;
            foreach (KeyValuePair<ulong, HelloEntry> pair in hellosByNonce)
            {
                HelloEntry e = pair.Value;
                long keep = e.Answer != null ? HelloAnswerKeepMs : HelloPendingKeepMs;
                if (now - e.CreatedMs >= keep)
                {
                    if (remove == null) remove = new List<HelloEntry>();
                    remove.Add(e);
                }
                else if (oldest == null || e.CreatedMs < oldest.CreatedMs)
                {
                    oldest = e;
                }
            }
            if (remove == null && makeRoom && oldest != null)
            {
                remove = new List<HelloEntry>();
                remove.Add(oldest);
            }
            if (remove == null) return;
            for (int i = 0; i < remove.Count; i++)
            {
                hellosByNonce.Remove(remove[i].Nonce);
                hellosById.Remove(remove[i].Id);
            }
        }

        private void PruneSources(long now, bool makeRoom)
        {
            List<uint> remove = new List<uint>();
            foreach (KeyValuePair<uint, SourceRecord> pair in sources)
            {
                SourceRecord s = pair.Value;
                if (now < s.BannedUntilMs) continue;
                if (makeRoom || now - s.LastSeenMs > Proto.HelloBanMs) remove.Add(pair.Key);
            }
            for (int i = 0; i < remove.Count; i++) sources.Remove(remove[i]);
        }

        // =====================================================================================
        //  guest side
        // =====================================================================================

        public void BeginJoin(JoinTarget target, string helloJson)
        {
            if (target == null) throw new ArgumentNullException("target");
            byte[] json = Encoding.UTF8.GetBytes(helloJson ?? "");
            if (json.Length > Proto.MaxHelloJsonBytes) throw new ArgumentException("the hello JSON is longer than 1024 bytes");
            lock (gate)
            {
                if (joining != null) CancelJoinLocked();
                if (mySlot >= 0) LeaveSessionLocked(false);
                if (transport == null)
                {
                    PostJoinResult(JoinOutcome.NoAnswer);
                }
                else
                {
                    long now = clock.NowMs;
                    JoinAttempt j = new JoinAttempt();
                    j.Keys = OverlayCrypto.DeriveJoinKeys(target.RoomBits);
                    j.Nonce = RandomBytes(8);
                    List<IPEndPoint> targets = new List<IPEndPoint>();
                    if (target.EndPoints != null)
                    {
                        for (int i = 0; i < target.EndPoints.Length && targets.Count < 8; i++)
                        {
                            IPEndPoint ep = target.EndPoints[i];
                            if (ep == null || ep.Port <= 0 || AddressValue(ep.Address) == 0) continue;
                            bool seen = false;
                            for (int k = 0; k < targets.Count; k++) if (SameEp(targets[k], ep)) seen = true;
                            if (!seen) targets.Add(ep);
                        }
                    }
                    j.Targets = targets.ToArray();
                    byte[] hello = new byte[16 + json.Length + Wire.TagBytes];
                    Encoding.ASCII.GetBytes(Wire.MagicHello, 0, 4, hello, 0);
                    Bytes.WriteU16(hello, 4, Proto.ProtocolVersion);
                    Buffer.BlockCopy(j.Nonce, 0, hello, 6, 8);
                    Bytes.WriteU16(hello, 14, json.Length);
                    Buffer.BlockCopy(json, 0, hello, 16, json.Length);
                    byte[] tag = OverlayCrypto.Tag(j.Keys.MacKey, hello, 0, 16 + json.Length);
                    Buffer.BlockCopy(tag, 0, hello, 16 + json.Length, Wire.TagBytes);
                    j.Hello = hello;
                    j.StartedMs = now;
                    j.NextSendMs = now + Proto.HelloRetransmitMs;
                    joining = j;
                    for (int i = 0; i < j.Targets.Length; i++) SendRaw(hello, j.Targets[i]);
                    log.Online("overlay", "Asking to join a room.");
                }
            }
            Flush();
        }

        public void CancelJoin()
        {
            lock (gate)
            {
                if (joining != null) CancelJoinLocked();
            }
            Flush();
        }

        private void CancelJoinLocked()
        {
            joining = null;
            PostJoinResult(JoinOutcome.Cancelled);
        }

        private void PostJoinResult(JoinOutcome outcome)
        {
            JoinResult r = new JoinResult();
            r.Outcome = outcome;
            PostJoinResult(r);
        }

        private void PostJoinResult(JoinResult result)
        {
            Post(delegate
            {
                Action<JoinResult> handler = JoinCompleted;
                if (handler != null) handler(result);
            });
        }

        // gate held
        private void TickJoin(long now)
        {
            JoinAttempt j = joining;
            if (j == null) return;
            if (j.Targets.Length == 0 || now - j.StartedMs >= Proto.JoinTimeoutMs)
            {
                joining = null;
                log.Online("overlay", "The host did not answer.");
                PostJoinResult(JoinOutcome.NoAnswer);
                return;
            }
            if (now >= j.NextSendMs)
            {
                j.NextSendMs = now + Proto.HelloRetransmitMs;
                for (int i = 0; i < j.Targets.Length; i++) SendRaw(j.Hello, j.Targets[i]);
            }
        }

        // gate held
        private void OnRefuse(byte[] d, IPEndPoint from)
        {
            JoinAttempt j = joining;
            if (j == null)
            {
                strayHandshakes++;
                return;
            }
            if (d.Length < 17 || !Bytes.Same(d, 6, j.Nonce, 0, 8))
            {
                strayHandshakes++;
                return;
            }
            int codeLength = d[14];
            if (15 + codeLength + 2 > d.Length)
            {
                strayHandshakes++;
                return;
            }
            int textLength = Bytes.ReadU16(d, 15 + codeLength);
            if (17 + codeLength + textLength > d.Length)
            {
                strayHandshakes++;
                return;
            }
            JoinResult r = new JoinResult();
            r.Outcome = JoinOutcome.Refused;
            r.HostProtocol = Bytes.ReadU16(d, 4);
            r.RefuseCode = CleanCode(Encoding.ASCII.GetString(d, 15, codeLength));
            r.RefuseText = CleanText(Encoding.UTF8.GetString(d, 17 + codeLength, textLength), 300);
            joining = null;
            log.Online("overlay", "The host refused the join (" + r.RefuseCode + ").");
            PostJoinResult(r);
        }

        // gate held
        private void OnJoined(byte[] d, IPEndPoint from)
        {
            JoinAttempt j = joining;
            if (j == null)
            {
                strayHandshakes++;
                return;
            }
            int cipherLength = d.Length - 22 - Wire.TagBytes;
            if (cipherLength < 39 || Bytes.ReadU16(d, 4) != Proto.ProtocolVersion || !Bytes.Same(d, 6, j.Nonce, 0, 8))
            {
                strayHandshakes++;
                return;
            }
            byte[] tag = OverlayCrypto.Tag(j.Keys.MacKey, d, 0, 22 + cipherLength);
            if (!Bytes.SameConstantTime(tag, 0, d, 22 + cipherLength, Wire.TagBytes))
            {
                counters.FailedAuthentication++;
                return;
            }
            byte[] plain = Bytes.Slice(d, 22, cipherLength);
            OverlayCrypto.Ctr(j.Keys.EncKey, d, 14, plain, 0, cipherLength);
            int slot = plain[0];
            int guestEpoch = Bytes.ReadU16(plain, 1);
            int hostEpoch = Bytes.ReadU16(plain, 3);
            int jsonLength = Bytes.ReadU16(plain, 37);
            if (slot < 1 || slot >= Proto.MaxPlayers || 39 + jsonLength != cipherLength)
            {
                malformedPayloads++;
                return;
            }

            long now = clock.NowMs;
            joining = null;
            mySlot = slot;
            myEpoch = guestEpoch;
            isHost = false;
            roomSecret = Bytes.Slice(plain, 5, 32);
            match = 0;
            string joinedJson = Encoding.UTF8.GetString(plain, 39, jsonLength);
            Array.Clear(plain, 0, plain.Length);

            PeerLink host = NewPeer(Proto.HostSlot, hostEpoch, true, now);
            host.ActiveEp = from;
            Candidate c = AddCandidate(host, from, false);
            if (c != null) c.Verified = true;
            host.Confirmed = true;
            host.LastHeardMs = now;
            host.LastPathPongMs = now;
            peers[Proto.HostSlot] = host;

            JoinResult r = new JoinResult();
            r.Outcome = JoinOutcome.Joined;
            r.Slot = slot;
            r.Epoch = guestEpoch;
            r.HostEpoch = hostEpoch;
            r.JoinedJson = joinedJson;
            log.Online("overlay", "Joined the room as " + LogFormat.Player(slot) + " (host: " + NetText.Describe(from) + ").");
            PostJoinResult(r);
            SetPath(host, NetText.IsPrivate(from.Address) ? LinkPath.Lan : LinkPath.Direct);
            TickPath(host, now);     // first PING at once, so the host sees us straight away
        }
    }
}
