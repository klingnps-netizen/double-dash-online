"""Original artwork for the "Online Race" patch, drawn with Pillow.

Nothing here is copied from the game or from any font: every letter is a polygon
written out by hand below.  The shapes are our own chunky block capitals, made to sit
comfortably next to the game's menu labels: white fill, thick rounded black outline,
slightly uneven letters, the same cap height and baseline as the neighbouring labels.

    label(text, width, height, ...)  -> RGBA array for an IA4 menu label
    badge_tiles(...)                 -> RGBA array for the centre of the lobby badge
"""
import math

import numpy as np
from PIL import Image, ImageDraw

# ---------------------------------------------------------------------------
# Block capitals.  Units: cap height = 100, y grows downwards, x starts at 0.
# Each glyph: advance width, list of filled polygons, list of holes (cut out).
# ---------------------------------------------------------------------------
GLYPHS = {
    "O": (92, [[(24, 0), (70, 0), (92, 22), (92, 78), (68, 100), (22, 100), (0, 78), (0, 24)]],
          [[(36, 34), (57, 32), (59, 66), (35, 68)]]),
    "N": (88, [[(0, 0), (30, 0), (58, 46), (58, 0), (88, 0), (88, 100), (58, 100), (30, 54),
                (30, 100), (0, 100)]], []),
    "L": (72, [[(0, 0), (37, 0), (37, 65), (72, 65), (72, 100), (0, 100)]], []),
    "I": (38, [[(0, 0), (38, 0), (38, 100), (0, 100)]], []),
    "E": (74, [[(0, 0), (74, 0), (74, 29), (36, 29), (36, 39), (64, 39), (64, 61), (36, 61),
                (36, 71), (74, 71), (74, 100), (0, 100)]], []),
    "R": (88, [[(0, 0), (60, 0), (82, 18), (82, 46), (70, 58), (90, 100), (54, 100), (42, 70),
                (36, 70), (36, 100), (0, 100)]],
          [[(35, 27), (50, 27), (54, 34), (50, 42), (35, 42)]]),
    "A": (94, [[(30, 0), (64, 0), (94, 100), (61, 100), (57, 85), (37, 85), (33, 100),
                (0, 100)]],
          [[(47, 36), (56, 63), (38, 63)]]),
    "C": (84, [[(24, 0), (66, 0), (84, 16), (84, 41), (52, 41), (48, 34), (40, 34), (35, 40),
                (35, 60), (40, 66), (48, 66), (52, 59), (84, 59), (84, 84), (66, 100),
                (24, 100), (0, 78), (0, 22)]], []),
    "Q": (92, [[(24, 0), (70, 0), (92, 22), (92, 76), (86, 84), (97, 97), (82, 108), (69, 97),
                (66, 100), (22, 100), (0, 78), (0, 24)]],
          [[(36, 34), (57, 32), (59, 66), (35, 68)]]),
    "U": (88, [[(0, 0), (35, 0), (35, 60), (44, 67), (53, 60), (53, 0), (88, 0), (88, 78),
                (68, 100), (20, 100), (0, 78)]], []),
    "T": (82, [[(0, 0), (82, 0), (82, 34), (59, 34), (59, 100), (23, 100), (23, 34), (0, 34)]],
          []),
    "M": (112, [[(0, 0), (33, 0), (56, 38), (79, 0), (112, 0), (112, 100), (81, 100), (81, 54),
                 (63, 84), (49, 84), (31, 54), (31, 100), (0, 100)]], []),
    "D": (86, [[(0, 0), (56, 0), (86, 24), (86, 76), (56, 100), (0, 100)]],
          [[(35, 35), (47, 35), (53, 41), (53, 59), (47, 65), (35, 65)]]),
}
SPACE = 46


