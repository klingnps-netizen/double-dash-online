"""New wording for lan.bmg (the 14 LAN message-box texts inside main.dol).

Rules kept by build_lan_bmg():
  * same file size (1,664 bytes), same message count, same attribute bytes;
  * every control code of the stock message is kept, byte for byte, in the same order;
  * text is plain ASCII that the stock messages already use (so the font has it);
  * no message has more lines than the stock one, and no line is wider - measured with
    the game font's own width table - than the widest line of the stock file.

`{0}`, `{1}` ... in a text below stand for the stock message's control codes, in order.
"""
import struct

import bmg

FIRST_LINE_FAIL = "Could not connect to the other players."

CHECK_ROOM = ("Check your internet connection\n"
              "and the room in the\n"
              "Double Dash Online window,\n"
              "then try again.")

WRONG_ANSWER = ("Something else answered\n"
                "instead of another player.\n"
                "Check that everyone in the room\n"
                "uses the same version of\n"
                "Double Dash Online.")

CHECK_ROOM_SHORT = ("Check your internet connection\n"
                    "and the room in the\n"
                    "Double Dash Online window.")

# index -> new text.  Stock text is shown beside each for the reviewer.
NEW_TEXT = {
    0: "Begin online setup.\nOK?",                          # Begin LAN setup. / OK?
    1: "Connecting online...\nPlease wait.",                 # Establishing LAN link...
    2: "Leave online play.\nOK?",                            # Disconnect LAN link. / OK?
    3: "Leaving online play...\n"                            # Disconnecting LAN link...
       "Do not close the game\n"
       "or Double Dash Online.",
    4: "Connection error.\n\n"                               # Linking error.
       "Leaving online play...\n"
       "Do not close the game\n"
       "or Double Dash Online.",
    5: CHECK_ROOM,                                           # Check LAN cable connections...
    6: WRONG_ANSWER,                                         # Make sure only ... systems ...
    7: "The connection to the\n"                             # Data could not be properly...
       "other players was lost.\n"
       "Check the room in the\n"
       "Double Dash Online window.",
    8: CHECK_ROOM_SHORT,                                     # Check router and other settings.
    9: "Looking for\nother players...\n\n{0}{1}",            # Looking for / ... systems...
    10: FIRST_LINE_FAIL + "\n" + CHECK_ROOM,                 # Could not establish LAN link. +5
    11: FIRST_LINE_FAIL + "\n" + WRONG_ANSWER,               # Could not establish LAN link. +6
    12: FIRST_LINE_FAIL + "\n" + CHECK_ROOM_SHORT,           # Could not establish LAN link. +8
    13: "{0}{1}{2}{3}{4} games are connected.\n"             # <n> Nintendo GameCube systems
        "Press START / PAUSE to begin\n"                     # are connected. Press START...
        "with this number.",
}


class FontWidths(object):
    """Advance widths from the game font (`FONTbfn1`, sections MAP1 + WID1).
    Only what is needed to compare line widths: a linear code map and the width table."""

    def __init__(self, bfn):
        if bfn[:8] != b"FONTbfn1":
            raise ValueError("not a BFN font")
        count = struct.unpack_from(">I", bfn, 0xC)[0]
        pos = 0x20
        self.first_code = None
        self.widths = None
        for _ in range(count):
            tag = bfn[pos:pos + 4]
            size = struct.unpack_from(">I", bfn, pos + 4)[0]
            if tag == b"MAP1":
                kind, first, last = struct.unpack_from(">HHH", bfn, pos + 8)
                if kind == 0 and self.first_code is None:
                    self.first_code, self.last_code = first, last
            elif tag == b"WID1":
                g0, g1 = struct.unpack_from(">HH", bfn, pos + 8)
                body = bfn[pos + 0xC:pos + 0xC + 2 * (g1 - g0)]
                self.widths = {g0 + i: body[2 * i + 1] for i in range(g1 - g0)}
            pos += size
        if self.first_code is None or self.widths is None:
            raise ValueError("font has no linear map or no width table")

    def has(self, code):
        return self.first_code <= code <= self.last_code and \
            (code - self.first_code) in self.widths

    def line_width(self, text_bytes):
        return sum(self.widths[c - self.first_code] for c in text_bytes)


def visible_lines(msg):
    """Message bytes -> list of lines (bytes) with control codes removed."""
    text = b"".join(b for kind, b in bmg.tokens(msg) if kind == "text")
    return text.split(b"\n")


def build_lan_bmg(stock_raw, font=None):
    """Returns (new file bytes, report rows).  Raises ValueError if any rule is broken."""
    stock = bmg.Bmg(stock_raw)
    if len(stock.messages) != len(NEW_TEXT):
        raise ValueError("stock file has %d messages, expected %d"
                         % (len(stock.messages), len(NEW_TEXT)))
    stock_chars = set()
    stock_max_w = 0
    for m in stock.messages:
        for line in visible_lines(m):
            stock_chars.update(line)
            if font:
                stock_max_w = max(stock_max_w, font.line_width(line))
    new = bmg.Bmg(stock_raw)
    rows = []
    for i, old in enumerate(stock.messages):
        codes = bmg.control_codes(old)
        parts = NEW_TEXT[i]
        out = bytearray()
        used = []
        p = 0
        while p < len(parts):
            ch = parts[p]
            if ch == "{":
                q = parts.index("}", p)
                k = int(parts[p + 1:q])
                out += codes[k]
                used.append(k)
                p = q + 1
            else:
                o = ord(ch)
                if not (o == 10 or 32 <= o <= 126):
                    raise ValueError("message %d: character %r is not plain ASCII" % (i, ch))
                out.append(o)
                p += 1
        msg = bytes(out)
        if used != list(range(len(codes))):
            raise ValueError("message %d: control codes must all be used once, in order" % i)
        if bmg.control_codes(msg) != codes:
            raise ValueError("message %d: control codes changed" % i)
        old_lines, new_lines = visible_lines(old), visible_lines(msg)
        if len(new_lines) > len(old_lines):
            raise ValueError("message %d: %d lines, stock has %d"
                             % (i, len(new_lines), len(old_lines)))
        widest = 0
        for line in new_lines:
            if font:
                for c in line:
                    if not font.has(c):
                        raise ValueError("message %d: the game font lacks %r" % (i, chr(c)))
                w = font.line_width(line)
                widest = max(widest, w)
                if w > stock_max_w:
                    raise ValueError("message %d: line %r is %d wide, stock maximum is %d"
                                     % (i, line.decode(), w, stock_max_w))
            for c in line:
                if c not in stock_chars and not font:
                    raise ValueError("message %d: %r is not used by the stock file"
                                     % (i, chr(c)))
        new.messages[i] = msg
        rows.append({"index": i, "old": bmg.plain_text(old), "new": bmg.plain_text(msg),
                     "old_lines": len(old_lines), "new_lines": len(new_lines),
                     "widest_px": widest, "stock_widest_px": stock_max_w,
                     "control_codes": len(codes)})
    raw = new.to_bytes(fixed_size=len(stock_raw))
    check = bmg.Bmg(raw)
    for i, old in enumerate(stock.messages):
        if bmg.control_codes(check.messages[i]) != bmg.control_codes(old):
            raise ValueError("message %d: control codes differ after writing" % i)
        if check.attrs[i] != stock.attrs[i]:
            raise ValueError("message %d: attribute bytes differ" % i)
    return raw, rows
