"""Yaz0 decompress / compress.

One file on the owner's disc uses it (files/AudioRes/Seqs/JaiSeqs.arc); nothing the
V1 patch touches does.  Written from the public description of the format:

  'Yaz0', u32 decompressed size, 8 zero bytes, then groups:
     one flag byte, read from the top bit down; for each bit
        1 -> one literal byte
        0 -> a back-reference: two bytes NR RR  (N = length-2, RRR = distance-1), or,
             when N is 0, three bytes 0R RR LL  (length = LL + 0x12)

compress() uses the well-known search the original tool is understood to use: longest
match (at most 0x111 bytes) in a 0x1000-byte window, earliest position on ties, and
one byte of look-ahead (take a literal now if the match starting at the next byte is at
least 2 longer).  On the one Yaz0 file of this disc it reproduces the stock bytes.

usage:
  python yaz0.py d <in> <out>
  python yaz0.py c <in> <out>
"""
import struct
import sys

WINDOW = 0x1000
MAX_LEN = 0x111


class Yaz0Error(Exception):
    pass


def is_yaz0(data):
    return bytes(data[:4]) == b"Yaz0"


def decompress(data):
    data = bytes(data)
    if data[:4] != b"Yaz0":
        raise Yaz0Error("not a Yaz0 file")
    size = struct.unpack_from(">I", data, 4)[0]
    out = bytearray()
    p = 0x10
    try:
        while len(out) < size:
            flags = data[p]
            p += 1
            for bit in range(7, -1, -1):
                if len(out) >= size:
                    break
                if flags >> bit & 1:
                    out.append(data[p])
                    p += 1
                else:
                    b0, b1 = data[p], data[p + 1]
                    p += 2
                    dist = ((b0 & 0x0F) << 8 | b1) + 1
                    n = b0 >> 4
                    if n == 0:
                        n = data[p] + 0x12
                        p += 1
                    else:
                        n += 2
                    start = len(out) - dist
                    if start < 0:
                        raise Yaz0Error("back-reference before the start of the data")
                    for k in range(n):
                        out.append(out[start + k])
    except IndexError:
        raise Yaz0Error("compressed data is cut short")
    return bytes(out[:size]), p


def _longest(src, pos):
    """(length, position) of the longest match for src[pos:] that starts in the window
    before pos.  Earliest position wins a tie.  Length 1 means no usable match."""
    size = len(src)
    start = max(0, pos - WINDOW)
    best_len, best_pos = 1, 0
    want = 3
    i = start
    limit = min(size - pos, MAX_LEN)        # the search itself stops at the longest
    while want <= limit:                    # length the format can store
        i = src.find(src[pos:pos + want], i, pos + want - 1)
        if i < 0:
            break
        j = want
        while j < limit and src[i + j] == src[pos + j]:
            j += 1
        best_len, best_pos = j, i
        want = j + 1
        i += 1
    return best_len, best_pos


def compress(src):
    src = bytes(src)
    size = len(src)
    out = bytearray(b"Yaz0" + struct.pack(">I", size) + b"\0" * 8)
    pos = 0
    held = None                 # match found by look-ahead for the next position
    flag_at = None
    bits = 0
    while pos < size:
        if bits == 0:
            flag_at = len(out)
            out.append(0)
        if held is not None:
            n, mpos = held
            held = None
        else:
            n, mpos = _longest(src, pos)
            if n >= 3:
                n1, mpos1 = _longest(src, pos + 1)
                if n1 >= n + 2:
                    n = 1
                    held = (n1, mpos1)
        if n < 3:
            out[flag_at] |= 0x80 >> bits
            out.append(src[pos])
            pos += 1
        else:
            dist = pos - mpos - 1
            if n >= 0x12:
                out += bytes((dist >> 8, dist & 0xFF, n - 0x12))
            else:
                out += bytes(((n - 2) << 4 | dist >> 8, dist & 0xFF))
            pos += n
        bits = (bits + 1) & 7
    return bytes(out)


def main(argv):
    if len(argv) != 4 or argv[1] not in ("d", "c"):
        print(__doc__)
        return 1
    data = open(argv[2], "rb").read()
    res = decompress(data)[0] if argv[1] == "d" else compress(data)
    open(argv[3], "wb").write(res)
    print("%d -> %d bytes" % (len(data), len(res)))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
