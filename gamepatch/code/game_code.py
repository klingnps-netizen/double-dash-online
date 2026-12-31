# The code that is added to the game. Compiled by pcc.py (see the language there); never run by Python itself.
# LINK RULE: everything outside the draw_ and snd functions runs in the lockstepped part of the game and may only use what
# is the same on every console (pads, menu state, race state). "Which console am I" may only pick colours and sounds.

def bit(m, i): return (m >> i) & 1
def pad(i): return ld32(0x80352808 + 4 * i)
def entry(): return ld32(ld32(0x803CBE28) + 0x28)
def me(): return ld8(ld32(0x803CBE18) + 0xC58)
def snd(c, id):
    if c == me(): call(0x80115E74, ld32(0x803CB658), id)

# ---- picks: characters and karts. Index = the game's id - 1 for characters, the game's id for karts
def weight(a, b):
    a = ld8(cweight + a)
    b = ld8(cweight + b)
    if a > b: return a
    return b

def char_used(ch, but):
    c = 0
    while c < 8:
        if ld8(front + c) == ch and but != c: return 1
        if ld8(back + c) == ch and but != c + 8: return 1
        c += 1
    return 0

def kart_used(k, but):
    c = 0
    while c < 8:
        if c != but and ld8(kart + c) == k: return 1
        c += 1
    return 0

def kart_ok(k, c):
    if kart_used(k, c): return 0
    return k == 20 or ld8(kweight + k) == weight(ld8(front + c), ld8(back + c))

def fix_kart(c):
    if kart_ok(ld8(kart + c), c): return 0
    k = ld8(ckart + ld8(front + c))
    if kart_ok(k, c) == 0: k = ld8(ckart + ld8(back + c))
    while kart_ok(k, c) == 0: k = (k + 1) % 21
    st8(kart + c, k)
    return 1

def step_char(tab, c, but, d):
    v = ld8(tab + c)
    v = (v + d + 20) % 20
    while char_used(v, but): v = (v + d + 20) % 20
    st8(tab + c, v)
    fix_kart(c)

def reset_picks():
    c = 0
    while c < 8:
        st8(front + c, ld8(defs + 3 * c))
        st8(back + c, ld8(defs + 3 * c + 1))
        st8(kart + c, ld8(defs + 3 * c + 2))
        st8(row + c, 0)
        c += 1

def rows(c):
    if c or ld8(0x803C6C40): return 4
    if ld8(cup_on): return 9
    return 5

def change(c, r, d):
    if r == 0: step_char(front, c, c, d)
    elif r == 1: step_char(back, c, c + 8, d)
    elif r == 2:
        k = (ld8(kart + c) + d + 21) % 21
        while kart_ok(k, c) == 0: k = (k + d + 21) % 21
        st8(kart + c, k)
    elif r == 4: st8(cup_on, 1 - ld8(cup_on))
    else: st8(trk + r - 5, (ld8(trk + r - 5) + d + 16) % 16)

def edit(c):
    p = pad(c)
    k = ld32(p + 0x30)
    r = ld8(row + c)
    n = rows(c)
    if r >= n: r = 0
    if k & 0x0C000000:
        if k & 0x08000000: r = (r + n - 1) % n
        else: r = (r + 1) % n
        snd(c, 0x2000C)
    st8(row + c, r)
    if r != 3:
        if k & 0x03000000:
            if k & 0x02000000: change(c, r, 1)
            else: change(c, r, -1)
            snd(c, 0x2000C)
        st32(p + 0x30, k & 0xFCFFFFFF)

# ---- the join screen
def h_wait(le):
    if ld8(cup_run):
        between(le)
        return 0
    c = 0
    while c < ld8(le + 0x10):
        if c < 8 and bit(ld8(le + 0x14), c) == 0: edit(c)
        c += 1
    call(0x801E53F4, le)

