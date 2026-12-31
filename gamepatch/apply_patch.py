"""Reference applier for .ddopatch files (see PATCH-FORMAT.md, which is the spec).

    python apply_patch.py <patch file> <game folder> [--check]

<game folder> holds `sys/` and `files/` (an extracted disc).  It is changed in place,
so point it at a private copy, never at the only copy of anything.

Exit codes: 0 applied (or already applied), 1 refused / failed, 2 bad command line.
With --check nothing is written; the exit code says whether applying would succeed.

Standard library only, on purpose: this file is the model for the C# applier.
"""
import hashlib
import json
import os
import sys
import zipfile

FORMAT = 1
TEMP_SUFFIX = ".ddotmp"


class PatchError(Exception):
    """The patch cannot be applied.  Nothing has been changed when this is raised
    from verify(); see apply() for the write phase."""


def sha1(data):
    return hashlib.sha1(data).hexdigest()


def safe_rel_path(path):
    """Manifest paths: relative, forward slashes, under sys/ or files/, no '..'."""
    if not isinstance(path, str) or not path or "\\" in path or ":" in path:
        return False
    parts = path.split("/")
    if parts[0] not in ("sys", "files") or len(parts) < 2:
        return False
    return all(p not in ("", ".", "..") for p in parts)


def safe_blob_name(name):
    if not isinstance(name, str) or "\\" in name or ":" in name:
        return False
    parts = name.split("/")
    return len(parts) == 2 and parts[0] == "blobs" and parts[1] not in ("", ".", "..")


class Patch(object):
    def __init__(self, patch_path):
        try:
            self.zip = zipfile.ZipFile(patch_path, "r")
            self.manifest = json.loads(self.zip.read("manifest.json").decode("utf-8"))
        except (OSError, KeyError, ValueError, zipfile.BadZipFile) as ex:
            raise PatchError("The patch file cannot be read: %s" % ex)
        m = self.manifest
        if m.get("format") != FORMAT:
            raise PatchError("This patch file is format %r; this applier knows format %d."
                             % (m.get("format"), FORMAT))
        for key in ("patch", "base", "result", "files", "ops"):
            if key not in m:
                raise PatchError("The patch manifest has no '%s'." % key)
        self.version = m["patch"]
        self.files = {}
        for f in m["files"]:
            if not safe_rel_path(f.get("path")):
                raise PatchError("The patch names a file outside the game folder: %r"
                                 % f.get("path"))
            self.files[f["path"]] = f
        self.ops = m["ops"]
        names = set(self.zip.namelist())
        for op in self.ops:
            if op.get("op") not in ("edit", "dol_add_text"):
                raise PatchError("This patch needs an operation this applier does not "
                                 "know: %r" % op.get("op"))
            if op.get("path") not in self.files:
                raise PatchError("An edit names a file that the patch does not list: %r"
                                 % op.get("path"))
            if not safe_blob_name(op.get("blob")) or op["blob"] not in names:
                raise PatchError("The patch file is missing %r." % op.get("blob"))
            if op["op"] == "dol_add_text":
                if op["path"] != "sys/main.dol" or not isinstance(op.get("address"), str):
                    raise PatchError("The new code has no usable address.")
                continue
            if not isinstance(op.get("offset"), int) or not isinstance(op.get("len"), int) \
                    or op["offset"] < 0 or op["len"] <= 0:
                raise PatchError("An edit has a bad offset or length.")

    def blob(self, name):
        return self.zip.read(name)

    def close(self):
        self.zip.close()


def _full(game_dir, rel):
    return os.path.join(game_dir, *rel.split("/"))


def _read(game_dir, rel):
    try:
        with open(_full(game_dir, rel), "rb") as f:
            return f.read()
    except OSError:
        raise PatchError("The game file %s is missing." % rel)


def state(patch, game_dir):
    """'stock'   every listed file matches old_sha1
       'patched' every listed file matches new_sha1
       'other'   anything else (wrong game version, other mod, half-applied)."""
    all_old = all_new = True
    for rel, f in patch.files.items():
        path = _full(game_dir, rel)
        if not os.path.isfile(path):
            return "other"
        with open(path, "rb") as fh:
            h = sha1(fh.read())
        all_old = all_old and h == f["old_sha1"]
        all_new = all_new and h == f["new_sha1"]
    if all_old:
        return "stock"
    if all_new:
        return "patched"
    return "other"


