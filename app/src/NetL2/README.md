# NetL2 (WP-D) - the game's side of the network

Namespace `Ddo.NetL2`. Everything between Dolphin's "Broadband Adapter (XLink Kai)" and the
overlay: the loopback port Dolphin talks to, the frame filter, the local DHCP and gateway answers,
the start barrier, the virtual switch, and the stand-in for the game's race ring. Implements
`src/Contracts/NetL2.cs` against CONTRACTS.md sections 3, 8, 9, 10, 13 and 16.

**Status (2026-12-31, evening): compiles with zero warnings; 81 self-tests pass.** The lead has run
this code with two real games in two copies of the app (`bypass/run/ra-*`). What was changed that
afternoon (last section) has run only against simulated consoles, never with a real game.

## What is here

| File | What it is |
|---|---|
| `L2Factory.cs` | Entry point. The four frozen methods (`CreateDolphinPort`, `CreateFilter`, `CreateDhcpAnswerer`, `CreateSwitch`) plus three extras for the lab: `CreateDolphinHub`, `CreateLocalBus`, `CreateLocalHub`. |
| `DolphinPort.cs` | `IDolphinPort`. UDP on 127.0.0.1:34523 (or any 127.x address / port). `connect;` -> `connected;`, `e;e;` frames both ways (max 2047 bytes), `keepalive;` every 5 s, lost after 15 s of silence, `message;` on-screen text (ASCII, 120 characters). Never sends `disconnected`. Picks up a running game from its first frame; a second sender cannot push aside a game heard in the last 2 s. Datagrams not from loopback are counted and ignored. |
| `LoopbackSocket.cs` | The one socket class. Refuses to bind anything but a 127.x.x.x address. |
| `DolphinHub.cs` | Several Dolphins on one PC sharing one port; each lands in the seat of its adapter address (`00:09:bf:77:01:0N`). Lab and tests only. |
| `FrameFilter.cs` | `IFrameFilter`. Default deny, every row of CONTRACTS.md 8.1-8.4, TCP SYN segment-size clamp to 1200 (8.3). Pure; never throws. |
| `DhcpAnswerer.cs` | `IDhcpAnswerer`. OFFER / ACK / NAK exactly as section 9 (342 bytes, lease one week), and the gateway ARP reply (60 bytes). |
| `StartBarrier.cs` | `IStartBarrier`. Modes `dhcp` (default), `frames`, `off`. See "Waiting for the start". |
| `FrameSwitch.cs` | `IFrameSwitch`. Ties the above together, observes the game's stage from its frames, counts every frame, raises warnings once per room, notices a game that hangs, writes the optional capture. |
| `RaceSite.cs` | The ring bypass (section 16): what this player's app does with the game's race packets. Pure logic, a twin of the Python file in `twin/`. See "A race when somebody is gone". |
| `PcapWriter.cs` | Classic `.pcap` (Ethernet), opens in Wireshark. Stops by itself at 256 MB. |
| `LocalFrameBus.cs` | In-process stand-in for the overlay (`IFrameCarrier` x 8). |
| `LocalHub.cs` | Hub + bus + one switch per seat: the whole L2 stack for N Dolphins on one PC with no overlay and no rooms. Releases the barrier for everyone at once when the last game has asked for its address. |
| `L2Wire.cs` | Offsets, bounds-checked header reading, checksums. |
| `SelfTest/` | The tests and their tools: `Frames.cs` builds frames by hand with its own checksum code; `Fakes.cs` has the scripted fake Dolphin over a real UDP socket; `Sim.cs` has simulated consoles that play whole sessions; `race-site-drops.txt.gz` is a recording. |
| `twin/` | The Python original of `RaceSite.cs` with this folder's changes, and two scripts for it. Not compiled. See "The Python twin". |

Threading: frames are handled on the thread they arrive on (port receive thread, overlay receive
thread); no lock is held while an event handler runs. `siteGate` is held while the site's answers are
sent, so that the game and the other players get them in order (lock order: `siteGate`, then `gate`).
`StageChanged` and `Warning` are raised one at a time, in order. All time logic is in `Tick()` and
uses `IClock`.

Privacy: no log line, warning text or exception message contains an IP or adapter address, or
the number of a socket on the player's machine (tests check the logs for addresses). The only
numbers logged are the game's own port pairs inside the virtual network ("New game port seen:
UDP 26512 to 26512."), which the contract asks for.

## Waiting for the start

The game waits only about 28 s for an address, and after it has one it searches for about 190 s.
So in mode `dhcp` two things are held, and only one of them can run out:

- **The address** is held for at most 20 s from the first request of a visit to Online Race.
- **The game's frames** stay on this PC until `Release()`, whatever happens. A game that was let
  through early cannot meet others while the room is still in the lobby. What it announced meanwhile
  is said again at the start (0, 1, 2.5, 5, 10 and 20 s after it), because the game says it only once.

