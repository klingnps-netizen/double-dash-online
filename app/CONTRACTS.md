# Double Dash Online - contracts (frozen)

Written 2026-12-30 by the lead engineer. This file and `src/Contracts/*.cs` are the only things two
packages share. They are frozen: builders do not edit them. If you need a change, append a request to
`CONTRACT-REQUESTS.md` and work around it meanwhile.

Revised 2026-12-31 by the integrator: every request in `CONTRACT-REQUESTS.md` is answered there, and
the ones that were right are worked into this file and into `src/Contracts/*.cs`. Each changed place
is marked "(2026-12-31)"; the list is in section 15.

Order of authority: `DESIGN.md` section 7 > this file > the rest of `DESIGN.md`. Where this file and
`src/Contracts/*.cs` disagree on a number or a name, the code wins (and tell the lead).

Section 15 lists every place where this file decided something DESIGN left open, or departs from it.

---

## 0. Ground rules for every C# builder

1. **Language**: C# 5 on .NET Framework 4.8, compiled by `build.ps1` with `/langversion:5`. No `$"..."`,
   `?.`, `nameof`, `=>` members, `out var`, tuples, pattern matching, `using static`, auto-property
   initialisers, `await` in catch/finally. Warnings are errors (except obsolete-API warnings).
2. **Namespaces**: shared contracts are in `Ddo`. Your code is in `Ddo.<Package>` (`Ddo.NetL2`,
   `Ddo.NetOverlay`, `Ddo.Rooms`, `Ddo.Engine`, `Ddo.Ui`, `Ddo.Tests`, `Ddo.App`) or deeper. Never put
   a type in `Ddo` itself. Every package is compiled both alone and into one exe with all the others,
   so do not rely on `internal` hiding a name from another package's namespace, and do not name a
   type `App`, `Contracts`, `Engine`, `NetL2`, `NetOverlay`, `Rooms`, `Tests` or `Ui` (those are
   namespaces in the combined build). Wire JSON is read and written with `Ddo.Json` only.
3. **References**: your package sees `Contracts.dll` and the .NET Framework only - never another
   package. Talk to other packages through the interfaces in `Ddo`.
4. **One factory per package** (section 13) is the only public entry point the integrator uses.
5. **Time**: take an `IClock`; never read the system time directly in protocol logic. Everything
   time-based happens inside `Tick()` (interface `ITickable`). No timer threads for protocol logic.
   The app calls every `Tick()` from one thread every 5 ms; tests call it after each step of a `FakeClock`.
6. **Threads**: only I/O receive threads (the UDP socket, the Dolphin port) and worker threads for
   slow one-off jobs (setup, UPnP, DNS). Lock internally; raise events outside your locks; handlers
   must be quick. The game-frame path never waits for `Tick()` and has no queue: a frame is handled
   on the thread that received it, end to end.
7. **Never log, show or put in an exception message**: an IP address, a room code, an invite, the
   room secret. Use `NetText.Describe` ("this PC" / "home network" / "internet"). In `online.log` a
   player is `LogFormat.Player(slot)` ("Player 3"), never a name.
8. **Tests**: a `SelfTest` folder in your package with class `Ddo.<Package>.SelfTest.Program` and
   `static int Main(string[] args)` that returns `TestRunner.Run(args)`. Loopback addresses only
   (`127.0.0.x`), no outside hosts, no real STUN, no real UPnP, no Dolphin.
9. **Text from the network is data**: names go through `Texts.CleanName`; JSON getters never throw;
   every size is checked before use; a malformed datagram is counted and dropped, never an exception.

Build commands (run from `app/`):

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package Contracts -Test
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package <NetL2|NetOverlay|Rooms|Engine|Ui|Tests> [-Test]
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package App  [-Test]
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package All  [-Test]
```

Outputs: `out/<Package>/<Package>.dll`, `out/<Package>/<Package>.SelfTest.exe` (and a private
`Contracts.dll` beside them); `out/App/DoubleDashOnline.exe`; `out/App/DoubleDashOnline.Tests.exe`
(all packages + the Tests package, see section 14). Exit code 0 = built (and, with `-Test`, passed).

---

## 1. Numbers (all in `Ddo.Proto`)

| Thing | Value |
|---|---|
| Protocol version | 1 |
| Players per room | 8; slots 0-7; **the host is always slot 0**; a guest gets the lowest free slot 1-7 |
| Dolphin port | UDP `127.0.0.1:34523` (extra test instances: `127.0.0.(10+i):34523`) |
| Overlay socket | one UDP socket; first free port of 47820..47829 |
| Port range a room code can carry | 47820..47835 |
| Largest game frame carried | 1300 bytes (bigger: counted, logged once, dropped, reported) |
| Largest overlay datagram | 1400 bytes |
| TCP MSS clamp | 1200 |
| Virtual LAN | `10.77.0.0/16`, mask `255.255.0.0`, broadcast `10.77.255.255` |
| Slot N address | adapter `00:09:bf:77:01:(N+1)`, IP `10.77.1.(N+1)` (`Ddo.SlotAddress`) |
| Local gateway / DHCP server | `00:09:bf:77:00:01`, `10.77.0.1` - exists only inside each app, never on the overlay |
| Game ports inside the tunnel | UDP 26512 (game data); UDP 1900 to `239.255.255.250` / `01:00:5e:7f:ff:fa` (discovery); TCP 1900 (description) |
| Display name | at most 20 characters after `Texts.CleanName` |

Timeouts and intervals (ms):

| Name | Value | Meaning |
|---|---|---|
| HelloRetransmitMs | 500 | guest repeats HELLO |
| JoinTimeoutMs | 10000 | guest gives up joining |
| JoinConfirmMs | 5000 | host frees the slot if nothing authenticated follows an accepted HELLO |
| PingIntervalMs | 1000 | PING to every peer (also keeps router mappings open) |
| PeerSilenceMs | 8000 | nothing authenticated heard from a peer -> lost |
| PunchIntervalMs / PunchDurationMs | 200 / 5000 | direct-path attempts to a new peer |
| RelayVerifyMs | 3000 | time allowed to verify the via-host path |
| PunchRetryMs | 30000 | a via-host pair retries a direct path this often while in the lobby |
| StatsIntervalMs | 1000 | guest -> host `stats` |
| SnapshotMinIntervalMs | 1000 | host sends number-only changes at most this often |
| Control retransmit | 200, doubling to 1600 | per unacknowledged control fragment |
| ControlGiveUpMs | 10000 | fragment still unacknowledged -> peer lost |
| BarrierMaxHoldMs | 20000 | longest the DHCP answer is held |
| ArmTimeoutMs | 2000 | host sends `go` anyway after this |
| AutoStartDelayMs | 1500 | auto start waits this long after everything is ready |
| LinkingWarnMs | 60000 | "linking is taking long" notice |
| LanSearchMs | 1500 | wait for home-network answers |
| StunRetransmitMs / StunTimeoutMs | 500 / 2000 | per STUN server |
| UpnpTimeoutMs | 5000 | one port-mapping attempt |
| DolphinKeepaliveMs / DolphinLostMs | 5000 / 15000 | Dolphin port liveness |
| GameStartTimeoutMs | 60000 | Dolphin did not come up |
| Hello failures | 5 in 10000, then ignore that address for 30000 | join limit per source address |

---

## 2. Room code and invite (`Ddo.RoomCode`, `Ddo.Invite`, `Ddo.JoinText` - already implemented)

### 2.1 Alphabet

`0123456789ABCDEFGHJKMNPQRSTVWXYZ` (value 0-31 by position). Reading is forgiving: lower case is upper
case, `O` is `0`, `I` and `L` are `1`, `U` is `V`; every other character (space, dash, punctuation,
line break) is skipped.

### 2.2 Room code: 60 bits, 12 characters, shown `ABCD-EFGH-JKMN`

```
value48 = IPv4 as a 32-bit number (first octet highest) << 16
        | (port - 47820) << 12            4 bits, port 47820..47835
        | room bits                       12 random bits
x       = value48;  x ^= x >> 23;  x = x * 0x2127599BF4325C37 mod 2^64;  x ^= x >> 47
check12 = (x xor 0xDD0) and 0xFFF
raw60   = value48 << 12 | check12
code60  = raw60 * 0x9E3779B97F4A7C15 mod 2^60
text    = 12 characters, 5 bits each, most significant first
```

Decoding: `raw60 = code60 * 0x01DE83E19937733D mod 2^60` (the inverse of the multiplier), split,
recompute `check12`, refuse on mismatch. An IPv4 of `0.0.0.0` means "no internet address": the code
only works through the home-network search (section 6.5), `JoinTarget.EndPoints` is empty.

### 2.3 Worked example

Host internet endpoint `203.0.113.5:47820`, room bits `0xABC`:

```
value48 = 0xCB0071050ABC          (203.0.113.5 = 0xCB007105, port offset 0, bits 0xABC)
code    = XFGV-9Z91-KBXX
```

(`Contracts.SelfTest.exe -examples` prints it; the self-test fails if this document is wrong. An
independent Python implementation of the text above gave the same code.)

### 2.4 Invite: `DDO1:` + base-32 text

```
byte 0       format = 1
bytes 1-2    room bits, big-endian (0-4095)
byte 3       number of endpoints n (1-5)
n x 6 bytes  IPv4 (4) + port (2, big-endian); first = internet endpoint or 0.0.0.0:0 if unknown,
             the rest = the host's home-network endpoints
