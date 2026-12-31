"""Tests for the game patch pipeline.

    python tests/test_gamepatch.py          plain runner, prints PASS/FAIL per test
    python -m pytest tests                  same tests under pytest

The tests read the owner's stock files in ../extracted (read only) and write only to a
temporary folder.  Nothing here starts Dolphin or touches the network.
"""
import hashlib
import io
import json
import os
import shutil
import struct
import sys
import tempfile
import zipfile

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, ROOT)

import apply_patch          # noqa: E402
import art                  # noqa: E402
import bmg                  # noqa: E402
import bti                  # noqa: E402
import build_patch          # noqa: E402
import messages             # noqa: E402
import rarc                 # noqa: E402
import yaz0                 # noqa: E402

STOCK = os.path.normpath(os.path.join(ROOT, "..", "extracted"))
SCENE = os.path.join(STOCK, "files", "SceneData", "English")
PATCHED_FILES = ["sys/main.dol", "files/SceneData/English/title.arc",
                 "files/SceneData/English/title2.arc", "files/SceneData/English/LANPlay.arc"]


def _read(rel):
    with open(os.path.join(STOCK, *rel.split("/")), "rb") as f:
        return f.read()


def _all_archives():
    """(label, bytes) for every RARC on the disc, inside main.dol, and nested ones."""
    out = []

    def nested(label, data):
        out.append((label, data))
        a = rarc.Rarc(data)
        for e in a.files():
            inner = a.raw[e.abs_off:e.abs_off + e.size]
            if inner[:4] == b"RARC":
                nested(label + "!" + e.path, inner)
            elif inner[:4] == b"Yaz0":
                dec = yaz0.decompress(inner)[0]
                if dec[:4] == b"RARC":
                    nested(label + "!" + e.path + "(yaz0)", dec)

    for base, _, names in os.walk(STOCK):
        for n in sorted(names):
            p = os.path.join(base, n)
            with open(p, "rb") as f:
                magic = f.read(4)
                f.seek(0)
                if magic == b"RARC":
                    nested(os.path.relpath(p, STOCK).replace("\\", "/"), f.read())
                elif magic == b"Yaz0":
                    dec = yaz0.decompress(f.read())[0]
                    if dec[:4] == b"RARC":
                        nested(os.path.relpath(p, STOCK).replace("\\", "/") + "(yaz0)", dec)
    dol = _read("sys/main.dol")
    for off, a in rarc.find_embedded(dol):
        if a.root_name == "system":
            nested("sys/main.dol@0x%X" % off, dol[off:off + a.file_size])
    return out


_ARCHIVES = []


def archives():
    if not _ARCHIVES:
        _ARCHIVES.extend(_all_archives())
    return _ARCHIVES


# ------------------------------------------------------------------ RARC
def test_rarc_round_trip_every_archive():
    arcs = archives()
    assert len(arcs) >= 80, "expected at least 80 archives, found %d" % len(arcs)
    bad = [label for label, data in arcs if rarc.Rarc(data).to_bytes() != data]
    assert not bad, "not byte-identical after unpack + repack: %s" % bad[:5]
    return "%d archives (disc, nested, and the one inside main.dol)" % len(arcs)


def test_rarc_name_hashes_match_stock():
    n = 0
    for label, data in archives():
        a = rarc.Rarc(data)
        for e in a.entries:
            assert rarc.name_hash(e.name) == e.hash, "%s: %s" % (label, e.name)
            n += 1
    return "%d entry names" % n


def test_rarc_in_place_replace():
    data = _read("files/SceneData/English/title.arc")
    a = rarc.Rarc(data)
    member = "timg/ttl_mozi_lanplay.bti"
    off, size = a.member_range(member)
    assert a.replace_in_place(member, a.read(member)) == data
    new = bytes((b ^ 0x5A) for b in a.read(member))
    out = rarc.Rarc(data).replace_in_place(member, new)
    assert len(out) == len(data)
    assert out[:off] == data[:off] and out[off + size:] == data[off + size:]
    assert out[off:off + size] == new
    assert rarc.Rarc(out).read(member) == new
    try:
        rarc.Rarc(data).replace_in_place(member, new + b"\0")
        raise AssertionError("a different-size replace must be refused")
    except rarc.RarcError:
        pass


