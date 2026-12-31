# Engine (WP-G)

Everything in Double Dash Online that touches the disk, Dolphin and the patched game:
data folder, settings, the two log files, finding and fingerprinting Dolphin, first-run
setup from the player's disc image, the private Dolphin profile, and starting, watching
and stopping the game. Contracts: `app/CONTRACTS.md` sections 11, 12, 13; DESIGN 1.5,
7.1, 7.5-7.7.

The one way in:

```csharp
IEngine engine = Ddo.Engine.EngineFactory.Create(exeDir, clock);   // CONTRACTS 13
```

Also public: `Ddo.Engine.ProcessTuning.DisablePowerThrottlingForThisProcess()` (optional;
asks Windows not to slow this app down when its window is in the background).

## What is here

| File | What it does |
|---|---|
| `EngineCore.cs` | `IEngine` itself and `EngineFactory`: setup status, fingerprint, launch / stop / tick, shutdown. |
| `EngineSetup.cs` | The setup run on its own thread: check Dolphin, check disc, unpack, patch, move into place, write profile. |
| `EngineOptions.cs` | Switches only the self-tests change (data-folder root, port number, time-outs, free-space probe) plus `MemoryCard`. |
| `PathLayout.cs` | Folder layout (`%APPDATA%\DoubleDashOnline`, or beside the exe when `portable.txt` is there), SHA-1 helpers, path shortening for logs. |
| `SettingsFile.cs` | `config.json`. Load never throws; Save keeps keys it does not know; bad values fall back to defaults. |
| `FileLog.cs` | `app.log` / `online.log`, rotation to `*.previous.log`, writer thread, 5 MB stop, address blanking. |
| `IniText.cs` | Minimal INI reader/writer in the form Dolphin writes (`Key = Value`, CRLF, no BOM). |
| `DolphinFinder.cs` | Looks for Dolphin, checks one `Dolphin.exe` (SHA-1, version text, XLink adapter option, DolphinTool beside it). |
| `ToolRunner.cs` | Runs `DolphinTool.exe` hidden with time-out and cancel; `DiscChecker` judges `header -j` output. |
| `PatchPackage.cs` | Reads `onlinerace-<version>.mkddpatch` (zip: `manifest.json` + `blobs/`); `DolFile` adds a code section to a DOL. |
| `PatchApplier.cs` | Applies a patch to the unpacked copy: checks first, writes on work copies, swaps each file in whole. |
| `ProfileWriter.cs` | The private `dolphin-user` profile: `Dolphin.ini`, `GFX.ini`, `Hotkeys.ini`, copied `GCPadNew.ini`, memory card folder. |
| `ControllerCheck.cs` | Will a controller drive the game, or only the keyboard, or nothing? Reads Port 1 of the player's normal Dolphin and says it in words. |
| `LaunchCommand.cs` | The Dolphin command line and its quoting; `PortProbe` finds who holds a UDP port without opening it. |
| `GameProcess.cs` | `CreateProcess` in a Windows job object (kill-on-close), polite close, forced stop. |
| `NativeMethods.cs` | The Windows calls used. |
| `SelfTest/` | `Engine.SelfTest.exe`: 80 self-contained tests, 2 against the project's own patch file, 3 opt-in against the real Dolphin tool and disc image. |

## Build and test