last 2 bytes CRC-16/CCITT-FALSE (poly 0x1021, start 0xFFFF) of everything before, big-endian
```

Base-32: bits most significant first, 5 per character, last character padded with zero bits, no
padding characters. Reading: prefix `DDO1` (any case; `DD01` accepted) then `:`; the rest decoded
with the forgiving rules; endpoints `0.0.0.0` or port 0 are left out.

Worked example: the room above plus home-network endpoint `192.168.1.20:47820`:

```
bytes  01 0A BC 02 CB 00 71 05 BA CC C0 A8 01 14 BA CC 0E 15
text   DDO1:045BR0PB01RGBEPCR2M0255TSG71A
```

### 2.5 Rules

- A code or invite **contains the host's IP address**. The readme says so. Never log either.
- The host's internet endpoint comes from the connection test. If it is unknown, or its port is outside
  47820..47835 (some routers change the port), there is **no room code**, only the invite.
- Joining by code: the room client also runs a home-network search (6.5) for `LanSearchMs / 4` (375 ms)
  first and adds the endpoints of any room whose room bits match, so two players behind the same
  router can join by code.
- (2026-12-31) **Twelve typed characters never make a PC send to a home-network or reserved address.**
  A code is only made for an internet address (`NetText.IsInternet`: not 0/8, 10/8, 100.64/10, 127/8,
  169.254/16, 172.16/12, 192.168/16, 192.0.0/24, 198.18/15, 224/4 or above; the three documentation
  ranges count as internet so the worked examples and tests can use them). `JoinText.TryParse` refuses
  a well-formed code that decodes to anything else with `Texts.BadCode` - such a code is a typo that
  slipped past the 7 check bits. The all-zero address is not refused: it is how a code says "no
  internet address, look on the home network" and it names no endpoint at all. Only the long invite
  may carry home-network addresses. `Ddo.Rooms.JoinCodes.TryParse` does the same and remains for the
  room package's own use; Ui and App call `JoinText.TryParse`.

---

## 3. Dolphin port (NetL2; fixed by Dolphin's XLink Kai adapter - `IDolphinPort`)

UDP, loopback only, default `127.0.0.1:34523`. ASCII text, fields separated by `;`, one message per
datagram, no terminator. Dolphin is the client and never retries.

| From Dolphin | What to do |
|---|---|
| `connect;<id>;dolphin;000...` (`<id>` = `dolphin` + its BBA_MAC text, e.g. `dolphin00:09:bf:77:01:03`) | Remember the sender endpoint as the client. Reply `connected;<id>;` (the id exactly as received). Learn the adapter address from the 17 characters after `dolphin` if they parse as a MAC. Raise `ClientAttached`. |
| bytes 0-3 = `e;e;` | The rest is one Ethernet frame, byte for byte. Raise `FrameFromGame`. If no client is known, or this sender differs from the known client and that client has been silent for 2 s or said `disconnect;`, adopt this sender as the client first (raise `ClientAttached`; do **not** send `connected;`). If the adapter address is not yet known, learn it from frame bytes 6-11. |
| `keepalive;` (the echo of ours) | Client is alive. |
| `disconnect;...` | Forget the client; raise `ClientLost("disconnect")`. Send nothing. |
| anything else (`setting;chat;true;` ...) | Ignore; count. |

| To Dolphin | Rule |
|---|---|
| `e;e;` + frame | Frame at most 2047 bytes (we never carry more than 1300). |
| `keepalive;` | Every 5 s from `Tick()`. |
| `message;` + text | On-screen text for 15 s. No trailing `;`. ASCII only (replace anything else with `?`), at most 120 characters. |
| `disconnected...` | **Never send it** (it can crash Dolphin later). |

Other rules: drop and count any datagram whose source address is not loopback. Any datagram from the
client refreshes its liveness; 15 s of silence raises `ClientLost("silent")`. `Start()` must have
succeeded before Dolphin is launched. A bind failure throws `PortBusyException`; the window shows
`Texts.XlinkRunning`.

---

## 4. Overlay datagrams (NetOverlay)

One UDP socket. A received datagram is sorted by its first bytes:

| First bytes | Kind | Section |
|---|---|---|
| `0xDD` | session datagram (encrypted, authenticated) | 4.1 |
| ASCII `DDOH` / `DDOR` / `DDOJ` | join handshake: HELLO / REFUSE / JOINED | 6.1 |
| ASCII `DDOQ` / `DDOA` | home-network query / answer | 6.5 |
| first byte `0x00` or `0x01` and bytes 4-7 = `21 12 A4 42` | STUN -> `IStun.HandleDatagram` | 6.6 |
| anything else, or longer than 1400 bytes | counted (`BadMagicOrSize`) and dropped | |

### 4.1 Session datagram

```
offset size field
0      1    magic 0xDD
1      1    type: 0x10 FRAME, 0x11 PING, 0x12 PONG, 0x13 CONTROL, 0x14 ACK, 0x15 BYE
2      1    sender slot (0-7)
3      1    receiver slot (0-7)
4      2    sender's join epoch (big-endian)
6      2    match number, low 16 bits
8      8    sequence number, big-endian
16     n    ciphertext of the payload (same length as the payload)
16+n   16   tag
```

All numbers big-endian. `Ddo.Wire` has the constants and `WriteHeader`.

### 4.2 Keys (`Ddo.OverlayCrypto` - reference implementation, already written)

HKDF-SHA256 (RFC 5869). For datagrams **from** slot S **to** slot R:

```
okm    = HKDF(ikm = room secret (32 bytes), salt = ASCII "DoubleDashOnline",
              info = ASCII "ddo-v1" | 0x00 | S | R | epoch of S (2 bytes) | epoch of R (2 bytes),
              length 64)
EncKey = okm[0..31]     AES-256 key
MacKey = okm[32..63]    HMAC-SHA256 key
```

So each direction of each pair has its own keys, and a member who rejoins (new epoch) never reuses a
counter under an old key. The room secret is 32 random bytes made by the host and delivered in JOINED.

### 4.3 Encryption and tag

- AES-256 in counter mode built on ECB: counter block = sequence number (8 bytes, as in the header) |
  `00 00 00 00` | block number (4 bytes, starting at 0). Keystream block i = AES(EncKey, counter block i).
- tag = first 16 bytes of HMAC-SHA256(MacKey, header (16 bytes) | ciphertext). Encrypt, then tag.
- Receiver: check sizes -> look up the sender's epoch and keys -> compare the tag in constant time ->
  replay check -> decrypt. A datagram that fails any step is counted and dropped without a reply.

### 4.4 Sequence numbers and replay

- One counter per (sender, receiver) pair, shared by all types, starting at 1, +1 per **new** datagram.
  It restarts at 1 only when either end's epoch changes (new keys).
- "Send twice" means sending the **same bytes** again (same sequence number).
- Receiver keeps, per sender, the highest number seen and a 128-entry window. A number at or below
  (highest - 128), or already seen, is dropped (`Replayed` / `RepeatsDropped`).
- Loss toward me from a peer = missing numbers in the window over the last 5 s (`LinkStats.LossPercent`).

### 4.5 Worked example

Room secret `00 01 02 ... 1f`; sender slot 1 (epoch 3) to receiver slot 2 (epoch 4):

```
EncKey  e492c56217410bc8a9ce97a8972eb0001c0cd000fd66d12543fc80b833df8672
MacKey  2116f1f78342595e29d1e29b0d672462a340c229e8c14879c303830a2de4a9a4
```

A PING, match 7, sequence 1, payload `00000001 00000000000003e8` (ping id 1, clock 1000):

```
header      dd 11 01 02 0003 0007 0000000000000001
ciphertext  a515937aebf7eb4dc5709c11
tag         3e154720ff0ca5c0a953531698ad0ff3
datagram    dd110102000300070000000000000001a515937aebf7eb4dc5709c113e154720ff0ca5c0a953531698ad0ff3
```

(The self-test pins these bytes. The keys and the tag were also reproduced by an independent Python
implementation, the keystream by a direct AES call.)

### 4.6 Payloads

| Type | Payload | Rules |
|---|---|---|
| FRAME | one Ethernet frame, 14-1300 bytes | Dropped (`WrongMatch`) unless the header's match equals the receiver's current match (low 16 bits). Never retransmitted, never batched. Raises `FrameReceived(senderSlot, frame)`. |
| PING | ping id (4) \| sender clock ms (8) | Answer with PONG **to the endpoint the PING came from** (through the host if it came through the host). |
| PONG | the PING's 12 bytes, echoed | round trip = now - time the ping id was sent. Smoothed: `rtt += (sample - rtt) / 8`, `jitter += (abs(sample - rtt) - jitter) / 4`. |
| CONTROL | section 5 | |
| ACK | section 5 | |
| BYE | empty | Sent 3 times on leaving. Receiver raises `PeerLost(slot, "bye")` once. |

The match field of non-FRAME datagrams is the sender's current match; receivers ignore it.

### 4.7 Honest limits (say this in notes and the readme)

- Every member holds the room secret, so members are not protected from each other. This is for friends.
- The join key (6.1) comes from 12 bits. It keeps strangers and port scanners out; it does not stop a
  determined attacker who knows the host's address.
- Players in a room see each other's IP addresses (true of any direct connection).

---

## 5. Reliable control channel (inside CONTROL / ACK datagrams)

Carries the JSON room messages of section 7. Guests exchange control only with the host; the host
with every guest. Reliable, ordered, per direction of each pair.

CONTROL payload:

```
0   4   unit number (big-endian), per direction, starts at 1, +1 per fragment
4   1   flags: 0x01 FIRST fragment of a message, 0x02 LAST fragment (0x03 = whole message)
5   n   fragment bytes (UTF-8 JSON), n <= 1100
```

ACK payload:

```
0   4   cumulative: every unit <= this has been received (0 = none yet)
4   4   bit mask: bit i set = unit (cumulative + 1 + i) has also been received
```

Rules:

- A message of up to 16384 UTF-8 bytes is cut into fragments of at most 1100 bytes with consecutive
  unit numbers. At most 32 units may be unacknowledged; further ones wait in a queue.
- The sender retransmits each unacknowledged unit after 200 ms, then 400, 800, 1600, 1600 ... A unit
  unacknowledged 10 s after its first send -> `PeerLost(slot, "control")`, the queue is discarded.
- The receiver answers **every** CONTROL datagram (repeats included) with an ACK at once, hands units
  on strictly in order, and joins FIRST..LAST into one message -> `ControlReceived(slot, json)`.
  A message that would exceed 16384 bytes, or a unit sequence that breaks the FIRST/LAST pattern, is
  discarded and counted.
- A new epoch on either side resets unit numbers to 1 (new keys, new channel).

---

## 6. Joining, paths, relay, home-network search, connection test

### 6.1 The fixed handshake datagrams (never change shape - any two builds can talk this far)

Join keys: `HKDF(ikm = room bits as 2 bytes big-endian, salt = "DoubleDashOnline", info = "ddo-join-v1", 64)`
-> EncKey | MacKey (`OverlayCrypto.DeriveJoinKeys`). Example for room bits `0xABC`:
MacKey = `851a4f8d520462a206cc461493a0bdafb05ce3e2ffae8b72947bf3040ed6f451`.

**HELLO** (guest -> host endpoint), plain text plus tag:

```
0    4   ASCII "DDOH"
4    2   protocol version (big-endian)
6    8   client nonce (random, new for each join attempt)
14   2   length L of the JSON (<= 1024)
16   L   hello JSON, UTF-8 (section 7.1)
16+L 16  tag = first 16 bytes of HMAC-SHA256(join MacKey, bytes 0 .. 16+L-1)
```

**REFUSE** (host -> guest), plain text, no tag:

```
0    4   ASCII "DDOR"
4    2   protocol version of the refusing host
6    8   client nonce, echoed
14   1   length C of the code
15   C   code, ASCII: version | build | full | closed | badcode | rate   (more may be added; never renamed)
15+C 2   length T of the text
17+C T   plain-English text, UTF-8 (the guest prefers its own Texts.ForRefusal(code) and falls back to this)
```

**JOINED** (host -> guest):

```
0    4   ASCII "DDOJ"
4    2   protocol version
6    8   client nonce, echoed
14   8   host nonce (random, new for each accepted HELLO)
22   n   ciphertext (AES-256-CTR with the join EncKey; counter block = host nonce | 00 00 00 00 | block number)
22+n 16  tag = first 16 bytes of HMAC-SHA256(join MacKey, bytes 0 .. 22+n-1)

