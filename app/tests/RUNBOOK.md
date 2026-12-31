# Runbook: the system test rig

Two programs run the same scenarios:

| Program | Built by | Packages under test | What its results mean |
|---|---|---|---|
| `out\Tests\Tests.SelfTest.exe` | `build.ps1 -Package Tests` | the rig's reference fakes | the rig works. **Nothing about the product.** |
| `out\App\DoubleDashOnline.Tests.exe` | `build.ps1 -Package App` | NetL2, NetOverlay, Rooms | product results |

The first two lines of every run say which packages are under test. Read them before anything else.

All commands are run from `app\`. Replace `RIG` below with either program.

```
RIG                          every scenario; about 1.5 minutes (the product exe: about 6, it has the races)
RIG -full                    long versions; about 4 minutes
RIG -list                    scenario names
RIG soak                     scenarios whose name contains "soak"
RIG loss_matrix relay_pair   several
RIG -no-sockets              skip everything that opens a real socket (pure simulation, about 50 s)
DoubleDashOnline.Tests.exe race_somebody_drops     one of the 12 race scenarios (10 to 40 s each)
DoubleDashOnline.Tests.exe race_                   all of them, about 5 minutes, about one core
RIG chaos -seed=7 -chaos=2000
RIG -players=4               rooms of 4 instead of 8 (2 to 8)
RIG -strict-timing sockets   judge real-time gaps too; only on a PC doing nothing else
RIG -echo-logs soak          print every package log line
DoubleDashOnline.Tests.exe -reference ...   same exe, reference fakes instead of the product
```

Exit code 0 means no check failed.

Several of these programs can run at the same time: each claims a block of loopback addresses (127.N.x.y) of
its own for as long as it lives. Real-time scenarios need a core to themselves, though, so two at once is
plenty on an ordinary PC. A name also finds longer names: `two_rooms_one_pc` starts `sockets_two_rooms_one_pc`
as well.

## Reading the output

```
PASS rig.soak.every_frame_arrived_once: sent=2016000 arrived=2016000 missing=0
FAIL rig.soak.duplicates_reaching_a_console: expected 0, got 12
INFO rig.soak: clean network: one-way delay p50=1.0 p95=1.0 ...
FAIL rig.soak: 1 of 21 checks failed: duplicates_reaching_a_console
RESULT rig: 32 passed, 1 failed
```

- `PASS`/`FAIL rig.<scenario>.<check>: numbers` is one check. The numbers are measured, not copied.
- `INFO` lines are never judged.
- A line that starts `INFO ... model only, not the game` is arithmetic about a lockstep game, not a
  measurement of Double Dash.
- A check named `room_of_N`, `race_started` or similar failing ends that scenario at once: the text
  after it says how far the room got (members, phase, each player's stage, or which consoles had
  not found which).

### First thing to do with any product failure

Run the same scenario with `-reference`. If it fails there too, the rig or the contract reading is
at fault, not the package. If it passes there, rerun the product run with `-echo-logs` and the same
`-seed`: simulated runs are deterministic, the same seed gives the same run.

### The six checks at the end of almost every scenario

| Check | Means | If it fails |
|---|---|---|
| `no_exceptions_escaped` | no package threw out of an event handler or `Tick` | the first exception is printed; it is a package bug |
| `nothing_sent_to_foreign_address` | no datagram went to an address that no player or stranger in the scenario ever had | a package invented an address (a home-network guess, a stale endpoint, a real STUN server) |
| `nothing_sent_off_this_pc` | the loopback transport refused 0 sends | in a socket run, a package tried to leave 127.0.0.0/8 |
| `consoles_saw_only_clean_frames` | no console got a frame it cannot explain, an address conflict, a bad checksum, a corrupted download or data with a forged sender | filter or switch let something through; `attack_*` and `filter_attack_set` will say what |
| `app_never_told_dolphin_disconnected` | the port never sent `disconnected;` (Dolphin shows an error box for it) | Dolphin port bug |
| `logs_hold_no_address_or_code` | no log line holds a dotted address, the room code or the invite | a package logged a secret; rerun with `-echo-logs` to see the line |

### Timing in simulated runs

One step is 1 ms. A datagram sent in one step arrives no earlier than the next, so a clean network
shows a one-way delay of exactly 1.0 ms, and a link with delay D shows D ms. Consoles send every
16.67 ms, so "longest gap 17 ms" is a stream with nothing missing.

## Scenarios

Numbers in the "expect" column are what the reference fakes give with the default seed. The product
must match every judged number; INFO numbers may differ.

### Rig self-checks (always run first)

| Scenario | Proves |
|---|---|
| `self_frame_builder_and_parser`, `self_stream_meter`, `self_delay_percentiles`, `self_memory_cable` | the rig's own tools count right |
| `self_simulated_network` | 40 ms +/-10 ms gives 40..51 ms; 10% loss of 20000 is about 2000; same seed, same losses; blocked pairs deliver nothing |
| `self_gate_freeze_and_kill` | a frozen player keeps 512 datagrams and loses the rest; scripted STUN answers without sending |
| `self_pair_cipher_matches_contract` | the reference overlay's fast cipher gives the same bytes as `OverlayCrypto.SealSession` |
| `self_detects_leaky_filter`, `self_detects_lost_frames`, `self_detects_repeated_frames`, `self_detects_address_in_log`, `self_detects_missing_mss_clamp` | the scenarios below are run against reference fakes with one fault put in, and the named checks must **fail**. If one of these fails, a scenario has gone blind: do not trust a green run until it is fixed. |
| `package_impaired_network` | only when the packages bring their own simulated network: delay, 10% loss and blocking behave |

### `xlink_port_conformance` - the Dolphin port against a raw UDP client

Real loopback UDP, fake clock. Checks, all exact: the answer to `connect;` is
`connected;dolphin<mac>;`; the adapter address is learned; 50 frames each way byte-identical and in
order; 2047 bytes accepted and 2048 refused and counted; `message;` text is ASCII and at most 120
characters; `keepalive;` after 5 s; lost after 15 s of silence with reason `silent`; a Dolphin that
was already running is adopted from its first frame without a `connected;`; a live client is not
replaced by a second one, a client silent for 2 s is; `disconnect;` is taken quietly;
`disconnected;` is never sent; a second program on the port gives `PortBusyException`; `Stop` frees
the port.

Failure reading: each check prints what it got. Skipped (INFO) with `-no-sockets`.

### `filter_attack_set` - the frame filter alone

57 bad frames as if from the game, 38 as if from another player, each with the drop reason the
contract names, in open and strict-ports mode: frames for the home LAN ranges (192.168.x, 10.x,
172.16.x), for the internet, for the gateway, for a seat nobody sits in, with another seat's source
address, with the wrong source MAC, oversized (1301 and 1515 bytes), runts, non-IP ethertypes
(IPv6, VLAN, 0x88CC), fragments, bad IP headers, ICMP, forged DHCP answers, ARP for foreign
addresses, IGMP from a peer. Plus: 14 good frames pass with the right target mask; TCP MSS is
clamped to 1200 in both directions with a valid checksum and the caller's array untouched; 30000
random and damaged frames never throw, and anything forwarded obeys the address rules.

Expect `57 of 57 dropped`, `38 of 38 dropped`, `... with the contract's reason`.
Failure reading: the check lists the names of the frames that got through or got another reason.

