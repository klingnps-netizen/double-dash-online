"""Check a patched game folder against the stock files and the patch manifest.

    python verify.py [--stock <extracted>] [--work <patched copy>] [--patch <file>]

Checks, each printed as PASS or FAIL:
  1. every file of the stock tree exists in the patched copy, and no extra files;
  2. every file the patch does not name is byte-identical to stock;
  3. each patched file has the same size and differs from stock ONLY inside the byte
     ranges the manifest lists;
  4. the patched archives still parse, and every member other than the edited textures
     is byte-identical;
  5. decoding the patched textures gives exactly the artwork art.py draws;
  6. the patched main.dol has an unchanged header (section table, bss, entry point) and
     the embedded archive still parses with only lan.bmg changed;
  7. the patched lan.bmg parses, has the same size, message count and attribute bytes,
     and every message keeps its control codes in order;
  8. the file hashes match the manifest (`files[].new_sha1`, `result.dol_sha1`).

Exit code 0 only if every check passes.
"""
import argparse
import hashlib
import json
import os
import sys
import zipfile

import numpy as np

import art
import bmg
import bti
import rarc

HERE = os.path.dirname(os.path.abspath(__file__))


def sha1_file(path):
    h = hashlib.sha1()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def tree(root):
    out = []
    for base, _, names in os.walk(root):
        for n in names:
            out.append(os.path.relpath(os.path.join(base, n), root).replace("\\", "/"))
    return sorted(out)


class Checker(object):
    def __init__(self):
        self.failed = 0
        self.passed = 0

    def check(self, ok, text):
        if ok:
            self.passed += 1
            print("PASS  " + text)
        else:
            self.failed += 1
            print("FAIL  " + text)
        return ok


def diff_ranges(a, b):
    """[(start, end)] of maximal runs where the two equal-length buffers differ."""
    x = np.frombuffer(a, dtype=np.uint8) != np.frombuffer(b, dtype=np.uint8)
    idx = np.nonzero(x)[0]
    if len(idx) == 0:
        return []
    breaks = np.nonzero(np.diff(idx) > 1)[0]
    starts = [int(idx[0])] + [int(idx[i + 1]) for i in breaks]
    ends = [int(idx[i]) + 1 for i in breaks] + [int(idx[-1]) + 1]
    return list(zip(starts, ends))