plain text inside:
0    1   slot given to the guest (1-7)
1    2   the guest's join epoch
3    2   the host's join epoch
5    32  room secret
37   2   length J of the JSON
39   J   joined JSON, UTF-8 (section 7.2)
```

### 6.2 Host handling of HELLO (overlay)

1. Shorter than 32 bytes, wrong magic, JSON length field inconsistent with the size -> drop silently.
2. Source address currently ignored (join limit) -> drop silently.
3. Protocol version not mine -> REFUSE `version` (at most one per source address per second). The tag
   is **not** checked in this case (another version may derive keys differently).
4. Tag wrong -> REFUSE `badcode`; count one failure for the source address (5 failures in 10 s ->
   one REFUSE `rate`, then ignore that address for 30 s).
5. Same (source endpoint, client nonce) as a HELLO already answered -> send the **same** answer again
   (same JOINED bytes). Otherwise raise `HelloReceived` once; the room logic answers with
   `AcceptHello` or `RefuseHello`.
6. After `AcceptHello` the guest is a peer: slot, epoch, endpoint = the HELLO's source. If no
   authenticated session datagram arrives from it within 5 s, forget it and raise
   `PeerLost(slot, "silent")`.

The host is not hosting (no `StartHosting`) -> every HELLO is dropped silently.

### 6.3 Guest side

`BeginJoin(target, helloJson)`: send HELLO to **every** endpoint in the target at once, repeat every
500 ms with the same client nonce. First valid answer wins:

- JOINED with my nonce and a good tag -> take slot, epochs and secret; the host (slot 0) becomes a
  verified peer at the endpoint that answered (path `lan` if that address is private, else `direct`);
  start PINGs at once; raise `JoinCompleted(Joined)`.
- REFUSE with my nonce -> `JoinCompleted(Refused)` with code, text and the host's protocol version.
  (If REFUSE answers arrive from several endpoints, the first one counts.)
- Nothing for 10 s -> `JoinCompleted(NoAnswer)`.

(2026-12-31) Pinned down:

- `CancelJoin()` **does** raise `JoinCompleted(Cancelled)`. (The room client swallows the one that
  belongs to its own cancel, so a join started right after a cancel is not ended by it.)
- A REFUSE or JOINED whose nonce is not the current attempt's is ignored.
- The sentence that reaches the player with a refusal (`JoinFinished.Text`) may be longer and more
  useful than `Texts.ForRefusal(code)` - the room package names both version numbers, or which file
  differs. The **code** is exact; the text only has to be a plain sentence.

### 6.4 Paths between members

`SetPeers` gives each member the other members' epochs and endpoints (observed internet endpoint
first, then home-network endpoints). For each new peer:

1. **Punch**: for 5 s send a PING to each of its endpoints every 200 ms (both sides do this at the
   same time; that is the hole punch). A PONG back from an endpoint verifies that endpoint. Use the
   first verified endpoint; prefer a private (home-network) one if both verify. Path = `lan` if the
   endpoint's address is private, else `direct`.
2. **Via host**: if nothing verified after 5 s, send PINGs for that peer to the **host's** endpoint
   (receiver slot = the peer). A PONG back (which also travels through the host) verifies the path
   `host`. If that does not happen within 3 s the path stays `none` and is retried every 3 s.
3. A datagram that authenticates as coming from that peer, arriving from an endpoint that is not the
   host's, also tells me where the peer is: PING that endpoint to verify it.
4. A verified path that produces no PONG for 4 s falls back: direct -> via host -> none
   (`PathChanged`). While the room is in the lobby, a via-host pair retries step 1 every 30 s.
   (2026-12-31) The integrator says which it is with `IOverlay.SetLobby(bool)` on every snapshot
   (`true` when the phase is `lobby`). After `SetLobby(false)` a pair that works through the host is
   never punched again until `SetLobby(true)`, however quiet the game is; a pair with no path at all
   is always retried. Until the first call in a session (and again after `LeaveSession`) the overlay
   falls back to "no game frame sent or received for 10 s" as its idea of the lobby.
5. Guest <-> host is always direct (the join proved it). Its endpoint follows the source of the
   latest authenticated datagram (routers may change the port).

**Relay on the host**: a session datagram whose receiver slot is not 0 is forwarded unchanged to that
slot's endpoint if (a) the sender slot is a member, (b) the datagram came from that member's current
endpoint, (c) the receiver slot is a member, (d) size <= 1400. Otherwise drop and count
(`RelayRefused`). The host does not decrypt it and does not touch the bytes.

`SendFrame(mask, frame, duplicate)`: for each target with a verified path, seal one FRAME datagram
and send it on that path (twice if `duplicate`); skip targets with path `none`.

**Peer lost**: nothing authenticated from a peer for 8 s -> `PeerLost(slot, "silent")`.

(2026-12-31) Pinned down:

- `SetPeers` for a member already known under the same slot and epoch **adds** any endpoint it did
  not have (the ones it had are kept) and punches again; a different epoch replaces the member.
- Control messages queued just before `LeaveSession()` may be lost. BYE (sent three times) and, last
  of all, silence are what the others go by.
- Round-trip figure (`LinkStats.RttMs`): the best of the first 4 answers on a path, then smoothed by
  one eighth per answer. (The first answer on a new path is slow for reasons that are not the path;
  plain smoothing kept such a figure in the lobby for half a minute.) The overlay also runs its
  cipher once when it opens, so the first real ping is not slowed by first use.
- `OverlayCounters.FramesTooBig` counts frames `SendFrame` refused for their size (under 14 or over
  1300 bytes); `FramesSkippedNoPath` counts targets skipped because no path was verified.

### 6.5 Finding rooms on the home network

```
query   "DDOQ" | protocol version (2) | query nonce (8)
answer  "DDOA" | protocol version (2) | query nonce echoed (8) | JSON length (2) | JSON (UTF-8)
```

`BeginLanSearch()` sends one query to every broadcast address of `INetworkEnvironment`, to each port
47820..47829. A host with an announcement set answers queries of its own protocol version, at most
5 per second in total, (2026-12-31) **and only when the query's source address is private**
(`NetText.IsPrivate`: 10/8, 172.16/12, 192.168/16, 169.254/16, 127/8). A query from any other
address gets no answer and is counted in `OverlayCounters.HellosIgnored`: the answer carries the
host's name and the room bits, which together with the address a stranger already has is the whole
room code, and it is larger than the question. Answers within 1500 ms raise `LanRoomFound`. Announcement JSON (set by the
room host, refreshed when it changes; null while not hosting):

```json
{"name":"Ann","players":3,"max":8,"phase":"lobby","bits":2748,"port":47820,"proto":1,"patch":"1.0.0","dol":"<40 hex>"}
```

A guest joins such a room with `JoinTarget{ RoomBits = bits, EndPoints = [answer's source address : port] }`.
The answer reveals the room bits to anyone on the home network; that is intended.

### 6.6 Connection test (`BeginConnectionTest`, result `ConnectionReport`)

1. `INetworkEnvironment.ResolveStunServers()` (`stun.l.google.com:19302`, `stun.cloudflare.com:3478`),
   then `IStun.Begin` from the overlay socket: RFC 5389 Binding Request (type `0x0001`, length 0,
   cookie `21 12 A4 42`, 12 random bytes), retransmitted every 500 ms, 2 s per server; the answer's
   XOR-MAPPED-ADDRESS (`0x0020`, fall back to MAPPED-ADDRESS `0x0001`) is this socket's outside endpoint.
2. `IPortMapper.TryMapUdp(localPort, localPort, "Double Dash Online", 5000)` on a worker thread.
3. Classify:

| Finding | `Nat` | `CanHost` |
|---|---|---|
| a LAN address of this PC equals the STUN address | `Open` | `Yes` |
| UPnP mapping made | as measured | `Yes` (public endpoint = STUN address : mapped port) |
| both servers report the same endpoint | `Easy` | `Probably` |
| the servers report different ports | `Difficult` | `Unlikely` |
| a LAN address or the router's outside address is in `100.64.0.0/10`, and no mapping | as measured | `HomeNetworkOnly` |
| no server answered | `NoAnswer` | `HomeNetworkOnly` |

4. `Headline` and `Details` are plain English and contain no addresses. Required headlines:
   `Yes`: "Good. Friends should be able to connect to you." `Probably`: "Probably fine. Most friends
   will be able to connect to you." `Unlikely`: "Your router makes hosting difficult. Let a friend
   host, or forward UDP port 47820 to this PC." `HomeNetworkOnly`: "You can't host over the internet
   from this connection. You can still join a friend's room, or host on your home network."
5. The mapping is removed by `ReleasePortMapping()` / `Close()`. Tests use fakes for both.

---

## 7. Room protocol (Rooms)

### 7.1 hello JSON (inside HELLO; fields may be added, never removed or renamed)

```json
{"proto":1,"app":"0.1.0","name":"Ben",
 "build":{"game":"GM4E01","rev":0,"dol":"<40 hex: SHA-1 of the patched main.dol>","patch":"1.0.0"},
 "dolphin":{"sha1":"<40 hex: SHA-1 of Dolphin.exe>","ver":"2612"},
 "lan":["192.168.1.33:47820"]}
```

`lan` = the guest's own home-network endpoints (at most 4). Build with `BuildFingerprint.BuildToJson`
/ `DolphinToJson`; read with `BuildFingerprint.FromHello`.

Host decision, in this order (`BuildFingerprint.GateCode` does 2):

1. JSON not an object -> `version`.
2. Protocol differs -> `version`; game, revision, patch version or `dol` differs -> `build`.
3. Room phase is not `lobby` -> `closed`.
4. No free slot -> `full`.
5. Otherwise accept: slot = lowest free of 1-7; epoch = the room's join counter + 1 (the host itself
   is epoch 1; the counter never goes back; refuse `full` beyond 65000); name = `Texts.CleanName`.

A different Dolphin fingerprint does not refuse: the member is flagged `dolphin_differs` (and blocks
the start only when the room setting `same_dolphin` is on).

### 7.2 joined JSON (inside JOINED)

```json
{"code":"XFGV-9Z91-KBXX","host_name":"Ann","match":0,"dolphin_differs":false}
```

`code` is "" when the host has none. The first `room` snapshot follows on the control channel.

(2026-12-31) Additions the room package makes, all ignored by a peer that does not know them:

- hello fields `run` (random per app start, up to 32 letters or digits) and `try` (join attempt
  counter); refuse code `stale` for an attempt not newer than the last one from the same run (the
  guest's overlay normally never sees it, because its nonce is old). `JoinFinished.Code` can
  therefore be a `RefuseCode` value, `noanswer`, `cancelled` or `stale`.
- notice field `why`: `leave`, `bye`, `silent`, `control`, `quiet` or `rejoin`.
- Right after `JoinCompleted(Joined)` the guest raises a stand-in snapshot with revision 0 (itself and
  the host, phase from `joined.match`), so the window has a lobby to draw before the first real one.
- The host sends a snapshot at least every 5 s even when nothing changed (heartbeat).
- Room-level limits (`Ddo.Rooms.RoomTimings`): a member whose room client is quiet for 12 s (lobby,
  linking) or 20 s (racing) is dropped; a guest that hears no room message for 20 s, or no first
  snapshot for 10 s, closes with `HostLost`; join backstop 12.5 s; 12 joins per address per 10 s,
  then 30 s refused (`rate`).
- After a return to the lobby the integrator reports the local stage again at once (7.5 step 6 needs
  a report that has `seen` >= the lobby snapshot).

### 7.3 Control messages (JSON objects; `t` = type; unknown `t` or unknown fields are ignored)

Guest -> host:

| `t` | Fields | When |
|---|---|---|
| `stats` | `seen` (rev of the latest snapshot the guest has), `stage`, `wait_ms`, `speed` (percent or -1), `links`: [{`to`, `path`, `rtt`, `jitter`, `loss`}] for every other member | every 1000 ms |
| `stage` | `seen`, `stage`, `wait_ms` | at once when the local game's stage changes |
| `armed` | `match` | after receiving a snapshot with a new match number (7.5) |
| `leave` | - | leaving by choice (then BYE) |

Host -> guest:

| `t` | Fields | When |
|---|---|---|
| `room` | the whole snapshot (7.4) | on every change; number-only changes at most once a second |
| `go` | `match` | release the start barrier now |
| `notice` | `kind` (`joined`, `left`, `lost`, `start`, `lobby`, `warning`), `slot` (-1 if none), `name`, `text`, `match` | when something happens that players should be told |
| `closed` | `reason` (`host_left`, `dropped`), `text` | the room is over for this guest |

`stage` values: `idle`, `booted`, `waiting`, `searching`, `linked`, `racing` (`GameStageText`).
`path` values: `none`, `lan`, `direct`, `host` (`LinkPathText`).

Not on the wire (DESIGN 4.5 had them for a separate room server): `create`, `join`, `set`, `start`,
`kick`, `signal`, `ping`/`pong`, `welcome`. The host's room logic runs in the host's own app, so the
host's actions are plain method calls; liveness and endpoints come from the overlay.

### 7.4 `room` - the full snapshot (`RoomSnapshot.ToJson` / `FromJson` - already implemented)

```json
{"t":"room","rev":17,"code":"XFGV-9Z91-KBXX","phase":"linking","match":3,"host":0,
 "settings":{"dup_send":true,"barrier":"dhcp","auto_start":false,"strict_ports":false,"input_delay":3,"same_dolphin":false},
 "members":[
   {"slot":0,"epoch":1,"name":"Ann","stage":"waiting","wait_ms":3200,"speed":100,"dolphin_differs":false,
    "ep":["203.0.113.5:47820","192.168.1.20:47820"],
    "links":[{"to":1,"path":"direct","rtt":18,"jitter":2,"loss":0}]},
   {"slot":1,"epoch":2,"name":"Ben","stage":"booted","wait_ms":0,"speed":-1,"dolphin_differs":true,
    "ep":["198.51.100.7:47820","192.168.1.33:47820"],
    "links":[{"to":0,"path":"direct","rtt":22,"jitter":0,"loss":1}]}],
 "why_not_start":"Waiting for Ben to choose Online Race in the game."}
```

- Always the whole room, never a delta. `rev` goes up by 1 per snapshot; ignore one older than yours.
- `ep` of a member = where the others should try to reach it: the endpoint the host observed (for the
  host itself: its internet endpoint from the connection test, if known), then its `lan` endpoints.
  For the overlay only; the window never shows it.
- `links` of member M = M's own latest `stats` (the host fills in its own from the overlay).
- A pair is **verified** when each end reports a path other than `none` to the other
  (`RoomSnapshot.PairVerified`).
- On every snapshot, both host and guests: raise `SnapshotChanged` **first**; then
  `overlay.SetPeers(all other members)`; then, if `match` changed, `overlay.SetMatch(match)` and (guest)
  send `armed`.

### 7.5 Phases and the start sequence

```
lobby --Start()--> linking --every member "linked" or beyond--> racing
  ^                   |                                            |
  +------- ReturnToLobby(), or a member lost / left ---------------+
           (not once the host's own game has been "racing": see step 6)
```

1. `Start()` (allowed only when `WhyNotStart()` is null): match + 1, phase `linking`, snapshot to
   everyone, notice `start`. The host's overlay gets `SetMatch` too.
2. Each guest, on that snapshot: `SnapshotChanged`, `SetMatch`, send `armed {match}`.
3. When every guest has sent `armed` for this match - or 2000 ms after step 1 - the host sends
   `go {match}` to everyone and raises `Go(match)` itself.
4. A guest raises `Go(match)` on a `go` whose match equals its current match; other `go`s are ignored.
   (The integrator answers `Go` with `IFrameSwitch.Release()`.)
5. When every member's stage is `linked` or `racing`: phase `racing`, snapshot. If 60 s pass in
   `linking` first: one notice `warning` with `Texts.LinkingSlow`; nothing else happens.
6. (2026-12-31) A member lost or left in phase `racing` after the host's stage has been `racing` at
   least once in this match: the phase stays `racing`, notice `left` / `lost` with
   `Texts.RaceGoesOnLeft` / `RaceGoesOnLost`; the switches race on without that member (section 16).
   Otherwise: `ReturnToLobby()`, or a member lost or left while not in the lobby: phase `lobby`, snapshot, notice
   (`lobby`, or `lost` / `left` with `Texts.BackToLobbyBecause`). The room is kept. The host then treats
   every member's stage as at most `booted` until it receives a `stats`/`stage` whose `seen` is at
   least that snapshot's `rev` (so stale "waiting" reports cannot trigger a start).
   (The integrator answers a snapshot whose phase became `lobby` with `IFrameSwitch.Hold()`.)
7. With setting `auto_start` on, the host calls `Start()` itself once `WhyNotStart()` has been null
   for 1500 ms without a break.

Members leaving: guest `leave` or `PeerLost(slot, "bye")` -> notice `left`; `PeerLost` with "silent" or
"control" -> notice `lost`. The slot is freed at once (no resume in V1); the epoch is never reused.
Host `Leave()`: `closed {host_left}` to everyone, then BYE; `Closed(YouLeft)` locally.
Guest: `PeerLost(0, ...)` -> `Closed(HostLost)` (or `HostClosed` after a `closed`/BYE from the host).

### 7.6 `WhyNotStart()` - first rule that applies (host; also sent in every snapshot)

| # | Condition | Text |
|---|---|---|
| 1 | phase is not `lobby` | `Texts.MatchRunning` |
| 2 | fewer than 2 members | `Texts.WaitingForFriend` |
| 3 | some pair is not verified (lowest slots first) | `Texts.StillConnecting(nameA, nameB)` |
| 4 | some member's stage is `idle` (lowest slot first) | `Texts.WaitingForGame(name)` |
| 5 | some member's stage is `booted` | `Texts.WaitingForOnlineRace(name)` |
| 6 | setting `same_dolphin` on and a member has `dolphin_differs` | `Texts.DifferentDolphin(name)` |
| - | otherwise | null: Start is allowed |

"Has asked for its address" (DESIGN 7.7.4) = stage `waiting` or beyond. With barrier mode `off`,
rules 4 and 5 are skipped.

### 7.7 Settings (host only; in every snapshot)

| JSON | C# | Default | Effect |
|---|---|---|---|
| `dup_send` | `DuplicateSend` | true | unicast game frames are sent twice (broadcast/multicast always are) |
| `barrier` | `Barrier` | `dhcp` | start-barrier mode, section 10 |
| `auto_start` | `AutoStart` | false | 7.5 step 7 |
| `strict_ports` | `StrictPorts` | false | frame-filter port list on, section 8.4 |
| `input_delay` | `InputDelayFrames` | 3 | 2, 3 or 4 frames from button to kart; section 16. Changes only in the lobby, and then every game is started again |
| `same_dolphin` | `RequireSameDolphin` | false | 7.6 rule 6 |

Every member applies the snapshot's settings to its own switch (`SwitchOptions`).

---

## 8. Frame filter and switch decision (NetL2 - `IFrameFilter.Classify`)

Default deny. Pure function of (direction, peer slot, frame, slot table, options). Offsets are from
the start of the Ethernet frame. "my" = `table.MySlot`; "member" = a slot present in `table`.

### 8.1 From my game (`FromGame`)

| # | Test | Result |
|---|---|---|
| G1 | length < 14 | Drop `TooShort` |
| G2 | length > 1300 | Drop `TooBig` (the switch also raises `SwitchWarning FrameTooBig`, once per session) |
| G3 | source address (bytes 6-11) is not my slot address | Drop `WrongSourceMac` (warning `WrongGameAddress`, once) |
| G4 | EtherType (12-13) is `0x0806` -> ARP rules; `0x0800` -> IPv4 rules; else | Drop `EtherType` |

(2026-12-31) One more IPv4 rule, checked right after the DHCP-request rule (I2): **UDP with source
port 67 and destination port 68 from the game -> Drop `LocalOnly`.** A game that sends something
shaped like a DHCP server's answer must not have it carried to every member before they drop it:
no DHCP ever crosses the overlay, in either direction.

ARP (needs length >= 42; hardware type 1, protocol `0x0800`, sizes 6 and 4, operation 1 or 2; else Drop `BadArp`):

| # | Test | Result |
|---|---|---|
| A1 | sender hardware address (22-27) is not my slot address | Drop `BadArp` |
| A2 | sender IP (28-31) is neither `0.0.0.0` nor my slot IP | Drop `WrongSourceIp` |
| A3 | target IP (38-41) is `10.77.0.1` and operation is 1 | `GatewayArp` (answered locally) |
| A4 | target IP is not one of `10.77.1.1` .. `10.77.1.8` | Drop `BadArp` |
| A5 | destination address is broadcast | Forward to all other members, duplicate |
| A6 | destination address is a member's slot address (not mine) | Forward to that slot; duplicate = `DuplicateUnicast` |
| A7 | otherwise | Drop `WrongDestination` |

IPv4 (needs length >= 34; version 4; header length >= 20 and inside the frame; total length <= frame length - 14; else Drop `BadIpHeader`):

| # | Test | Result |
|---|---|---|
| I1 | more-fragments flag set or fragment offset not 0 | Drop `IpFragment` |
| I2 | UDP, source port 68, destination port 67 | `Dhcp` (handled locally; never forwarded) |
| I3 | protocol 2 (IGMP) | Drop `Igmp` (expected and harmless) |
| I4 | source IP is not my slot IP | Drop `WrongSourceIp` (if it is `169.254.x.x`: warning `GameSelfAssigned`, once) |
| I5 | protocol is neither 6 (TCP) nor 17 (UDP) | Drop `Protocol` |
| I6 | destination address `01:00:5e:7f:ff:fa`, destination IP `239.255.255.250`, UDP, destination port 1900 | Forward to all other members, duplicate |
| I7 | destination address broadcast, destination IP `255.255.255.255` or `10.77.255.255`, UDP | strict ports: Drop `Port`; otherwise Forward to all other members, duplicate |
| I8 | destination address is member S's slot address (S not me) **and** destination IP is S's slot IP | port check 8.4, then Forward to S; duplicate = `DuplicateUnicast` |
| I9 | otherwise (gateway address, absent slot, address/IP mismatch, other multicast) | Drop `WrongDestination` |

### 8.2 From a peer (`FromPeer`, sender slot S already authenticated by the overlay)

| # | Test | Result |
|---|---|---|
| P1 | length < 14 / > 1300 | Drop `TooShort` / `TooBig` |
| P2 | source address is not S's slot address (this also rejects the gateway address) | Drop `WrongSourceMac` |
| P3 | EtherType not ARP / IPv4 | Drop `EtherType` |
| P4 | ARP: malformed, or sender hardware address not S's | Drop `BadArp` |
| P5 | ARP: sender IP neither `0.0.0.0` nor S's slot IP | Drop `WrongSourceIp` |
| P6 | ARP: target IP is `10.77.0.1` | Drop `LocalOnly` |
| P7 | ARP: destination address is broadcast or my slot address | Forward (deliver to my game) |
| P8 | IPv4: header bad / fragment | Drop `BadIpHeader` / `IpFragment` |
| P9 | IPv4: UDP with ports 68 -> 67 or 67 -> 68 | Drop `LocalOnly` |
| P10 | IPv4: IGMP | Drop `Igmp` |
| P11 | IPv4: source IP is not S's slot IP | Drop `WrongSourceIp` |
| P12 | IPv4: protocol not TCP / UDP | Drop `Protocol` |
| P13 | IPv4: destination is the SSDP group (as I6), or broadcast (as I7, not in strict mode), or my slot address **and** my slot IP (port check 8.4) | Forward (deliver) |
| P14 | otherwise | Drop `WrongDestination` |

### 8.3 TCP MSS clamp (both directions, on frames that are being forwarded)

For a TCP segment with the SYN flag: walk the options (kind 0 = end, 1 = no-op, others have a length
byte); an MSS option (kind 2, length 4) larger than 1200 is rewritten to 1200 and the TCP checksum
fixed incrementally (RFC 1624: `HC' = ~(~HC + ~m + m')`). The decision's `Frame` is then a new array.
This keeps every TCP 1900 frame under 1300 bytes without fragmenting.

### 8.4 Port check (only when `StrictPorts` is on)

- UDP between slots: source or destination port 26512, or source or destination port 1900.
- TCP between slots: source or destination port 1900.
- Anything else: Drop `Port`.

With `StrictPorts` off (the V1 default, see section 15), any UDP or TCP port between slot addresses
passes, and the switch logs each new (protocol, source port, destination port) once in `app.log`
("New game port seen: UDP 1900 to 3074") so the lab can confirm the list. The address rules above
are what keep the tunnel closed: a frame can only come from an emulated console and only go to
another member's emulated console.

### 8.5 What the switch does with the decision

| Decision | Action |
|---|---|
| FromGame `Dhcp` | section 9 / 10 |
| FromGame `GatewayArp` | deliver `BuildGatewayArpReply` to my game |
| FromGame `Forward` | if the barrier is holding frames (section 10) -> count as `Held`; else `carrier.SendFrame(TargetMask, Frame, Duplicate)` |
| FromPeer `Forward` | if the barrier is holding frames -> count as `Held`; else `port.Deliver(Frame)` |
| `Drop` | count under the reason; log the first of each reason per session in `app.log` |

No slot table set: every frame both ways is dropped as `Held` and DHCP is not answered.

(2026-12-31) Two drops that have no reason of their own use these: a DHCP request whose client
address is not this seat's console counts as `LocalOnly` (the player is told through warning
`WrongGameAddress`); a peer's frame that arrives while no Dolphin is attached counts as `Held`.
`SwitchStats` carries totals so nothing goes unaccounted: `FromGameTotal = FromGameForwarded +
FromGameDropped + DhcpRequests + GatewayArpAnswers` and `FromPeerTotal = FromPeerDelivered +
FromPeerDropped`. `DhcpAnswers` counts answers actually given to an attached game.

---

## 9. Local answers: DHCP and gateway ARP (NetL2 - `IDhcpAnswerer`)

Request (from the game): Ethernet | IPv4 | UDP 68 -> 67 | BOOTP (op 1, htype 1, hlen 6, xid at +4,
flags at +10, ciaddr at +12, chaddr at +28, magic `63 82 53 63` at +236, options from +240).
Option 53 = message type: 1 DISCOVER, 3 REQUEST (others: no reply). `chaddr` must be my slot
address, otherwise no reply.

Reply frame:

| Layer | Contents |
|---|---|
| Ethernet | destination = the game's address (broadcast if BOOTP flags bit `0x8000` is set); source `00:09:bf:77:00:01`; type `0x0800` |
| IPv4 | `45 00`, total length, id 0, no flags, TTL 64, protocol 17, header checksum, source `10.77.0.1`, destination `255.255.255.255` |
| UDP | source 67, destination 68, length, checksum computed over the pseudo-header (0 is sent as `0xFFFF`) |
| BOOTP | op 2, htype 1, hlen 6, hops 0, xid echoed, secs 0, flags echoed, ciaddr 0, **yiaddr = slot IP**, siaddr `10.77.0.1`, giaddr 0, chaddr echoed (16 bytes), sname and file zero, magic cookie |
| Options, in this order | 53 = 2 (OFFER, answering DISCOVER) or 5 (ACK, answering REQUEST); 54 server `10.77.0.1`; 51 lease 604800 s; 58 renew 302400 s; 59 rebind 529200 s; 1 mask `255.255.0.0`; 28 broadcast `10.77.255.255`; 3 router `10.77.0.1`; 6 DNS `10.77.0.1`; 255 end |
| Padding | zero bytes until the BOOTP part (from op) is 300 bytes |

REQUEST is answered with ACK when (option 50 absent or = slot IP) and (ciaddr = 0 or = slot IP) and
(option 54 absent or = `10.77.0.1`); otherwise NAK: option 53 = 6, option 54, end; yiaddr 0;
Ethernet destination broadcast.

Gateway ARP reply (to an ARP request for `10.77.0.1`): Ethernet destination = requester, source =
gateway address, type `0x0806`; ARP operation 2, sender = gateway address + `10.77.0.1`, target =
the request's sender address and IP; padded with zeros to 60 bytes.

Nothing from or to `10.77.0.1` / `00:09:bf:77:00:01`, and no DHCP, ever crosses the overlay (rules
G/I send it to local handling; P2, P6, P9 reject it from peers).

---

## 10. Start barrier and game stage (NetL2 - `IStartBarrier`, `IFrameSwitch`)

`Hold()` arms the barrier, `Release()` opens it. The integrator calls `Hold()` when a room is entered
and whenever the phase becomes `lobby`, and `Release()` on `Go`.

| Mode (`settings.barrier`) | While holding | On `Release()` |
|---|---|---|
| `dhcp` (default) | Remember the latest DISCOVER/REQUEST; do not answer. Stage `waiting`. If 20 s pass since the first request of this hold: answer anyway (so the game never falls back to a `169.254` address), mark `Expired`, raise warning `BarrierExpired`, stage `searching`. Frames other than DHCP from the game are dropped (`Held`); frames from peers are delivered. | Answer the remembered request at once; answer later requests at once; forward normally. |
| `frames` | Answer DHCP at once. Stage `waiting` once answered. Forward nothing to peers and deliver nothing from peers (`Held`). No expiry. | Forward and deliver normally. Stage `searching`. |
| `off` | Nothing is held. | - |

(2026-12-31) In every mode, holding or not, an ARP request for the gateway `10.77.0.1` is answered
locally as soon as a slot table is set (8.5): it never leaves the PC, and a game that checks its
gateway before it searches must not be starved.

(2026-12-31) `Hold()` while a request is still unanswered keeps the request, `AskedAtMs` and stage
`AskedForAddress`; the 20 s limit keeps counting from the first request. `Hold()` on a game that
already has its address gives `Booted`, `Answered = false`, `AskedAtMs = -1`. The integrator may call
`Hold()` as often as it likes.

Why three modes: the game's own patience (DHCP wait before self-assigning, length of the search
window) was unmeasured when this was written; the lab experiments pick the default. `dhcp` is
DESIGN's bet. (2026-12-31) Since read from the game's code (`re/net/README.md`, not yet seen in a
running game): the game asks for its address at 4, 8 and 16 s and gives up after about 28 s, then
spends up to 80 s on a self-assigned address. `BarrierMaxHoldMs` = 20 s stays inside that. The same
reading says the game ends a race when a console is silent for 300 frames (5 s), not 20 s, and that
whoever presses START on the "systems connected" screen becomes the game's own host, the lowest
address winning a tie - so the app tells the room's host (slot 0, the lowest address) to press it and
everyone else to wait.