# ------------------------------------------------------------------ Yaz0
def test_yaz0_round_trip_stock_file():
    data = _read("files/AudioRes/Seqs/JaiSeqs.arc")
    raw, used = yaz0.decompress(data)
    assert raw[:4] == b"RARC" and len(raw) == struct.unpack_from(">I", data, 4)[0]
    again = yaz0.compress(raw)
    assert again == data[:used], "recompressed stream differs from the disc"
    assert again + b"\0" * (-len(again) % 0x20) == data, "file padding differs"
    return "%d -> %d -> %d bytes, byte-identical" % (len(data), len(raw), len(data))


def test_yaz0_synthetic():
    rng = np.random.RandomState(7)
    samples = [b"", b"a", b"abc", b"a" * 5000, bytes(range(256)) * 20,
               rng.randint(0, 4, 6000).astype(np.uint8).tobytes(),
               rng.randint(0, 256, 3000).astype(np.uint8).tobytes()]
    for s in samples:
        assert yaz0.decompress(yaz0.compress(s))[0] == s


# ------------------------------------------------------------------ BTI
SCENE_ARCS = ["title.arc", "title2.arc", "lanentry.arc", "LANPlay.arc", "titleline.arc"]


def test_bti_round_trip_title_and_lan_textures():
    counts = {}
    for name in SCENE_ARCS:
        a = rarc.Rarc(_read("files/SceneData/English/" + name))
        for e in a.files():
            if not e.path.endswith(".bti"):
                continue
            raw = a.read(e.path)
            head, img = bti.decode(raw)
            assert img.shape == (head.height, head.width, 4)
            assert bti.encode_like(raw, img) == raw, "%s!%s (%s)" % (name, e.path,
                                                                    head.format_name)
            counts[head.format_name] = counts.get(head.format_name, 0) + 1
    assert set(counts) == {"I4", "I8", "IA4", "IA8", "RGB565", "RGB5A3", "CMPR"}, counts
    return ", ".join("%s x%d" % kv for kv in sorted(counts.items()))


def test_bti_plain_encoder_is_exact_for_lossless_formats():
    """Without help from the original bytes: decode then encode_pixels must give the
    stock pixel data for every format that has one encoding per pixel value."""
    n = 0
    for name in SCENE_ARCS:
        a = rarc.Rarc(_read("files/SceneData/English/" + name))
        for e in a.files():
            if not e.path.endswith(".bti"):
                continue
            raw = a.read(e.path)
            head = bti.Header(raw)
            if head.format in (bti.FMT_RGB5A3, bti.FMT_CMPR):
                continue
            off, size = bti.pixel_range(raw)
            padded = bti.decode_pixels(head.format, head.width, head.height, raw[off:])
            assert bti.encode_pixels(head.format, padded) == raw[off:off + size], e.path
            n += 1
    return "%d textures" % n


def test_bti_cmpr_fresh_encode_keeps_visible_pixels():
    """CMPR is lossy; our own encoder must at least reproduce, pixel for pixel, an image
    that came out of a CMPR decoder (small textures only, the encoder is slow)."""
    n = 0
    for name, member in (("lanentry.arc", "timg/button_b.bti"), ("LANPlay.arc", "timg/tagmark.bti"),
                         ("LANPlay.arc", "timg/lanmark.bti")):
        raw = rarc.Rarc(_read("files/SceneData/English/" + name)).read(member)
        head, img = bti.decode(raw)
        again = bti.decode_pixels(head.format, head.width, head.height,
                                  bti.encode_pixels(head.format, img))[:head.height, :head.width]
        vis = lambda p: p * (p[..., 3:4] >= 128)                    # noqa: E731
        assert np.array_equal(vis(img), vis(again)), member
        n += 1
    return "%d textures" % n


