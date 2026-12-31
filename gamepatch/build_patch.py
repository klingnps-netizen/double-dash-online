"""Build the "Online Race" V1 patch file.

    python build_patch.py [--stock <extracted folder>] [--out <folder>] [--preview <folder>]

Reads the stock game files (read only), makes the new artwork and text, and writes

    out/onlinerace-1.0.0.ddopatch     zip: manifest.json + blobs/   (our bytes only)
    out/onlinerace-1.0.0.mkddpatch    the same bytes under the name app/CONTRACTS.md 11.4 uses
    out/manifest.json                 loose copy of the manifest, for reading
    out/build-report.json             what was changed, message by message
    preview/*.png                     before / after pictures

Every edit is a same-size, in-place byte range.  No code is changed.  The patch file
holds only bytes made here; it never contains a stock file.  The format is described
in PATCH-FORMAT.md.  The build is deterministic: same inputs, same patch bytes.
"""
import argparse
import hashlib
import io
import json
import os
import struct
import sys
import zipfile

import numpy as np
from PIL import Image

import art
import bmg
import bti
import messages
import rarc

PATCH_VERSION = "1.1.0"
FORMAT = 1
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "code"))
import build_code  # noqa: E402
DEFAULT_STOCK = os.path.normpath(os.path.join(HERE, "..", "extracted"))

DOL = "sys/main.dol"
TITLE_ARCS = ["files/SceneData/English/title.arc", "files/SceneData/English/title2.arc"]
LANPLAY_ARC = "files/SceneData/English/LANPlay.arc"

# lobby badge: 128x40 CMPR = 16 x 5 tiles of 8x8 pixels, 32 bytes per tile.
BADGE_TILE_FIRST, BADGE_TILE_COUNT, BADGE_TILES_PER_ROW, BADGE_TILE_ROWS = 5, 6, 16, 5


def sha1(b):
    return hashlib.sha1(bytes(b)).hexdigest()


def read(root, rel):
    with open(os.path.join(root, *rel.split("/")), "rb") as f:
        return f.read()