def _wobble(index, ch):
    """A small fixed tilt, lift and stretch per letter position so the row looks
    hand-cut instead of typeset.  Deterministic: same text, same picture."""
    k = (index * 7 + ord(ch) * 3) % 11
    tilt = (-3.5, 2.5, -1.5, 3.0, 0.0, -3.0, 3.5, -2.0, 1.5, -3.0, 2.0)[k]      # degrees
    lift = (0.0, -2.0, 1.5, -1.0, 2.0, 0.0, -1.5, 2.0, -1.0, 1.0, -2.0)[(k * 5) % 11]
    grow = (1.00, 1.03, 0.98, 1.02, 1.00, 1.03, 0.97, 1.02, 1.03, 0.99, 1.02)[(k * 3) % 11]
    return tilt, lift, grow


def _place(poly, adv, tilt, lift, grow, x0, scale, top):
    """Glyph units -> supersampled pixel coordinates."""
    cx, cy = adv / 2.0, 50.0
    c, s = math.cos(math.radians(tilt)), math.sin(math.radians(tilt))
    out = []
    for (x, y) in poly:
        dx, dy = (x - cx) * grow, (y - cy) * grow
        rx, ry = dx * c - dy * s, dx * s + dy * c
        out.append(((x0 + cx + rx) * scale, top + (cy + ry + lift) * scale))
    return out


def text_width(text, gap):
    w = 0.0
    for i, ch in enumerate(text):
        if ch == " ":
            w += SPACE
        else:
            w += GLYPHS[ch][0]
            if i + 1 < len(text) and text[i + 1] != " ":
                w += gap
    return w


def label(text, width, height, cap_top, cap_height, outline=5.0, gap=17.0, ss=6,
          centre_x=None):
    """Render `text` as a white block-capital label with a black outline.

    width, height   size of the texture in pixels
    cap_top         y of the top of the capitals (pixels)
    cap_height      height of the capitals (pixels)
    outline         outline thickness (pixels)
    gap             space between letters in glyph units
    Returns an RGBA uint8 array: RGB = intensity (white letters, black outline),
    A = coverage of letters plus outline.  Ready for the IA4 encoder.
    """
    W, H = width * ss, height * ss
    scale = cap_height * ss / 100.0            # glyph unit -> supersampled pixel
    total = text_width(text, gap)
    if centre_x is None:
        centre_x = width / 2.0
    x = (centre_x * ss) / scale - total / 2.0  # in glyph units
    fill = Image.new("L", (W, H), 0)
    edge = Image.new("L", (W, H), 0)
    df, de = ImageDraw.Draw(fill), ImageDraw.Draw(edge)
    r = outline * ss
    top = cap_top * ss
    for i, ch in enumerate(text):
        if ch == " ":
            x += SPACE
            continue
        adv, polys, holes = GLYPHS[ch]
        tilt, lift, grow = _wobble(i, ch)
        for poly in polys:
            pts = _place(poly, adv, tilt, lift, grow, x, scale, top)
            df.polygon(pts, fill=255)
            de.polygon(pts, fill=255)
            # round outline: thick lines along every edge plus a disc on every corner
            closed = pts + [pts[0]]
            de.line(closed, fill=255, width=int(round(2 * r)))
            for (px, py) in pts:
                de.ellipse((px - r, py - r, px + r, py + r), fill=255)
        for hole in holes:
            pts = _place(hole, adv, tilt, lift, grow, x, scale, top)
            df.polygon(pts, fill=0)
        x += adv + gap
    fill = fill.resize((width, height), Image.BOX)
    edge = edge.resize((width, height), Image.BOX)
    i8 = np.asarray(fill, dtype=np.uint8)
    a8 = np.maximum(np.asarray(edge, dtype=np.uint8), i8)
    out = np.zeros((height, width, 4), dtype=np.uint8)
    out[..., 0] = out[..., 1] = out[..., 2] = i8
    out[..., 3] = a8
    return snap_ia4(out)