### `rooms_create_join`

8 players. The code is 12 characters and decodes to the host; guests join in turn by a sloppily
typed code and by the invite; seats 1..7 in order; all 28 pairs connected; every player holds the
same room revision; a 9th is refused `full`; a wrong code `badcode`; a mistyped code is caught; a
code for an address where nobody hosts gives `noanswer` after 10.0 to 10.6 s; a guest leaves and
everyone sees it; the freed seat goes to a newcomer with a new join number; the host leaves and all
7 guests are told. Then a home-network-only host: no room code, found by home-network search,
joined with path `Lan`, invite works.

Expect: join by code takes about 377 ms (375 ms home-network search first), pairs connected within
about 1 s of the last join.

### `start_barrier`

Players reach Online Race 700 ms apart. Judged: Start is refused until the last one is there;
nobody gets an address before Start (0 offers, 8 of 8 barriers holding); the lobby shows all 8
waiting; all 8 consoles get on-screen text; after Start all 8 get their address within 60 ms of each
other (20 ms links; expect 20 ms) and it is `10.77.1.(seat+1)`; no console complains about a DHCP
answer; all consoles link (expect about 0.7 s); back to lobby closes the barrier again and 0 frames
reach a console in 2 s although the consoles still send; a second match starts and its data is
complete. Then: a request held with nobody pressing Start is answered after 20 s (`Proto.BarrierMaxHoldMs`;
20.0 to 22.1 s) with a warning and without a self-assigned address, and that console is still in the
match when the others get ready and Start is pressed; `HoldFrames` mode gives addresses at once but
nothing crosses; `Off` mode links without Start.

