# Ui - the window of Double Dash Online (WP-F)

The app's face: every page the player sees, built in WPF entirely in code (no XAML), C# 5,
.NET Framework 4.8. It talks only to `Ddo.IAppController`. It never opens a socket, never starts
the game and never reads or writes a file other than through the controller.

Entry point (CONTRACTS.md section 13):

```csharp
namespace Ddo.Ui { public static class UiFactory { public static int Run(IAppController controller); } }
```

`Run` creates the WPF Application and the main window on the calling STA thread, runs until the
window closes, calls `controller.Shutdown()` once, and returns 0.

## What is here

| File | What it holds |
|---|---|
| `UiTexts.cs` | Every sentence the window shows. Shared sentences come from `Ddo.Texts`. |
| `Theme.cs` | Colours, fonts (Bahnschrift, Segoe UI, Consolas - all part of Windows), text helpers, the drawn background. No artwork files. |
| `Nav.cs` | Pure logic: `PadRepeater` (controller rules: threshold 0.5, repeat after 0.45 s then every 0.12 s, A = choose, B = back, first reading ignored, nothing while unfocused) and `FocusGrid` (where the highlight goes for a direction). |
| `XInputPad.cs` | Reads up to four controllers through `xinput1_4.dll` (falls back to `xinput9_1_0.dll`). Never throws. |
| `CodeEntry.cs` | Pure logic: `CodeEntryModel` (the twelve boxes) and `PasteCleaner` (finds a code or invite in whatever was pasted). |
| `Models.cs` | Pure logic: `Router` (which page shows for which app state), `ToastQueue`, `PathText`, `LobbyView` (cards, per-player link summary, worst pair, the limit sentence, and `Guide`: what this player does next in the game), `ConnectionView`. |
| `Controls.cs` | `FocusScope` (one highlight shared by controller, keyboard and mouse), `NavButton`, `NavToggle`, `CodeBoxes`, `ProgressStrip`, `HintBar`, `ToastLayer`. |
| `Services.cs` | Small interfaces the pages use instead of Windows directly (clipboard, file dialog, "later on the window's thread"), plus the page base classes. |
| `Overlays.cs` | The yes/no question and the on-screen keyboard for names. |
| `PagesMenu.cs` | Main menu, Online Race (Create / Join / your name), the "Creating / Joining" wait. |
| `PageJoin.cs` | Join: 12 boxes in three groups, on-screen character grid, typing, paste, auto-join, rooms on the home network. |
| `PagesRoom.cs` | Lobby (8 cards, connections, Start with the reason beside it, host switches, code + Copy code / Copy invite) and the match page (who is linking / racing, what happened, Back to lobby). |
| `PagesSetup.cs` | First-run setup, Connection Test, Settings. |
| `ShellView.cs` | The whole 1280 x 720 picture: listens to the controller, picks the page, routes input, shows toasts and dialogs, and looks up the controller when the game starts. Needs no window, which is how the tests drive it. |
| `MainWindow.cs` | The real window: scales the picture to any size, keys, drag and drop, F11 / Alt+Enter, the 60-per-second controller poll (only while the window is focused). |
| `UiFactory.cs` | The entry point above. |
| `SelfTest/` | Fake controller, scenes, the headless stage and layout audit, and the tests. Not part of the product. |

Input, in short: arrows / stick / d-pad move, Enter / Space / A choose, Esc / B go back, Tab and
Shift+Tab step through everything, the mouse moves the same highlight. Join page: type the code,
Backspace / X deletes, Ctrl+V / Shift+Insert / Y pastes. Lobby: Ctrl+C / X copies the code, Y the
invite. F11 or Alt+Enter toggles full screen. Files can be dragged onto the setup and settings pages.

## Build