def snap_ia4(rgba):
    """Round intensity and alpha to the 16 levels IA4 can store, so that what we
    preview is exactly what the game will get."""
    out = rgba.copy()
    for k in (0, 3):
        q = (rgba[..., k].astype(np.uint16) * 15 + 127) // 255
        out[..., k] = (q * 17).astype(np.uint8)
    out[..., 1] = out[..., 0]
    out[..., 2] = out[..., 0]
    return out


# ---------------------------------------------------------------------------
# Small pixel capitals for the lobby badge (9 rows tall, drawn 1:1).
# ---------------------------------------------------------------------------
SMALL = {
    "O": [".#####.", "##...##", "##...##", "##...##", "##...##", "##...##", "##...##",
          "##...##", ".#####."],
    "N": ["##...##", "###..##", "###..##", "####.##", "##.#.##", "##.####", "##..###",
          "##..###", "##...##"],
    "L": ["##....", "##....", "##....", "##....", "##....", "##....", "##....", "######",
          "######"],
    "I": ["##", "##", "##", "##", "##", "##", "##", "##", "##"],
    "E": ["######", "######", "##....", "##....", "#####.", "##....", "##....", "######",
          "######"],
    "M": ["##.....##", "###...###", "###...###", "####.####", "##.###.##", "##.###.##",
          "##..#..##", "##..#..##", "##.....##"],
    "D": ["#####..", "##..##.", "##...##", "##...##", "##...##", "##...##", "##...##",
          "##..##.", "#####.."],
}


def _small_text(canvas, text, centre_x, top, gap=2, colour=(255, 255, 255, 255)):
    w = sum(len(SMALL[c][0]) for c in text) + gap * (len(text) - 1)
    x = int(round(centre_x - w / 2.0))
    for c in text:
        rows = SMALL[c]
        for dy, row in enumerate(rows):
            for dx, v in enumerate(row):
                if v == "#":
                    canvas[top + dy, x + dx] = colour
        x += len(rows[0]) + gap
    return w


def badge_centre(width=48, height=40, line1="ONLINE", line2="MODE"):
    """The middle strip of the lobby badge, redrawn from scratch: a black plate with a
    white rule top and bottom, a blue divider, and two lines of small capitals.
    Colours are the plain flat values the plate uses (white, near-black, black, blue)."""
    img = np.zeros((height, width, 4), dtype=np.uint8)
    img[..., 3] = 255
    img[0, :] = (0, 0, 0, 0)                    # clear edge row
    img[1, :] = (255, 255, 255, 255)            # top rule
    img[2:4, :] = (49, 48, 49, 255)             # soft shadow under the rule
    img[19, :] = (41, 97, 239, 255)             # divider
    img[20, :] = (33, 101, 255, 255)
    img[21, :] = (11, 33, 85, 255)              # divider shadow
    img[height - 2, :] = (255, 255, 255, 255)   # bottom rule
    img[height - 1, :] = (0, 0, 0, 0)
    _small_text(img, line1, width / 2.0, 7)
    _small_text(img, line2, width / 2.0, 24, gap=3)
    return img


def title_label():
    """ "ONLINE RACE" for the title menu row (352x40, IA4).  Cap height and baseline
    measured from the neighbouring rows: white letters span y 6..33."""
    return label("ONLINE RACE", 352, 40, cap_top=7.2, cap_height=26.2)


def quit_label():
    """ "QUIT ONLINE" for the lobby's quit row (352x40, IA4).  The lobby's own rows are
    a little taller than the title rows (white letters span y 5..35)."""
    return label("QUIT ONLINE", 352, 40, cap_top=5.6, cap_height=27.6, centre_x=175.5)


def composite(rgba, bg=(40, 60, 110), scale=1):
    """Flatten onto a background colour for previews."""
    im = Image.fromarray(rgba, "RGBA")
    back = Image.new("RGB", im.size, bg)
    back.paste(im, (0, 0), im)
    if scale != 1:
        back = back.resize((im.width * scale, im.height * scale), Image.NEAREST)
    return back