| What the game does in the lobby | Stage |
|---|---|
| asks for an address | `AskedForAddress` (ready), for at most 20 s |
| took the early address (it answers the offer with a REQUEST) | `Searching` (ready) for 130 s, then `Booted`; the player is told both times what to do |
| does not take the offer within 3 s (the player backed out meanwhile) | `Booted`, the next visit is held afresh |
| says goodbye or gives its address back (the player left Online Race) | `Booted`, the next visit is held afresh |
| asks again with another number (a new visit) | held afresh, the full 20 s |

`Racing` counts only packets that the game sends after START was pressed. The "N games are
connected" screen sends 60 packets a second as well (`lab/run/e1/e1.pcap`), and is `Linked`.

## A race when somebody is gone

Every console believes that its button presses travel round a ring. `RaceSite` ends that ring in each
app and sends them straight to everybody. When a player is gone, three jobs may need another holder:

- **Lead**: settles which frame was the last one with that player's buttons. The lowest address that is still there.
- **Driver**: sends everybody to sleep before a loading screen and wakes them up after it. The console whose
  player pressed START; the lead once that player is gone.
- **Stand-in**: in the menus only the one who pressed START can choose. When that player is gone, the buttons of
  the lowest other address count for them, and that player is told on their screen.

A game that owes an answer for 6 s (10 s while it loads) counts as gone for the others. If it wakes
up later it does not disturb them, and its player is told why they are out.

## Build