From `app/`:

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package Ui
```

gives `out/Ui/Ui.dll` and `out/Ui/Ui.SelfTest.exe`. Warnings are errors.

## Test

```
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package Ui -Test
```

runs `out/Ui/Ui.SelfTest.exe`: 111 tests, no window, no network, no game, nothing written outside
`out/Ui/screens/`. Three groups:

- **logic** (`LogicTests.cs`): focus movement, repeat timing on a fake clock, code-entry editing,
  paste cleaning, page routing, toasts, the lobby summary, the connection-test wording, and a scan
  of every string for promises about distance and for addresses.
- **pages** (`PageTests.cs`): each page driven through the fake controller with the same steps a
  controller, keyboard or mouse sends; includes "every button on every page can be reached with
  the stick, and the way back exists".
- **screens** (`ScreenTests.cs`): every page in every state worth looking at is rendered to
  `out/Ui/screens/*.png` (58 pictures) and audited: no text cut off, off screen, sticking out of
  its box or printed over other text, with 8 players and 20-character names made of the widest
  letters. One test breaks a page on purpose to prove the audit objects.

Other ways to run the exe:

```
out\Ui\Ui.SelfTest.exe -list           names of the tests
out\Ui\Ui.SelfTest.exe lobby           only tests with "lobby" in the name
out\Ui\Ui.SelfTest.exe -window window. also opens the real window for about three seconds (no click needed)
out\Ui\Ui.SelfTest.exe -demo           the real window on a pretend app, to look at and drive by hand
```

`-demo` tests nothing: rooms fill up by themselves, a race "starts", someone "drops". It touches
no network, game or settings.

## Known gaps

- Never run against the real controller - the App package did not exist yet. Everything here was
  exercised against `SelfTest/FakeAppController.cs` only.
- A physical controller was not used. The repeat rules are tested with scripted readings; the
  XInput test only proves that asking Windows for the controller does not throw.
- The window's own full screen is not remembered between starts (no settings field for it; see
  CONTRACT-REQUESTS.md).
- "Who dropped and why" is only as good as the controller's `Message` sentences; the page lists
  the newest four. The reason the player's own game closed is a fixed sentence (request filed).
- Host switches shown: Button delay (Short / Normal / Long = 2 / 3 / 4 frames), Auto start, Same
  Dolphin only. `DuplicateSend`, `Barrier` and `StrictPorts` are not offered.
- The green / amber / red limits depend on the button delay: `Proto.RttGreenMs(delay)` /
  `RttAmberMs(delay)`, from the runs with two real games in `bypass/README.md`.
- With four toasts at once the top-right corner of the lobby (room code, Copy buttons) is covered
  for a few seconds; one short toast covers no button. The three lines about a missing controller
  cover the Copy buttons for seven seconds.
- `Guide` goes by the room's phase. Phase `racing` should begin when START is pressed in the game, but
  the stage the games report is reached on the "N games are connected" screen already
  (CONTRACT-REQUESTS.md, 2026-12-31). Until that is changed the words still never send the host ahead
  while a game is looking for the others, but they skip the last "now press START".
- The words about the game's own screens come from its reverse-engineered flow (`re/menu/FLOW.md`)
  and the runs with two real games (`lab/results/REPORT.md`). Nobody has followed them by hand yet.
- English only. No sounds. No screen-reader (UI Automation) names on the custom buttons.
- Mouse: click and hover only; the on-screen boxes of the code take a click to place the cursor,
  nothing is draggable.

## Changed when the packages were put together (2026-12-31, integrator)

- `UiDriver.cs`: `IUiDriver` and `UiFactory.Run(controller, script)` - a script thread presses, types
  into and reads the real window (private in-memory clipboard). Used by `--script` runs of the exe.
- The window's own full screen is remembered (`AppSettings.WindowFullscreen`).
- The lobby and match pages show why the player's game closed (`AppStatus.GameProblem`), and say who
  presses START in the game once a room has two or more players.
- The controller is not read while the game is starting, running or stopping (Dolphin reads it in
  the background); one toast says so. Keyboard and mouse still work.

## Changed after the review (2026-12-31, fixer)

- What the "YOUR GAME" text says (`LobbyView.Guide`):

  | Room | Host | Guest |
  |---|---|---|
  | lobby | START RACE in this window comes first, whatever the game shows | wait for the host, press nothing |
  | linking, not every game linked | wait for "N games are connected" (N = players in the room), only then START | not A, not START |
  | linking, every game linked | START, once the game itself says N | the same |
  | linking, somebody's game missing | who, the full number, and the number without them | the same |
  | racing | pick the settings; at "Awaiting entries" everybody presses A once | press nothing until "Awaiting entries", then A once |
  | racing, a game still looking for the others | who, and "if your game still asks for START, wait for N" | as above |
  | racing, own game still looking | leave it on its waiting screen; if they race without it, Back to lobby when they have finished | the same |
  | racing, own game closed or restarted | the others play on; Back to lobby lets everybody in again | the same |

- Alt+Tab and Alt+Enter are named where the game takes over the screen: while it starts, in its
  menus, and on the match page. Esc no longer closes the game (Engine package).
- No controller set up in Dolphin (`DolphinInfo.Problem` of a Dolphin that is `Ok`): an amber line on
  the setup page, looked up again every 3 s until it is gone; a warning in Settings; and at every
  start of the game a warning toast, a line under "Restart game" in the lobby and an entry under
  "What happened". With a controller the toast is the one about who owns it (`PadBelongsToGame`).
- START RACE when the room allows a start although somebody is not ready: names who, instead of
  "Everyone is ready".