def test_bti_synthetic_pixels():
    rng = np.random.RandomState(3)
    img = np.zeros((40, 352, 4), dtype=np.uint8)
    img[..., 0] = img[..., 1] = img[..., 2] = rng.randint(0, 16, (40, 352)) * 17
    img[..., 3] = rng.randint(0, 16, (40, 352)) * 17
    px = bti.encode_pixels(bti.FMT_IA4, img)
    assert len(px) == 352 * 40
    assert np.array_equal(bti.decode_pixels(bti.FMT_IA4, 352, 40, px), img)
    # tile order: pixel (x=9, y=5) lives in tile 1 of tile-row 1 -> byte (44+1)*32 + 1*8 + 1
    one = np.zeros((40, 352, 4), dtype=np.uint8)
    one[5, 9] = (255, 255, 255, 0x33)
    px = bti.encode_pixels(bti.FMT_IA4, one)
    assert px[(44 + 1) * 32 + 8 + 1] == 0x3F and sum(1 for b in px if b) == 1
    # RGB5A3: opaque pixels use 5 bits a channel, others 3 bits alpha + 4 bits a channel
    img = np.zeros((8, 8, 4), dtype=np.uint8)
    img[0, 0] = (255, 0, 0, 255)
    img[0, 1] = (0, 255, 0, 0)
    img[4, 4] = (0x11 * 3, 0x11 * 9, 0x11 * 15, 0x24)
    px = bti.encode_pixels(bti.FMT_RGB5A3, img)
    assert px[0:4] == bytes.fromhex("fc0000f0") and len(px) == 128
    assert np.array_equal(bti.decode_pixels(bti.FMT_RGB5A3, 8, 8, px), img)
    # RGB565 and I4 hold every value they can store
    img = np.zeros((4, 4, 4), dtype=np.uint8)
    img[..., 3] = 255
    img[1, 2, :3] = (0xFF, 0x82, 0x08)
    px = bti.encode_pixels(bti.FMT_RGB565, img)
    assert px[2 * (1 * 4 + 2):2 * (1 * 4 + 2) + 2] == bytes.fromhex("fc01")
    assert np.array_equal(bti.decode_pixels(bti.FMT_RGB565, 4, 4, px), img)
    # sizes that are not a whole number of tiles are padded up
    assert len(bti.encode_pixels(bti.FMT_IA4, np.zeros((5, 9, 4), dtype=np.uint8))) == 16 * 8


# ------------------------------------------------------------------ BMG
def _system_archive():
    dol = _read("sys/main.dol")
    hits = [(o, a) for o, a in rarc.find_embedded(dol) if a.root_name == "system"]
    assert len(hits) == 1
    return hits[0]


def test_bmg_round_trip_every_message_file():
    _, a = _system_archive()
    names = [e.path for e in a.files() if e.path.endswith(".bmg")]
    assert len(names) == 10 and "message/english/lan.bmg" in names
    for n in names:
        raw = a.read(n)
        b = bmg.Bmg(raw)
        assert b.to_bytes() == raw, n
        assert b.to_bytes(fixed_size=len(raw)) == raw, n
    return "%d files" % len(names)


def test_bmg_lan_location_and_shape():
    off, a = _system_archive()
    moff, size = a.member_range("message/english/lan.bmg")
    assert off + moff == 0x2E9660 and size == 1664, (hex(off + moff), size)
    b = bmg.Bmg(a.read("message/english/lan.bmg"))
    assert len(b.messages) == 14 and b.group_id == 5 and b.encoding == 3
    # a control code holds NUL bytes; the reader must not stop at them
    assert bmg.control_codes(b.messages[9]) == [bytes.fromhex("1a07ff00010096"),
                                                bytes.fromhex("1a05010000")]
    assert len(bmg.control_codes(b.messages[13])) == 5


def test_bmg_too_long_is_refused():
    _, a = _system_archive()
    raw = a.read("message/english/lan.bmg")
    b = bmg.Bmg(raw)
    b.messages[0] = b"x" * 400
    try:
        b.to_bytes(fixed_size=len(raw))
        raise AssertionError("an over-long file must be refused")
    except bmg.BmgError:
        pass