Failure reading: `everyone_released_together` failing with a large spread means a console's held
request was not answered at Go but at its next retry (2 s later). `address_answers_are_well_formed`
prints the console's first complaint.

### `soak` - 10 minutes, exact accounting

8 players race for 600 simulated seconds on a clean network (about 35 s of real time).
`-soak-seconds=N` changes the length.

| Check | Expect |
|---|---|
| `every_frame_arrived_once` | `sent=2016000 arrived=2016000 missing=0` (56 streams x 36000) |
| `duplicates_reaching_a_console`, `reordered_on_a_clean_network` | 0 |
| `each_stream_sent_60_a_second` | 56 streams, 0 not within 1 of 36000 |
| `one_way_delay_max_us` | 1000 (limit 2000) |
| `longest_gap_ms` | 17 (limit 20) |
| `console_to_port_exact` | frames the consoles sent = frames the ports took |
| `port_to_console_exact` | frames the ports sent = frames the consoles got |
| `switch_to_port_exact` | switch delivered + DHCP answers + gateway ARP answers = frames the ports sent |
| `switch_judged_every_frame` | forwarded + dropped = frames from the consoles, less the address requests answered locally |
| `discovery_multicast_reached_everyone` | 112 of 112 |
| `tcp_download_worked_and_mss_clamped` | 0 unfinished, largest MSS seen 1200 |

Failure reading: `every_frame_arrived_once` with `missing>0` and the accounting checks green means
the overlay lost frames; with `switch_to_port_exact` red the switch or port miscounts or drops.
A duplicate reaching a console means the overlay's repeat filter let a duplicate-send copy through.

### `delay_matrix` - added delay 0, 20, 40, 80 ms, and jitter

10 s of racing per case (60 s with `-full`). Judged per case: all 33600 datagrams arrive once, no
duplicates, one-way p50 between D and D+2 ms (1 to 2 ms when D is 0), max at most D+3 ms, nobody
dropped, exact accounting.
The jitter case is 40 ms +/-15 ms with 1% duplication and 1% reordering on the network: everything
still arrives exactly once (expect p50 44, p95 52, max 55 ms; reordering between a datagram and its
duplicate copy is absorbed, so `reordered 0`). INFO: the round trip the lobby shows (expect 2xD).

### `loss_matrix` - 1% and 3% loss, with and without duplicate-send

20 ms links, 10 s per case. Judged: delivery within a band around theory, no duplicates reaching a
console, nobody dropped from the room.

| Case | Theory | Expect (default seed) |
|---|---|---|
| 1%, duplicate-send off | 99.00% | 99.04% |
| 1%, duplicate-send on | 99.99% | 99.99% |
| 3%, duplicate-send off | 97.00% | 97.02% |
| 3%, duplicate-send on | 99.91% | 99.89% |

Failure reading: "on" no better than "off" means `RoomSettings.DuplicateSend` does not reach the
switch (`SetOptions`) or the overlay ignores the `duplicate` flag. Better than theory with "off"
means something retransmits game frames, which adds delay the game cannot use.

### `relay_pair` - one pair that cannot reach each other

A room of 5 on 10 ms links; guests 1 and 2 are blocked from each other. Judged: the lobby shows
the pair as `ViaHost` and the 9 other pairs as direct; all data arrives exactly once, including the
pair's own two streams; relayed one-way p50 20 to 24 ms (two hops) while a direct pair shows 10 to
12; the host's `RelayedForOthers` is at least what the pair sent; `RelayRefused` is 0; exact
accounting. INFO: how often the pair tried the direct path (all attempts must show as blocked).

### `guest_killed`

A guest's PC dies mid-race (its sockets go dead without a goodbye). Judged: the host drops it after
the 8 s silence rule (2 to 11 s; expect 8.02 s); **the other 7 race on** (`everyone_else_races_on`: all
of them see a room of 7 whose phase is still `racing`, also two seconds later); all 7 are told
`"<name> lost connection. The race goes on without them."`; then the host presses Back to lobby and
the 7 are in the lobby with barriers closed; no holes in the survivors' streams; the host sends nothing
more to the dead address; the seat goes to a newcomer; the next match starts and its data is complete.

### `host_killed`

