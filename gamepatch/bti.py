"""BTI texture decode / encode for the formats used by the title and LAN screens.

Formats handled: I4, I8, IA4, IA8, RGB565, RGB5A3, CMPR (single image, no mipmaps,
no palette).  Written from the GX texture format facts in research/mod-toolchain.md
and checked against the owner's own disc files; no code copied from other projects.

A BTI file is a 0x20-byte header followed by pixel data in GX tiles:

  +0x00 u8  format (0 I4, 1 I8, 2 IA4, 3 IA8, 4 RGB565, 5 RGB5A3, 0xE CMPR)
  +0x01 u8  alpha setting
  +0x02 u16 width      +0x04 u16 height
  +0x06 u8  wrap S     +0x07 u8  wrap T
  +0x08 .. +0x1B  palette / filter / mipmap fields (kept as they are)
  +0x18 u8  image count (1 = no mipmaps)
  +0x1C u32 offset of pixel data from the start of the header (0x20)

Decoded images are numpy uint8 arrays of shape (h, w, 4), RGBA.

usage:
  python bti.py decode <in.bti> <out.png>
  python bti.py info   <in.bti>
"""
import struct
import sys

import numpy as np

FMT_I4, FMT_I8, FMT_IA4, FMT_IA8, FMT_RGB565, FMT_RGB5A3, FMT_RGBA8, FMT_CMPR = 0, 1, 2, 3, 4, 5, 6, 14
NAMES = {0: "I4", 1: "I8", 2: "IA4", 3: "IA8", 4: "RGB565", 5: "RGB5A3", 6: "RGBA8",
         8: "C4", 9: "C8", 10: "C14X2", 14: "CMPR"}
# (tile width, tile height, bits per pixel)
TILES = {FMT_I4: (8, 8, 4), FMT_I8: (8, 4, 8), FMT_IA4: (8, 4, 8), FMT_IA8: (4, 4, 16),
         FMT_RGB565: (4, 4, 16), FMT_RGB5A3: (4, 4, 16), FMT_CMPR: (8, 8, 4)}


class BtiError(Exception):
    pass