def test_new_messages_keep_the_rules():
    _, a = _system_archive()
    stock_raw = a.read("message/english/lan.bmg")
    font = messages.FontWidths(a.read("font/kartfont.bfn"))
    new_raw, rows = messages.build_lan_bmg(stock_raw, font)
    assert len(new_raw) == len(stock_raw) == 1664
    old, new = bmg.Bmg(stock_raw), bmg.Bmg(new_raw)
    assert new.attrs == old.attrs and len(new.messages) == 14
    for i in range(14):
        assert bmg.control_codes(new.messages[i]) == bmg.control_codes(old.messages[i]), i
        assert b"LAN" not in new.messages[i]
        text = b"".join(t for k, t in bmg.tokens(new.messages[i]) if k == "text")
        assert all(c == 10 or 32 <= c <= 126 for c in text)
        assert rows[i]["new_lines"] <= rows[i]["old_lines"]
        assert rows[i]["widest_px"] <= rows[i]["stock_widest_px"]
    assert new.used_pool_bytes() <= new.pool_capacity
    return "pool %d of %d bytes" % (new.used_pool_bytes(), new.pool_capacity)


def test_new_messages_guard_rails():
    _, a = _system_archive()
    stock_raw = a.read("message/english/lan.bmg")
    font = messages.FontWidths(a.read("font/kartfont.bfn"))
    saved = dict(messages.NEW_TEXT)
    try:
        for bad in ("Looking for\nother players...\n\n{0}",            # a control code dropped
                    "Looking for\nother players...\n\n{1}{0}",         # order changed
                    "W" * 60 + "\n{0}{1}",                             # too wide
                    "a\nb\nc\nd\ne\n{0}{1}",                           # too many lines
                    "caf\u00e9 {0}{1}"):                               # not ASCII
            messages.NEW_TEXT[9] = bad
            try:
                messages.build_lan_bmg(stock_raw, font)
                raise AssertionError("should have been refused: %r" % bad)
            except ValueError:
                pass
    finally:
        messages.NEW_TEXT.clear()
        messages.NEW_TEXT.update(saved)


# ------------------------------------------------------------------ artwork
def test_artwork_fits_like_its_neighbours():
    def boxes(img):
        ys, xs = np.nonzero(img[..., 3] > 0)
        wy, wx = np.nonzero((img[..., 0] > 128) & (img[..., 3] > 128))
        return (xs.min(), xs.max(), ys.min(), ys.max()), (wx.min(), wx.max(), wy.min(), wy.max())

    t = rarc.Rarc(_read("files/SceneData/English/title.arc"))
    stock_tops, stock_bottoms = [], []
    for n in ("gamestart", "lanplay", "option", "record"):
        _, white = boxes(bti.decode(t.read("timg/ttl_mozi_%s.bti" % n))[1])
        stock_tops.append(white[2])
        stock_bottoms.append(white[3])
    img = art.title_label()
    assert img.shape == (40, 352, 4)
    alpha, white = boxes(img)
    assert min(stock_tops) <= white[2] <= max(stock_tops), (white, stock_tops)
    assert min(stock_bottoms) <= white[3] <= max(stock_bottoms), (white, stock_bottoms)
    assert alpha[0] >= 8 and alpha[1] <= 343, "label must not touch the side edges"
    assert abs((white[0] + white[1]) / 2.0 - 176) <= 3, "label must be centred"
    # only values IA4 can hold, grey only
    assert np.all(img[..., 0] % 17 == 0) and np.all(img[..., 3] % 17 == 0)
    assert np.array_equal(img[..., 0], img[..., 1]) and np.array_equal(img[..., 0], img[..., 2])
    q = art.quit_label()
    qa, _ = boxes(q)
    assert q.shape == (40, 352, 4) and qa[0] >= 4 and qa[1] <= 347
    assert art.badge_centre().shape == (40, 48, 4)
    return "white rows %d-%d (stock rows span %d-%d)" % (white[2], white[3], min(stock_tops),
                                                         max(stock_bottoms))