From `app/`:

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package Engine -Test
```

Result on the build PC: zero warnings, `RESULT Engine: 82 passed, 0 failed` (80 + the 2 `project.*` tests).

`out\Engine\Engine.SelfTest.exe <text>` runs only tests whose name contains the text
(`patch.`, `setup.`, `game.` ...); `-list` prints the names.

The tests work in `%TEMP%\ddo-engine-selftest-<pid>` and delete it afterwards. They never
start the real Dolphin: at start-up they compile two tiny stand-in programs with the C#
compiler that ships with Windows - a "Dolphin.exe" that writes down how it was started
and can open a window, ignore a close request, exit with a code, hold a UDP port or start
a child; and a "DolphinTool.exe" that answers `header` and `extract` from a text file.
All sockets are on 127.x.x.x.

Two groups of tests are added only when their inputs exist; otherwise a `NOTE` line says
they were not run (they are never counted as passed):

- `project.*` (2 tests) run when `gamepatch/out/onlinerace-*.mkddpatch` and `extracted/`
  are found above the exe. They load the project's real patch file and apply it to a
  temporary copy of the stock files it names (also: interrupted apply, refusal of a
  modified file).
- `real.*` (3 tests) run when these are set. They read the real `Dolphin.exe`, run the
  real `DolphinTool.exe` on the real disc image, and do a whole setup into the scratch
  folder, then delete it. Dolphin is not started.

```
set DDO_REAL_DOLPHIN_DIR=<folder with Dolphin.exe and DolphinTool.exe>
set DDO_REAL_DISC=<the .rvz / .iso>
set DDO_REAL_SCRATCH=<app>\out\Engine\scratch
out\Engine\Engine.SelfTest.exe real.
```

Last run here: all 3 passed; setup from the real image took 3 seconds (172 files, patched
`main.dol` = `b08262771ddf3ab3a6eddb48eacf775587f2b748`, as `gamepatch` promises).

## Things the integrator and the UI need to know

- **Events come from other threads.** `SetupProgressChanged` is raised on the setup
  thread; `GameStateChanged` on whichever thread called `Tick`, `LaunchGame` or
  `StopGame`. A listener that throws is logged and ignored.
- **`GetSetupStatus()`** is a handful of file-system calls (hashes are remembered until a
  file's size or time changes). Fine once a second; not meant for every frame.
- **Setup saves two settings itself**: `dolphin_path` once Dolphin passes, and
  `disc_image_path` once the image passes. Reload settings after `Done`.
  `BeginSetup(null, image)` uses the remembered or last picked Dolphin.
- **Setup always rebuilds** from the disc image into `temp\game-build`, and only a
  finished, patched copy is moved to `game\` (one rename; an existing `game\` is moved
  aside first and removed after). A failed or cancelled run never touches a working
  `game\`. If a run dies in the patch step, the next run carries on from the unpacked
  copy instead of unpacking again.
- **Setup is refused while the game runs** ("Close the game before running setup again.").
- **`LaunchGame` when another program holds UDP 34523** does not throw: the state goes
  to `ExitedUnexpectedly` with `LastGameProblem == Texts.XlinkRunning`, and Dolphin is
  not started. If *nobody* holds the port (the app's own Dolphin port is not open yet)
  the game is still started and a warning goes to `app.log`. `LaunchGame` throws
  `InvalidOperationException` only as the contract says (setup incomplete, game running,
  setup running) and `ArgumentException` for a slot outside 0-7 or a non-loopback address.
- **A Dolphin without a controller.** `LocateDolphin` then answers `Ok = true` *and* a `Problem`:
  one or two sentences for the player (`ControllerCheck.KeyboardText` / `NothingText`). It is a
  caution, not a refusal; nothing else in the engine stops for it. It is worked out afresh on
  every call and is cheap, so asking again after the player opened Dolphin is how to notice that
  a controller has been set up. The settings are copied at every game start, so "Restart game"
  is enough afterwards. It cannot tell whether the controller is plugged in.
- **`StopGame` does not block.** It asks the window to close and returns; `Tick` finishes
  the job (forced stop after 3 seconds). Call `StopGame` on `ExitedUnexpectedly` to go
  back to `NotRunning`. `Dispose` does block briefly (1.5 s polite, then forced).
- **`LastGameProblem`** texts: closed at once after start; closed by the player (exit
  code 0); stopped unexpectedly; no window within a minute; XLink port taken; could not
  start Dolphin; could not write settings.
- **`GameSpeedPercent` is always -1.** Dolphin's window title carries no speed figure in
  this build, and nothing else has been proven.
- **Command line.** As CONTRACTS 11.3, plus one more pair at the end:
  `-C Dolphin.Display.Fullscreen=True|False` (so the choice holds even if the INI is
  edited). The profile is rewritten before every launch.
- **Patch file name.** `<ExeDir>\patch\onlinerace-<version>.mkddpatch`; the same file
  named `.ddopatch` is accepted too. Highest version wins.
- **Logs.** Dotted IPv4 addresses are blanked in every line written through the engine's
  log, whoever wrote it. Paths under the player's profile are shown as `%USERPROFILE%\...`.

## The patch file

Implemented from `gamepatch/PATCH-FORMAT.md` (format 1) and DESIGN 4.7:

- Refused as "needs a newer app": `format` above 1, an unknown op kind.
- Refused as damaged: bad JSON, missing version, another game or revision, a path outside
  `sys/` or `files/` or with `..`, a blob not named `blobs/<name>`, `len` different from
  the blob, a blob that does not match its `new_sha1`, overlapping edits, a `files` list
  that does not cover an op or disagrees with `base` / `result`.
- Before writing anything: `sys/boot.bin` must be `GM4E01` revision 0; `main.dol` must be
  the base or the result; every listed file must be its `old_sha1` or its `new_sha1`;
  every range must have its `old_sha1` (or already equal the new bytes); every working
  copy must come out as its `new_sha1`.
- Each file is replaced with one atomic rename, then every listed file is read back.
- `dol_add_text` (reserved for V2) is implemented and tested on synthetic files only.
- The game counts as ready only when the marker, the `main.dol` hash **and every `files`
  row** match the patch file the app carries.

## Where the Dolphin setting names come from

None of this has been confirmed by starting Dolphin (this package's builder was not
allowed to). Names were read as text out of the `Dolphin.exe` on the build PC (build
2612) and from the INI files Dolphin itself wrote there; `lab/launch_n.py` uses the same
names.

- `Dolphin.ini` `[Core]`: `SerialPort1 = 10` (XLink Kai adapter), `BBA_XLINK_IP`,
  `BBA_MAC`, `BBA_XLINK_CHAT_OSD`, `EnableCheats`, `EmulationSpeed`, `OverclockEnable`,
  `Overclock`, `VIOverclockEnable`, `CPUThread`, `SkipIPL`, `EnableSaveStates`,
  `SlotA = 8` (GCI folder), `SlotB = 255` (nothing), `GCIFolderAPathOverride`.
  `[Interface]` `ConfirmStop`, `PauseOnFocusLost`, `UsePanicHandlers`,
  `OnScreenDisplayMessages`; `[Input]` `BackgroundInput`; `[Display]` `Fullscreen`,
  `RenderToMain`; `[Analytics]` `Enabled`, `PermissionAsked`; `[AutoUpdate]` `UpdateTrack`.
- `AudioStretch = False` is written but **build 2612 has no such setting** (setup logs
  this). It is there for older builds only.
- `GFX.ini` `[Settings]` `ShaderCompilationMode = 2`, `WaitForShadersBeforeStarting = True`
  (the values in the owner's own `GFX.ini`). The player's other graphics choices are kept.
- `Hotkeys.ini`: every pause, speed, frame-advance, recording and save-state hotkey is
  written with an empty binding. Kept: Alt+Enter (full screen). Escape is Dolphin's default
  for "stop" and is unbound too: with `ConfirmStop` off it would end the game at once, without
  a question (`EngineOptions.EscapeStopsGame`, off). Reading Dolphin.exe 2612 shows no other
  use of Escape in the game window, and that the question behind `ConfirmStop` pauses the game
  while it is on screen, which would stall everybody.
- Carried over from the player's normal Dolphin (read only): `GCPadNew.ini`, the video
  backend, the controller port types - at every game start, not only at setup. Nothing is ever
  written there.
- Port types (`SIDevice0`): 0 nothing, 6 standard controller, 12 GameCube USB adapter, 8 / 9 / 10
  steering wheel, dance mat, bongos (from the table in Dolphin.exe 2612). A missing key means a
  standard controller in port 1 (as on the build PC).

## Known gaps

- **Not tried in a real Dolphin yet:** that Escape now does nothing in the game, and what
  Dolphin does without a `GCPadNew.ini`. It is taken to use its built-in keyboard keys: after
  the lead's test runs it had written its other missing key file (`GCKeyNew.ini`) that way.
- **Real Dolphin: only the lead's two-game runs** (`bypass/realapp.py`, 2026-12-31, build 2612):
  the patched copy booted, its window came up and it connected to the app. Each settings line
  above was not checked one by one there, nor that an empty hotkey line means "unbound".
- **The numbers 10, 8 and 255** (adapter and memory-card device types) are by reading and
  convention, not by observation.
- **Memory card.** The contract (a GCI folder the app owns) is implemented, with a seed
  mechanism (`<DataDir>\save-seed\*.gci` or `<ExeDir>\patch\save\*.gci` reset the card
  before every launch). No seed file exists. `CONTRACT-REQUESTS.md` has an open request
  for "no memory card at all": that is `EngineOptions.MemoryCard = false` (implemented
  and tested, not the default).
- **Windows Firewall.** Dolphin may raise its own prompt on first start. Nothing here
  answers it.
- **Busy-port check** reads Windows' table of UDP listeners; if Windows refuses to answer,
  the port is treated as free.
- **Dolphin's bundled per-game settings** are checked for overrides during setup and
  only logged; setup does not stop for them (today's files override nothing).
- **Free-space check** asks for 700 MB free on the data folder's drive before unpacking
  (the unpacked game is 491 MB). A rebuild keeps the old copy until the new one is in
  place, so for a moment about 1 GB is in use.
- **Wide (non-ASCII) Windows user names** are covered only by the command-line quoting
  test, not by a whole setup run.

## Changed when the packages were put together (2026-12-31, integrator)

- `AppSettings.WindowFullscreen` (`window_fullscreen`) and `MemoryCard` (`memory_card`, default true;
  false gives the card-less profile for experiments) are read and written by `SettingsFile`.
- `EngineFactory.Create(exeDir, clock, dataRootOrNull)`: a test instance's own data root.
- First real run of setup (from `dist\DoubleDashOnline.exe`, through the window, test mode, no game):
  Dolphin 2612 found by itself, the `.rvz` accepted, 468 MB unpacked, patch 1.0.0 applied (9 changes),
  `main.dol` = `b08262771ddf3ab3a6eddb48eacf775587f2b748` as predicted, profile written, controller
  settings copied; about 2.5 s. `LaunchGame` has still never been called with a real Dolphin.
