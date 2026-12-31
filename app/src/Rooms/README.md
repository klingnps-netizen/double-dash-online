# Rooms (WP-H)

The room: who is in it, which slot each player has, whether the host may press Start, and what
everyone is told when somebody joins, leaves or drops. It runs on top of the overlay's control
channel (`IOverlay`) and knows nothing about sockets, Dolphin or the game.

Namespace `Ddo.Rooms`. Depends on `Contracts.dll` and the .NET Framework only. C# 5.

## What is here

| File | What it holds |
|---|---|
| `RoomHostService.cs` | `RoomHostService : IRoomHost`. Creates the room, answers every HELLO (rate limit, size cap, version gate, stale attempt, rejoin, closed, full, accept), gives slots 1-7 and a fresh epoch per join, publishes a full snapshot on every change, owns settings, `WhyNotStart()`, start / armed / go, the phases lobby -> linking -> racing -> lobby, timeouts, and "who left and why". |
| `RoomClientService.cs` | `RoomClientService : IRoomClient`. Join by code or invite (home-network search first for a code), cancel, snapshots, `armed`, `go`, notices, stats once a second, leave, and the three ways a room ends for a guest. Also `RoomFactory` (the contract's entry point). |
| `VersionGate.cs` | `VersionGate.Judge` (blocks on protocol, game, revision, patch version, patched `main.dol`; flags a different Dolphin) and the refusal sentences that name what differs. `NameRules` (20 characters, no markup, unique within the room). |
| `JoinCodes.cs` | `JoinCodes` (make a code or invite; `TryParse` for what a player typed) and `JoinLimiter` (joins per address). |
| `RoomCore.cs` | `RoomTimings` (every room-level number), `RoomWords` (notice kinds, log lines, the few sentences `Texts` lacks), `EffectQueue`, wire helpers. |
| `SelfTest/FakeOverlay.cs` | `FakeNet` + `FakeOverlay`: an in-memory `IOverlay` with loss, delay, reordering, retransmission, silence detection, HELLO/REFUSE/JOINED, home-network search and guest-to-guest paths (lan / direct / via host / none). No sockets. |
| `SelfTest/Harness.cs` | `World`, `Player`, `Recorder`, `ManualGuest` (a guest driven by hand for things a real client never sends). |
| `SelfTest/CodeTests.cs`, `RoomTests.cs`, `RaceTests.cs`, `FuzzTests.cs`, `Program.cs` | The self-tests. `RaceTests.cs`: when a match is a race, who can end it, what is sent during it. |

## Build and test

From `app/`:

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package Rooms -Test
```

Output goes to `app/out/Rooms/`. One test or a group: `out\Rooms\Rooms.SelfTest.exe <part of name> ...`
(`-list` prints the names). The whole run takes about two minutes, nearly all of it the 500 random
sequences; they are in five parts of 100 (`fuzz_random_sequences_part_1` to `_5`, 20 to 26 s each), so
that each fits into a minute and several can run side by side. Everything is in memory on a fake clock:
no network, no Dolphin, no files.

Last run (62 tests, all passing). Measured by the first one (48 tests):

- room code: 100,000 round trips, shown and typed back (lower case, O/0, I/L/1, U/V, spaces, dashes);
- one wrong character in a code: 1,116,000 tried, **99.982 % caught** by the code's own check bits,
  **99.985 %** with the internet-address rule on top (167 slipped through); two neighbouring
  characters swapped: 99.978 % caught;
- 1,000,000 random 12-character texts: 234 accepted as a code, none of them a home or reserved address;
- invite: one wrong character never changed what it says (269,700 tried);
- worst-case snapshot (8 players, longest names, 5 endpoints each): 5,500 bytes of the 16,384 allowed;
- fuzz: 500 sequences, about 3,900 joins, 870 leaves, 560 silent vanishes, 185 restarts, 465 starts;
  33,515 host snapshots and 82,418 guest snapshots compared word for word.

## How to wire it (integrator)

- `RoomFactory.CreateHost(overlay, clock, log)` and `CreateClient(...)` on the **same** overlay. Each
  stays silent while it is not the one in use. Call `Tick()` on **both**, every loop.
- Turn typed text into a target with **`JoinCodes.TryParse`**, not `JoinText.TryParse`: it is the one
  that refuses a typed code which decodes to a home or reserved address.
- On every snapshot the order is: `SnapshotChanged`, then `overlay.SetPeers`, then `SetMatch` when the
  match changed (the guest then sends `armed`), later `Go(match)`. Hold the barrier in the
  `SnapshotChanged` handler, release it in `Go`.
- Report the game's stage with `ReportLocalStage` whenever it changes; after a return to the lobby,
  report it again (inside the `SnapshotChanged` handler is best). Until then it counts as "booted".
- A guest gets a stand-in snapshot (revision 0: the host and itself) right after `JoinCompleted`;
  the real one follows within milliseconds.
- `Start()` does nothing unless `WhyNotStart()` is null. Show `Snapshot.WhyNotStart` under the button.

## A match, from START RACE to the lobby (2026-12-31)

| Phase | From | To |
|---|---|---|
| `linking` | `Start()` | `racing`; or the lobby when only one player is left, or by the host |
| `racing` | the **first** member reports stage `racing`: START has been pressed in somebody's game | the lobby: by the host, or by itself (below) |

- **Nobody's leaving ends a match for the others**, whether they were in the race or not. Linking goes on
  while two are left. "The race goes on without them" is said only about somebody who was in it.
- **A race ends by itself** when no member's game is linked any more for 3 s (everybody has quit online
  play in the game, or every game shows its communication error); 60 s while somebody's game is on the way
  back in.
- **`Start()` without somebody.** `WhyNotStart()` is null when everybody is ready, or when the host and at
  least one more are ready and connected and nobody has joined, left or got ready for 15 s. The snapshot's
  `WhyNotStart` always names who is missing. Auto start waits for everybody. Whoever is left behind stays
  in the room and can still link up until START is pressed.
- **Coming back while the others link:** a member whose app was restarted (same address) is let in again
  and gets `go` at once. During a race everybody is refused with `closed`, as before.
- **Hardly anything is sent during a race.** Changes of numbers and the heartbeat go out every 10 s, and a
  snapshot goes to one guest at a time, 20 ms apart (5 ms when a player, a stage or the phase changed).
  A full room's snapshot is 28 datagrams; all at once they held the race's own packets up for 50 ms on a
  5 Mbit/s line. The overlay still sends one guest's four datagrams together.

## Decisions worth knowing

- One lock per object. Events and ordered overlay calls are queued under the lock and run outside it,
  in order, by one drainer (`EffectQueue`).
- A link report about slot S counts only if the reporter has seen a snapshot that lists S's current
  holder; reports about a slot are thrown away when its member goes. Stage reports count as at most
  "booted" until the reporter has seen the lobby snapshot. A guest's `racing` makes the room race only
  when that guest has seen the linking snapshot.
- A HELLO from the address of an existing member replaces that member (its app was restarted): the
  old one is announced as lost, and in the lobby and while linking the new one joins.
- The hello carries `run` (random, new at every app start) and `try` (join attempt counter). An
  attempt that is not newer than the last one seen from the same run is refused with code `stale`.
  This covers "cancel, retry, and the two datagrams swap places".
- `left` and `lost` notices carry an extra `why` (`leave`, `bye`, `silent`, `control`, `quiet`,
  `rejoin`) so host and guests write the same log line.
- Room-level timeouts beyond the contract's (all in `RoomTimings`): member's room client quiet for
  12 s in lobby and linking, 20 s racing -> dropped and told; snapshot heartbeat every 5 s; guest
  hears no room message for 20 s -> host lost; no first snapshot for 10 s -> host lost; overlay never
  answers a join for 12.5 s -> no answer; 12 joins per address in 10 s, then refused for 30 s.
- A room code is only made for an internet address with a port 47820-47835. Documentation ranges
  (such as 203.0.113.x) count as internet, because the contract's worked example uses one.
- Logs never hold a name, an address, a code or an invite; players are "Player N". A self-test checks it.

## Known gaps

- The self-tests here use the fake overlay in this folder. The real NetOverlay is covered by the
  system rig (see the last section). Not yet run on a real network, with Dolphin or with the game.
- The goodbye messages (`leave`, `closed`) are sent just before `LeaveSession`. If the overlay does
  not flush them, the other side falls back to BYE or to 8 s of silence. The meaning is the same,
  the wording becomes "lost connection" instead of "left".
- A player behind the host's own router is listed with a home-network address only. Players outside
  reach that player through the host (path "via host"); the room cannot offer anything better.
- When a cancelled first try reaches the host before the retry, the others briefly see
  "X joined / X lost connection / X joined".
- The join limiter forgets everything when 256 addresses are being tracked at once. The room part of
  a code is 12 bits; guessing is held back by the overlay's and the room's rate limits, not by size.
- `JoinRequest` does not say whether the target came from a code or an invite, so the
  "no home address from a code" rule lives in `JoinCodes.TryParse`, before the request is made.
- No host migration: when the host goes, the room is over (as designed).

- The host cannot remove a player. Two ready players who cannot reach each other block the start.

## Changed when the packages were put together (2026-12-31, integrator)

- Now run against the real NetOverlay: every rig scenario in `out\App\DoubleDashOnline.Tests.exe`
  uses this package with the real overlay, and so do the two app-controller scenarios and the
  two-copies runs (`tests\RUNBOOK.md`). Still not run with Dolphin, the game or a real network.
- `JoinCodes.IsInternetAddress` now forwards to `NetText.IsInternet` (Contracts), where
  `JoinText.TryParse` applies the same rule for every caller. `RoomWords.LeftDuringMatch` forwards
  to `Texts.LeftDuringMatch`.
- `SelfTest/FakeOverlay.cs` gained an empty `SetLobby` (new `IOverlay` member).
- `threads_smoke` failed in 3 of 20 runs on a busy PC ("nobody was lost: expected 4 but was 3").
  Cause: a test-harness effect, not the room code - the made-up clock ran thousands of 5 ms steps
  while the thread handing out events was parked by Windows, so 12 made-up seconds passed with no
  event delivered and the host dropped members as "stopped reporting". The test now takes one step
  per millisecond of real time (at most 7.5 made-up seconds, below every room timeout) and says who
  was lost and why if it ever fails again. 30 of 30 passes afterwards with other tests running.
