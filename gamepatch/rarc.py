"""RARC (.arc) archive reader, writer and in-place member replace.

Written from the format facts in research/mod-toolchain.md and from reading the
owner's own disc files.  No code copied from other projects.

Layout (all big endian):

  0x00 header (0x20 bytes)
       'RARC', u32 file_size, u32 header_size(0x20), u32 data_off (relative to 0x20),
       u32 data_len, u32 mram_len, u32 aram_len, u32 dvd_len
  0x20 info block (0x20 bytes), offsets relative to 0x20
       u32 node_count, u32 node_off, u32 entry_count, u32 entry_off,
       u32 strtab_len, u32 strtab_off, u16 next_id, u8 sync_ids, 5 pad
  nodes   (0x10 each): 4-char tag, u32 name_off, u16 name_hash, u16 entry_count, u32 first_entry
  entries (0x14 each): u16 id, u16 name_hash, u8 flags, u24 name_off,
                       u32 data_off (file: relative to data start; dir: node index),
                       u32 size, u32 zero
  string table, then file data.

usage:
  python rarc.py list <archive>
  python rarc.py extract <archive> <outdir>
"""
import os
import struct
import sys

FLAG_FILE = 0x01
FLAG_DIR = 0x02


class RarcError(Exception):
    pass


def name_hash(name):
    h = 0
    for c in name.encode("ascii"):
        h = (h * 3 + c) & 0xFFFF
    return h


def _cstr(buf, off):
    end = buf.index(b"\0", off)
    return buf[off:end].decode("ascii")


class Node(object):
    __slots__ = ("tag", "name_off", "name", "hash", "count", "first")


class Entry(object):
    __slots__ = ("id", "hash", "flags", "name_off", "name", "data_off", "size", "tail",
                 "path", "abs_off")

    @property
    def is_dir(self):
        return bool(self.flags & FLAG_DIR)


