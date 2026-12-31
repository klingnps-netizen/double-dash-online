"""build_code - compiles game_code.py for its place in the game and lists the words of the game that call it.

    python build_code.py [OUT.dol [IN.dol]]     also writes a complete main.dol (default IN: gamepatch/work/sys/main.dol)
"""
import os, struct, sys
import pcc
HERE = os.path.dirname(os.path.abspath(__file__))
BASE = 0x803E2300                      # the game's own memory ends here; its heap started here
CHARS = ["BABY MARIO", "BABY LUIGI", "PARATROOPA", "KOOPA", "PEACH", "DAISY", "MARIO", "LUIGI", "WARIO", "WALUIGI", "YOSHI",
         "BIRDO", "DK", "DIDDY", "BOWSER", "BOWSER JR", "TOAD", "TOADETTE", "KING BOO", "PETEY"]
KARTS = ["RED FIRE", "DK JUMBO", "TURBO YOSHI", "KOOPA DASHER", "HEART COACH", "GOO-GOO BUGGY", "WARIO CAR", "KOOPA KING",
         "GREEN FIRE", "BARREL TRAIN", "TURBO BIRDO", "PARA-WING", "BLOOM COACH", "RATTLE BUGGY", "WALUIGI RACER",
         "BULLET BLASTER", "TOAD KART", "TOADETTE KART", "BOO PIPES", "PIRANHA PIPES", "PARADE KART"]
TRACKS = ["LUIGI CIRCUIT", "PEACH BEACH", "BABY PARK", "DRY DRY DESERT", "MUSHROOM BRIDGE", "MARIO CIRCUIT", "DAISY CRUISER",
          "WALUIGI STADIUM", "SHERBET LAND", "MUSHROOM CITY", "YOSHI CIRCUIT", "DK MOUNTAIN", "WARIO COLOSSEUM",
          "DINO DINO JUNGLE", "BOWSER'S CASTLE", "RAINBOW ROAD"]
CWEIGHT = [0, 0, 0, 0, 1, 1, 1, 1, 2, 1, 1, 1, 2, 0, 2, 0, 0, 0, 2, 2]
CKART = [5, 13, 11, 3, 4, 12, 0, 8, 6, 14, 2, 10, 1, 9, 7, 15, 16, 17, 18, 19]
KWEIGHT = [1, 2, 1, 0, 1, 0, 2, 2, 1, 0, 1, 0, 1, 0, 1, 0, 0, 0, 2, 2, 2]
DEFS = [6, 7, 0, 4, 5, 4, 10, 11, 2, 12, 13, 1, 14, 15, 7, 8, 9, 6, 3, 2, 3, 16, 17, 16]
Z = lambda n: bytes(n)
TABLES = dict(cname=CHARS, kname=KARTS, tname=TRACKS, rname=["RACE 1", "RACE 2", "RACE 3", "RACE 4"],
              cweight=bytes(CWEIGHT), ckart=bytes(CKART), kweight=bytes(KWEIGHT), defs=bytes(DEFS),
              points=bytes([15, 12, 10, 9, 8, 7, 6, 5]),
              front=bytes(DEFS[0::3]), back=bytes(DEFS[1::3]), kart=bytes(DEFS[2::3]), row=Z(8),
              sfront=Z(8), sback=Z(8), skey=b"\xff" * 8, kface=Z(32), trk=bytes([0, 1, 2, 3]), num=Z(8),
              cup_on=Z(1), cup_run=Z(1), cup_race=Z(1), cupmask=Z(1), actv=Z(1), tallied=Z(1), entry_coop=Z(1),
              keys=[0], wait_t=[0], idle=[0] * 8, score=[0] * 32, gain=[0] * 32, tmp=[0], ortho=[0] * 64)
# where the game calls it: address, the word there, our function, 1 = bl / 0 = b
HOOKS = [(0x801E5D54, 0x4BFFF6A1, "h_wait", 1), (0x801D9FF4, 0x4800AA9D, "h_title", 1), (0x801D9FB0, 0x4800A4C9, "h_rules", 1),
         (0x801DA050, 0x4800A429, "h_rules", 1), (0x801E59EC, 0x4800122D, "h_shuffle", 1), (0x801DA0C4, 0x4800C6FD, "h_course", 1),
         (0x801E6FAC, 0x5480103A, "h_front", 0), (0x801E6FCC, 0x5480103A, "h_back", 0), (0x8019F770, 0x48000F69, "h_raceend", 1),
         (0x801D9DEC, 0x4800C595, "h_draw_join", 1), (0x801CD918, 0x4BFBB915, "h_draw_race", 1)]


def compile_code():
    u = pcc.Unit(open(os.path.join(HERE, "game_code.py")).read(), BASE, {}, TABLES, {})
    words = [(a, old, (0x48000000 | (u.syms[f] - a) & 0x3FFFFFC | link)) for a, old, f, link in HOOKS]
    end = BASE + len(u.image)                       # the heap now starts behind the new code
    words += [(0x800E5CD4, 0x3C60803E, 0x3C600000 | (end - 0x1F + 0x8000 >> 16)),
              (0x800E5CD8, 0x386322F8, 0x38630000 | (end - 0x1F & 0xFFFF))]
    return u, [w for w in words if w[1] != w[2]]


def add_section(dol, address, blob):
    """The same as the app's DolFile.AddTextSection: first free text slot, code at the next multiple of 32 bytes."""
    d = bytearray(dol)
    slot = next(i for i in range(7) if struct.unpack_from(">I", d, 0x90 + 4 * i)[0] == 0)
    d += bytes(-len(d) & 31)
    struct.pack_into(">I", d, 4 * slot, len(d)); struct.pack_into(">I", d, 0x48 + 4 * slot, address)
    blob = blob + bytes(-len(blob) & 31)
    struct.pack_into(">I", d, 0x90 + 4 * slot, len(blob))
    return d + blob


def offset(dol, addr):
    for i in range(18):
        o, a, s = [struct.unpack_from(">I", dol, b + 4 * i)[0] for b in (0, 0x48, 0x90)]
        if s and a <= addr < a + s: return o + addr - a
    raise ValueError("%08X" % addr)


def main():
    u, words = compile_code()
    print("code and data: %d bytes, %08X..%08X, %d changed words" % (len(u.image), BASE, BASE + len(u.image), len(words)))
    if len(sys.argv) < 2: return
    src = sys.argv[2] if len(sys.argv) > 2 else os.path.join(HERE, "..", "work", "sys", "main.dol")
    d = bytearray(open(src, "rb").read())
    for a, old, new in words:
        o = offset(d, a); assert struct.unpack_from(">I", d, o)[0] == old, "%08X holds %08X, not %08X" % (a, struct.unpack_from(">I", d, o)[0], old)
        struct.pack_into(">I", d, o, new)
    open(sys.argv[1], "wb").write(add_section(d, BASE, u.image))


if __name__ == "__main__": main()