def test_artwork_is_deterministic():
    assert np.array_equal(art.title_label(), art.title_label())
    assert np.array_equal(art.quit_label(), art.quit_label())


# ------------------------------------------------------------------ patch build + apply
_BUILT = {}


def built():
    if not _BUILT:
        tmp = tempfile.mkdtemp(prefix="ddopatch-test-")
        manifest, b = build_patch.build(STOCK, os.path.join(tmp, "out"), None)
        _BUILT.update(tmp=tmp, manifest=manifest, builder=b,
                      patch=os.path.join(tmp, "out", "onlinerace-%s.ddopatch"
                                         % build_patch.PATCH_VERSION))
    return _BUILT


def _mini_game(name):
    """A private folder holding only the files the patch reads (about 5 MB)."""
    root = os.path.join(built()["tmp"], name)
    for rel in PATCHED_FILES + ["sys/boot.bin"]:
        dst = os.path.join(root, *rel.split("/"))
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copyfile(os.path.join(STOCK, *rel.split("/")), dst)
    return root


def _hashes(root):
    out = {}
    for base, _, names in os.walk(root):
        for n in names:
            p = os.path.join(base, n)
            with open(p, "rb") as f:
                out[os.path.relpath(p, root)] = hashlib.sha1(f.read()).hexdigest()
    return out


def _repack(src, dst, change):
    """Copy a patch zip, letting `change(manifest_dict, blobs_dict)` tamper with it."""
    with zipfile.ZipFile(src) as z:
        manifest = json.loads(z.read("manifest.json"))
        blobs = {n: z.read(n) for n in z.namelist() if n != "manifest.json"}
    change(manifest, blobs)
    with zipfile.ZipFile(dst, "w") as z:
        z.writestr("manifest.json", json.dumps(manifest))
        for n, d in blobs.items():
            z.writestr(n, d)
    return dst


def _refused(patch, game):
    before = _hashes(game)
    try:
        apply_patch.apply(patch, game, log=lambda s: None)
    except apply_patch.PatchError as ex:
        assert _hashes(game) == before, "a refused patch must not change any file"
        return str(ex)
    raise AssertionError("the patch should have been refused")


def test_patch_build_is_deterministic_and_matches_shipped_file():
    b = built()
    with open(b["patch"], "rb") as f:
        first = f.read()
    tmp2 = os.path.join(b["tmp"], "out2")
    build_patch.build(STOCK, tmp2, None)
    with open(os.path.join(tmp2, os.path.basename(b["patch"])), "rb") as f:
        assert f.read() == first, "two builds gave different patch files"
    shipped = os.path.join(ROOT, "out", os.path.basename(b["patch"]))
    if os.path.exists(shipped):
        with open(shipped, "rb") as f:
            assert f.read() == first, "out/ holds a patch that this source does not build"
        return "identical to out/%s" % os.path.basename(shipped)
    return "out/ not built yet; compared two fresh builds only"


def test_manifest_shape():
    m = built()["manifest"]
    assert m["format"] == 1 and m["patch"] == "1.1.0"
    assert m["base"]["game"] == "GM4E01" and m["base"]["rev"] == 0
    assert len(m["base"]["dol_sha1"]) == 40 and len(m["result"]["dol_sha1"]) == 40
    assert m["base"]["dol_sha1"] != m["result"]["dol_sha1"]
    assert sorted(f["path"] for f in m["files"]) == sorted(PATCHED_FILES)
    assert [op["op"] for op in m["ops"][:-1]] == ["edit"] * (len(m["ops"]) - 1), "the new code is the last op"
    new = m["ops"].pop()
    assert new["op"] == "dol_add_text" and new["address"] == "0x803E2300" and new["path"] == "sys/main.dol"
    dol_ops = [op for op in m["ops"] if op["path"] == "sys/main.dol"]
    assert [(op["offset"], op["len"]) for op in dol_ops] == [(0x2E9660, 1664), (0x12AB40, 4), (0x1D84A0, 4), (0x1D84A8, 4), (0x1D84B4, 16)] + [(op["offset"], 4) for op in dol_ops[5:]]
    assert len(dol_ops) == 17
    # edits never overlap inside one file
    for rel in PATCHED_FILES:
        spans = sorted((op["offset"], op["offset"] + op["len"]) for op in m["ops"]
                       if op["path"] == rel)
        assert all(a[1] <= b[0] for a, b in zip(spans, spans[1:])), rel
    return "%d ops on %d files" % (len(m["ops"]), len(m["files"]))


