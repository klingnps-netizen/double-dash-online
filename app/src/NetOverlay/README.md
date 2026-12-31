# NetOverlay (WP-E)

One UDP socket that carries everything Double Dash Online sends between players: the join
handshake, the reliable room-control channel, game frames, pings, hole punching, and (on the host)
relaying for pairs that cannot reach each other directly. Namespace `Ddo.NetOverlay`; contracts are
in `app/CONTRACTS.md` sections 4, 5, 6 and 13 and `app/src/Contracts/Overlay.cs`.

## What is here

| File | What it holds |
|---|---|
| `OverlayFactory.cs` | The four factory methods other packages call (CONTRACTS section 13). |
| `OverlayNode.cs` | `OverlayNode : IOverlay` - socket open/close, sorting of incoming datagrams, event dispatch, `Tick`. |
| `OverlayNode.Join.cs` | HELLO / REFUSE / JOINED, wrong-code limit and 30 s ban, repeat-HELLO cache. |
| `OverlayNode.Session.cs` | Peers, sealing, `SendFrame`, `SendControl`, receiving session datagrams, host relay, stats. |
| `OverlayNode.Paths.cs` | Punch, via-host fallback, ping/pong, round trip, jitter, silence and control give-up. |
| `OverlayNode.Extras.cs` | Room search on the home network, connection test, `ConnectionAdvice` (headline and details), and what keeps a router's way in open while a room is (see "Can friends get in?"). |
| `SessionCrypto.cs` | `AesCtr` (AES-256-CTR on ECB), `PairCipher` (encrypt-then-MAC, 16-byte tag), `ReplayWindow` (128), `LossMeter`. |
| `ControlChannel.cs` | Reliable ordered channel: fragments of 1100 bytes, window 32, ack + bitmap, backoff 200..1600 ms, give-up 10 s. |
| `UdpTransport.cs` | The real socket. Non-blocking sends, one receive thread at above-normal priority, UDP "connection reset" switched off. |
| `ImpairedNetwork.cs` | In-memory network: delay, jitter, loss, duplication, reordering, blocking; deterministic from a seed and a fake clock. |
| `Stun.cs` | `StunMessage` (build/parse Binding, XOR-MAPPED-ADDRESS and MAPPED-ADDRESS) and `StunClient : IStun`. |
| `RealEnvironment.cs` | `RealEnvironment` (sockets, name lookup of the two STUN servers, adapters) and `UpnpPortMapper` (COM `HNetCfg.NATUPnP`, late-bound). |
| `TestDoubles.cs` | Public fakes other packages may use: `TestEnvironment`, `FakeStun`, `FakePortMapper`, `FakeStunServer`, `FakeNatRouter` (full cone / port-restricted / symmetric, optional loop-back, port forward, and with `Clock` and `ForgetAfterMs` a router that closes a port nobody used for a while). |
| `SelfTest/` | The self-tests (60), see below. |

## Can friends get in?

`ConnectionAdvice` says "Good" only when the port is known to be open. A usual home router lets nobody in
whom this PC has not asked first, and no question asked from inside can tell such a router from one that lets
everybody in, or from one where the port was forwarded by hand. So:

| What the test found | Verdict | Headline |
|---|---|---|
| this PC is on the internet directly, or the router opened the port | `Yes` | Good. Friends should be able to connect to you. |
| the router did not open the port | `Unlikely` | Your router did not open the port. Forward UDP port 47820 to this PC, or let a friend host. |
| the same with a difficult router, or a second router in front | `Unlikely` | Your router makes hosting difficult. Let a friend host, or forward UDP port 47820 to this PC. |
| a shared internet address (carrier NAT), or no test server answered | `HomeNetworkOnly` | You can't host over the internet from this connection. ... |

`HostAbility.Probably` is not used any more. The texts name the port that is really in use when 47820 was taken.
With a difficult router the public endpoint is its address with OUR port: the ports it showed belong to the two
test servers, and a friend can only come in through a forwarded one.