class Header(object):
    def __init__(self, raw):
        if len(raw) < 0x20:
            raise BtiError("file shorter than a BTI header")
        self.raw = bytes(raw[:0x20])
        self.format, self.alpha, self.width, self.height = struct.unpack_from(">BBHH", raw, 0)
        self.image_count = raw[0x18]
        self.data_off = struct.unpack_from(">I", raw, 0x1C)[0]

    @property
    def format_name(self):
        return NAMES.get(self.format, "?%d" % self.format)

    def data_size(self):
        if self.format not in TILES:
            raise BtiError("format %s is not handled" % self.format_name)
        tw, th, bpp = TILES[self.format]
        pw = -(-self.width // tw) * tw
        ph = -(-self.height // th) * th
        return pw * ph * bpp // 8


def _padded(w, h, fmt):
    tw, th, _ = TILES[fmt]
    return -(-w // tw) * tw, -(-h // th) * th


def _untile(a, pw, ph, tw, th):
    """a: (n_tiles, th, tw, ...) in file order -> (ph, pw, ...)."""
    rest = a.shape[3:]
    a = a.reshape((ph // th, pw // tw, th, tw) + rest)
    a = a.swapaxes(1, 2)
    return a.reshape((ph, pw) + rest)


def _tile(img, tw, th):
    """(ph, pw, ...) -> (n_tiles, th, tw, ...) in file order."""
    ph, pw = img.shape[:2]
    rest = img.shape[2:]
    a = img.reshape((ph // th, th, pw // tw, tw) + rest)
    a = a.swapaxes(1, 2)
    return a.reshape((-1, th, tw) + rest)


def _exp(v, bits):
    """Expand an n-bit channel to 8 bits by bit replication."""
    v = v.astype(np.uint16)
    if bits == 3:
        return ((v << 5) | (v << 2) | (v >> 1)).astype(np.uint8)
    if bits == 4:
        return ((v << 4) | v).astype(np.uint8)
    if bits == 5:
        return ((v << 3) | (v >> 2)).astype(np.uint8)
    if bits == 6:
        return ((v << 2) | (v >> 4)).astype(np.uint8)
    raise ValueError(bits)


def _quant(v, bits):
    """Nearest n-bit value for an 8-bit channel (inverse of _exp on exact values)."""
    top = (1 << bits) - 1
    return ((v.astype(np.uint32) * top + 127) // 255).astype(np.uint16)


def _rgb565_to_rgb(c):
    return np.stack([_exp((c >> 11) & 31, 5), _exp((c >> 5) & 63, 6), _exp(c & 31, 5)], axis=-1)


# ---------------------------------------------------------------- decode
def decode_pixels(fmt, w, h, data):
    """Returns the padded RGBA image (ph, pw, 4)."""
    tw, th, bpp = TILES[fmt]
    pw, ph = _padded(w, h, fmt)
    need = pw * ph * bpp // 8
    if len(data) < need:
        raise BtiError("pixel data is %d bytes, need %d" % (len(data), need))
    buf = np.frombuffer(bytes(data[:need]), dtype=np.uint8)
    out = np.zeros((ph, pw, 4), dtype=np.uint8)
    if fmt == FMT_I4:
        nib = np.stack([buf >> 4, buf & 15], axis=-1).reshape(-1, th, tw)
        i = _exp(_untile(nib, pw, ph, tw, th), 4)
        out[..., 0] = out[..., 1] = out[..., 2] = i
        out[..., 3] = i
    elif fmt == FMT_I8:
        i = _untile(buf.reshape(-1, th, tw), pw, ph, tw, th)
        out[..., 0] = out[..., 1] = out[..., 2] = i
        out[..., 3] = i
    elif fmt == FMT_IA4:
        b = _untile(buf.reshape(-1, th, tw), pw, ph, tw, th)
        i = _exp(b & 15, 4)
        out[..., 0] = out[..., 1] = out[..., 2] = i
        out[..., 3] = _exp(b >> 4, 4)
    elif fmt == FMT_IA8:
        b = _untile(buf.reshape(-1, th, tw, 2), pw, ph, tw, th)
        out[..., 0] = out[..., 1] = out[..., 2] = b[..., 1]
        out[..., 3] = b[..., 0]
    elif fmt == FMT_RGB565:
        c = buf.reshape(-1, 2).astype(np.uint16)
        c = (c[:, 0] << 8) | c[:, 1]
        c = _untile(c.reshape(-1, th, tw), pw, ph, tw, th)
        out[..., :3] = _rgb565_to_rgb(c)
        out[..., 3] = 255
    elif fmt == FMT_RGB5A3:
        c = buf.reshape(-1, 2).astype(np.uint16)
        c = (c[:, 0] << 8) | c[:, 1]
        c = _untile(c.reshape(-1, th, tw), pw, ph, tw, th)
        opaque = (c & 0x8000) != 0
        r5, g5, b5 = _exp((c >> 10) & 31, 5), _exp((c >> 5) & 31, 5), _exp(c & 31, 5)
        r4, g4, b4 = _exp((c >> 8) & 15, 4), _exp((c >> 4) & 15, 4), _exp(c & 15, 4)
        a3 = _exp((c >> 12) & 7, 3)
        out[..., 0] = np.where(opaque, r5, r4)
        out[..., 1] = np.where(opaque, g5, g4)
        out[..., 2] = np.where(opaque, b5, b4)
        out[..., 3] = np.where(opaque, 255, a3)
    elif fmt == FMT_CMPR:
        blocks = buf.reshape(-1, 8)                       # one DXT1 block each
        px = _cmpr_decode_blocks(blocks)                  # (n, 4, 4, 4)
        # four sub-blocks per 8x8 tile, order: top-left, top-right, bottom-left, bottom-right
        t = px.reshape(-1, 2, 2, 4, 4, 4).swapaxes(2, 3).reshape(-1, 8, 8, 4)
        out = _untile(t, pw, ph, 8, 8).copy()
    else:
        raise BtiError("format %d is not handled" % fmt)
    return out


def _cmpr_palette(c0, c1):
    """c0, c1: uint16 arrays (n,).  Returns (n, 4, 4) RGBA palette."""
    p0 = _rgb565_to_rgb(c0).astype(np.uint16)
    p1 = _rgb565_to_rgb(c1).astype(np.uint16)
    gt = (c0 > c1)[:, None]
    p2 = np.where(gt, (2 * p0 + p1) // 3, (p0 + p1) // 2)
    p3 = np.where(gt, (p0 + 2 * p1) // 3, (p0 + p1) // 2)
    pal = np.zeros((len(c0), 4, 4), dtype=np.uint8)
    pal[:, 0, :3], pal[:, 1, :3], pal[:, 2, :3], pal[:, 3, :3] = p0, p1, p2, p3
    pal[:, :, 3] = 255
    pal[:, 3, 3] = np.where(c0 > c1, 255, 0)
    return pal


def _cmpr_decode_blocks(blocks):
    b = blocks.astype(np.uint16)
    c0 = (b[:, 0] << 8) | b[:, 1]
    c1 = (b[:, 2] << 8) | b[:, 3]
    pal = _cmpr_palette(c0, c1)
    rows = blocks[:, 4:8]                                # one byte per row, 2 bits per pixel
    idx = np.stack([(rows >> 6) & 3, (rows >> 4) & 3, (rows >> 2) & 3, rows & 3], axis=-1)
    n = len(blocks)
    return pal[np.arange(n)[:, None, None], idx]         # (n, 4, 4, 4)


def decode(raw):
    """raw BTI bytes -> (Header, RGBA array cropped to width x height)."""
    h = Header(raw)
    if h.image_count not in (0, 1):
        raise BtiError("mipmapped textures are not handled (count %d)" % h.image_count)
    img = decode_pixels(h.format, h.width, h.height, raw[h.data_off:])
    return h, img[:h.height, :h.width].copy()


# ---------------------------------------------------------------- encode
def encode_pixels(fmt, rgba):
    """RGBA (h, w, 4) uint8 -> pixel data bytes.  Padding pixels are zero."""
    h, w = rgba.shape[:2]
    tw, th, _ = TILES[fmt]
    pw, ph = _padded(w, h, fmt)
    img = np.zeros((ph, pw, 4), dtype=np.uint8)
    img[:h, :w] = rgba
    r, g, b, a = (img[..., k] for k in range(4))
    if fmt == FMT_I4:
        n = _tile(_quant(r, 4), tw, th).reshape(-1, 2)
        return ((n[:, 0] << 4) | n[:, 1]).astype(np.uint8).tobytes()
    if fmt == FMT_I8:
        return _tile(r, tw, th).astype(np.uint8).tobytes()
    if fmt == FMT_IA4:
        v = (_quant(a, 4) << 4) | _quant(r, 4)
        return _tile(v, tw, th).astype(np.uint8).tobytes()
    if fmt == FMT_IA8:
        v = np.stack([a, r], axis=-1)
        return _tile(v, tw, th).astype(np.uint8).tobytes()
    if fmt == FMT_RGB565:
        c = (_quant(r, 5) << 11) | (_quant(g, 6) << 5) | _quant(b, 5)
        return _tile(c, tw, th).astype(">u2").tobytes()
    if fmt == FMT_RGB5A3:
        opaque = a == 255
        c5 = 0x8000 | (_quant(r, 5) << 10) | (_quant(g, 5) << 5) | _quant(b, 5)
        c4 = (_quant(a, 3) << 12) | (_quant(r, 4) << 8) | (_quant(g, 4) << 4) | _quant(b, 4)
        return _tile(np.where(opaque, c5, c4), tw, th).astype(">u2").tobytes()
    if fmt == FMT_CMPR:
        tiles = _tile(img, 8, 8)                                     # (n, 8, 8, 4)
        sub = tiles.reshape(-1, 2, 4, 2, 4, 4).swapaxes(2, 3).reshape(-1, 4, 4, 4)
        return _cmpr_encode_blocks(sub)
    raise BtiError("format %d is not handled" % fmt)


def _cmpr_encode_blocks(sub):
    """Simple exhaustive-over-block-colours DXT1 encoder.

    Candidate end points are the block's own distinct colours (rounded to RGB565) plus
    the block's min/max box corners; every ordered pair is tried in both DXT1 modes and
    the pair with the least squared error wins.  A block that came out of a DXT1 decoder
    therefore re-encodes to the same pixels.  Alpha < 128 means "transparent".
    """
    out = bytearray()
    for blk in sub:
        px = blk.reshape(16, 4).astype(np.int32)
        clear = px[:, 3] < 128
        solid = px[~clear, :3]
        if len(solid) == 0:
            out += b"\x00\x00\xff\xff" + b"\xff\xff\xff\xff"
            continue
        q = np.stack([_quant(solid[:, 0], 5), _quant(solid[:, 1], 6), _quant(solid[:, 2], 5)],
                     axis=-1).astype(np.int32)
        cands = set((int(x[0]) << 11) | (int(x[1]) << 5) | int(x[2]) for x in q)
        lo, hi = solid.min(axis=0), solid.max(axis=0)
        for c in (lo, hi):
            cq = (int(_quant(c[0:1], 5)[0]) << 11) | (int(_quant(c[1:2], 6)[0]) << 5) | \
                int(_quant(c[2:3], 5)[0])
            cands.add(cq)
        cands = sorted(cands)
        if len(cands) > 12:   # keep the search small on photographic blocks
            step = len(cands) / 12.0
            cands = sorted(set(cands[int(i * step)] for i in range(12)) | {cands[0], cands[-1]})
        best = None
        need_clear = bool(clear.any())
        for a0 in cands:
            for a1 in cands:
                if need_clear and a0 > a1:
                    continue            # 4-colour mode has no transparent entry
                pal = _cmpr_palette(np.array([a0], dtype=np.uint16),
                                    np.array([a1], dtype=np.uint16))[0].astype(np.int32)
                usable = pal[:, 3] == 255
                d = ((px[:, None, :3] - pal[None, :, :3]) ** 2).sum(axis=2)
                d[:, ~usable] = 1 << 30
                idx = d.argmin(axis=1)
                err = int(d[np.arange(16), idx][~clear].sum())
                if need_clear:
                    idx = np.where(clear, 3, idx)
                if best is None or err < best[0]:
                    best = (err, a0, a1, idx)
                    if err == 0:
                        break
            if best is not None and best[0] == 0:
                break
        _, a0, a1, idx = best
        rows = idx.reshape(4, 4)
        packed = bytes(int((r[0] << 6) | (r[1] << 4) | (r[2] << 2) | r[3]) for r in rows)
        out += struct.pack(">HH", a0, a1) + packed
    return bytes(out)


def encode_like(original_raw, rgba):
    """Build a BTI with the SAME header as `original_raw` (format, size, wrap, filters)
    and new pixels.  The result has exactly the same length as the original.

    Two formats have more than one encoding for the same pixel (RGB5A3: opaque pixels
    can be stored either way; CMPR: many blocks decode alike).  For those, every pixel
    or 4x4 block whose decoded value did not change keeps its original bytes, so an
    unchanged image re-encodes byte for byte and an edit touches only what it changes.
    """
    h = Header(original_raw)
    if rgba.shape[0] != h.height or rgba.shape[1] != h.width:
        raise BtiError("image is %dx%d, texture is %dx%d"
                       % (rgba.shape[1], rgba.shape[0], h.width, h.height))
    fmt = h.format
    size = h.data_size()
    old_px = bytes(original_raw[h.data_off:h.data_off + size])
    old_img = decode_pixels(fmt, h.width, h.height, old_px)
    new_img = old_img.copy()                       # padding pixels stay as they were
    new_img[:h.height, :h.width] = rgba
    if fmt == FMT_CMPR:
        px = bytearray(old_px)
        vis_old = np.where(old_img[..., 3:4] < 128, 0, old_img)
        vis_new = np.where(new_img[..., 3:4] < 128, 0, new_img)
        same = (vis_old == vis_new).all(axis=-1)                        # (ph, pw)
        same_blk = _tile(same, 8, 8).reshape(-1, 2, 4, 2, 4).swapaxes(2, 3) \
            .reshape(-1, 16).all(axis=1)
        sub = _tile(new_img, 8, 8).reshape(-1, 2, 4, 2, 4, 4).swapaxes(2, 3).reshape(-1, 4, 4, 4)
        changed = np.nonzero(~same_blk)[0]
        if len(changed):
            enc = _cmpr_encode_blocks(sub[changed])
            for k, bi in enumerate(changed):
                px[bi * 8:bi * 8 + 8] = enc[k * 8:k * 8 + 8]
        px = bytes(px)
    elif fmt == FMT_RGB5A3:
        new_words = np.frombuffer(encode_pixels(fmt, new_img), dtype=">u2")
        old_words = np.frombuffer(old_px, dtype=">u2")
        same = _tile((old_img == new_img).all(axis=-1), 4, 4).reshape(-1)
        px = np.where(same, old_words, new_words).astype(">u2").tobytes()
    else:
        px = encode_pixels(fmt, new_img)
    if len(px) != size:
        raise BtiError("encoded size %d differs from original %d" % (len(px), size))
    return bytes(original_raw[:h.data_off]) + px + bytes(original_raw[h.data_off + size:])


def pixel_range(raw):
    """(offset, length) of the pixel data inside a BTI file."""
    h = Header(raw)
    return h.data_off, h.data_size()


def to_png(raw, path):
    from PIL import Image
    _, img = decode(raw)
    Image.fromarray(img, "RGBA").save(path)


def main(argv):
    if len(argv) < 3:
        print(__doc__)
        return 1
    raw = open(argv[2], "rb").read()
    h = Header(raw)
    if argv[1] == "info":
        print("%s %dx%d alpha=%d images=%d data@0x%X size=%d"
              % (h.format_name, h.width, h.height, h.alpha, h.image_count, h.data_off, len(raw)))
    elif argv[1] == "decode":
        to_png(raw, argv[3])
    else:
        print(__doc__)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