class Builder(object):
    def __init__(self, stock_root):
        self.root = stock_root
        self.stock = {}          # rel path -> stock bytes
        self.patched = {}        # rel path -> bytearray
        self.ops = []
        self.blobs = {}          # blob name -> bytes
        self.report = {"textures": [], "messages": []}

    def load(self, rel):
        if rel not in self.stock:
            self.stock[rel] = read(self.root, rel)
            self.patched[rel] = bytearray(self.stock[rel])
        return self.stock[rel]

    def edit(self, rel, offset, new_bytes, blob_name, note):
        stock = self.load(rel)
        new_bytes = bytes(new_bytes)
        old = stock[offset:offset + len(new_bytes)]
        if len(old) != len(new_bytes):
            raise ValueError("%s: edit runs past the end of the file" % rel)
        if blob_name in self.blobs and self.blobs[blob_name] != new_bytes:
            raise ValueError("blob name %s used for two different contents" % blob_name)
        self.blobs[blob_name] = new_bytes
        self.patched[rel][offset:offset + len(new_bytes)] = new_bytes
        self.ops.append({"op": "edit", "path": rel, "offset": offset, "len": len(new_bytes),
                         "old_sha1": sha1(old), "new_sha1": sha1(new_bytes),
                         "blob": blob_name, "note": note})

    def add_code(self, address, code, blob_name):
        """One new code section at the end of main.dol. The last op: edits name offsets in the stock file."""
        self.blobs[blob_name] = code
        self.patched[DOL] = build_code.add_section(self.patched[DOL], address, code)
        self.ops.append({"op": "dol_add_text", "path": DOL, "address": "0x%08X" % address, "len": len(code),
                         "new_sha1": sha1(code), "blob": blob_name, "note": "our code"})

    # ------------------------------------------------------------ textures
    def replace_label(self, arc_rel, member, rgba, blob_name, note):
        """Whole-image replace of an IA4 label: one op covering the pixel data only
        (the 0x20-byte texture header is left alone)."""
        arc = rarc.Rarc(self.load(arc_rel))
        moff, msize = arc.member_range(member)
        raw = arc.read(member)
        head = bti.Header(raw)
        if head.format != bti.FMT_IA4 or (head.width, head.height) != (rgba.shape[1],
                                                                        rgba.shape[0]):
            raise ValueError("%s!%s is %s %dx%d, not what the artwork was made for"
                             % (arc_rel, member, head.format_name, head.width, head.height))
        poff, plen = bti.pixel_range(raw)
        px = bti.encode_pixels(head.format, rgba)
        if len(px) != plen or poff + plen != msize:
            raise ValueError("%s!%s: pixel data size mismatch" % (arc_rel, member))
        self.edit(arc_rel, moff + poff, px, blob_name, note)
        self.report["textures"].append({"archive": arc_rel, "member": member,
                                        "format": head.format_name, "width": head.width,
                                        "height": head.height, "member_offset": moff,
                                        "pixel_offset": moff + poff, "pixel_bytes": plen})
        return raw

    def replace_badge_centre(self, arc_rel, member, strip_rgba, blob_prefix, note):
        """Replace tile columns 5..10 of the 128x40 CMPR lobby badge, one op per tile
        row, leaving the stock tiles on both sides untouched on the player's disc."""
        arc = rarc.Rarc(self.load(arc_rel))
        moff, _ = arc.member_range(member)
        raw = arc.read(member)
        head = bti.Header(raw)
        if head.format != bti.FMT_CMPR or (head.width, head.height) != (128, 40):
            raise ValueError("%s!%s is not the 128x40 CMPR badge" % (arc_rel, member))
        want = (BADGE_TILE_ROWS * 8, BADGE_TILE_COUNT * 8)
        if strip_rgba.shape[:2] != want:
            raise ValueError("badge strip must be %dx%d" % (want[1], want[0]))
        poff, _ = bti.pixel_range(raw)
        px = bti.encode_pixels(bti.FMT_CMPR, strip_rgba)      # 5 rows x 6 tiles x 32 bytes
        row_bytes = BADGE_TILE_COUNT * 32
        for r in range(BADGE_TILE_ROWS):
            off = moff + poff + (r * BADGE_TILES_PER_ROW + BADGE_TILE_FIRST) * 32
            self.edit(arc_rel, off, px[r * row_bytes:(r + 1) * row_bytes],
                      "%s_row%d.cmpr" % (blob_prefix, r), "%s (tile row %d)" % (note, r))
        self.report["textures"].append({"archive": arc_rel, "member": member,
                                        "format": head.format_name, "width": 128,
                                        "height": 40, "member_offset": moff,
                                        "tiles": "columns 5-10 of 16, all 5 rows"})
        return raw

    # ------------------------------------------------------------ text
    def replace_lan_bmg(self):
        dol = self.load(DOL)
        hits = [(off, a) for off, a in rarc.find_embedded(dol) if a.root_name == "system"]
        if len(hits) != 1:
            raise ValueError("expected one 'system' archive inside main.dol, found %d"
                             % len(hits))
        aoff, arc = hits[0]
        moff, msize = arc.member_range("message/english/lan.bmg")
        font = messages.FontWidths(arc.read("font/kartfont.bfn"))
        stock_bmg = arc.read("message/english/lan.bmg")
        new_bmg, rows = messages.build_lan_bmg(stock_bmg, font)
        if len(new_bmg) != msize:
            raise ValueError("lan.bmg changed size")
        self.edit(DOL, aoff + moff, new_bmg, "blobs/lan.bmg",
                  "LAN message boxes reworded for online play")
        self.report["messages"] = rows
        self.report["lan_bmg"] = {"file_offset": aoff + moff, "size": msize,
                                  "address": "0x%08X" % dol_address(dol, aoff + moff),
                                  "pool_bytes_used": bmg.Bmg(new_bmg).used_pool_bytes(),
                                  "pool_bytes_available": bmg.Bmg(new_bmg).pool_capacity}


def dol_sections(dol):
    """[(file_offset, address, size)] for the 18 section slots of a DOL header."""
    offs = struct.unpack_from(">18I", dol, 0x00)
    addrs = struct.unpack_from(">18I", dol, 0x48)
    sizes = struct.unpack_from(">18I", dol, 0x90)
    return list(zip(offs, addrs, sizes))


def dol_address(dol, file_offset):
    for off, addr, size in dol_sections(dol):
        if size and off <= file_offset < off + size:
            return addr + (file_offset - off)
    raise ValueError("file offset 0x%X is not inside a DOL section" % file_offset)


def write_zip(path, manifest_bytes, blobs):
    """Deterministic zip: fixed order, fixed time stamps, stored (no compression)."""
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_STORED) as z:
        for name, data in [("manifest.json", manifest_bytes)] + sorted(blobs.items()):
            info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_STORED
            info.create_system = 0
            info.external_attr = 0
            z.writestr(info, data)
    with open(path, "wb") as f:
        f.write(buf.getvalue())
    return buf.getvalue()