def between(le):
    n = ld8(le + 0x10)
    t = ld32(wait_t) + 1
    st32(wait_t, t)
    m = ld8(actv)
    lead = 0
    c = 0
    while c < n:
        if ld32(pad(c) + 0x1C): m = m | (1 << c)
        c += 1
    m = m & ld8(cupmask)
    st8(actv, m)
    while lead < 7 and bit(m, lead) == 0: lead += 1
    trig = ld32(pad(lead) + 0x1C)
    if t < 30: trig = 0
    if trig & 0x200:
        st8(cup_run, 0)
        snd(lead, 0x20004)
        return 0
    if ld8(cup_race) >= 4:
        if (trig & 0x100) or t > 3600:
            st8(cup_run, 0)
            snd(lead, 0x20002)
        return 0
    if (trig & 0x100) == 0 and t < 600: return 0
    if (m & (m - 1)) == 0:
        st8(cup_run, 0)
        return 0
    st8(cupmask, m)
    c = 0
    while c < n:
        st32(pad(c) + 0x1C, bit(m, c) << 8)
        st32(pad(c) + 0x30, 0)
        c += 1
    call(0x801E53F4, le)
    if ld32(le) == 1:
        call(0x801E58C4, le)
        st8(le + 0x1E, 0)

def h_title(t):
    if ld8(cup_run) == 0: return call(0x801E4A90, t)
    p = pad(0)
    trig = ld32(p + 0x1C)
    st32(t + 4, 0)
    st32(p + 0x1C, 0x100)
    st32(p + 0x30, 0)
    r = call(0x801E4A90, t)
    st32(p + 0x1C, trig)
    return r

def h_rules(sm, again):
    st8(cup_run, 0)
    st8(tallied, 0)
    if again == 0:
        reset_picks()
        st8(cup_on, 0)
        c = 0
        while c < 4:
            st8(trk + c, c)
            c += 1
    return call(0x801E4478, sm, again)

# ---- a race is set up: who drives what, and where
def h_shuffle(info, n):
    call(0x801E6C18, info, n)
    le = entry()
    st8(entry_coop, ld8(le + 0x1D) != 0)
    c = 0
    s = 0
    ch = 0
    used = 0
    kused = 0
    while c < 8:
        if bit(ld8(le + 0x14), c):
            used = used | (1 << ld8(front + c)) | (1 << ld8(back + c))
            kused = kused | (1 << ld8(kart + c))
        c += 1
    c = 0
    while c < 8:
        if bit(ld8(le + 0x14), c):
            p = 0
            while p < ld8(le + 0x15 + c) and s < 8:
                a = ld8(front + c)
                b = ld8(back + c)
                k = ld8(kart + c)
                if p:
                    # more players on the same console: the next free characters
                    while bit(used, ch): ch += 1
                    a = ch
                    used = used | (1 << a)
                    while bit(used, ch): ch += 1
                    b = ch
                    used = used | (1 << b)
                    k = 0
                    while k < 20 and (bit(kused, k) or ld8(kweight + k) != weight(a, b)): k += 1
                    kused = kused | (1 << k)
                st8(sfront + s, a)
                st8(sback + s, b)
                st8(skey + s, 4 * c + (p & 3))
                st8(info + 0x1C + 4 * s, k)
                s += 1
                p += 1
        c += 1
    while s < 8:
        st8(skey + s, 255)
        s += 1

def h_front(info, i): return ld8(sfront + (i & 7)) + 1
def h_back(info, i): return ld8(sback + (i & 7)) + 1

def h_course(info):
    c = 0
    while c < 8:
        st32(idle + 4 * c, 0)
        c += 1
    st8(tallied, 0)
    st8(actv, 0)
    st32(wait_t, 0)
    if ld8(info) or ld8(cup_on) == 0:
        st8(cup_run, 0)
        return call(0x801E67C0, info)
    if ld8(cup_run) == 0:
        st8(cup_run, 1)
        st8(cup_race, 0)
        st8(cupmask, ld8(entry() + 0x14))
        st32(keys, 0)
        c = 0
        while c < 32:
            st32(score + 4 * c, 0)
            st32(gain + 4 * c, 0)
            c += 1
    return ld32(0x80337928 + 4 * ld8(trk + ld8(cup_race)))

# ---- the race
def checker(s): return ld32(ld32(0x803CB7E8) + 0x48 + 4 * s)