def test_patch_file_holds_only_our_bytes():
    b = built()
    with zipfile.ZipFile(b["patch"]) as z:
        names = z.namelist()
        assert names[0] == "manifest.json"
        assert all(n == "manifest.json" or n.startswith("blobs/") for n in names)
        m = json.loads(z.read("manifest.json"))
        total = 0
        for op in m["ops"]:
            blob = z.read(op["blob"])
            total += len(blob)
            assert hashlib.sha1(blob).hexdigest() == op["new_sha1"]
            if op["op"] == "dol_add_text":
                continue
            assert op["new_sha1"] != op["old_sha1"]
            stock = _read(op["path"])
            assert stock[op["offset"]:op["offset"] + op["len"]] != blob
    # no stock texture or message survives inside a blob: none of the stock ranges being
    # replaced, nor any 64-byte piece of them, appears in the patch file
    with open(b["patch"], "rb") as f:
        patch_bytes = f.read()
    for op in m["ops"]:
        if op["op"] == "dol_add_text":
            continue
        stock = _read(op["path"])[op["offset"]:op["offset"] + op["len"]]
        for i in range(0, len(stock) - 64, 64):
            piece = stock[i:i + 64]
            if len(set(piece)) > 4:         # skip flat runs (all clear / all black / all white)
                assert piece not in patch_bytes, "stock bytes found in the patch (%s +%d)" \
                    % (op["path"], i)
    assert len(patch_bytes) < 100000
    return "%d bytes, %d blob bytes" % (len(patch_bytes), total)


def test_apply_then_apply_again():
    b = built()
    game = _mini_game("game-apply")
    assert apply_patch.apply(b["patch"], game, check_only=True, log=lambda s: None) == "would-apply"
    assert _hashes(game) == _hashes(_mini_game("game-apply-ref")), "--check must not write"
    assert apply_patch.apply(b["patch"], game, log=lambda s: None) == "applied"
    m = b["manifest"]
    for f in m["files"]:
        with open(os.path.join(game, *f["path"].split("/")), "rb") as fh:
            data = fh.read()
        assert hashlib.sha1(data).hexdigest() == f["new_sha1"]
        assert len(data) == f["size"] or (f["path"] == "sys/main.dol" and len(data) > f["size"])
        assert data == bytes(b["builder"].patched[f["path"]])
    assert not [n for n in _hashes(game) if n.endswith(apply_patch.TEMP_SUFFIX)]
    assert apply_patch.apply(b["patch"], game, log=lambda s: None) == "already"


def test_apply_refuses_changed_game_file():
    b = built()
    game = _mini_game("game-changed")
    p = os.path.join(game, "files", "SceneData", "English", "title.arc")
    with open(p, "r+b") as f:                 # one byte inside the range to be replaced
        f.seek(0x3A20 + 100)
        f.write(b"\x99")
    assert "title.arc" in _refused(b["patch"], game)
    game = _mini_game("game-changed2")
    p = os.path.join(game, "sys", "main.dol")
    with open(p, "r+b") as f:                 # one byte far away from any edit
        f.seek(0x1000)
        byte = f.read(1)
        f.seek(0x1000)
        f.write(bytes([byte[0] ^ 1]))
    assert "main.dol" in _refused(b["patch"], game)


def test_apply_refuses_half_patched_folder():
    b = built()
    game = _mini_game("game-half")
    done = _mini_game("game-half-done")
    apply_patch.apply(b["patch"], done, log=lambda s: None)
    shutil.copyfile(os.path.join(done, "sys", "main.dol"), os.path.join(game, "sys", "main.dol"))
    _refused(b["patch"], game)