class Rarc(object):
    """Parsed archive.  Keeps every field so that to_bytes() reproduces the input."""

    def __init__(self, data, base=0):
        """data: bytes-like holding the archive at offset `base`."""
        self.base = base
        d = data
        if bytes(d[base:base + 4]) != b"RARC":
            raise RarcError("not a RARC archive")
        (self.file_size, self.header_size, self.data_off, self.data_len,
         self.mram_len, self.aram_len, self.dvd_len) = struct.unpack_from(">7I", d, base + 4)
        if self.header_size != 0x20:
            raise RarcError("unexpected header size 0x%X" % self.header_size)
        ib = base + 0x20
        (self.node_count, self.node_off, self.entry_count, self.entry_off,
         self.strtab_len, self.strtab_off, self.next_id, self.sync_ids) = \
            struct.unpack_from(">6IHB", d, ib)
        self.info_pad = bytes(d[ib + 0x1B:ib + 0x20])
        self.raw = bytes(d[base:base + self.file_size])
        if len(self.raw) != self.file_size:
            raise RarcError("archive is cut short")
        r = self.raw
        st = 0x20 + self.strtab_off
        self.strtab = r[st:st + self.strtab_len]
        self.nodes = []
        for i in range(self.node_count):
            o = 0x20 + self.node_off + i * 0x10
            n = Node()
            n.tag = r[o:o + 4]
            n.name_off, n.hash, n.count, n.first = struct.unpack_from(">IHHI", r, o + 4)
            n.name = _cstr(self.strtab, n.name_off)
            self.nodes.append(n)
        self.entries = []
        for i in range(self.entry_count):
            o = 0x20 + self.entry_off + i * 0x14
            e = Entry()
            e.id, e.hash, w, e.data_off, e.size, e.tail = struct.unpack_from(">HHIIII", r, o)
            e.flags = w >> 24
            e.name_off = w & 0xFFFFFF
            e.name = _cstr(self.strtab, e.name_off)
            e.path = None
            e.abs_off = None
            self.entries.append(e)
        self.data_start = 0x20 + self.data_off
        self._walk(0, "")

    def _walk(self, node_index, prefix):
        n = self.nodes[node_index]
        for i in range(n.first, n.first + n.count):
            e = self.entries[i]
            if e.is_dir:
                if e.name in (".", ".."):
                    continue
                self._walk(e.data_off, prefix + e.name + "/")
            else:
                e.path = prefix + e.name
                e.abs_off = self.data_start + e.data_off

    # -- reading ---------------------------------------------------------
    @property
    def root_name(self):
        return self.nodes[0].name

    def files(self):
        return [e for e in self.entries if e.path is not None]

    def find(self, path):
        want = path.lower()
        hits = [e for e in self.files() if e.path.lower() == want]
        if len(hits) != 1:
            raise KeyError("%s: %d matches" % (path, len(hits)))
        return hits[0]

    def read(self, path):
        e = self.find(path)
        return self.raw[e.abs_off:e.abs_off + e.size]

    def member_range(self, path):
        """(offset of the member inside the archive, size)."""
        e = self.find(path)
        return e.abs_off, e.size

    # -- writing ---------------------------------------------------------
    def replace_in_place(self, path, new_bytes):
        """Same-size replace of one member.  Returns the new archive bytes."""
        e = self.find(path)
        if len(new_bytes) != e.size:
            raise RarcError("%s: replacement is %d bytes, member is %d (in-place needs equal)"
                            % (path, len(new_bytes), e.size))
        self.raw = self.raw[:e.abs_off] + bytes(new_bytes) + self.raw[e.abs_off + e.size:]
        return self.raw

    def to_bytes(self):
        """Rebuild the whole archive from the parsed structure (not from self.raw slices
        of the tables).  Used by the round-trip test: output must equal the input."""
        out = bytearray()
        out += b"RARC" + struct.pack(">7I", 0, 0x20, 0, 0, self.mram_len, self.aram_len,
                                     self.dvd_len)
        out += b"\0" * 0x20  # info block, filled below
        node_off = len(out) - 0x20
        for n in self.nodes:
            out += n.tag + struct.pack(">IHHI", n.name_off, name_hash(n.name), n.count, n.first)
        out += b"\0" * (-len(out) % 0x20)
        entry_off = len(out) - 0x20
        for e in self.entries:
            out += struct.pack(">HHIIII", e.id, name_hash(e.name),
                               (e.flags << 24) | e.name_off, e.data_off, e.size, e.tail)
        out += b"\0" * (-len(out) % 0x20)
        strtab_off = len(out) - 0x20
        strtab = self._build_strtab()
        out += strtab
        out += b"\0" * (-len(out) % 0x20)
        strtab_len = len(out) - 0x20 - strtab_off
        data_off = len(out) - 0x20
        files = sorted(self.files(), key=lambda e: e.data_off)
        pos = 0
        for e in files:
            if e.data_off < pos:
                raise RarcError("overlapping members")
            out += b"\0" * (e.data_off - pos)
            out += self.raw[e.abs_off:e.abs_off + e.size]
            pos = e.data_off + e.size
        out += b"\0" * (-len(out) % 0x20)
        data_len = len(out) - 0x20 - data_off
        struct.pack_into(">I", out, 4, len(out))
        struct.pack_into(">II", out, 0xC, data_off, data_len)
        struct.pack_into(">6IHB", out, 0x20, len(self.nodes), node_off, len(self.entries),
                         entry_off, strtab_len, strtab_off, self.next_id, self.sync_ids)
        out[0x3B:0x40] = self.info_pad
        return bytes(out)

    def _build_strtab(self):
        """Lay names out at their recorded offsets (checks they do not collide)."""
        items = {}
        for n in self.nodes:
            items[n.name_off] = n.name
        for e in self.entries:
            if items.get(e.name_off, e.name) != e.name:
                raise RarcError("string table collision")
            items[e.name_off] = e.name
        end = max(off + len(nm) + 1 for off, nm in items.items())
        tab = bytearray(end)
        for off, nm in items.items():
            tab[off:off + len(nm)] = nm.encode("ascii")
        return bytes(tab)


def load(path):
    with open(path, "rb") as f:
        return Rarc(f.read())


def find_embedded(blob):
    """Yield (offset, Rarc) for every RARC archive found inside a blob (e.g. main.dol)."""
    pos = 0
    while True:
        pos = blob.find(b"RARC", pos)
        if pos < 0:
            return
        try:
            size, hdr = struct.unpack_from(">II", blob, pos + 4)
            if hdr == 0x20 and 0x40 <= size <= len(blob) - pos:
                yield pos, Rarc(blob, pos)
        except (RarcError, struct.error, ValueError, IndexError):
            pass
        pos += 4


def main(argv):
    if len(argv) < 3:
        print(__doc__)
        return 1
    arc = load(argv[2])
    if argv[1] == "list":
        print("root:", arc.root_name)
        for e in arc.files():
            print("%8d  0x%06X  %s" % (e.size, e.abs_off, e.path))
    elif argv[1] == "extract":
        for e in arc.files():
            dst = os.path.join(argv[3], arc.root_name, *e.path.split("/"))
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            with open(dst, "wb") as w:
                w.write(arc.raw[e.abs_off:e.abs_off + e.size])
        print("extracted %d files" % len(arc.files()))
    else:
        print(__doc__)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