From `app/`:

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package NetL2 -Test
```

Output: `out/NetL2/NetL2.dll` and `out/NetL2/NetL2.SelfTest.exe`.

## Test

```
out\NetL2\NetL2.SelfTest.exe            all 81 tests, 15 to 30 s
out\NetL2\NetL2.SelfTest.exe -long      the real-socket soak for a full 60 s
out\NetL2\NetL2.SelfTest.exe filter     only tests whose name contains "filter"
out\NetL2\NetL2.SelfTest.exe -list
```

Every socket a test opens is on 127.x.x.x with a port chosen by Windows; the tests never use
34523, so they can run while the app, another builder's tests or the real XLink Kai is running.
They write one temporary capture file in the user's temp folder and delete it. The two replay tests look
for `tests\data\race-site.txt.gz` and `src\NetL2\SelfTest\race-site-drops.txt.gz` upwards from the program.

What the groups cover:

- `filter.*` (10) - every rule row both directions, strict ports, the segment-size clamp with an
  independently computed checksum, "local traffic never crosses", masks following membership.
- `dhcp.*` (5) - the OFFER byte for byte, ACK, the NAK cases, all 8 seats, what is not answered, the gateway ARP reply byte for byte.
- `barrier.*`, `switch.*` (22) - the three barrier modes, expiry at exactly 20 s, stages up to
  Racing and back, warnings once per room, a game that comes and goes, handlers that throw, log
  lines, the capture file read back byte for byte, the accounting identities, races through the site.
- `early:` (8) - everything in "Waiting for the start".
- `site:` (3) - two recordings made by the Python original, byte for byte (the second one has the room's host,
  the player who pressed START and the lead after them leaving), and garbage.
- `gone:` (13) - everything in "A race when somebody is gone", with 3 to 8 simulated consoles: the host's
  game closing, the starter leaving at every step of a session, several at once on a bad network, a game that
  hangs for ever or stands still and comes back, and the next match after "Back to lobby". Whoever is left
  must reach the next race and must have been handed the same buttons in every frame.
- `port.*` (8) - a scripted fake Dolphin over real loopback UDP: attach, frames both ways byte for
  byte, size limits, keepalive timing on a fake clock, 15 s silence, pick-up from traffic,
  hijack refusal, loopback-only bind and receive, port busy, stop and restart, malformed datagrams.
- `stack.*`, `hub.*`, `bus.*` (4) - two players from boot to Linked over real sockets (address
  held, released together, ARP, discovery, TCP, race data) with exact counts at every layer;
  three games on one port.
- `soak.*` (2) - 8 games x 8 switches x the bus: 60 s of game time on a fake clock with loss, a member
  leaving and rejoining and a return to the lobby, every counter equal to the test's own ledger; and the
  same 8 stacks over real UDP with a ticking thread (3 s by default, 60 s with `-long`).
- `fuzz.*` (6) - random, damaged and truncated frames into the filter, the DHCP answerer, the port, the hub
  and a switch, with the accounting checked throughout, and four threads hammering one switch. Seeds are fixed.

The rules of `RaceSite` about players who are gone were each broken once on purpose: every break is caught
by at least one `gone:` test, and all but one (a position check of somebody who is gone must not be
compared) by the second recording too.

## The Python twin

`RaceSite.cs` and `bypass/site26512.py` must stay twins. `bypass/` was read-only for this work, so the
changed original is here:

- `twin/site26512.py` - to be copied over `bypass/site26512.py`. It still reproduces the old recording
  (`tests/data/race-site.txt.gz`) byte for byte.
- `twin/stress_any.py` - simulated sessions in which ANY player may vanish. The file in `bypass/` as it is now
  finishes 0 of 12 such sessions, the changed one all of them.
- `twin/record_any.py` - makes `SelfTest/race-site-drops.txt.gz`.

Both scripts need `console.py`, `sim.py` and `stress.py` from `bypass/`: put the three files there, or all of
them together into another folder.

## Lab mode (not a test)

```
out\NetL2\NetL2.SelfTest.exe -hub -players 2 [-port 34523] [-bind 127.0.0.1] [-barrier dhcp|frames|off] [-strict] [-norelease] [-pcap FILE] [-seconds S]
```

Runs `LocalHub` on the real clock: N Dolphins on this PC, each started with its seat's adapter
address, get their addresses together and are switched through the product's own filter. Prints
stage changes, warnings and a stats line per seat every 5 s. Written for the experiments; `LocalHub`
is what `hub.three_games_on_one_port` drives with fake Dolphins.

## Readings of the contract worth knowing

1. **Gateway ARP is answered while the barrier holds** (it never leaves the PC).
2. **`Hold()` keeps an unanswered request**, its time (`AskedAtMs`) and stage `AskedForAddress`, so the 20 s cap
   still protects that game. `Hold()` on a game that has its address gives `Booted`.
3. **A DHCP request this seat cannot answer** (it names another console's adapter address) is
   dropped and counted as `LocalOnly`; there is no reason of its own for it.
4. **A frame for a game that is not attached** is counted as `Held`.
5. **From the game, UDP 67 -> 68 is dropped as `LocalOnly`.**
6. **A UDP or TCP header that does not fit in the datagram** is `BadIpHeader`.
7. **`connect;` is always honoured**, even while another sender is attached (a restarted Dolphin
   says it first); only frame-based pick-up waits for 2 s of silence.
8. **The port does not rate-limit `Osd`.** "Not more than once a second" (section 10) is the caller's job.
9. **`DhcpAnswers` counts answers the game was actually given.**
10. The IPv4 header checksum of a frame from the game is not verified (the contract does not ask
    for it); the frame is carried byte for byte and the receiving console checks it.

## Known gaps

- **The changes of the last section have not run with a real game.** The simulated consoles follow what is known
  from the game's code and from recordings of it.
- **A player who vanishes within a fraction of a second after START**, while the game itself still sends its list
  of players round, breaks that start (5 of 500 simulated rounds in which the drop was aimed at that moment).
  The others stay on the "connected" screen, where anybody can press START again, or get the game's own error after
  about 15 s.
- **Several players who vanish one after another, each noticed many seconds late,** can stop the race for longer than
  the 15 s after which the other games give up (once in 330 simulated rounds of such drops with 8 players).
- **A single player who is left** cannot start a race, because the game wants two entries. They go back to the lobby.
- **When the player who pressed START is gone**, the stand-in's A button on "Awaiting entries" also enters the empty
  console, so the next race has one kart that stands still.
- **A player who backs out of Online Race before they have an address** still counts as waiting until the 20 s
  and another 3 s are over: the game leaves that screen without a word.
- No IPv6, no VLAN tags, no IP options beyond skipping them, no IP fragments (dropped by rule).
- The capture has no ring buffer: it stops at 256 MB.
- `LocalHub` / `-hub` gives every seat the same options and has no way to seat a Dolphin whose
  adapter address is not a seat address (it counts such datagrams as "no seat").

## Changed when the packages were put together (2026-12-31, integrator)

- `SwitchStats.FromGameTotal`, `FromPeerTotal`, `DhcpRequests` are filled by `FrameSwitch.GetStats()`.
- Log wording: a game that disconnects is logged as "Player N's game: Not connected." The closing totals
  line is written once, not again on `Dispose` after the room was already left.

## Changed after the review (2026-12-31, fixer)

- **The host's game closes, is restarted or stands still in a race: the others race on.** Before, the lead was the
  lowest address of all seats, gone ones included, so nobody settled the last frame and every game froze.
- **The player who pressed START leaves: the next loading screen works.** Before, nobody sent the others to sleep
  or woke them up. New: driver and stand-in.
- **The hold in the lobby comes back.** Before, one expiry after 20 s let everything through for the rest of the lobby:
  games linked early, and a player who had left Online Race counted as ready for ever, so START RACE hung.
- A game that hangs while it loads gets 10 s instead of 6 s before the others go on without it.
- `Racing` is no longer reported on the "N games are connected" screen (asked for by the Ui fixer).
- 22 new tests, the second recording, the folder `twin/`.