**While a room is open** behind a router that did not open the port, the host asks one of the two test servers again
every 20 s (one small question, one small answer). Routers forget a port that is silent, often after 30 s or a few
minutes; the kind that lets everybody in while the port is remembered would otherwise shut an empty room. It is not
sent when the port is open, when the router is difficult (each question would get a new port), or without a room.

## Build

From `app/`:

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package NetOverlay
```

Output: `app/out/NetOverlay/NetOverlay.dll` and `NetOverlay.SelfTest.exe`. C# 5, warnings are errors.

## Test

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package NetOverlay -Test
app\out\NetOverlay\NetOverlay.SelfTest.exe -list
app\out\NetOverlay\NetOverlay.SelfTest.exe relay punch        (run only tests whose name contains a word)
```

The whole suite takes about 40 s; 31 s of that is the 8-node, 10-minute mesh. Everything runs in
memory on a fake clock except `udp_*` and `real_*`, which open real sockets on 127.0.0.1 (ports
48200-48440). No test contacts a STUN server, a router or any other machine.

What the tests cover:

- **Crypto**: HKDF (RFC 5869 cases 1-3), HMAC-SHA256 (RFC 4231 cases 1, 2, 5 truncated), AES-256-CTR
  (RFC 3686 vectors 7-9, NIST SP 800-38A F.5.5), the worked example of CONTRACTS 4.5 byte for byte,
  `PairCipher` against the reference in Contracts at 18 sizes, bit flips in every byte rejected, keys bound
  to both slots, both epochs and the room secret.
- **Replay window and loss meter** against a model.
- **Control channel** on its own (fragmenting 16384 bytes into 15 units, exact backoff times, window,
  broken fragment patterns) and through a live session with 30 % loss, 20 % reordering, 5 % duplication.
- **Join**: slots, epochs, refusals (`badcode`, `full`, `version`, `rate` + 30 s ban), HELLO repeats
  absorbed under 30 % loss, a guest that never confirms, no answer at exactly 10 s, cancel.
- **Replay and tamper** on a live session; **rejoin with a new epoch** (old datagrams refused by
  epoch, relabelled ones fail authentication, counters and the control channel restart).