def h_raceend(dir):
    r = call(0x801A06D8, dir) & 255
    if ld8(0x803C6C40): return r
    n = ld16(0x803B145C + 0x1C)
    coop = ld8(entry_coop)
    s = 0
    done = 0
    away = 0
    while s < n and s < 8:
        b = ld32(pad(s << coop) + 0x18)
        if coop: b = b | ld32(pad(2 * s + 1) + 0x18)
        t = ld32(idle + 4 * s) + 1
        if b:
            t = 0
            st8(actv, ld8(actv) | (1 << (ld8(skey + s) >> 2)))
        st32(idle + 4 * s, t)
        if ld8(checker(s) + 0x29): done += 1
        elif t > 3600: away += 1
        s += 1
    # somebody who has not touched the pad for a minute does not keep the others waiting
    if n > 1 and done and done + away >= n - 1: r = 1
    if r and ld8(cup_run) and ld8(tallied) == 0: tally(n)
    return r

def tally(n):
    st8(tallied, 1)
    s = 0
    while s < 32:
        st32(gain + 4 * s, 0)
        s += 1
    s = 0
    while s < n and s < 8:
        k = ld8(skey + s)
        p = 0
        pl = ld32(checker(s) + 0x88)
        if bit(ld8(actv), k >> 2) and pl >= 1 and pl <= 8: p = ld8(points + pl - 1)
        st32(gain + 4 * k, p)
        st32(score + 4 * k, ld32(score + 4 * k) + p)
        st8(kface + k, ld8(sfront + s))
        st32(keys, ld32(keys) | (1 << k))
        s += 1
    st8(cup_race, ld8(cup_race) + 1)

# ---- drawing. Nothing here may change anything the other consoles depend on
def draw_begin():
    fcall(0x80026FBC, ortho, 6, 0, 0, 640, 480, -1, 1)
    call(0x800270A0, ortho)

def draw_box(x, y, w, h, col):
    st32(tmp, col)
    fcall(0x800273CC, tmp, 4, x, y, w, h)

def draw_text(x, y, size, s, col):
    n = 0
    while ld8(s + n): n += 1
    f = ld32(0x803CBDC0)
    st32(tmp, col)
    call(0x8001D834, f, tmp)
    call(ld32(ld32(f) + 0xC), f)
    fcall(0x8001D8EC, f, 4, x, y, size, size, s, n, 1)