The host's PC dies mid-race. Judged: all 7 guests are told `Lost connection to the host.` exactly
once within 11 s (expect 8.02 s); their consoles are stopped and seat tables cleared; the dead room
sends 0 datagrams over the next 4 s; the old code gives `noanswer`; a survivor hosts a new room,
the others join, a race runs and its data is complete.

### `guest_freeze` - a guest's PC stops for 1 s, 5 s, 25 s

The frozen player's sockets neither send nor deliver; on waking it gets the 512 newest-kept
datagrams, as a real socket buffer would. Judged for 1 s and 5 s: nobody is dropped; the sleeper's
stream shows one gap of the freeze length (up to +1.2 s); data flows again; the others' streams to
each other never gap more than 60 ms. For 25 s: the host dropped the sleeper and the rest race on;
the sleeper learns it is out within 13 s of waking; nothing the "ghost" sent reached a console; it can
rejoin once the host is back in the lobby.

Reference numbers: gaps 1017 and 5050 ms; the sleeper learns it is out 8.0 s after waking (it
waits for the host's silence). An overlay may do better by answering a dropped member at once.

### `late_joiner_refused`

Judged: a join during linking and during the race is refused with code `closed`, by code and by
invite; the race is untouched and its data complete; no console was started for the refused player;
after the host returns to the lobby the same player gets in.

### `mismatch_refused`

Judged: another protocol number is refused `version`; another main.dol hash, patch version, disc
revision or game id is refused `build`; a refused player leaves no trace in the room; a player with
a different Dolphin build gets in and is flagged `DolphinDiffers`; with "require the same Dolphin"
switched on the host is told why it cannot start, and guests see the changed setting. Only refusal
codes are compared exactly; the sentence must merely be a sentence.

### `two_rooms_one_pc`

Two rooms of 4, all 8 programs on one address (different ports), both rooms using the same seat
numbers and the same game addresses. Judged: 8 overlay sockets on one address; both races complete
with exact per-room accounting; every console knows exactly 3 neighbours; 0 address conflicts;
closing room B leaves room A racing. The proof that nothing crossed is the exact counting: every
frame a console received is one its own room's switch delivered or answered.

`sockets_two_rooms_one_pc` is the same over real loopback sockets, one loopback address.

### `attack_from_game`, `attack_from_peer`, `attack_from_outside`

- `attack_from_game`: in a 4-player race a console sends the 57-frame attack set three times.
  Judged: each one counted as dropped by its switch with the contract's reason (the INFO line lists
  drops by reason), none delivered anywhere, no frame carrying the attack marker seen by any
  console, oversized frames raise the `FrameTooBig` warning, the race goes on with complete data.
  Then a console with the wrong adapter address: warned, nothing forwarded.
- `attack_from_peer`: a member with a tampered app pushes the 38-frame set straight into the tunnel.
  Judged: the victim's overlay accepts them (they are properly encrypted), the victim's switch
  drops and counts every one, none reaches the console, no forged DHCP offer is taken, the room and
  race are unharmed. Oversized frames must not arrive at all.
- `attack_from_outside`: during a 3-player race a stranger sends random datagrams, datagrams with
  the right shape and a wrong seal, 100 genuine datagrams recorded off the wire and played back,
  100 of them with one bit flipped, and relay requests. Judged: none reaches a console; the host
  and the guest count every one (the INFO line splits them: bad shape, failed authentication,
  replayed, unknown sender, relay refused); the playback does not move the guest's address in the
  host's eyes; the stranger gets no answer to garbage. Then join requests: another version is told
  `version`; the right code during a race is told `closed`; 5 wrong codes get 4 `badcode` answers
  and then `rate`; a flood of 300 more gets silence and is counted as ignored; the stranger is never
  let in; the room is unchanged and the race data complete. INFO only: whether the host answers a
  home-network query from an internet address (see CONTRACT-REQUESTS.md, 2026-12-31, Tests).

### `chaos`

500 steps (`-chaos=N`), seeded (`-seed=N`), 10 players, 15 ms +/-5 ms network. Each step does one
of: create, join, leave, start, back to lobby, short freeze, long freeze, kill a guest, host
leaves, kill the host, cancel a join, console wanders the menus, consoles go to race rate. After
every step: no escaped exception, nothing sent to a foreign address, no console saw anything
unexplained, every player in a room has a seat table with its own seat and every player outside
has none, the host's room has 1 to 8 members with no seat taken twice. Every 25 steps the room is
left alone until it settles (25 s limit), all members must agree on members, phase and match, and a
short race is run and counted exactly.

