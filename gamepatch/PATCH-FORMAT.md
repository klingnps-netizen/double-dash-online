# The `.ddopatch` file format (format 1)

This is the specification the C# app implements. `apply_patch.py` in this folder is the
reference applier; `build_patch.py` is the only writer. Where this text and the reference
applier disagree, this text is wrong - tell WP-C.

Version 1 of the patch is cosmetic: nine same-size byte edits in four files, no code.

## 1. Container

- A plain **zip** file named `onlinerace-<version>.ddopatch`.
  The same bytes are also written as `onlinerace-<version>.mkddpatch`, the name
  `app/CONTRACTS.md` 11.4 and `src/Engine/PatchPackage.cs` look for. One of the two names
  should be dropped once the lead decides (see `app/CONTRACT-REQUESTS.md`).
- Entries: `manifest.json` first, then `blobs/<name>` in byte order of the name. No folders
  entries, no other entries. Entry names use `/`.
- Every entry is **stored** (zip method 0), dated 1980-01-01 00:00:00, so the file is
  reproducible: the same source and the same stock disc always give the same patch bytes.
  A reader must also accept deflated entries (method 8); nothing else.
- The file holds only bytes made by this project. It never holds a stock game file or a
  range copied from one.

## 2. `manifest.json`

UTF-8 without a byte-order mark; in practice pure ASCII. All numbers are non-negative
decimal integers below 2^31. All SHA-1 values are 40 lower-case hex digits. Unknown keys
must be ignored (they are how later versions add information).

```json
{
 "format": 1,
 "name": "onlinerace",
 "patch": "1.0.0",
 "base":   { "game": "GM4E01", "rev": 0, "dol_sha1": "<stock sys/main.dol>" },
 "result": { "dol_sha1": "<patched sys/main.dol>" },
 "files": [
  { "path": "sys/main.dol", "size": 3572640, "old_sha1": "<whole stock file>", "new_sha1": "<whole patched file>" }
 ],
 "ops": [
  { "op": "edit", "path": "sys/main.dol", "offset": 3053152, "len": 1664,
    "old_sha1": "<stock bytes of the range>", "new_sha1": "<the blob>",
    "blob": "blobs/lan.bmg", "note": "free text for people" }
 ]
}
```

| Key | Required | Meaning |
|---|---|---|
| `format` | yes (writer) | Format number, `1`. A reader that finds a larger number refuses: "needs a newer app". A reader may treat a missing value as 1. |
| `name` | no | Always `"onlinerace"`. |
| `patch` | yes | Patch version, `[0-9A-Za-z.+_-]{1,32}`. This is the `patch` value of the app's build fingerprint. |
| `base.game`, `base.rev` | yes | Disc the patch is for: bytes 0-5 of `sys/boot.bin` as ASCII, and byte 7. |
| `base.dol_sha1` | yes | SHA-1 of the stock `sys/main.dol`. |
| `result.dol_sha1` | yes | SHA-1 of `sys/main.dol` after the patch. This is the `dol` value of the app's build fingerprint. |
| `files[]` | yes (writer) | One row per file any op touches, sorted by `path`: `size` (unchanged by this format), `old_sha1` and `new_sha1` of the whole file. A reader may use these for a quick "stock / already patched / something else" answer and for the final check; a reader that ignores them is still correct if it follows section 3. |
| `ops[]` | yes | Edits, in the order to apply them. |
| `ops[].op` | yes | `"edit"`, or since patch 1.1.0 `"dol_add_text"`: `path` is `sys/main.dol`, `address` ("0x803E2300") is where the blob is loaded, there is no `offset`; the blob goes to the end of the file (next multiple of 32 bytes) and into the first free text section of the header. It is the last op. `files[].size` stays the stock size. Any other kind: refuse the whole patch ("needs a newer app"). |
| `ops[].path` | yes | File inside the game folder. Rules below. |
| `ops[].offset` | yes | First byte of the range, counted from the start of the file. |
| `ops[].len` | yes | Length of the range. Always equals the blob's length. |
| `ops[].old_sha1` | yes | SHA-1 of the range in the **stock** file. |
| `ops[].new_sha1` | yes (writer) | SHA-1 of the blob. Lets a reader detect a damaged patch file before touching the game. |
| `ops[].blob` | yes | Zip entry with the new bytes, always `blobs/<name>`. Two ops may name the same blob (the title label goes into two archives). |
| `ops[].note` | no | Words for people. Never parsed. |