def draw_num(x, y, size, v, col):
    # right aligned in three places
    s = num
    st8(s + 3, 0)
    st8(s + 2, 48 + v % 10)
    st8(s + 1, 32)
    st8(s, 32)
    if v > 9: st8(s + 1, 48 + v // 10 % 10)
    if v > 99: st8(s, 48 + v // 100)
    if v > 99: draw_text(x, y, size, s, col)
    elif v > 9: draw_text(x + size * 5 // 8, y, size, s + 1, col)
    else: draw_text(x + size * 5 // 4, y, size, s + 2, col)

def draw_who(x, y, size, k, col):
    s = num
    st8(s, 80)
    st8(s + 1, 49 + (k >> 2))
    st8(s + 2, 0)
    if k & 3:
        st8(s + 2, 65 + (k & 3))
        st8(s + 3, 0)
    draw_text(x, y, size, s, col)

def draw_row(r, x, y, label, value, sel):
    col = 0xFFFFFFFF
    if r == sel: col = 0xFFF060FF
    draw_text(x, y, 16, label, 0xC8D8FFFF)
    draw_text(x + 88, y, 16, value, col)

# All boxes come before the first text: the font leaves the graphics chip in a state in which boxes do not show.
def h_draw_join(le, g):
    call(0x801E6380, le, g)
    draw_begin()
    if ld8(cup_run):
        draw_standings(1)
        return 0
    m = me()
    sel = ld8(row + m)
    joined = ld8(le + 0x14)
    if bit(joined, m): sel = 99
    draw_box(24, 148, 560, 266, 0x081030F4)
    if sel < 4: draw_box(34, 180 + 23 * sel, 264, 21, 0x2060E0FF)
    elif sel < 9: draw_box(306, 180 + 23 * (sel - 4), 270, 21, 0x2060E0FF)
    draw_text(40, 172, 16, "YOUR TEAM", 0x80FF90FF)
    draw_row(0, 40, 196, "DRIVER", ld32(cname + 4 * ld8(front + m)), sel)
    draw_row(1, 40, 219, "PARTNER", ld32(cname + 4 * ld8(back + m)), sel)
    draw_row(2, 40, 242, "KART", ld32(kname + 4 * ld8(kart + m)), sel)
    st8(num, 48 + ld8(le + 0x15 + m))
    st8(num + 1, 0)
    draw_row(3, 40, 265, "PLAYERS", num, sel)
    if ld8(0x803C6C40) == 0:
        draw_text(312, 172, 16, "CUP - P1 CHOOSES", 0x80FF90FF)
        if ld8(cup_on):
            draw_row(4, 312, 196, "4 RACES", "ON", sel)
            i = 0
            while i < 4:
                draw_row(5 + i, 312, 219 + 23 * i, ld32(rname + 4 * i), ld32(tname + 4 * ld8(trk + i)), sel)
                i += 1
        else: draw_row(4, 312, 196, "4 RACES", "OFF", sel)
    i = 0
    while i < ld8(le + 0x10) and i < 8:
        x = 40 + 272 * (i & 1)
        y = 314 + 22 * (i >> 1)
        col = 0xFFFFFFFF
        if i == m: col = 0xFFF060FF
        draw_who(x, y, 16, 4 * i, col)
        draw_text(x + 30, y, 13, ld32(cname + 4 * ld8(front + i)), col)
        draw_text(x + 134, y, 13, ld32(cname + 4 * ld8(back + i)), col)
        if bit(joined, i): draw_text(x + 238, y, 13, "OK", 0x80FF90FF)
        i += 1
    if sel < 99: draw_text(40, 405, 14, "STICK: CHOOSE     A: READY", 0xC8D8FFFF)
    else: draw_text(40, 405, 14, "WAITING FOR THE OTHERS     B: CHANGE", 0xC8D8FFFF)

def next_best(left):
    best = 32
    k = 0
    while k < 32:
        if bit(left, k):
            if best == 32: best = k
            elif ld32(score + 4 * k) > ld32(score + 4 * best): best = k
        k += 1
    return best

def draw_standings(menu):
    race = ld8(cup_race)
    left = ld32(keys)
    m = me()
    draw_box(84, 100, 440, 290, 0x081030E8)
    seen = 1
    while left:
        best = next_best(left)
        left = left & ~(1 << best)
        if best >> 2 == m: draw_box(94, 116 + 26 * seen, 420, 24, 0x2060E0FF)
        seen += 1
    if race >= 4: draw_text(104, 126, 22, "FINAL RESULTS", 0xFFF060FF)
    else:
        draw_text(104, 126, 22, "STANDINGS AFTER RACE", 0xFFF060FF)
        draw_num(404, 126, 22, race, 0xFFF060FF)
    left = ld32(keys)
    place = 0
    seen = 0
    last = -1
    while left:
        best = next_best(left)
        left = left & ~(1 << best)
        seen += 1
        if ld32(score + 4 * best) != last: place = seen
        last = ld32(score + 4 * best)
        y = 134 + 26 * seen
        col = 0xFFFFFFFF
        if best >> 2 == m: col = 0xFFF060FF
        draw_num(92, y, 18, place, col)
        draw_who(152, y, 18, best, col)
        draw_text(194, y, 18, ld32(cname + 4 * ld8(kface + best)), col)
        draw_text(356, y, 15, "+", 0x80FF90FF)
        draw_num(368, y, 15, ld32(gain + 4 * best), 0x80FF90FF)
        draw_num(434, y, 18, last, col)
    if menu:
        if race >= 4: draw_text(104, 380, 15, "A: NEW CUP", 0xC8D8FFFF)
        else:
            draw_text(104, 380, 15, "NEXT", 0xC8D8FFFF)
            draw_text(164, 380, 15, ld32(tname + 4 * ld8(trk + race)), 0xFFFFFFFF)
            draw_text(334, 380, 15, "A: GO   B: END CUP", 0xC8D8FFFF)

def h_draw_race(mgr):
    call(0x8018922C, mgr)
    if ld8(tallied) and ld8(cup_run):
        draw_begin()
        draw_standings(0)