Stage of the local game (`IFrameSwitch.Stage`, raises `StageChanged`):

| Stage | Wire | Rule |
|---|---|---|
| `NotRunning` | `idle` | no Dolphin attached to the port |
| `Booted` | `booted` | Dolphin attached; also after `Hold()` |
| `AskedForAddress` | `waiting` | per the table above |
| `Searching` | `searching` | the game has its address and the barrier is open |
| `Linked` | `linked` | at least one UDP 26512 datagram sent to a peer **and** one received from a peer since the release |
| `Racing` | `racing` | `GameDataPerSecond` >= 20 for 3 s in a row; back to `Linked` after 3 s below 5 |

`ClientLost` -> `NotRunning`. A new DHCP request after release (the player left and re-entered Online
Race) is answered at once and sets the stage back to `Searching`. `WaitingMs` = time since the first
request of the current hold while `waiting`, else 0. The integrator merges in the engine: if the
switch says `NotRunning` but `IEngine.GameState` is `Running`, it reports `Booted`.

While the barrier holds and Dolphin is attached, the integrator shows `Texts.OsdWaiting(ready, total)`
through `IDolphinPort.Osd` when the count changes (not more than once a second).

---

## 11. Engine

### 11.1 Folders (`AppPaths`)

`DataDir` = `%APPDATA%\DoubleDashOnline`, or the exe's folder when an empty `portable.txt` lies beside
the exe. Inside: `config.json`, `game\` (`sys\main.dol`, `files\...` - the private patched copy),
`dolphin-user\`, `logs\`, `temp\`. Never write to `%APPDATA%\Dolphin Emulator` (reading the player's
controller settings from it once, to copy them, is allowed). Never modify the disc image.

### 11.2 `config.json` (`AppSettings`)

```json
{"player_name":"Ann","dolphin_path":"C:\\...\\Dolphin.exe","disc_image_path":"D:\\...\\game.rvz",
 "fullscreen":true,"overlay_port":47820,"dolphin_port_address":"127.0.0.1",
 "last_join_text":"","duplicate_send":true,"capture_frames":false,
 "window_fullscreen":false,"memory_card":true}