- **8 nodes, full mesh, 10 simulated minutes**, 60 frames/s each to all, 2 % loss + duplication +
  reordering per direction, one pair forced through the host. Exact accounting per ordered pair
  (frames sent = `FramesSent`; different FRAME datagrams the network delivered = `FramesReceived` =
  frames handed to the application, each exactly once, bytes checked), per node (`Replayed` = repeats
  the network delivered), host (`RelayedForOthers` = datagrams that reached it for somebody else) and
  for the network (sent + duplicated = delivered + lost + pending; the overlays' counters add up to
  the network's).
- **Relay**: 5 s punch then host, byte-for-byte forwarding, refusals (wrong source, non-members,
  former member), no punching during a game, back to direct in the lobby, direct path dying
  mid-game with no gap.
- **Punching through fake routers**: port-restricted x port-restricted (direct), symmetric x
  port-restricted (via host, stays up for 100 s of retries), symmetric x full cone (direct through a
  learned endpoint), same home network (lan / via host / loop-back), host behind a router with and
  without a forwarded port.
- **Home-network room search**, **connection test** (fakes, and the real STUN code against
  in-memory STUN servers behind fake routers), `ConnectionAdvice` table.
- **Hosting** (`hosting_*`, 3 tests): what the connection test says is tried out with a friend behind another router.
  A closed router keeps the friend out and is not called fine. With the port forwarded as the headline says, the
  same room code works, on all three kinds of fake router. A room that was empty for 100 s can still be joined
  behind a router that forgets a silent port after 30 s, and nothing is sent without a room or when the port is open.
- **Real loopback UDP**: 3 overlays on 127.0.0.1 join, verify all links, send 900 frames to two peers each and
  control messages, BYE; receive-thread priority checked.
- **Fuzz**: STUN parser and client, control channel, cipher, replay window, 120 000 random and
  mutated datagrams of every kind into live overlays (host, guests, a joiner, a searcher), forged
  join answers carrying the right nonce, and 40 000 correctly sealed datagrams with garbage inside.
- **Logs**: no address, port, room bits or secret in any log line.

## Known gaps

- **Never run against the real thing.** `UpnpPortMapper` (the COM calls) and
  `RealEnvironment.ResolveStunServers` (DNS) are not executed by any test, by rule. The STUN client
  has only talked to in-memory servers. Nothing here has run next to Dolphin or the game, and no two
  real PCs behind real routers have been connected with it.
- **Friends cannot get through a closed router.** If the router does not open the port, somebody has to forward it by
  hand or another player has to host. The connection test says so; it cannot open the way. What would: the host's app
  has to send one datagram to the friend first (tried with fake routers: the friend is then in after 1.4 s), and
  for that it has to know the friend's address. The proposal is in `app/CONTRACT-REQUESTS.md`; it needs work in Ui and App.
- **The test cannot see** a port that was forwarded by hand, or whether Windows' firewall lets the app receive.
- **Real routers differ from the fake ones.** The fake routers model the three textbook kinds.
  Real ones also time mappings out (the 1 s ping keeps them open), sometimes change ports, and some
  loop back. The 5 s punch + host relay is the safety net; it is tested, the real-world success
  rate is not.
- **Lobby or racing?** Answered at integration: `IOverlay.SetLobby` (see the last section).
- **Oversized-frame counter**: now also in `OverlayCounters` (`FramesTooBig`, `FramesSkippedNoPath`).
- **What the encryption does and does not do.** Every member holds the room secret, so any member
  (including the host that relays) could derive any pair's keys; the keys stop outsiders and mix-ups,
  not a dishonest member. The join key comes from the 12 room bits only: it stops stray datagrams,
  not someone who has the code. Players' PCs see each other's IP addresses (direct paths).
- **A guest whose router changes its outside port mid-session** is handled in code (the host link
  follows the latest authenticated source; other pairs re-learn it), but there is no test for it.
- **Process-wide settings** (opting the process out of Windows power throttling, timer resolution)
  are not done here; only the receive thread's priority is raised. That belongs to the app.
- **IPv4 only.**

## Changed when the packages were put together (2026-12-31, integrator)

- `IOverlay.SetLobby(bool)`: the room phase now decides when a pair that works through the host
  punches again (CONTRACTS 6.4 rule 4). The "no game frame for 10 s" guess is only the fallback
  before the first call in a session. Test: `set_lobby_decides_when_a_relayed_pair_punches_again`.
- A home-network search (`DDOQ`) is answered only when it comes from a private address; others are
  counted in `HellosIgnored` (CONTRACTS 6.5). The fuzz test's host and seeker moved to 192.168.7.x.
- Round-trip figure: best of the first 4 answers on a path, then smoothed by 1/8 (`UpdateRtt`,
  `WarmUpSamples`). Before, one slow first answer (first use of the cipher code) showed two copies
  on one PC as "Slow, 41 ms" for half a minute. `Open` also runs the cipher once on a pool thread.
  Test: `round_trip_figure_ignores_a_slow_first_answer`.
- `OverlayCounters.FramesTooBig` and `FramesSkippedNoPath` are filled.
- Self-tests: 57 (were 55).

## Changed after the review (2026-12-31, fixer)

- **The connection test no longer says "Probably fine. Most friends will be able to connect to you"** about a router
  that did not open the port. Behind the most common kind of router nobody could join such a room.
- New headline `HeadlineClosed`; new detail lines about a port that was forwarded by hand.
- A difficult router's room code now carries the port that has to be forwarded. Before, it carried a port that only a
  test server could use, so nobody got in even with the port forwarded as told.
- Port opened but own address unknown: `HomeNetworkOnly` (was `Probably`, against its own detail line).
- An open room asks a test server again every 20 s when the router did not open the port (see above).
- `FakeNatRouter`: `Clock`, `ForgetAfterMs`; whoever came in through a forwarded port is answered through it on every
  kind of router.
- Self-tests: 60 (were 57).