def stack_preview(rows, path, scale=2, bg=(34, 52, 110)):
    """rows: list of RGBA arrays, drawn one under another on a flat background."""
    ims = [art.composite(r, bg, scale) for r in rows]
    w = max(i.width for i in ims)
    h = sum(i.height for i in ims) + 8 * (len(ims) + 1)
    sheet = Image.new("RGB", (w + 16, h), bg)
    y = 8
    for im in ims:
        sheet.paste(im, (8 + (w - im.width) // 2, y))
        y += im.height + 8
    sheet.save(path)


UNLOCK = [(0x8012DC00, "4082001C", "4800001C"),
          (0x801DB560, "38000000", "3C001FFF"), (0x801DB568, "B01F0004", "600001FF"),
          (0x801DB574, "B01F0006981F0008981F000A981F0009", "901F000438000000B01F0008981F000A")]


def build(stock_root, out_dir, preview_dir):
    b = Builder(stock_root)
    boot = read(stock_root, "sys/boot.bin")
    game_id, rev = boot[:6].decode("ascii"), boot[7]
    if game_id != "GM4E01" or rev != 0:
        raise ValueError("this patch is for GM4E01 revision 0; found %s revision %d"
                         % (game_id, rev))

    # --- artwork
    title = art.title_label()
    quit_ = art.quit_label()
    badge = art.badge_centre()
    stock_title = {}
    for arc_rel in TITLE_ARCS:
        stock_title[arc_rel] = b.replace_label(
            arc_rel, "timg/ttl_mozi_lanplay.bti", title, "blobs/ttl_online_race.ia4",
            'title menu row "LAN MODE" -> "ONLINE RACE"')
    stock_quit = b.replace_label(LANPLAY_ARC, "timg/ttl_mozi_endlan01.bti", quit_,
                                 "blobs/ttl_quit_online.ia4",
                                 'lobby row "QUIT LAN MODE" -> "QUIT ONLINE"')
    stock_badge = b.replace_badge_centre(LANPLAY_ARC, "timg/lanmark.bti", badge,
                                         "blobs/lanmark_centre",
                                         'lobby badge "LAN MODE" -> "ONLINE MODE"')
    # --- text
    b.replace_lan_bmg()
    # --- everything unlocked, memory card question skipped (re/menu/SAVE.md, P2 + P3)
    dol = b.load(DOL)
    for addr, old, new in UNLOCK:
        off = next(o + addr - a for o, a, size in dol_sections(dol) if size and a <= addr < a + size)
        if dol[off:off + len(new) // 2].hex().upper() != old:
            raise ValueError("unexpected code at %08X" % addr)
        b.edit(DOL, off, bytes.fromhex(new), "blobs/unlock_%08x" % addr, "all tracks, characters and karts unlocked")
    # --- our own code: character and kart choice, four-race cup (code/game_code.py)
    unit, words = build_code.compile_code()
    for addr, old, new in words:
        off = build_code.offset(dol, addr)
        if struct.unpack_from(">I", dol, off)[0] != old:
            raise ValueError("unexpected code at %08X" % addr)
        b.edit(DOL, off, struct.pack(">I", new), "blobs/hook_%08x" % addr, "calls our code, or makes room for it")
    b.add_code(build_code.BASE, unit.image, "blobs/game_code")

    # --- self checks on the result before anything is written
    for rel in b.stock:
        if rel != DOL and len(b.patched[rel]) != len(b.stock[rel]):
            raise ValueError("%s changed size" % rel)
    dol_old, dol_new = b.stock[DOL], bytes(b.patched[DOL])
    if [x for x in zip(dol_sections(dol_old), dol_sections(dol_new)) if x[0] != x[1] and x[0][2]]:
        raise ValueError("an existing DOL section changed")
    for rel in b.stock:
        if rel.endswith(".arc"):
            rarc.Rarc(bytes(b.patched[rel]))          # still parses

    files = []
    for rel in sorted(b.stock):
        files.append({"path": rel, "size": len(b.stock[rel]),
                      "old_sha1": sha1(b.stock[rel]), "new_sha1": sha1(b.patched[rel])})
    manifest = {
        "format": FORMAT,
        "name": "onlinerace",
        "patch": PATCH_VERSION,
        "base": {"game": game_id, "rev": rev, "dol_sha1": sha1(dol_old)},
        "result": {"dol_sha1": sha1(dol_new)},
        "files": files,
        "ops": b.ops,
    }
    manifest_bytes = (json.dumps(manifest, indent=1, sort_keys=False) + "\n").encode("ascii")

    os.makedirs(out_dir, exist_ok=True)
    base = os.path.join(out_dir, "onlinerace-%s" % PATCH_VERSION)
    zip_bytes = write_zip(base + ".ddopatch", manifest_bytes, b.blobs)
    with open(base + ".mkddpatch", "wb") as f:
        f.write(zip_bytes)
    with open(os.path.join(out_dir, "manifest.json"), "wb") as f:
        f.write(manifest_bytes)
    b.report["patch_sha1"] = sha1(zip_bytes)
    b.report["patch_bytes"] = len(zip_bytes)
    b.report["blobs"] = [{"name": n, "bytes": len(d), "sha1": sha1(d)}
                         for n, d in sorted(b.blobs.items())]
    with open(os.path.join(out_dir, "build-report.json"), "w", encoding="ascii",
              newline="\n") as f:
        json.dump(b.report, f, indent=1)
        f.write("\n")

    # --- previews
    if preview_dir:
        os.makedirs(preview_dir, exist_ok=True)
        t_arc = rarc.Rarc(b.stock[TITLE_ARCS[0]])
        neighbours = {n: bti.decode(t_arc.read("timg/ttl_mozi_%s.bti" % n))[1]
                      for n in ("gamestart", "option", "record")}
        before = bti.decode(stock_title[TITLE_ARCS[0]])[1]
        after = bti.decode(rarc.Rarc(bytes(b.patched[TITLE_ARCS[0]]))
                           .read("timg/ttl_mozi_lanplay.bti"))[1]
        # the row order is a guess for looking at style only; nobody has seen the menu run
        stack_preview([neighbours["gamestart"], before, neighbours["option"],
                       neighbours["record"]], os.path.join(preview_dir, "title_rows_before.png"))
        stack_preview([neighbours["gamestart"], after, neighbours["option"],
                       neighbours["record"]], os.path.join(preview_dir, "title_rows_after.png"))
        Image.fromarray(after, "RGBA").save(os.path.join(preview_dir, "ttl_online_race.png"))
        l_arc_old = rarc.Rarc(b.stock[LANPLAY_ARC])
        l_arc_new = rarc.Rarc(bytes(b.patched[LANPLAY_ARC]))
        lob = {n: bti.decode(l_arc_old.read("timg/ttl_mozi_%s.bti" % n))[1]
               for n in ("gamestart", "selectmode01")}
        q_before = bti.decode(stock_quit)[1]
        q_after = bti.decode(l_arc_new.read("timg/ttl_mozi_endlan01.bti"))[1]
        stack_preview([lob["gamestart"], lob["selectmode01"], q_before],
                      os.path.join(preview_dir, "lobby_rows_before.png"))
        stack_preview([lob["gamestart"], lob["selectmode01"], q_after],
                      os.path.join(preview_dir, "lobby_rows_after.png"))
        Image.fromarray(q_after, "RGBA").save(os.path.join(preview_dir, "ttl_quit_online.png"))
        m_before = bti.decode(stock_badge)[1]
        m_after = bti.decode(l_arc_new.read("timg/lanmark.bti"))[1]
        art.composite(m_before, scale=4).save(os.path.join(preview_dir, "lanmark_before.png"))
        art.composite(m_after, scale=4).save(os.path.join(preview_dir, "lanmark_after.png"))
        with open(os.path.join(preview_dir, "lan_messages.txt"), "w", encoding="ascii",
                  newline="\n") as f:
            for r in b.report["messages"]:
                f.write("--- message %d  (%d line(s) -> %d, %d control code(s) kept)\n"
                        % (r["index"], r["old_lines"], r["new_lines"], r["control_codes"]))
                f.write("BEFORE:\n%s\nAFTER:\n%s\n\n" % (r["old"], r["new"]))
    return manifest, b


def main(argv):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--stock", default=DEFAULT_STOCK)
    ap.add_argument("--out", default=os.path.join(HERE, "out"))
    ap.add_argument("--preview", default=os.path.join(HERE, "preview"))
    args = ap.parse_args(argv[1:])
    manifest, b = build(args.stock, args.out, args.preview)
    print("patch %s for %s rev %d" % (manifest["patch"], manifest["base"]["game"],
                                      manifest["base"]["rev"]))
    print("  stock main.dol   sha1 %s" % manifest["base"]["dol_sha1"])
    print("  patched main.dol sha1 %s" % manifest["result"]["dol_sha1"])
    for op in manifest["ops"]:
        if op["op"] != "edit":
            print("  new code at %s, %d bytes" % (op["address"], op["len"]))
            continue
        print("  edit %-40s @0x%06X len %5d  %s" % (op["path"], op["offset"], op["len"],
                                                    op["blob"]))
    print("  %d ops, %d blobs, patch file %d bytes, sha1 %s"
          % (len(manifest["ops"]), len(b.blobs), b.report["patch_bytes"],
             b.report["patch_sha1"]))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