def run(stock, work, patch_path):
    c = Checker()
    with zipfile.ZipFile(patch_path) as z:
        manifest = json.loads(z.read("manifest.json").decode("utf-8"))
    named = {f["path"]: f for f in manifest["files"]}

    # 1
    st, wk = tree(stock), tree(work)
    c.check(st == wk, "same file list in stock and patched copy (%d files)" % len(st))

    # 2
    different = []
    for rel in st:
        if rel in named or rel not in wk:
            continue
        a, b = os.path.join(stock, rel), os.path.join(work, rel)
        if os.path.getsize(a) != os.path.getsize(b) or sha1_file(a) != sha1_file(b):
            different.append(rel)
    c.check(not different, "all %d untouched files are byte-identical to stock%s"
            % (len(st) - len(named), "" if not different else " - DIFFER: %s" % different))

    # 3
    old, new = {}, {}
    for rel in sorted(named):
        with open(os.path.join(stock, rel), "rb") as f:
            old[rel] = f.read()
        with open(os.path.join(work, rel), "rb") as f:
            new[rel] = f.read()
        whole = new[rel]
        added = [op for op in manifest["ops"] if op["path"] == rel and op["op"] == "dol_add_text"]
        if added:                                   # new code: one more text section behind the stock file
            op, size = added[0], len(old[rel])
            slot = next(i for i in range(7) if old[rel][0x90 + 4 * i:0x94 + 4 * i] == bytes(4))
            at = (size + 31) & ~31
            head = bytearray(old[rel][:0x100])
            for where, value in ((4 * slot, at), (0x48 + 4 * slot, int(op["address"], 16)),
                                 (0x90 + 4 * slot, (op["len"] + 31) & ~31)):
                head[where:where + 4] = value.to_bytes(4, "big")
            c.check(len(added) == 1 and whole[:0x100] == bytes(head)
                    and hashlib.sha1(whole[at:at + op["len"]]).hexdigest() == op["new_sha1"]
                    and not any(whole[size:at]) and not any(whole[at + op["len"]:])
                    and len(whole) == at + ((op["len"] + 31) & ~31),
                    "main.dol has exactly one new section, our %d bytes at %s" % (op["len"], op["address"]))
            new[rel] = old[rel][:0x100] + whole[0x100:size]
        same_size = len(old[rel]) == len(new[rel]) == named[rel]["size"]
        c.check(same_size, "%s keeps its size (%d bytes)" % (rel, len(old[rel])))
        if not same_size:
            continue
        allowed = [(op["offset"], op["offset"] + op["len"]) for op in manifest["ops"]
                   if op["path"] == rel and op["op"] == "edit"]
        runs = diff_ranges(old[rel], new[rel])
        outside = [r for r in runs if not any(s <= r[0] and r[1] <= e for s, e in allowed)]
        changed = sum(e - s for s, e in runs)
        c.check(bool(runs) and not outside,
                "%s differs only inside its %d listed range(s) (%d bytes differ of %d allowed)"
                % (rel, len(allowed), changed, sum(e - s for s, e in allowed)))
        c.check(hashlib.sha1(whole).hexdigest() == named[rel]["new_sha1"],
                "%s matches the manifest's new_sha1" % rel)
        c.check(hashlib.sha1(old[rel]).hexdigest() == named[rel]["old_sha1"],
                "%s (stock) matches the manifest's old_sha1" % rel)

    # 4 + 5
    edited = {
        "files/SceneData/English/title.arc": {"timg/ttl_mozi_lanplay.bti": art.title_label()},
        "files/SceneData/English/title2.arc": {"timg/ttl_mozi_lanplay.bti": art.title_label()},
        "files/SceneData/English/LANPlay.arc": {"timg/ttl_mozi_endlan01.bti": art.quit_label(),
                                                "timg/lanmark.bti": None},
    }
    for rel, members in edited.items():
        if rel not in new:
            c.check(False, "%s is named by the patch" % rel)
            continue
        try:
            a_old, a_new = rarc.Rarc(old[rel]), rarc.Rarc(new[rel])
            c.check(a_new.to_bytes() == new[rel], "%s still parses and re-serialises" % rel)
        except Exception as ex:                                   # noqa
            c.check(False, "%s still parses (%s)" % (rel, ex))
            continue
        others = [e.path for e in a_old.files()
                  if e.path not in members and a_old.read(e.path) != a_new.read(e.path)]
        c.check(not others, "%s: all %d other members unchanged"
                % (rel, len(a_old.files()) - len(members)))
        for member, want in members.items():
            o_raw, n_raw = a_old.read(member), a_new.read(member)
            c.check(o_raw[:0x20] == n_raw[:0x20], "%s!%s keeps its texture header"
                    % (rel, member))
            got = bti.decode(n_raw)[1]
            if want is not None:
                c.check(np.array_equal(got, want),
                        "%s!%s decodes to exactly the new artwork" % (rel, member))
            else:
                strip = art.badge_centre()
                before = bti.decode(o_raw)[1]
                # CMPR is lossy: compare against what the encoder's own output decodes to
                enc = bti.encode_pixels(bti.FMT_CMPR, strip)
                strip_dec = bti.decode_pixels(bti.FMT_CMPR, 48, 40, enc)
                vis = lambda p: p * (p[..., 3:4] >= 128)           # noqa
                c.check(np.array_equal(vis(got[:, 40:88]), vis(strip_dec)),
                        "%s!%s centre (x 40-87) decodes to the new badge artwork"
                        % (rel, member))
                c.check(np.array_equal(vis(strip_dec), vis(strip)),
                        "%s!%s: the CMPR encoding of the badge artwork is exact"
                        % (rel, member))
                c.check(np.array_equal(got[:, :40], before[:, :40]) and
                        np.array_equal(got[:, 88:], before[:, 88:]),
                        "%s!%s sides (x 0-39, 88-127) are pixel-identical to stock"
                        % (rel, member))

    # 6
    dol_rel = "sys/main.dol"
    if dol_rel in new:
        c.check(old[dol_rel][:0x100] == new[dol_rel][:0x100],
                "main.dol: the stock sections, bss and entry point are where they were")
        emb_old = [(o, a) for o, a in rarc.find_embedded(old[dol_rel]) if a.root_name == "system"]
        emb_new = [(o, a) for o, a in rarc.find_embedded(new[dol_rel]) if a.root_name == "system"]
        ok = len(emb_old) == 1 and len(emb_new) == 1 and emb_old[0][0] == emb_new[0][0]
        c.check(ok, "embedded 'system' archive still found at the same offset in main.dol")
        if ok:
            a_old, a_new = emb_old[0][1], emb_new[0][1]
            others = [e.path for e in a_old.files() if e.path != "message/english/lan.bmg"
                      and a_old.read(e.path) != a_new.read(e.path)]
            c.check(not others, "embedded archive: all %d other members unchanged"
                    % (len(a_old.files()) - 1))
            # 7
            b_old = bmg.Bmg(a_old.read("message/english/lan.bmg"))
            try:
                raw_new = a_new.read("message/english/lan.bmg")
                b_new = bmg.Bmg(raw_new)
                c.check(b_new.to_bytes(len(raw_new)) == raw_new,
                        "patched lan.bmg parses and re-serialises byte for byte")
                c.check(len(b_new.messages) == len(b_old.messages) and
                        b_new.attrs == b_old.attrs and b_new.group_id == b_old.group_id,
                        "lan.bmg keeps %d messages, group id and attribute bytes"
                        % len(b_old.messages))
                codes_ok = all(bmg.control_codes(x) == bmg.control_codes(y)
                               for x, y in zip(b_old.messages, b_new.messages))
                n_codes = sum(len(bmg.control_codes(x)) for x in b_old.messages)
                c.check(codes_ok, "all %d control codes kept, in order, in the same messages"
                        % n_codes)
                c.check(not any(b"LAN" in m for m in b_new.messages),
                        'no message still says "LAN"')
            except Exception as ex:                               # noqa
                c.check(False, "patched lan.bmg parses (%s)" % ex)
        c.check(sha1_file(os.path.join(work, dol_rel)) == manifest["result"]["dol_sha1"],
                "patched main.dol matches result.dol_sha1 %s" % manifest["result"]["dol_sha1"])
        c.check(hashlib.sha1(old[dol_rel]).hexdigest() == manifest["base"]["dol_sha1"],
                "stock main.dol matches base.dol_sha1 %s" % manifest["base"]["dol_sha1"])
    else:
        c.check(False, "sys/main.dol is named by the patch")

    print("\n%d passed, %d failed" % (c.passed, c.failed))
    return c.failed == 0


def main(argv):
    ap = argparse.ArgumentParser()
    ap.add_argument("--stock", default=os.path.normpath(os.path.join(HERE, "..", "extracted")))
    ap.add_argument("--work", default=os.path.join(HERE, "work"))
    ap.add_argument("--patch", default=os.path.join(HERE, "out", "onlinerace-1.1.0.ddopatch"))
    args = ap.parse_args(argv[1:])
    return 0 if run(args.stock, args.work, args.patch) else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