def test_apply_refuses_wrong_game_and_missing_file():
    b = built()
    game = _mini_game("game-wrong-id")
    with open(os.path.join(game, "sys", "boot.bin"), "r+b") as f:
        f.write(b"GM4P01")
    assert "GM4P01" in _refused(b["patch"], game)
    game = _mini_game("game-wrong-rev")
    with open(os.path.join(game, "sys", "boot.bin"), "r+b") as f:
        f.seek(7)
        f.write(b"\x01")
    assert "revision 1" in _refused(b["patch"], game)
    game = _mini_game("game-missing")
    os.remove(os.path.join(game, "files", "SceneData", "English", "title2.arc"))
    assert "title2.arc" in _refused(b["patch"], game)


def test_apply_refuses_bad_patch_files():
    b = built()
    tmp = b["tmp"]
    game = _mini_game("game-badpatch")

    def tamper_blob(m, blobs):
        blobs["blobs/lan.bmg"] = blobs["blobs/lan.bmg"][:-1] + b"\x01"

    def unknown_op(m, blobs):
        m["ops"].append({"op": "dol_add_text", "path": "sys/main.dol", "address": "0x803E2300",
                         "blob": "blobs/lan.bmg"})

    def escape_path(m, blobs):
        m["files"].append({"path": "../outside.bin", "size": 1, "old_sha1": "0" * 40,
                           "new_sha1": "0" * 40})

    def absolute_path(m, blobs):
        m["files"][0]["path"] = "C:/Windows/notepad.exe"

    def newer_format(m, blobs):
        m["format"] = 2

    def missing_blob(m, blobs):
        del blobs["blobs/ttl_online_race.ia4"]

    def overlap(m, blobs):
        op = dict(m["ops"][-1])
        m["ops"].append(op)

    def past_end(m, blobs):
        m["ops"][0]["offset"] = 10 ** 9

    for i, change in enumerate((tamper_blob, unknown_op, escape_path, absolute_path,
                                newer_format, missing_blob, overlap, past_end)):
        bad = _repack(b["patch"], os.path.join(tmp, "bad%d.ddopatch" % i), change)
        _refused(bad, game)
    with open(os.path.join(tmp, "notzip.ddopatch"), "wb") as f:
        f.write(b"this is not a zip")
    _refused(os.path.join(tmp, "notzip.ddopatch"), game)
    assert not os.path.exists(os.path.join(os.path.dirname(game), "outside.bin"))
    return "8 tampered patches and 1 non-zip refused, game files untouched"


def test_work_copy_if_present():
    """The big private copy (gamepatch/work) must verify clean when it exists."""
    work = os.path.join(ROOT, "work")
    patch = os.path.join(ROOT, "out", "onlinerace-1.1.0.ddopatch")
    if not (os.path.isdir(work) and os.path.exists(patch)):
        return "SKIPPED: work/ or out/ not present"
    import verify
    old = sys.stdout
    sys.stdout = io.StringIO()
    try:
        ok = verify.run(STOCK, work, patch)
        text = sys.stdout.getvalue()
    finally:
        sys.stdout = old
    assert ok, text
    return text.strip().splitlines()[-1]


def _cleanup():
    if _BUILT:
        shutil.rmtree(_BUILT["tmp"], ignore_errors=True)


def teardown_module(module):       # pytest hook
    _cleanup()


def main():
    tests = [(n, f) for n, f in sorted(globals().items())
             if n.startswith("test_") and callable(f)]
    passed = failed = skipped = 0
    for name, fn in tests:
        try:
            note = fn()
            if isinstance(note, str) and note.startswith("SKIPPED"):
                skipped += 1
                print("SKIP  %s - %s" % (name, note))
            else:
                passed += 1
                print("PASS  %s%s" % (name, " - %s" % note if note else ""))
        except Exception as ex:                                     # noqa
            failed += 1
            print("FAIL  %s - %s: %s" % (name, type(ex).__name__, ex))
    _cleanup()
    print("\n%d passed, %d failed, %d skipped" % (passed, failed, skipped))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
