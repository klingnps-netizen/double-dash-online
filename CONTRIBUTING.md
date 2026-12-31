# Contributing

## The most useful thing: play it and report

Open an issue and tell us:

- how many players, and roughly how far apart (same city, same country, further)
- the ping the lobby showed and the button delay the host chose
- the version at the bottom right of the app's window, and your Dolphin version
- what happened, and when

You can attach `app.log` and `online.log` from `%APPDATA%\DoubleDashOnline\logs`. They are plain text and are made not to contain IP addresses or room codes, but have a look before you post them. **Never post a room code or invite in public: it contains the host's internet address.**

## Changing the code

- Build and run the tests first: [docs/BUILDING.md](docs/BUILDING.md).
- The wire formats and package rules are in [app/CONTRACTS.md](app/CONTRACTS.md).
- Code that runs inside the game (`gamepatch/code/game_code.py`) must do exactly the same on every console. Outside the drawing and sound functions it may only use pads, menu state and race state.
- If a change affects what the games compute or what the apps send, raise the patch or protocol version, so different versions refuse each other instead of drifting apart.

## Never commit

Disc images, extracted game files, a patched game, textures or sounds from the game, or Dolphin itself. Pull requests with any of these will be closed. Don't ask for game files in issues.
