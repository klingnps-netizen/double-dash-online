# Double Dash Online

Race **Mario Kart: Double Dash!!** with friends over the internet. Everyone plays on their own PC with their own full screen, up to 8 players in a room.

**[Download for Windows](../../releases/latest)** (get `DoubleDashOnline.zip`)

> **Early version.** It has been played over the real internet, but not yet by many people or on many kinds of connection. Races with more than two real games still need testing. However it goes for you, please [tell us](../../issues).

![The lobby: a room code, the players and how good each connection is](docs/images/lobby_host_two_ready.png)

## What it does

- **Rooms and invites.** Create a room, send the 12-character code, race. The host's PC is the server; there is no account and no company server in the middle.
- **Pick your team.** Any driver, partner and kart. No two players get the same one.
- **Four-race cups.** Player 1 picks four tracks. Points work like Mario Kart 8: 15, 12, 10, 9, 8, 7, 6, 5, with standings after every race.
- **Everything unlocked.** All tracks, characters and karts from the start.
- **Built for distance.** The game's own link mode slows down with lag. This replaces that part and lets the host choose a button delay to match the connection.
- **Races survive drop-outs.** If somebody leaves or their game crashes, the others race on.

## What you need

1. Windows 10 or 11, 64-bit.
2. The [Dolphin emulator](https://dolphin-emu.org/), a recent version. Built against Dolphin 2612.
3. **Your own copy of the game** as a disc image (`.rvz`, `.iso` or `.gcm`): the USA version, revision 0.
4. About 1.5 GB of free space, and a controller set up in Dolphin (Port 1).

**No game files are included, and we can't help you find them.** The app reads your own disc image, never changes it, and builds a private patched copy on your PC.

## Quick start

1. Download `DoubleDashOnline.zip` from [Releases](../../releases/latest) and unzip the **whole** folder.
2. Start `DoubleDashOnline.exe`. Windows may say "Windows protected your PC", because the program isn't signed. Choose "More info", then "Run anyway".
3. Point it to `Dolphin.exe` and your disc image, then press **START SETUP**. This happens once.
4. **Host:** ONLINE RACE > CREATE A ROOM, then send your friends the code. Allow the app through the firewall when Windows asks.
   **Friends:** ONLINE RACE > JOIN A ROOM, then type the code.
5. When the game opens, choose **ONLINE RACE** in its menu and leave it on the waiting screen.
6. When everyone is ready, the host presses **START RACE** in the app, then START in the game once all games are connected.
7. On "Awaiting entries", pick your team with the stick. Then everybody presses A.

Everyone in a room needs the same version of this app. The full guide, with cups, button delay and troubleshooting, is in [dist/README.txt](dist/README.txt) and in the download.

## Good to know

- **A room code contains the host's internet address**, and players in a room can see each other's address. Only share codes with people you trust.
- Some connections (many mobile networks, some campus and apartment networks) can't host. **Connection Test** in the main menu tells you. In that case let someone else host.
- If one PC can't run the game at full speed, everybody slows down.

## What has been tested

| | Status |
|---|---|
| Online play over the real internet | Works in the first session; more reports welcome |
| Two real games on one PC, simulated ping up to about 90 ms and 1% packet loss | Works; both games matched in every compared frame |
| Full 7-lap race driven by a script, to a real finish | Works |
| Four-race cup with points and final results | Works (races shortened for the test) |
| A player's game crashing in mid-race | The other player races on |
| Rooms and races with up to 8 players | Simulated players only |
| More than two real games | **Not tested yet** |
| Battle modes | **Not tested yet** |

Known problem: once in testing, the connection dropped on the team screen for a reason we haven't found. The host can recover with "Back to lobby".

## Build it yourself

The app needs nothing but Windows: it builds with the C# compiler that comes with .NET Framework 4.8. See [docs/BUILDING.md](docs/BUILDING.md).

| Folder | What is in it |
|---|---|
| `app/` | The Windows app (C#) and its tests |
| `gamepatch/` | The game patch: menu texts, team choice, cups (Python tools) |
| `dist/` | What goes into the download |
| `docs/` | Building, pictures |

Bug reports and help are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md).

## Legal

The code is under the [MIT license](LICENSE). This is a fan-made, non-commercial project. It is not made, endorsed or supported by Nintendo or by the Dolphin project. Mario Kart and related names belong to Nintendo. This repository contains no game files; you need your own legally obtained copy.
