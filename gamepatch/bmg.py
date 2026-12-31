"""BMG message file reader / writer (the `MESGbmg1` variant inside main.dol).

Written from the format facts in research/mod-toolchain.md and from reading the
owner's own files.  No code copied from other projects.

Layout (big endian):

  0x00 'MESGbmg1', u32 file_size, u32 section_count, u8 encoding (3 here), 15 pad
  0x20 'INF1', u32 section_size, u16 count, u16 entry_size (8), u16 group_id,
       u8 default_colour, u8 pad, then `count` entries:
           u32 offset of the text inside the DAT1 pool, then (entry_size-4) attribute bytes
       padded with zeros to a multiple of 0x20
  ...  'DAT1', u32 section_size, then the text pool.  Pool offset 0 holds a single NUL
       (the empty message).  Each message ends with a NUL.
       Control code: 0x1A, length byte L (counts the 0x1A and itself), then L-2 bytes.
       A control code may contain NUL bytes, so the end of a message can only be found
       by walking the control codes.

usage:
  python bmg.py dump <file.bmg>
"""
import struct
import sys

ESC = 0x1A


class BmgError(Exception):
    pass


def message_end(pool, start):
    """Index of the terminating NUL of the message that starts at `start`."""
    p = start
    while True:
        if p >= len(pool):
            raise BmgError("message runs off the end of the pool")
        c = pool[p]
        if c == 0:
            return p
        if c == ESC:
            if p + 1 >= len(pool) or pool[p + 1] < 2:
                raise BmgError("bad control code at pool offset %d" % p)
            p += pool[p + 1]
        else:
            p += 1


def tokens(msg):
    """Split message bytes into [('text', bytes) | ('code', bytes)] in order."""
    out = []
    p = 0
    run = bytearray()
    while p < len(msg):
        if msg[p] == ESC:
            if run:
                out.append(("text", bytes(run)))
                run = bytearray()
            ln = msg[p + 1]
            if ln < 2 or p + ln > len(msg):
                raise BmgError("bad control code in message")
            out.append(("code", bytes(msg[p:p + ln])))
            p += ln
        else:
            if msg[p] == 0:
                raise BmgError("NUL inside message text")
            run.append(msg[p])
            p += 1
    if run:
        out.append(("text", bytes(run)))
    return out


def control_codes(msg):
    return [b for kind, b in tokens(msg) if kind == "code"]


def plain_text(msg):
    """Readable form: control codes shown as <hex>."""
    parts = []
    for kind, b in tokens(msg):
        parts.append(b.decode("ascii", "replace") if kind == "text" else "<%s>" % b.hex())
    return "".join(parts)


class Bmg(object):
    def __init__(self, raw):
        raw = bytes(raw)
        if raw[:8] != b"MESGbmg1":
            raise BmgError("not a MESGbmg1 file")
        self.file_size, self.section_count = struct.unpack_from(">II", raw, 8)
        self.encoding = raw[0x10]
        self.header_pad = raw[0x11:0x20]
        if self.file_size != len(raw):
            raise BmgError("size field %d, file is %d bytes" % (self.file_size, len(raw)))
        pos = 0x20
        inf = dat = None
        for _ in range(self.section_count):
            tag = raw[pos:pos + 4]
            size = struct.unpack_from(">I", raw, pos + 4)[0]
            if tag == b"INF1":
                inf = (pos, size)
            elif tag == b"DAT1":
                dat = (pos, size)
            else:
                raise BmgError("unexpected section %r" % tag)
            pos += size
        if inf is None or dat is None or inf[0] != 0x20 or dat[0] != 0x20 + inf[1]:
            raise BmgError("expected INF1 then DAT1")
        if pos != len(raw):
            raise BmgError("sections do not fill the file")
        ip = inf[0]
        (count, self.entry_size, self.group_id, self.default_colour,
         self.inf_pad) = struct.unpack_from(">HHHBB", raw, ip + 8)
        if self.entry_size < 4:
            raise BmgError("entry size %d" % self.entry_size)
        pool = raw[dat[0] + 8:dat[0] + dat[1]]
        self.pool_capacity = len(pool)          # bytes available for text in this file size
        self.offsets = []                       # original pool offsets (information only)
        self.attrs = []
        self.messages = []                      # bytes, without the terminating NUL
        for i in range(count):
            eo = ip + 0x10 + i * self.entry_size
            off = struct.unpack_from(">I", raw, eo)[0]
            self.offsets.append(off)
            self.attrs.append(raw[eo + 4:eo + self.entry_size])
            self.messages.append(pool[off:message_end(pool, off)])

    # ---------------------------------------------------------------- writing
    def _pool(self):
        """Pool rule seen in every stock file: one NUL at offset 0, then every message
        in index order, each followed by a NUL.  Nothing is shared, and an empty
        message still gets its own NUL."""
        pool = bytearray(b"\0")
        offs = []
        for m in self.messages:
            tokens(m)                           # validates control codes
            offs.append(len(pool))
            pool += m + b"\0"
        return bytes(pool), offs

    def used_pool_bytes(self):
        return len(self._pool()[0])

    def to_bytes(self, fixed_size=None):
        """Serialise.  With fixed_size, the file is zero-padded to exactly that many
        bytes and an error is raised if the text does not fit."""
        pool, offs = self._pool()
        inf = bytearray(b"INF1" + struct.pack(">IHHHBB", 0, len(self.messages),
                                              self.entry_size, self.group_id,
                                              self.default_colour, self.inf_pad))
        for off, attr in zip(offs, self.attrs):
            inf += struct.pack(">I", off) + attr
        inf += b"\0" * (-len(inf) % 0x20)
        struct.pack_into(">I", inf, 4, len(inf))
        dat = bytearray(b"DAT1" + b"\0\0\0\0" + pool)
        total = 0x20 + len(inf) + len(dat)
        if fixed_size is None:
            fixed_size = total + (-total % 0x20)
        if total > fixed_size:
            raise BmgError("text needs %d bytes, the file may only be %d (over by %d)"
                           % (total, fixed_size, total - fixed_size))
        dat += b"\0" * (fixed_size - total)
        struct.pack_into(">I", dat, 4, len(dat))
        head = b"MESGbmg1" + struct.pack(">II", fixed_size, 2) + bytes([self.encoding]) + \
            self.header_pad
        return head + bytes(inf) + bytes(dat)


def main(argv):
    if len(argv) != 3 or argv[1] != "dump":
        print(__doc__)
        return 1
    b = Bmg(open(argv[2], "rb").read())
    print("group %d, %d messages, pool %d of %d bytes used"
          % (b.group_id, len(b.messages), b.used_pool_bytes(), b.pool_capacity))
    for i, m in enumerate(b.messages):
        print("%2d  %r" % (i, plain_text(m)))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