```

(2026-12-31) `fullscreen` is the game's full screen; `window_fullscreen` is the app window's own
(F11 / Alt+Enter), remembered by the window through `SaveSettings`. `memory_card` is a developer
switch, see 11.3.

Missing or damaged file -> defaults. Keys this build does not know survive a load and save.

### 11.3 Launch

```
Dolphin.exe -u "<DataDir>\dolphin-user" -b -e "<DataDir>\game\sys\main.dol"
  -C Dolphin.Core.SerialPort1=10
  -C Dolphin.Core.BBA_XLINK_IP=<GameLaunch.DolphinPortAddress>
  -C Dolphin.Core.BBA_MAC=<SlotAddress.MacText(slot)>          e.g. 00:09:bf:77:01:03
  -C Dolphin.Core.BBA_XLINK_CHAT_OSD=True
  -C Dolphin.Core.EnableCheats=False
  -C Dolphin.Display.Fullscreen=<True|False>                   from GameLaunch.Fullscreen   (2026-12-31)
```

plus the locked-down private profile of DESIGN 7.7.5 written into `dolphin-user\Config\` before the
launch (hybrid ubershaders; save-state, load-state, speed, pause and reset hotkeys unbound; no pause
on focus loss; background input on; emulation speed 100%; no CPU clock override; dual core; memory
card = a GCI folder inside `dolphin-user`). The exact INI keys are the engine
builder's to confirm against Dolphin's source notes in `research/dolphin-bba.md`; anything not
confirmed there is a listed risk, not a fact. Booting an extracted folder through `sys\main.dol` is
"by code reading" (DESIGN 4.7) and has not been run.

`LaunchGame` requires the Dolphin port to be listening already (the integrator guarantees the order).
`StopGame` stops only the process the engine started, by process id.

(2026-12-31)

- **Audio**: "audio stretching off" is gone from the list. Dolphin build 2612 has no `AudioStretch`
  key at all (its audio keys are `AudioPreservePitch`, `AudioFillGaps`, `AudioBufferSize`,
  `AudioLatency`; none changes emulation speed), so no audio setting is needed. The engine still
  writes `AudioStretch = False` for builds that have the key; a build without it ignores the line,
  and setup notes the unknown name in `app.log`.
- **When the game's port is taken**: `LaunchGame` does not throw. If another program holds UDP 34523
  on the Dolphin port address, Dolphin is not started, `GameState` becomes `ExitedUnexpectedly` and
  `LastGameProblem` is `Texts.XlinkRunning`. If nothing at all listens there, the game is started
  anyway and `app.log` gets a warning. The controller copies `LastGameProblem` into
  `AppStatus.GameProblem`, and the window shows it where it used to say only "Your game closed."
- **`StopGame` does not block**: keep ticking the engine; the state goes `Stopping` -> `NotRunning`.
  `StopGame` on `ExitedUnexpectedly` clears it to `NotRunning`.
- **Memory card**: the GCI folder stays the default. `re/menu/SAVE.md` argues for no card at all
  (every player then has the factory record; unlock flags are ORed across consoles in LAN mode, so a
  save is not needed for equal unlocks) - but without the title-screen edit P2 a card-less game asks
  a question at every boot whose default answer is No, and P2 has not been run in the emulator. Until
  it has, `"memory_card": false` in `config.json` is the way to try the card-less profile.
- **Controller**: background input is on (DESIGN 7.7.5), so a press on the controller reaches the
  game even while the app window is in front. The window therefore stops reading the controller
  while the game is starting, running or stopping (keyboard and mouse still work) and says so once.

### 11.4 Setup and fingerprint

Steps (`SetupStep`): CheckingDolphin (exe + `DolphinTool.exe` beside it, XLink adapter present, SHA-1
of the exe) -> CheckingDisc (`DolphinTool header`: game id `GM4E01`, revision 0) -> Extracting
(`DolphinTool extract` to `temp\`) -> Patching (in `temp\`: manifest of DESIGN 4.7; refuse on any
`old_sha1` mismatch; check `result.dol_sha1`) -> the finished copy is moved to `game\` with one
rename -> PreparingProfile -> Done. Any failure: `Failed` with a plain sentence; nothing half-made is
left in `game\`. (2026-12-31: the order was "move, then patch", which could leave an unpatched game
in `game\`.) Setup saves `dolphin_path` and `disc_image_path` into `config.json` itself as each check
passes - also when it was started from Settings with a new disc - so the controller and the window
only re-read the settings after `Done`.

The patch file is `<ExeDir>\patch\onlinerace-<version>.mkddpatch` (a zip of `manifest.json` and
`blobs\`, our bytes only). (2026-12-31) `.mkddpatch` is the one name; the engine also accepts the
same file named `.ddopatch`, and the distribution folder carries only `.mkddpatch`. Besides the
fields of DESIGN 4.7 the manifest carries `format` (1), `files[]` (`path`, `size`, `old_sha1`,
`new_sha1` of each whole file) and `ops[].new_sha1`; unknown keys are ignored; "already patched" is
judged from every `files[]` row, not from `main.dol` alone (three of the four patched files are
archives). Full format: `gamepatch/PATCH-FORMAT.md`. Patch 1.0.0: 9 same-size edits in 4 files, stock
`main.dol` `e389e50357d4a5076ab3d38672204658f411123d`, patched
`b08262771ddf3ab3a6eddb48eacf775587f2b748`. The three further `main.dol` edits asked for by the menu
analysis (LAN row always shown, no memory-card question, everything unlocked) are **not** in 1.0.0:
none has been run in the emulator. No patch file -> `Failed`: "The online patch file is missing. Unzip the
whole Double Dash Online folder again."

`GetFingerprint()`: `Protocol` = 1, `Game`/`Rev` from the disc check, `PatchVersion` = manifest
`patch`, `DolSha1` = SHA-1 of `game\sys\main.dol` after patching, `DolphinSha1` = SHA-1 of
`Dolphin.exe`, `DolphinVersion` = what Dolphin reports.

---

## 12. Logs (`ILog`; the file-backed log is the engine's)

- Two files in `logs\`: `app.log` (setup, Dolphin, window, errors, filter counters) and `online.log`
  (rooms, links, stages - readable by a player). At start-up each existing file is renamed to
  `*.previous.log` (replacing the older one).
- File line: `HH:mm:ss.fff [source] sentence` (`LogFormat.FileLine`); first line of each file: the
  date, the app version and the protocol version. One event = one line. `source` is one of `l2`,
  `overlay`, `rooms`, `engine`, `ui`, `app`, `test`.
- Plain English sentences that end with a full stop: "Player 3 joined.", "Player 2 and Player 5 are
  connected directly (round trip 24 ms).", "Player 4 lost connection (no data for 8 seconds).".
- Never an IP address, room code, invite, secret or file content. `online.log` never has a player's
  name: use `LogFormat.Player(slot)`. Places are "this PC", "home network", "internet".
- Shared events are logged on both sides with the same wording and the match number
  ("Match 3: start released.").
- Repeating events are logged once with a count later ("Dropped 214 frames: not for a member."),
  never once per frame. A file stops growing at 5 MB with one last line saying so.
- Logging never throws and never blocks the frame path (queue the line; a writer thread flushes
  within a second).

---

## 13. Putting it together (integrator; every builder must provide its factory exactly)

```csharp
namespace Ddo.NetL2 {
  public static class L2Factory {
    public static IDolphinPort  CreateDolphinPort(DolphinPortOptions options, IClock clock, ILog log);
    public static IFrameFilter  CreateFilter();
    public static IDhcpAnswerer CreateDhcpAnswerer();
    public static IFrameSwitch  CreateSwitch(IClock clock, ILog log);
  }
}
namespace Ddo.NetOverlay {
  public static class OverlayFactory {
    public static INetworkEnvironment CreateRealEnvironment(ILog log);
    public static IOverlay            CreateOverlay(INetworkEnvironment environment, IClock clock, ILog log);
    public static IImpairedNetwork    CreateImpairedNetwork(IClock clock, int seed);
    // An environment whose transport is an endpoint of the impaired network. stun/mapper may be null
    // (then STUN gets no answer and port mapping fails).
    public static INetworkEnvironment CreateTestEnvironment(IImpairedNetwork network, System.Net.IPAddress myAddress,
                                                            IStun stun, IPortMapper mapper);
  }
}
namespace Ddo.Rooms {
  public static class RoomFactory {
    public static IRoomHost   CreateHost(IOverlay overlay, IClock clock, ILog log);
    public static IRoomClient CreateClient(IOverlay overlay, IClock clock, ILog log);
  }
}
namespace Ddo.Engine {
  public static class EngineFactory {
    public static IEngine Create(string exeDir, IClock clock);   // owns its own file log (IEngine.Log)
    // (2026-12-31) dataRootOrNull plays the part of %APPDATA% (the data folder is
    // dataRootOrNull\DoubleDashOnline); portable.txt beside the exe still wins. For test instances.
    public static IEngine Create(string exeDir, IClock clock, string dataRootOrNull);
  }
}
namespace Ddo.Ui {
  public static class UiFactory {
    // Creates the WPF Application and main window on the calling (STA) thread, runs until the window
    // closes, returns the process exit code. Calls controller.Shutdown() on close.
    public static int Run(IAppController controller);
    // (2026-12-31) Test hook: the same window with a private in-memory clipboard; script runs once on
    // its own thread and presses, types and reads the real window through IUiDriver.
    public static int Run(IAppController controller, Action<IUiDriver> script);
  }
}
```

(2026-12-31) Also public in `Ddo.NetL2`, additions only: `L2Factory.CreateDolphinHub`,
`CreateLocalBus`, `CreateLocalHub` and the classes `DolphinHub` (several local Dolphins on one
loopback port, seated by adapter address), `LocalFrameBus` (in-process `IFrameCarrier` x 8) and
`LocalHub` (hub + bus + one switch per seat). They exist for the lab and for
`NetL2.SelfTest.exe -hub`; the app does not use them.

Wiring order in `src/App` (the integrator's job, listed so every builder knows the calls it will get):

1. `engine = EngineFactory.Create(exeDir, clock)`; `log = engine.Log`.
2. `overlay = CreateOverlay(CreateRealEnvironment(log), clock, log)`; `overlay.Open(...)` at start.
3. `port = CreateDolphinPort(...)`; `sw = CreateSwitch(clock, log)`; `sw.Attach(port, overlay)`.
4. `host = CreateHost(overlay, ...)`; `client = CreateClient(overlay, ...)`.
5. One tick thread (above-normal priority, 5 ms): `overlay.Tick(); host.Tick(); client.Tick(); sw.Tick(); port.Tick(); engine.Tick();`
6. Entering a room (created or joined): `port.Start()`; `sw.SetSlotTable(...)`; `sw.Hold()`;
   `engine.LaunchGame(slot)`.
7. `SnapshotChanged`: `sw.SetSlotTable(new SlotTable(mySlot, snapshot.MemberMask))`,
   `sw.SetOptions(from snapshot.Settings)`, `overlay.SetLobby(phase == lobby)`; phase became `lobby`
   -> `sw.Hold()` and report the stage again.
8. `sw.StageChanged` / once a second: `session.ReportLocalStage(stage, sw.WaitingMs)`,
   `session.ReportLocalGameSpeed(...)`.
9. `Go` -> `sw.Release()`.
10. `Closed` / leaving: `engine.StopGame()`; `sw.SetSlotTable(null)`; `overlay.LeaveSession()` (the room
    object does this itself on `Leave()`); host also `overlay.ReleasePortMapping()` and
    `SetLanAnnouncement(null)`.

Who calls what on the overlay: the **room objects** call `StartHosting`, `AcceptHello`, `RefuseHello`,
`BeginJoin`, `CancelJoin`, `SetPeers`, `SetMatch`, `SendControl`, `LeaveSession`, `SetLanAnnouncement`,
`BeginLanSearch`, `GetLinkStats`, `GetObservedEndPoint`. The **frame switch** calls `SendFrame` and
listens to `FrameReceived`. The **integrator** calls `Open`, `Close`, `BeginConnectionTest`,
`ReleasePortMapping`, `Tick`, `SetLobby`, and `BeginLanSearch` for the window's list of home-network
rooms (it turns each `LanRoomFound` announcement into a `LanRoomEntry`).

(2026-12-31) What `src/App` does beyond the ten steps, so the window and the tests can rely on it:

- **One place starts and stops Dolphin**: the tick thread. Entering a room and `RestartGame` ask for
  a fresh game (a running one is stopped first; never two at once); leaving, `Closed` and `Shutdown`
  ask for none. A game that closed by itself is not restarted behind the player's back, and a start
  that failed is shown (`AppStatus.GameProblem`) and not retried until the player asks.
- **The Dolphin port** is opened on entering a room and closed on leaving it.
- **The router's port** stays open only while a room is hosted: `CreateRoom` runs a fresh connection
  test every time, and a test run from the menu gives its mapping back when it ends.
- **Messages**: every room notice becomes an `IAppController.Message` (Warning for `lost` and
  `warning`, Info otherwise) with `UiMessage.Slot` set to the player it is about; a room that closes
  for any reason but the player's own Leave gives a Warning; join failures give an Error and the
  phase goes back to `Ready`; a cancelled join gives nothing. A switch warning is shown once per
  room. When a match starts the host is told to press START in the game and guests are told to wait.
- **Home-network list**: only a search the window asked for (`FindLanRooms`, last 2.5 s, phase
  `Ready`) fills it - the room client's own searches while joining by code do not.
- **Shutdown** (once; later calls do nothing): leave or close the room, stop the game and wait up to
  6 s for it, stop the tick thread, dispose rooms, switch, port; `ReleasePortMapping`; `Close` the
  overlay (which removes the router mapping); dispose the engine (which ends a Dolphin that is
  somehow still there, and flushes the logs).
- **One copy per data folder** (a named mutex made from the folder's path); `--data-root DIR` gives a
  test instance its own. **Crash handler**: `crash.txt` in the logs folder and a line in `app.log`
  (exception type and stack, never the message), then the game it started is stopped.
- **Test mode** (`--test-loopback 127.x.y.z` and friends, see `src/App/README.md`): the real network
  environment is never created; one loopback address, no STUN, no UPnP, no name lookup, and a
  transport that refuses and counts any datagram for an address outside 127.0.0.0/8.

---

## 14. Tests

- Every package: `build.ps1 -Package <P> -Test` must end `BUILD OK`. Output lines are
  `PASS suite.name (ms)`, `FAIL suite.name: reason`, `RESULT suite: N passed, M failed`.
- Deterministic network tests: `FakeClock` + `IImpairedNetwork` (seeded). The loop is: advance the
  clock 1 ms, `network.Tick()`, `Tick()` every node. No sleeping, no real sockets needed.
- Real-socket tests bind `127.0.0.x` only. No test contacts another host, starts Dolphin, maps a
  port or shows a window that needs a click.
- The Tests package (`src/Tests` and/or `app/tests`): its own code and `SelfTest` build against
  Contracts alone; code under an `Integration` folder is compiled only into
  `out/App/DoubleDashOnline.Tests.exe`, where every package's real code is present
  (entry point `Ddo.Tests.Integration.Program`).
- Exit numbers for the product (DESIGN 7.7.1): game speed at least 95% averaged over a race, no
  stall over 250 ms, identical finishing order on every console. Nobody may claim these from a test
  that did not run the game.

---

## 15. Decisions made here, and where this departs from DESIGN

Things DESIGN left open, decided here:

1. **Host = slot 0, always.** Guests get the lowest free slot. No host migration.
2. **Session header** is 16 bytes with a receiver slot and the sender's epoch (DESIGN 4.4 had 14 bytes
   and neither). Needed for per-pair keys and for the host to relay without decrypting.
3. **Keys include both epochs** (DESIGN 7.7.3 names only the sender's). Without the receiver's epoch,
   a newcomer who takes a freed slot could be replayed old datagrams addressed to that slot.
4. **JOINED carries a binary part** (slot, epochs, secret) so the overlay can start the session
   without understanding room JSON.
5. **`armed` before `go`** (new message). Game frames carry the match number and stale ones are
   dropped; without `armed`, a console that released first would lose its first discovery packets at
   consoles that had not yet heard of the new match.
6. **Messages removed** from DESIGN 4.5's set because the room server is in the host's own process:
   `create`, `join`, `set`, `start`, `kick`, `signal`, `ping`/`pong`, `welcome`. `stage` is kept and
   also folded into `stats`. `notice` is new ("who left and why").
7. **Three barrier modes** (`dhcp`, `frames`, `off`) instead of one, because the game's DHCP patience
   and search window are unmeasured. Default stays DESIGN's (`dhcp`), with a 20 s cap after which the
   game gets its address anyway.
8. **Frame-filter ports are not enforced by default** (`strict_ports` off). DESIGN says "only the
   game's ports", but the port list is unconfirmed (SSDP answers may use other source ports) and a
   wrong list silently breaks discovery. Addresses are enforced always; ports are logged until the
   lab confirms them, then the default flips.
9. **TCP MSS clamp to 1200** so the 1300-byte frame limit (DESIGN 7.7.9: no fragmentation) cannot be
   hit by the TCP 1900 description fetch.
10. **DHCP option list** (section 9), lease 7 days.
11. **Check bits** of the room code: the 12-bit mix in 2.2. Invite layout: 2.4.
12. **Join by code also searches the home network** for 375 ms, so two players behind one router work.
13. **A room code is only offered when the outside port is 47820..47835**; otherwise invite only.
14. **Timeouts** in section 1 (join 10 s, silence 8 s, punch 5 s, and so on).
15. **`auto_start` is off by default**, so a host can wait for late friends.
16. **Stage names**: `searching` added between `waiting` and `linked`.
17. **Room code, invite, JSON, snapshot conversion and the crypto reference live in Contracts** (already
    written and tested) so both ends cannot drift apart.

Changed on 2026-12-31 when the packages were put together (each is answered in
`CONTRACT-REQUESTS.md`):

18. **A typed room code is refused unless it names an internet address** (2.5), in Contracts, so no
    caller can forget the check.
19. **A host answers a home-network search only from a home-network address** (6.5).
20. **`IOverlay.SetLobby`** tells the overlay the room phase (6.4 rule 4); the 10 s idle guess is
    only the fallback before the first call.
21. **Round-trip figure**: best of the first 4 answers, then smoothed (6.4). Found by running two
    copies of the real app on one PC: the lobby showed 25 to 41 ms and "Slow" for a link that
    measures under 1 ms.
22. **New fields, additions only**: `OverlayCounters.FramesTooBig` / `FramesSkippedNoPath`;
    `SwitchStats.FromGameTotal` / `FromPeerTotal` / `DhcpRequests`; `AppSettings.WindowFullscreen` /
    `MemoryCard`; `AppStatus.GameProblem`; `UiMessage.Slot`; `Texts.LeftDuringMatch`;
    `NetText.IsInternet`.
23. **Setup patches in `temp\` and moves once** (11.4); **`.mkddpatch`** is the patch file's name.
24. **Sixth `-C` pair** for full screen; **no audio key**; **`LaunchGame` never throws for a taken
    port** (11.3).
25. **Filter**: a DHCP-server-shaped frame from the game is dropped at the sender (8.1); gateway ARP
    is answered while the barrier holds, and `Hold()` keeps an unanswered request (10).
26. **Not adopted**: no memory card by default, and the three extra `main.dol` edits (11.3, 11.4) -
    both wait for a run in the emulator. No new `DropReason` values (8.5 names the ones to use).
27. **Test hooks**: `UiFactory.Run(controller, script)` with `IUiDriver`, `EngineFactory.Create` with
    a data root, `RigMain.AddExtra` (scenarios that only the product exe has), and the app's
    `--test-...` switches (13).

28. **Protocol version 2**: input delay, race traffic (16), 20 s DHCP hold.

Known tensions and unknowns (not solved by this file):

- DESIGN 7.3 says the join handshake is protected by "the room bits plus the invite". The invite adds
  no secret of its own here: both ways in use the same 12-bit join key. Stated honestly in 4.7.
- The DHCP hold gives all players about 20 s to reach the game's confirm screen and the host to
  press Start. If the lab shows the game's own search window is short too, mode `frames` does not
  help either and a game-side patch is needed (DESIGN 5 risk 2).
- Which console the game treats as "console 0" (the one that picks settings) is decided by the game
  (critic gap 4). Slot 0 = host is our numbering only.
- Racing detection from traffic rate is a guess; nothing depends on it.
- Game speed per player: no proven way to read it yet (`IEngine.GameSpeedPercent` may stay -1).
- Nothing here has been run against the game or Dolphin. (2026-12-31: still true of the app. The
  whole chain has been run on one PC with stand-in consoles - the rig's and the lab's - and two
  copies of the real exe; first-run setup has been run once with the real `DolphinTool.exe` and a
  real disc image and gave the predicted `main.dol` hash; no copy of Dolphin has been started by the
  app, and no session has crossed the internet.)
- The controller reaches the game even when the app window is in front (background input). The
  window ignores the controller while the game is open; whether Dolphin's background input should
  stay on at all is worth a second look once someone plays with it.

## 16. Race traffic and input delay (added 2026-12-31)

In a race the game passes its button presses round a ring, console by console, so its speed falls with
the *sum* of all distances. `NetL2/RaceSite.cs` stands in for that ring: it answers the game's race
packets (UDP 26512) itself and sends every console's buttons straight to every other member.
Logic, proofs and test records: `bypass/README.md`.

- **On the wire**: an Ethernet frame with EtherType `0x88B5` inside an ordinary overlay game frame,
  payload = the site's own messages. It never reaches a game and never comes from one; the frame filter
  drops it in both directions (`DropReason.RaceTraffic` when it does not fit the session).
- **Input delay** `D` = 2, 3 or 4 frames (`Proto.MinInputDelay`..`MaxInputDelay`, default 3). It is
  written into the private copy of `main.dol` before every start (`Engine/RacePatch.cs`), together with
  the longer waits and the words that let the app see the game's own position check. The file's
  fingerprint is computed with those words read as stock, so it does not depend on `D`.
- **What a delay carries**: green up to 40 / 70 / 100 ms ping (`Proto.RttGreenMs(D)`), amber 10 ms more.
- **Somebody is gone** (left, lost, or `SwitchOptions.AbsentMask`): after the members agree on the last
  frame that player's buttons were used in, the race goes on with a kart that stands still. Frames to
  the empty seat are swallowed and ARP for it is answered, so the game does not notice.
- **`AbsentMask`** (bit = slot): in phase `racing`, the integrator sets the bit of a member whose stage is
  below `linked`: that member's game has closed or left the session. A game that owes an answer to a race
  packet for 6 s counts as gone too (its own switch reports `booted`).
- **`OutOfStep`** warning: a game's own check saw different positions on two consoles.
- **The game's own rule**: a race ends once all karts but one have finished. One missing player does not
  matter; with two or more missing the host ends the race (`Texts.RaceNeedsHostToEnd`).
- `InputDelayFrames = 0` in `SwitchOptions` means the plain ring (stand-in games in tests only).