Expect with the default seed (reference fakes): 19 rooms, 98 joins, 16 counted races, 16 PCs
killed, most members at once 8, 0 violations.

Failure reading: `invariants_held` prints the first three violations with their step number. Rerun
with the same seed, `-chaos=<that step>` and `-echo-logs`: the run then stops just after that step
and prints one line per step (time, what was done, who is in the room and how many members each
player sees) between the package log lines. "sees N" differing between members for many steps
points at the member whose picture is stale.

### `sockets_8_stacks`, `live_impaired` (real time)

- `sockets_8_stacks`: 8 full stacks over real UDP on 127.x.y.10 to .17, each with the product's own
  Dolphin port on its own loopback address and a fake Dolphin on a real socket. The room is joined
  by invite (a loopback address gets no room code). 6 s of racing (30 s with `-full`). Judged:
  every stream sent about 60 a second, at least 99.9% arrived, 0 duplicates, exact accounting, MSS
  clamped, host closing ends the room. Printed, and judged only with `-strict-timing`: one-way p99
  under 20 ms, longest gap under 250 ms. Expect p50 about 0.6 ms, p99 about 3 ms, longest gap about
  25 ms on an idle PC.
- `live_impaired`: 4 players in real time over the simulated network at 40 ms +/-5 ms and 1% loss.
  Judged: nobody dropped, at least 99.5% delivered with duplicate-send, 0 duplicates.

If these fail on a loaded PC but pass alone, it is the PC. If delivery is low only here and never
in simulation, look for a package that does blocking work on the receive thread.

### `mixed_with_reference` (product run only)

Rooms of 4 where even players use the product packages and odd players the reference fakes, with
either kind hosting. Judged: the room forms, the race starts, the data is complete. A failure here
with everything else green means the product packages agree with each other but not with
CONTRACTS.md as the rig reads it: compare the wire formats in sections 4 to 7.

### `app_controller_host_and_guest`, `app_controller_refusals_and_cancel` (product run only)

