# Tests package: the system test rig (WP-J)

This folder is the rig that proves, without Dolphin and without the internet, that the networking
stack of Double Dash Online carries the game's LAN traffic between up to 8 players and survives
the things that go wrong. Everything runs in one process, on this PC, on loopback addresses only.

How to run each scenario, what numbers to expect and how to read a failure: **RUNBOOK.md**.

## What is here

| Folder | What |
|---|---|
| `Rig/Seam.cs` | **The composition seam.** `IPackageFactory` + `PackageRegistry`. The only way the rig reaches a package. |
| `Rig/FakeDolphin.cs` | A fake Dolphin with a fake console behind it: speaks the XLink port protocol over UDP (connect, keepalive echo, frames, screen text), asks for an address by DHCP, ARPs, joins the multicast group, announces itself on 239.255.255.250:1900, fetches a 2.6 kB description over TCP 1900, then sends UDP 26512 to every known console at 10 Hz (linking) or 60 Hz (racing) with a sequence number and a send time in every datagram. Counts everything it must never see. |
| `Rig/Stats.cs` | Per-stream meters: delivery, duplicates, reordering, longest gap, one-way delay percentiles. |
| `Rig/RigNetwork.cs` | The rig's simulated internet (delay, jitter, loss, duplication, reordering, blocked pairs, per-pair counters, "foreign address" counter), a loopback-only real UDP transport that refuses any non-127 address, the freeze/kill gate, scripted STUN and port mapper (no real ones are ever called). |
| `Rig/Stack.cs`, `Rig/World.cs` | One player's full stack (fake Dolphin + Dolphin port + switch + overlay + room host/client) wired the way CONTRACTS.md section 13 tells the integrator to wire it, and a world of such players in one of three modes: simulated time, real sockets, real time over the simulated network. |
| `Rig/Report.cs`, `Rig/RigMain.cs` | Options, PASS/FAIL lines with numbers, the scenario list. |
| `Scenarios/` | The scenarios (see RUNBOOK.md) and `RigSelfChecks.cs`: tests of the rig itself, including five runs against **deliberately broken** packages that must fail. |
| `Reference/` | Minimal reference fakes of the three packages (`RefFrameFilter`, `RefDhcpAnswerer`, `RefFrameSwitch`, `RefDolphinPort`, `RefOverlay`, `RefRoomHost`, `RefRoomClient`), written from CONTRACTS.md only. They exist so the rig can run and be tested by itself. They are not the product and are never shipped. |
| `SelfTest/Program.cs` | Entry point of `out/Tests/Tests.SelfTest.exe`: every scenario against the reference fakes. |
| `Integration/` | `RealPackages.cs` (the product packages behind the seam) and `Program.cs`, the entry point of `out/App/DoubleDashOnline.Tests.exe`. Compiled only into that exe. |
| `Integration/AppSeats.cs` | One player's app without a window and without Dolphin: the real `AppController` with its real network packages on a loopback address of its own, and a stand-in engine that starts a stand-in game. Product exe only, like everything below. |
| `Integration/RaceConsole.cs` | A game that speaks the **race protocol**: link screen, START, sync, pads, loading screens (sleep and wake), next race, "quit?", communication error, "byebye" and DHCP RELEASE. Its console part is `bypass/console.py` in C#. |
| `Integration/RaceSeats.cs`, `RaceScenarios.cs` | A party of two to eight such players, and 12 scenarios (`race_*`): whole matches and what goes wrong in them. |
| `Integration/AppScenarios.cs`, `AppPartScenarios.cs` | Two scenarios for the controller with the rig's plain fake console, and three small ones for its parts. Added to the list with `RigMain.AddExtra`. |
| `pack.ps1` | Puts the exe that was built last into `dist/`, and with `-Check` fails when `dist/` holds another one or an exe older than its sources. See RUNBOOK, "The friend pack". |

## The seam, for the integrator

```
PackageRegistry.RegisterReference(new Ddo.Tests.Reference.ReferencePackages());
PackageRegistry.Register(new Ddo.Tests.Integration.RealPackages());   // or any IPackageFactory
return RigMain.Run(args);
```

That is all `Integration/Program.cs` does. `RealPackages` calls only the factories fixed in
CONTRACTS.md section 13 (`L2Factory`, `OverlayFactory`, `RoomFactory`). If a factory signature
changes, `Integration/RealPackages.cs` is the one file to edit. No scenario names a package class.

