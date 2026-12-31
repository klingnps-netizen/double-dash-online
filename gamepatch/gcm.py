"""Minimal GameCube disc image reader (works on plain and NKit .iso).

usage:
  python gcm.py list    <image>
  python gcm.py extract <image> <outdir> [prefix ...]   # prefixes like sound/ dll/ ; none = everything
  python gcm.py sys     <image> <outdir>                # boot.bin, bi2.bin, apploader.img, main.dol, fst.bin
"""
import os
import struct
import sys


def be32(b, o):
    return struct.unpack_from(">I", b, o)[0]


class Gcm:
    def __init__(self, path):
        self.path = path
        self.f = open(path, "rb")
        self.header = self.f.read(0x440)
        self.game_id = self.header[:6].decode("ascii", "replace")
        self.dol_off = be32(self.header, 0x420)
        self.fst_off = be32(self.header, 0x424)
        self.fst_size = be32(self.header, 0x428)
        self.f.seek(self.fst_off)
        self.fst = self.f.read(self.fst_size)
        self.files = self._parse()

    def _parse(self):
        fst = self.fst
        n = be32(fst, 8)
        str_base = n * 12
        out = []
        stack = []  # (end_index, path)
        for i in range(1, n):
            while stack and i >= stack[-1][0]:
                stack.pop()
            o = i * 12
            is_dir = fst[o] == 1
            name_off = int.from_bytes(fst[o + 1:o + 4], "big")
            a = be32(fst, o + 4)
            b = be32(fst, o + 8)
            end = fst.index(b"\0", str_base + name_off)
            name = fst[str_base + name_off:end].decode("ascii", "replace")
            parent = stack[-1][1] if stack else ""
            full = parent + name
            if is_dir:
                stack.append((b, full + "/"))
            else:
                out.append({"index": i, "path": full, "offset": a, "size": b})
        return out

    def read(self, entry):
        self.f.seek(entry["offset"])
        return self.f.read(entry["size"])

    def find(self, path):
        for e in self.files:
            if e["path"].lower() == path.lower():
                return e
        raise KeyError(path)

    def dol_size(self):
        self.f.seek(self.dol_off)
        h = self.f.read(0x100)
        size = 0x100
        for i in range(18):
            off = be32(h, i * 4)
            ln = be32(h, 0x90 + i * 4)
            if off and ln:
                size = max(size, off + ln)
        return size


def copy_out(g, entry, outdir):
    dst = os.path.join(outdir, *entry["path"].split("/"))
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    g.f.seek(entry["offset"])
    left = entry["size"]
    with open(dst, "wb") as w:
        while left:
            chunk = g.f.read(min(left, 1 << 22))
            if not chunk:
                raise IOError("short read on " + entry["path"])
            w.write(chunk)
            left -= len(chunk)


def main(argv):
    if len(argv) < 3:
        print(__doc__)
        return 1
    cmd, image = argv[1], argv[2]
    g = Gcm(image)
    if cmd == "list":
        for e in g.files:
            print(f"{e['size']:>12}  0x{e['offset']:08X}  {e['path']}")
    elif cmd == "extract":
        outdir = argv[3]
        prefixes = [p.lower() for p in argv[4:]]
        n = total = 0
        for e in g.files:
            if prefixes and not any(e["path"].lower().startswith(p) for p in prefixes):
                continue
            copy_out(g, e, outdir)
            n += 1
            total += e["size"]
        print(f"extracted {n} files, {total / 1048576:.1f} MB -> {outdir}")
    elif cmd == "sys":
        outdir = argv[3]
        os.makedirs(outdir, exist_ok=True)
        g.f.seek(0)
        open(os.path.join(outdir, "boot.bin"), "wb").write(g.f.read(0x440))
        open(os.path.join(outdir, "bi2.bin"), "wb").write(g.f.read(0x2000))
        g.f.seek(0x2440)
        ah = g.f.read(0x20)
        asz = 0x20 + be32(ah, 0x14) + be32(ah, 0x18)
        g.f.seek(0x2440)
        open(os.path.join(outdir, "apploader.img"), "wb").write(g.f.read(asz))
        dol_size = g.dol_size()
        g.f.seek(g.dol_off)
        open(os.path.join(outdir, "main.dol"), "wb").write(g.f.read(dol_size))
        open(os.path.join(outdir, "fst.bin"), "wb").write(g.fst)
        print(f"sys files -> {outdir} (dol {dol_size} bytes)")
    else:
        print(__doc__)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