The app's own controller (`src/App/AppController.cs`), two or three of them in one process, wired
exactly as the exe wires them and talking over real loopback sockets (127.0.0.31 to .35). Two
stand-ins: the engine (no disc, no Dolphin - "starting the game" starts one of the rig's fake
consoles on the controller's Dolphin port) and the window (the test calls `IAppController`). They
are registered with `RigMain.AddExtra` in `Integration/AppScenarios.cs`, so they exist only in
`DoubleDashOnline.Tests.exe`, are not run with `-reference`, and are skipped with `-no-sockets`.

- `..._host_and_guest` (50 checks): create a room (code and invite appear, the host's game is started
  for seat 0 on its own address); the guest finds the room on the home network and joins by the
  typed code (nothing is sent to the code's internet address: the test network refuses it and the
  count is checked); both games choose Online Race and are held at the barrier; Start; both get
  their address, link and race (at least 40 frames a second arrive); the guest's game closes by
  itself - the reason is shown and the game is not restarted until Restart game is pressed; back to
  the lobby; Restart game while one is running stops it first (never two at once); a start that is
  refused because the port is taken is shown and not retried in a loop; the guest leaves (its game
  is stopped, the host is told); rejoin by invite; the host shuts down (its game and engine are
  stopped, the guest is told the host closed and its own game is stopped); a second shutdown does
  nothing; no log line holds an address, the code or the invite, and no `online` line holds a name.
- `..._refusals_and_cancel` (22 checks): room buttons outside a room; nonsense, a blank and a typed
  code for a home-network address are refused with the right sentence and nothing is sent; a host
  with no internet address gets an invite and no code; `--no-game` starts no game; a second create
  and a second join are refused; cancelling a join returns at once with no error message; a join
  nobody answers ends with one sentence after 10 s; joining from the home-network list; a room that
  is no longer in the list; a room setting reaches the guest and is remembered; a guest whose app
  closes is seen leaving by the host.

Failure reading: every check prints what it saw (phase, stage, launch count, the last message).
A failure in the first scenario after `both_wait_at_the_barrier` with the rig's own `start_barrier`
green points at the controller's wiring (step 6 to 9 of CONTRACTS 13), not at a package.

Their consoles do not speak the race protocol, so these two run with `--test-plain-ring`. The app itself
does not wait for START then: a game counts as racing when the switch says so.

`app_screen_lines`, `app_screen_pace` and `app_build_number` (product run only) take no time: the line
on the game's screen for every situation and 20000 made-up ones (none may be cut), at most one line a
second, and the build number read back from the exe.

### `race_*` - whole matches with the game's race protocol (product run only)

Real controllers, one per player, on loopback sockets, each with a console (`Integration/RaceConsole.cs`)
that does what the game does: link screen, START, sync, a pad packet per frame, loading screens, the next
race. The switch replaces the game's token ring exactly as in the product. A console computes a checksum
over all pads of every frame: `same_race_everywhere` compares them, so a race in which two players see
different things fails. "races on" = at least 90 % of 59.94 frames a second and no communication error.
Parties run side by side inside a scenario (`RaceTrial`), each on its own addresses.

| Scenario | What happens | Judged above all |
|---|---|---|
| `race_match_after_match` (23 s) | room, link screen for 5 s, START, race, Back to lobby, next match | "linking" as long as nobody has pressed START; the game's own screen says at each step what comes next (room code, Alt+Tab, START RACE, who presses START), and nothing in the race |
| `race_somebody_drops` (23 s) | in a race: a guest's game closes; the host's game closes; the guest who pressed START leaves the room | the others race on after a second, all see the same race, one message each; Back to lobby gives everybody a fresh game |
| `race_drop_on_the_way_in` (38 s) | a guest's or the host's game closes in the menus, at three points of the loading screen, and between two races | the others get into the race |
| `race_hang_on_the_way_in` (31 s) | the same, but the game does not close, it stands still for good (menus, loading screen, between two races) | its app needs 6 to 10 s to be sure; the others get into the race before their games give up (15 s) |
| `race_back_out_before_start` (18 s) | "3 systems connected": a guest presses B, the host presses B, a guest's game is restarted; each comes back; START | a race with all three, nobody was told that a game has closed |
| `race_quit_inside_the_game` (22 s) | everybody quits online play in the game; back in at once, or not at all; with and without the game's "byebye" | the next session has everybody; else the room returns to the lobby by itself with fresh games |
| `race_begun_without_one` (25 s) | one game closes as START RACE is pressed, the other three race; then a racer drops, or the fourth leaves, or it comes back in | the three are as safe as in any race; the fourth is no part of it |
| `race_fresh_games_in_the_lobby` (28 s) | a game hangs for good; one hangs for 8 s; all games, or two of three, show the communication error | whoever is out knows it; every game is started again on the way to the lobby |
| `race_several_drops` (18 s) | eight players; two games close and a third player leaves within 0.6 s; then a loading screen | the other five finish the race and race the next one, the same everywhere |
| `race_short_outage` (18 s) | a guest's network is gone for 1.8 s at START, another's for 2.5 s in the race | everybody races on, nobody is written off |
| `race_start_without_one` (29 s) | one player stays at the title screen | no start for 15 s, then the first press asks and the second starts; the next match has everybody |
| `race_game_port_taken` (10 s) | another program has the game's port | no game is started, the app says why; free again, the game starts by itself (or by Restart game) and the race works |

Failure reading: a failed check prints what every player's app and console was doing at that moment
(`phase/stage/game [console, script, race and frame, ERROR ...]`) and everything each window was told,
with times. `got_as_far_as_the_test` failing means that the party never reached the situation. If only the
frame counts are too low, the PC was busy: each is measured a second time before it counts.

## The friend pack

```
powershell -NoProfile -ExecutionPolicy Bypass -File tests\pack.ps1            put the exe built last into dist\
powershell -NoProfile -ExecutionPolicy Bypass -File tests\pack.ps1 -Check     only look; exit code 1 when something is wrong
... -Zip ..\DoubleDashOnline-test.zip                                         write the zip for friends too (with -Check: compare it)
```

The last step of every change to the program, after `build.ps1 -Package App`. Both forms fail when the
exe in `out\App` is older than any source file it is made of, when `dist\` lacks `README.txt` or the
patch, when it holds anything that does not belong there (a file with a name that nobody expects, such as
a disc image or a log), and, after copying or with `-Check`, when `dist\DoubleDashOnline.exe` is not
byte for byte the exe in `out\App`. They print the build number that the app shows in its window. A zip that
was made earlier does not change by itself: make it again with `-Zip`.

## What the rig cannot tell you

See "Known gaps" in README.md. In short: it does not run the game, so it cannot say that the game
links or how it feels; it does not test real NAT, STUN or port mapping; and real-socket timing is
only as good as the PC it runs on.
