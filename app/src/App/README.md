# App - the part that puts the packages together

Namespace `Ddo.App`. Compiled only into the single exe (`build.ps1 -Package App` or `-Package All`),
together with every package's sources, so there is one assembly: `out\App\DoubleDashOnline.exe`.

## What is here

| File | What |
|---|---|
| `Program.cs` | Entry point. Command line, one-copy-per-data-folder guard, crash handler, then engine -> network environment -> controller -> window. Also `NativeTimer` (1 ms timer resolution while the app runs) and `CrashReport`. |
| `AppController.cs` | `AppController : IAppController` - the only thing the window talks to. Owns the overlay, the Dolphin port, the frame switch, the room host and client and the engine, and the one tick thread that drives them (CONTRACTS 13). Also `AppTexts` (the controller's own sentences). |
| `GameScreen.cs` | What the app writes on the game's own screen, which covers the window: one standing line for the present situation (room code, how to get to START RACE, who presses START), repeated when Dolphin has taken it away, nothing in a race; news in between, one line a second at most. |
| `BuildNumber.cs` | "0.1.0 (build 20261231.0818)": the version plus the moment this exe was compiled (UTC, from its own header). In the window, in the logs and in crash reports, so that two packs with the same version number can be told apart. |
| `AppOptions.cs` | Command-line parser. |
| `TestSupport.cs` | Test mode only: `LoopbackEnvironment` (a network environment that lives on one 127.x address and cannot reach anything else), `LoopbackOnlyTransport` (refuses and counts any datagram for an address outside 127.0.0.0/8), `ScriptRunner` (drives the real window from a text file). |

How the controller behaves beyond the ten wiring steps is written down in `CONTRACTS.md` section 13
("What `src/App` does beyond the ten steps"). The short version:

- Dolphin is started and stopped in exactly one place, on the tick thread. In a room the game is
  wanted; outside it is not. A game that closed by itself, or a start that failed, is shown to the
  player and waits for "Restart game".
- Create room: a fresh connection test every time, then the room; the router's port stays open only
  while the room is hosted.
- Join: the typed code or pasted invite goes through `JoinText.TryParse`; a failure is one Error
  message and the phase goes back to `Ready`.
- **The game's port.** No game is started while the app cannot listen on the port the game talks to
  (another program has it, usually XLink Kai): such a game could never connect. The app says so, tries
  again every second and starts the game by itself as soon as the port is free. "Restart game" tries at
  once and says it again if need be.
- **Who is still in the race** (`WatchSession`, `FollowTheOthers`) is decided from the online session of
  this PC's own game: from the moment START was pressed in the game until the game leaves it. Before
  START a game that is not linked is simply waited for (its player may have pressed B and be on the way
  back). In the session a game that closed is out at once, one that hangs or shows its communication
  error 0.5 s after its app has said so (2 s when this PC's own game is silent as well, as on a loading
  screen; the games give up by themselves after 15 s, and a hang takes the other app 6 to 10 s to
  notice); the others' consoles then go on without it. If everybody quits
  online play in the game, nobody is "out", and the next session begins with everybody who is linked.
  This PC's game counts as `racing` for the room only while it is in a session, never on the
  "N systems connected" screen. A game that stood still for more than 6 s and wakes up is not `racing`
  again unless the race really goes on for it.
- **Fresh games.** On the way back to the lobby every game that has been online since its launch, or
  that has closed, is started again, whatever state it is in at that moment (hung, communication error,
  title screen). A game that never went online stays open.
- **Start without somebody.** When the room allows it (host and one more ready, nothing has changed for
  15 s), the first press of START RACE names who is missing; a second press within 10 s starts without
  them.
- Every room notice, close reason and switch warning reaches the window as a `Message`; what a player in
  a full screen game has to know goes to the game's screen as well.
- The room code is shown on the host's own game screen in the lobby. It is never logged, and the
  product's Dolphin profile switches Dolphin's own log off.
- `Shutdown()` is safe to call twice and from the crash handler; it leaves the room, stops the game
  it started (waits up to 6 s), closes the port, gives the router mapping back and disposes the engine.

## Command line

A normal start has no arguments. Everything else is for tests.

| Switch | Meaning |
|---|---|
| `--version` | exit at once with code 0 (checks that the exe loads) |
| `--data-root DIR` | `DIR` plays the part of `%APPDATA%`; the data folder is `DIR\DoubleDashOnline`. Lets several copies run side by side. |
| `--test-loopback 127.x.y.z` | **test mode**: the app's own address for everything (overlay port and Dolphin port). No STUN, no UPnP, no name lookup, nothing can leave this PC. |
| `--test-peers A,B,...` | the other test copies' loopback addresses (they play the part of "the home network" for room search) |
| `--test-public A` | pretend the connection test found this internet address, so a 12-character room code exists. Nothing is ever sent there: the transport refuses it. |
| `--no-game` | never start Dolphin; the lobby says the game is not running |
| `--test-skip-setup` | pretend first-run setup is done (made-up fingerprint); implies `--no-game` |
| `--script FILE` | drive the window from a script (below); needs test mode |
| `--result FILE` | where the script writes its result lines |

Exit codes: 0 fine, 2 a scripted run failed, 3 another copy is using this data folder, 4 bad command
line, 5 crash.

**Never start the exe without `--test-loopback` on a development PC** (except `--version`): a normal
start listens on all addresses, which makes Windows show its firewall question, and the connection
test talks to real STUN servers and the real router.

### Script commands

One per line; `#` starts a comment; a failed `wait` or `expect` ends the run with exit code 2.

```
wait page NAME [ms]        wait text "..." [ms]      wait notext "..." [ms]    wait button "LABEL" [ms]
wait file PATH [ms]        wait members N [ms]       wait phase NAME [ms]      wait stage NAME [ms]
wait out [ms]              press "LABEL"             key NAME                  type "text"
type-file PATH             paste-file PATH           clip-to-file PATH         drop PATH
expect text "..."          expect notext "..."       status TAG                dump TAG
touch PATH                 sleep MS                  close
```

`press` moves the focus to the button with that label and presses it the way the Enter key does;
`type` goes through the same text input path as the keyboard; the clipboard is a private in-memory
one, so the player's real clipboard is never read or changed.

## Build and test

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package App
out\App\DoubleDashOnline.Tests.exe app_                 the controller and its small parts (about 20 s)
out\App\DoubleDashOnline.Tests.exe race_                whole matches with race consoles (about 5 minutes)
out\App\DoubleDashOnline.Tests.exe race_somebody_drops  one of them (10 to 40 s each; -list names them)
out\App\DoubleDashOnline.Tests.exe                      everything (rig scenarios + all of these)
```

- `race_*` (12 scenarios, `tests\Integration\RaceScenarios.cs`): two to eight real controllers with
  consoles that speak the game's race protocol. The way into a race, a race, and what can go wrong on
  the way: `tests\RUNBOOK.md` lists them.
- `app_screen_lines`, `app_screen_pace`, `app_build_number`: the small parts on their own.

- `app_controller_host_and_guest` (50 checks) and `app_controller_refusals_and_cancel` (22 checks) are
  in `tests\Integration\AppScenarios.cs`. Two real controllers in one process on real loopback
  sockets, with the real overlay, port, switch and rooms. Two stand-ins: the engine (no disc, no
  Dolphin - "starting the game" starts one of the rig's fake consoles on the Dolphin port) and the
  window (the test calls `IAppController` itself).
- The real exe twice on one PC, driven through its real window by `--script`: see
  `tests\RUNBOOK.md`, "The real exe, twice".
- The lab's Python fake console against the real exe's Dolphin port: same section.

## Known gaps

- **With real games** the app has been run by the project lead only: two copies on one PC, two real
  games (`bypass\realapp.py`, results in `bypass\run\ra-*`), before the changes of 2026-12-31 13:00.
  What those changed (session watching, the game's port, START RACE without somebody, the lines on the
  game's screen, the automatic return to the lobby) is tested with stand-in games only.
- **Nobody has seen the lines on a real game's screen yet.** That Dolphin shows a `message;` line for
  15 seconds is read from its source.
- Two players who are both ready but cannot reach each other still block the start, and the host has no
  way to remove a player from the room. One of the two has to leave.
- When somebody's game hangs, the others read "X's game has closed": there is no sentence of its own
  for it (`Texts.RaceGoesOnGameClosed`).
- **No session has crossed the internet.** The real network environment (STUN, UPnP, the firewall
  question, binding to all addresses) is compiled in and covered by the NetOverlay self-tests with
  fakes, but the exe has only ever been run with `--test-loopback`.
- First-run setup through the real window has been run **once**, by hand-written script, from
  `dist\DoubleDashOnline.exe` with the real `DolphinTool.exe` (build 2612) and a real `.rvz` (read
  only): Dolphin was found by itself, the disc was accepted, 468 MB were unpacked, patch 1.0.0 made
  its 9 changes and the patched `main.dol` came out as `b08262771ddf3ab3a6eddb48eacf775587f2b748`,
  the hash the patch builder predicted; about 2.5 s in all. A second copy with made-up game files
  was then refused by that host with the "game files don't match" sentence. This run is not part of
  any automated test (it needs the owner's disc); every scripted test uses `--test-skip-setup`. The
  private game copy it made was deleted afterwards. `.iso` and `.gcm` images were not tried.
- `AppStatus.GameSpeedPercent` is the speed of the race as the switch counts it, for everybody
  together. Whose PC slows it down cannot be told from it.
- No app manifest and no icon.