The packages get the rig's `INetworkEnvironment` (`RigEnvironment`): its transport is an endpoint
of the simulated internet or a loopback socket, its STUN and port mapper are scripted fakes.

## Build and test

From `app/`:

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package Tests          # compile
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package Tests -Test    # compile + rig self-test
out\Tests\Tests.SelfTest.exe -list                                                    # scenario names
out\Tests\Tests.SelfTest.exe soak loss_matrix                                         # some scenarios
```

`-Package Tests` builds `out/Tests/Tests.dll` (the rig, no entry point) and
`out/Tests/Tests.SelfTest.exe` (the rig + reference fakes). The self-test takes about 1.5 minutes;
about 35 seconds of that is real-time socket scenarios. (The race and app scenarios are not in it.)

`-Package App` builds `out/App/DoubleDashOnline.Tests.exe`: the same rig with the product packages
registered. Its results are product results. `DoubleDashOnline.Tests.exe -reference` runs the same
exe against the reference fakes, to tell a rig fault from a product fault.

Output: `PASS rig.<scenario>.<check>: numbers`, `FAIL rig.<scenario>.<check>: numbers`,
`INFO rig.<scenario>: ...`, then one `PASS`/`FAIL rig.<scenario>` per scenario and
`RESULT rig: N passed, M failed`. Exit code 0 only if nothing failed.

## Rules the rig keeps

- Loopback only. Real sockets bind `127.0.<n>.<10+i>` (`<n>` differs per process and per world, so
  two test runs on one PC do not collide). The transport refuses to send anywhere else and counts
  the attempt; every scenario checks that count is 0.
- Simulated addresses are documentation ranges (203.0.113.x players, 198.51.100.x strangers,
  192.168.77.x the pretend home network). They exist in memory only.
- No Dolphin is started, no port is mapped, no window is shown, nothing is downloaded, no game or
  emulator file is read. Build fingerprints are made-up constants.
- No address, room code or invite is printed. Every scenario scans every package log line for
  dotted addresses and for the room's own code and invite.

## Known gaps

- **The fake Dolphin is a model of the game, not the game.** It reproduces the traffic shapes in
  DESIGN 4.3 (DHCP, ARP, multicast discovery, a TCP fetch, 60 Hz UDP 26512). Whether the real game
  links, and how fast it runs at a given delay, is the experiments agent's business. The "model"
  speed lines are INFO only and say so.
- In simulated time the rig uses its own in-memory Dolphin port (`RefDolphinPort`) even with the
  product packages, because the product port owns a real socket and a real-time thread. The product
  port is exercised in `xlink_port_conformance`, `sockets_8_stacks` and `sockets_two_rooms_one_pc`.
- A datagram from a non-loopback address to the Dolphin port cannot be produced here (the rig never
  sends from one). That rule of the port is not tested.
- Real STUN, UPnP/NAT-PMP, real routers and real NAT types are not tested and must not be: they are
  scripted fakes here. The connection test is only checked for "no public address means no room
  code".
- Real-socket timing depends on how busy the PC is. Gaps are printed, and judged only with
  `-strict-timing`.
- The rig's own stacks (`Rig/Stack.cs`) wire the packages themselves, with the game's token ring as it
  is (`InputDelayFrames` 0). The controller's wiring, the race code (`NetL2/RaceSite.cs`) and who counts
  as absent are tested by the `race_*` and `app_*` scenarios. Engine and Ui are not under test here.
- `RaceConsole` is a model of the game, too. It is a twin of `bypass/console.py`, which the lead checked
  against two real games; what it does on a loading screen when somebody is gone, and with three to eight
  consoles, nobody has compared with real games.
- The recording `data/race-site.txt.gz` (made by `bypass/record.py`) drops the addresses 2, 3 and 4, never
  address 1. Its Python original, `bypass/site26512.py`, does not carry a session on without the first
  player (tried on 2026-12-31: 0 of 14 sessions finished their races, 14 of 14 when somebody else was
  gone); `NetL2/RaceSite.cs` does. Drops of the host and of the first console are therefore in NetL2's own
  recording (`src/NetL2/SelfTest/race-site-drops.txt.gz`, made with the newer original in
  `src/NetL2/twin`), in its `gone:` self-tests, and in whole races here (`race_somebody_drops`,
  `race_drop_on_the_way_in`, `race_hang_on_the_way_in`).
- IPv6 is not covered (the contracts are IPv4 only).
