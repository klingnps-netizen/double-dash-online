# Building

## The app

Windows 10 or 11 with .NET Framework 4.8 (already part of Windows). In PowerShell, from the `app` folder:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Package All
```

The program is `app\out\App\DoubleDashOnline.exe`. It needs the `patch` folder beside it:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\pack.ps1 -Zip ..\DoubleDashOnline.zip
```

That puts the program into `dist\`, checks it, and writes the zip.

### Tests

Add `-Test` to the build command, or run one package's tests alone, for example `out\Rooms\Rooms.SelfTest.exe`. `out\App\DoubleDashOnline.Tests.exe` plays whole matches with simulated games; see [app/tests/RUNBOOK.md](../app/tests/RUNBOOK.md). All of it stays on your own PC and needs neither Dolphin nor the game. Some comments mention `lab/`, `bypass/` and `re/`: development tools and notes that are not part of this repository.

## The game patch

A built patch is in `gamepatch/out/`, so you only need this to change it. You need Python 3 with `numpy` and `Pillow`, and **your own** copy of the game (GM4E01, revision 0), unpacked into `extracted/` at the top of the repository:

```powershell
DolphinTool extract -i "your disc image.rvz" -o extracted
```

Then, from `gamepatch`:

```powershell
python build_patch.py
```

- `code/game_code.py`: the new code in the game, in a small subset of Python
- `code/pcc.py`: the compiler for that subset (GameCube PowerPC) and a simulator
- `code/build_code.py`: where it hooks into the game
- `code/test_pcc.py`, `code/test_game_code.py`: tests in the simulator
- `PATCH-FORMAT.md`: the patch file format

`extracted/` and everything made from it are in `.gitignore`. Keep it that way.