def verify(patch, game_dir):
    """Phase 1.  Reads only.  Returns {rel path: patched bytes} ready to be written.
    Raises PatchError with a plain sentence on the first problem."""
    base = patch.manifest["base"]
    boot = _read(game_dir, "sys/boot.bin")
    game = boot[:6].decode("ascii", "replace")
    if game != base["game"] or boot[7] != base["rev"]:
        raise PatchError("This patch is for %s revision %d. The game here is %s revision %d."
                         % (base["game"], base["rev"], game, boot[7]))
    data = {}
    for rel, f in sorted(patch.files.items()):
        raw = _read(game_dir, rel)
        if len(raw) != f["size"] or sha1(raw) != f["old_sha1"]:
            raise PatchError("%s is not the original file this patch expects "
                             "(different game version, or already changed)." % rel)
        data[rel] = bytearray(raw)
    if "sys/main.dol" in patch.files and \
            patch.files["sys/main.dol"]["old_sha1"] != base["dol_sha1"]:
        raise PatchError("The patch manifest disagrees with itself about main.dol.")
    for i, op in enumerate(patch.ops):
        buf = data[op["path"]]
        if op["op"] == "dol_add_text":
            continue
        off, ln = op["offset"], op["len"]
        if off + ln > len(buf):
            raise PatchError("Edit %d runs past the end of %s." % (i, op["path"]))
        blob = patch.blob(op["blob"])
        if len(blob) != ln or ("new_sha1" in op and sha1(blob) != op["new_sha1"]):
            raise PatchError("The patch file is damaged (%s)." % op["blob"])
        # old_sha1 is checked against the ORIGINAL bytes: edits never overlap
        original = _read_range(patch, game_dir, op, data, i)
        if sha1(original) != op["old_sha1"]:
            raise PatchError("Edit %d does not match the original bytes in %s."
                             % (i, op["path"]))
        buf[off:off + ln] = blob
    for op in patch.ops:                               # after the edits: these make the file longer
        if op["op"] == "dol_add_text":
            data[op["path"]] = add_text_section(data[op["path"]], int(op["address"], 16), patch.blob(op["blob"]))
    for rel, f in patch.files.items():
        if sha1(bytes(data[rel])) != f["new_sha1"]:
            raise PatchError("%s would not come out as the patch expects." % rel)
    result = patch.manifest["result"]
    if "sys/main.dol" in data and sha1(bytes(data["sys/main.dol"])) != result["dol_sha1"]:
        raise PatchError("main.dol would not come out as the patch expects.")
    return data


def add_text_section(dol, address, code):
    """New code goes to the first unused text section (0..6) and to the end of the file, both padded to 32 bytes."""
    d = bytearray(dol)
    free = [i for i in range(7) if d[0x90 + 4 * i:0x94 + 4 * i] == bytes(4)]
    if not free:
        raise PatchError("The game program has no room for new code.")
    d += bytes(-len(d) & 31)
    code = code + bytes(-len(code) & 31)
    for base, value in ((0, len(d)), (0x48, address), (0x90, len(code))):
        d[base + 4 * free[0]:base + 4 * free[0] + 4] = value.to_bytes(4, "big")
    return d + code


def _read_range(patch, game_dir, op, data, index):
    """Bytes of the op's range as they are in the stock file.  Edits to one file must
    not overlap, so an earlier edit can never have touched this range."""
    off, ln = op["offset"], op["len"]
    for j, other in enumerate(patch.ops[:index]):
        if other["op"] == "edit" and other["path"] == op["path"] and \
                off < other["offset"] + other["len"] and other["offset"] < off + ln:
            raise PatchError("Edits %d and %d overlap in %s." % (j, index, op["path"]))
    return bytes(data[op["path"]][off:off + ln])


def apply(patch_path, game_dir, check_only=False, log=print):
    """Returns 'applied', 'already' or 'would-apply' (check_only).  Raises PatchError."""
    patch = Patch(patch_path)
    try:
        st = state(patch, game_dir)
        if st == "patched":
            log("Already patched (patch %s). Nothing to do." % patch.version)
            return "already"
        data = verify(patch, game_dir)             # raises on any mismatch, no writes yet
        if check_only:
            log("Check passed: patch %s can be applied (%d edits in %d files)."
                % (patch.version, len(patch.ops), len(data)))
            return "would-apply"
        # Phase 2: write every new file beside the old one, then swap them in.
        temps = []
        try:
            for rel in sorted(data):
                tmp = _full(game_dir, rel) + TEMP_SUFFIX
                with open(tmp, "wb") as f:
                    f.write(data[rel])
                    f.flush()
                    os.fsync(f.fileno())
                temps.append((tmp, _full(game_dir, rel)))
            for tmp, dst in temps:
                os.replace(tmp, dst)
        finally:
            for tmp, _ in temps:
                if os.path.exists(tmp):
                    os.remove(tmp)
        if state(patch, game_dir) != "patched":
            raise PatchError("The files were written but do not read back as expected.")
        log("Applied patch %s: %d edits in %d files." % (patch.version, len(patch.ops),
                                                         len(data)))
        return "applied"
    finally:
        patch.close()


def main(argv):
    args = [a for a in argv[1:] if not a.startswith("--")]
    flags = [a for a in argv[1:] if a.startswith("--")]
    if len(args) != 2 or any(f != "--check" for f in flags):
        print(__doc__)
        return 2
    try:
        apply(args[0], args[1], check_only="--check" in flags)
    except PatchError as ex:
        print("REFUSED: %s" % ex)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