Path rules (`files[].path`, `ops[].path`): relative; `/` separators only; first part is
exactly `sys` or `files`; no empty part, `.` or `..`; no `:`; no `\`. The spelling and
letter case are those of `DolphinTool extract` output (`files/SceneData/English/LANPlay.arc`).
Blob names: exactly two parts, the first `blobs`.

Guarantees the writer gives and a reader may rely on:

- An `edit` never changes a file's size; `dol_add_text` makes `sys/main.dol` longer.
- Two edits of the same file never overlap, so every `old_sha1` can be checked against
  the stock bytes whatever the order.
- Every op's `path` has a row in `files[]`.
- `files[]` has a row for `sys/main.dol` whose hashes equal `base.dol_sha1` /
  `result.dol_sha1`. (In 1.0.0 the DOL is edited. A future patch that does not edit it
  would still list it with `old_sha1 == new_sha1`.)

## 3. Applying

Input: the patch file and a game folder holding `sys/` and `files/` (a private copy made
by `DolphinTool extract`). Never the player's disc image.

**Step 0 - read the patch.** Open the zip, read `manifest.json`, check everything in
section 2, check every blob exists, has length `len` and SHA-1 `new_sha1`. Any failure:
refuse ("the patch file is damaged" or, for an unknown `format`/`op`, "needs a newer app").

**Step 1 - what is in the folder?**

- every `files[]` file has SHA-1 `new_sha1` -> already patched: success, change nothing;
- otherwise go on to step 2. (Do not use `main.dol` alone to decide "already patched":
  three of the four files are not the DOL.)

**Step 2 - verify, reading only.** Refuse, having written nothing, if any of these fails:

1. `sys/boot.bin` bytes 0-5 equal `base.game` and byte 7 equals `base.rev`.
2. Each `files[]` file exists, has `size` bytes and SHA-1 `old_sha1`.
3. For each op: `offset + len` is inside the file, and SHA-1 of the stock range equals
   `old_sha1`. (Implied by 2 for an honest patch; checked anyway.)
4. After applying every op in memory: each file has SHA-1 `new_sha1`, and `sys/main.dol`
   has `result.dol_sha1`.

**Step 3 - write.** For each file: write the whole new content to a temporary file in the
same folder (`<name>.ddotmp` here; the name is the applier's choice), flush it, then
replace the original with one rename. Remove temporaries on every exit path.

**Step 4 - confirm.** Re-read: every `files[]` file has `new_sha1`.

If the process dies during step 3 some files are new and some old. Each file is still
entirely one or the other. An applier may either resume (treat a range that already
equals its blob as done, as `src/Engine/PatchApplier.cs` does) or refuse and let the app
extract the disc again (as `apply_patch.py` does). Both end in the same bytes. Stale
temporaries from an earlier run are deleted, never trusted.

Refusal texts in the reference applier are plain sentences; the app has its own.

## 4. What patch 1.0.0 changes (GM4E01 revision 0, USA)

| # | File | Offset | Length | What | Blob |
|---|---|---|---|---|---|
| 1 | `files/SceneData/English/title.arc` | 0x003A20 | 14,080 | pixel data of `timg/ttl_mozi_lanplay.bti` (IA4, 352x40): "LAN MODE" -> "ONLINE RACE" | `blobs/ttl_online_race.ia4` |
| 2 | `files/SceneData/English/title2.arc` | 0x005E80 | 14,080 | the same texture in the second title archive | same blob |
| 3 | `files/SceneData/English/LANPlay.arc` | 0x0BA7A0 | 14,080 | pixel data of `timg/ttl_mozi_endlan01.bti` (IA4, 352x40): "QUIT LAN MODE" -> "QUIT ONLINE" | `blobs/ttl_quit_online.ia4` |
| 4-8 | `files/SceneData/English/LANPlay.arc` | 0x0C90E0, 0x0C92E0, 0x0C94E0, 0x0C96E0, 0x0C98E0 | 192 each | `timg/lanmark.bti` (CMPR, 128x40): tile columns 5-10 of each of the 5 tile rows, i.e. pixels x 40-87: "LAN / MODE" -> "ONLINE / MODE". The console pictures left and right stay stock bytes on the player's disc. | `blobs/lanmark_centre_row0..4.cmpr` |
| 9 | `sys/main.dol` | 0x2E9660 (address 0x802EC660) | 1,664 | the whole of `lan.bmg`: 14 message-box texts reworded | `blobs/lan.bmg` |

Texture headers (the first 0x20 bytes of each `.bti`) are not touched; archive tables are
not touched; the DOL header is not touched. Nothing moves.

Hashes for 1.0.0:

- stock `sys/main.dol`: `e389e50357d4a5076ab3d38672204658f411123d`
- patched `sys/main.dol`: `b08262771ddf3ab3a6eddb48eacf775587f2b748`
- patch file: see `out/build-report.json` (`patch_sha1`)

## 5. Version rules

- A change to artwork or wording gives a new `patch` version and therefore a new
  `result.dol_sha1` only if `lan.bmg` changed. Players are matched on the `patch`
  version **and** the DOL hash (CONTRACTS 5: `build`), so two players on different patch
  versions never race even when the DOL hash happens to be equal.
- `format` goes up only when a reader of the old format would apply a new file wrongly.
