#!/usr/bin/env python3
"""site26512 - what one player's app does with the game's UDP 26512 packets.

One Site stands between ONE console and the network. It is pure logic: no sockets, no clock of its own.
The caller passes what arrived and the time in seconds, and carries out the actions that come back, in order:

    ("net",  dst_ip, payload)   forward this game payload to that player, unchanged
    ("pad",  dst_ip, message)   send this app-to-app message to that player's Site (never to a game)
    ("game", payload)           hand this payload to the local console (UDP 26512, from another console's address)

`Site` is the ring bypass, the one meant for the app: pads go straight to everybody, and the game's own ring
never crosses the network. `FilterSite` keeps the game's ring and only drops stray awake packets
(re/net/RACE-START-BUG.md); it exists to show in the lab that those packets are the cause of the failed starts.

How the bypass works (addresses: re/net/dis/NetGameMgr.s)
  * The game learns each frame's pads from a token that needs 2n-2 network hops in a row. A Site ends that
    token locally instead. A non-head console is asked for its next frame with an EMPTY token; it answers with
    its own pads as soon as it has sampled them. The head builds its token by itself.
  * The Site sends its console's pads for the newest 2 x delay frames to every other Site, each frame. A
    console can never be more than that ahead of what another one is missing, so any single message that gets
    through repairs every loss before it. No acknowledgements are needed.
  * When the pads of all n consoles for a frame are here, the Site hands its console the FINISHED token.
  * Frames restart at 0 after every Sync and every Awake. Each restart is an "epoch"; the head's Site counts
    them, and every message carries the number, so nothing old can be mistaken for something new.
  * Sync, Sleep and Awake go round the ring in the game: one lost packet in n hops and the lap is wasted, and a
    console that has finished loading no longer passes a Sleep on. Here the head's Site asks every other Site
    directly, again and again; each hands the packet to its console, and reports when the console has passed it
    on. When all have, the head's own packet "comes back" to it, exactly once in the case of Awake.
  * When a player leaves, drop() is called at every remaining Site. The LEAD (the lowest address of those who
    are still there: the room's host, until its own game is gone) collects what each still has of that player's
    pads, announces the last frame anybody has, and from the next frame on everybody uses empty pads for that
    seat, so the race goes on. When a lead leaves, the next one asks again; what the one before had settled stays.
  * The head's console leads every loading. When the head has left, the lead's Site does what that console would
    have done (the DRIVER): it hands out Sleep once everybody asks to sleep, Awake once everybody sleeps, and
    opens the next epoch once everybody is awake. In the menus only the head can move on, so there the pads of
    the lowest address among the others count for the head's seat as well (the STAND-IN).

What the game itself does that this relies on:
  * frames 0 and 1 of every epoch have empty pads, whatever is pressed (fetchPadData 801D8D90)
  * a console remembers its own last 3 samples; asked for one of those it answers at once, asked for the
    next one it answers when it has sampled it, asked for an older one it never answers
  * while it waits it speaks once per retrace (the head by itself, the others because they are asked again)
  * a finished token may be handed over any number of times; so may a Sync and, before the race, an Awake
  * a console that is looking for others sends Link packets every frame, and only then
"""
import collections
import struct
import zlib

LINK, SYNC, PAD, SLEEP, AWAKE, HALT = 1, 2, 3, 4, 5, 6
M_PADS, M_CTL = 0xD1, 0xD2
HDR = struct.Struct(">BBHHI4sBBH")         # kind, seat<<4|count-1, tag, epoch, newest frame, check, ports, flags, sleep bits
CTL = struct.Struct(">BBHH")               # kind, seat<<4|what, tag, epoch; for SYNC_ASK the game's packet follows
SYNC_ASK, SYNC_DONE, SLEEP_ASK, SLEEP_DONE, AWAKE_ASK, AWAKE_DONE = 1, 2, 3, 4, 5, 6
DROP_ASK = 7                               # + 1 byte: the seat that left
F_CHECK_KNOWN = 1
F_HAVE, F_FINAL, F_NONE = 2, 4, 8          # pads of a seat that left: what I have / the last there are / there are none
F0 = b"\0\0\0\0"
NO_PADS = b"\0\0\0\0\0\0\0\0"
MAX_FRAMES = 16
REMEMBERED = 3                             # own samples a console keeps
GIVE_SLEEP = bytes((SLEEP, 1, 0, 0))       # one hop left: the console passes it on, which is its answer
GIVE_AWAKE = bytes((AWAKE, 0, 1, 0))
SLEEP_BACK = bytes((SLEEP, 0, 0, 0))       # no hops left: for the head, it has been round
AWAKE_BACK = bytes((AWAKE, 0, 0, 0))

IDLE, SYNCING, RUN, SLEEPING, WAKING = "idle", "sync", "run", "asleep", "waking"


def sync_order(p):
    """The console addresses in a Sync packet, in ring order, or None if it is not a sound one."""
    if len(p) < 8 or p[0] != SYNC or not 2 <= p[1] <= 8 or len(p) < 8 + 4 * p[1]:
        return None
    return [bytes(p[8 + 4 * i:12 + 4 * i]) for i in range(p[1])]


def sync_tag(p, delay):
    """Names the session. The input delay is part of it: consoles that disagree about it must not start."""
    return zlib.crc32(bytes(p[:8 + 4 * p[1]]) + bytes((delay,))) & 0xFFFF


class Site(object):
    def __init__(self, my_ip, delay=2, own_check=False, second_copy=0.006, resend=0.016, ask_again=0.022,
                 hand_again=0.019, give_every=0.030, assume_joined=0.25, drop_every=0.040):
        self.me = bytes(my_ip)
        self.delay = delay
        self.window = min(2 * delay, MAX_FRAMES)
        self.own_check = own_check         # the game patch that makes a console report its own check value is in
        self.second_copy = second_copy     # None = send each message once
        self.resend = resend               # nothing new to say: repeat the newest message this often
        self.ask_again = ask_again         # no answer for this long (more than one retrace): ask again
        self.hand_again = hand_again       # still waiting this long after it was given everything: give it again
        self.give_every = give_every       # Sync, Sleep and Awake are handed to a console at most this often
        self.assume_joined = assume_joined
        self.drop_every = drop_every       # how often the talk about a player who left is repeated
        self.stats = collections.Counter()
        self.desync = None                 # (epoch, frame, [check values by seat]) of the first difference seen
        self._no_session()

    # ------------------------------------------------------------ session and epoch
    def _no_session(self):
        self.phase = IDLE
        self.n = 0
        self.order = []
        self.seat = None
        self.tag = None
        self.epoch = 0
        self.early = {}                    # head only: messages for the epoch my console is about to open
        self.gone = set()                  # seats whose player has left
        self.frozen = set()                # of those: nothing more is taken from them, I have reported what I have
        self.closed = set()                # of those: everybody agrees on their last frame
        self.joining = None                # [tag, first time, last time]: a Sync my console has not passed on yet
        self._reset_epoch(0.0)

    def _reset_epoch(self, t):
        self.ending = False                # a frame in which everybody asked to sleep has been handed over
        self.drive_t = t                   # driver only: when I last asked the others to sleep or to wake up
        self.data = [dict() for _ in range(self.n)]     # seat -> frame -> (8 pad bytes, asks to sleep)
        self.checks = [dict() for _ in range(self.n)]   # seat -> frame -> 4 check bytes
        self.last = -1                     # newest frame of my console with nothing missing before it
        self.ahead = {}                    # my console's samples after a missing one: frame -> (pads, sleep)
        self.new_t = t                     # when my console last said something new
        self.done = 0                      # next frame to hand over finished
        self.handed_t = t                  # when a finished token was last handed over
        self.fed_t = t                     # when I last asked my console for a frame
        self.asked = 0                     # how often in a row without an answer
        self.sent_t = t
        self.copy_at = None
        self._reset_answers()
        self.final = dict((s, -1) for s in self.closed)     # seat -> its last real frame of this epoch
        self.haves = {}                    # host only: seat that left -> seats that have reported
        self.drop_t = t
        self.given_t = -1.0                # when a Sleep or Awake was last handed to my console

    def _reset_answers(self):
        self.answers = set()               # driver only: seats whose console has passed on what I am asking for
        self.back_t = None                 # head only: when my console got its Awake back
        self.since_back = 0                # how many Awakes it has sent since

    def _session(self, p, order, tag, t):
        self._no_session()
        self.n, self.order, self.tag = len(order), order, tag
        self.seat = order.index(self.me)
        self.phase = SYNCING
        self._reset_epoch(t)
        self.stats["sessions"] += 1

    def _all_answered(self):
        return all(s in self.answers or s in self.gone for s in range(self.n) if s != self.seat)

    @property
    def lead(self):
        """The seat that settles what a leaving player's last frame was: the lowest address of those still there."""
        return self._lowest(self.gone)

    @property
    def driver(self):
        """The seat that sends everybody to sleep and wakes them up again."""
        return self.lead if 0 in self.gone else 0

    def _lowest(self, without):
        return min((ip, s) for s, ip in enumerate(self.order) if s not in without)[1]

    def _stand_in(self, without):
        """Whose pads count for the head's in the menus when the head has left."""
        return self._lowest(set(without) | {0})

    @property
    def lead_has_moved(self):
        """The first lead of this session is gone, so some of what is asked again may be settled already."""
        return self._lowest(()) in self.gone

    @property
    def head(self):
        return self.seat == 0

    def _open_epoch(self, number, t):
        self.epoch = number
        self.phase = RUN
        self._reset_epoch(t)
        self.stats["epochs"] += 1

    # ------------------------------------------------------------ from my console
    def on_local(self, p, dst_ip, t):
        k = p[0] if p else 0
        if k == PAD:
            return self._local_token(p, t)
        if k == SYNC:
            return self._local_sync(p, t)
        if k == SLEEP:
            return self._local_sleep(t)
        if k == AWAKE:
            return self._local_awake(t)
        if k == LINK and self.phase != IDLE:
            self._no_session()             # my console is looking for others again
        return [("net", bytes(dst_ip), bytes(p))]

    def _local_sync(self, p, t):
        order = sync_order(p)
        if order is None or self.me not in order:
            self.stats["odd_sync"] += 1
            return []
        tag = sync_tag(p, self.delay)
        if order[0] == self.me:            # my console is the head and says so every frame until it comes back
            if tag != self.tag or self.phase not in (SYNCING, RUN):
                self._session(p, order, tag, t)
            if self._all_answered():
                return [("game", bytes(p))]
            return self._ask_sites(SYNC_ASK, bytes(p))
        if tag == self.tag and self.phase != IDLE:
            return self._tell_driver(SYNC_DONE)
        return self._joined(p, order, tag, t)

    def _joined(self, p, order, tag, t):
        self._session(p, order, tag, t)
        # A non-head that passes a Sync on starts sampling immediately (state 0xC, not 0x11), and it only
        # remembers its last 3 samples. With a delay of 4 frames the first one is gone before the head's first
        # message can get here, so do not wait for it: the first epoch is always number 1.
        self._open_epoch(1, t)
        return self._tell_driver(SYNC_DONE) + self._ask(0, t)

    def _local_sleep(self, t):
        if self.n < 2:
            self.stats["packet_without_session"] += 1
            return []
        if self.phase == RUN:
            self.phase = SLEEPING
            self._reset_answers()
        if not self.head:
            return self._tell_driver(SLEEP_DONE)
        if self._all_answered():
            return [("game", SLEEP_BACK)]
        return self._ask_sites(SLEEP_ASK)

    def _local_awake(self, t):
        if self.n < 2:
            self.stats["packet_without_session"] += 1
            return []
        if not self.head:
            if self.phase == RUN:          # passed on just before the race began, seen here just after: no news
                self.stats["late_local_awake"] += 1
                return []
            if self.phase != WAKING:
                self._reset_answers()
            self.phase = WAKING
            return self._tell_driver(AWAKE_DONE)
        if self.phase != WAKING:
            self.phase = WAKING
            self._reset_answers()
        if self.back_t is not None:
            self.since_back += 1
        return self._awake_back(t) if self._all_answered() else self._ask_sites(AWAKE_ASK)

    def _awake_back(self, t):
        """Give the head its Awake back - exactly once. A second one reaching it after its race has begun would cost
        it a race frame. Only if it plainly goes on asking was the first one lost."""
        if self.back_t is not None and (self.since_back < 8 or t - self.back_t < 0.1):
            return []
        self.back_t = t
        self.since_back = 0
        return [("game", AWAKE_BACK)]

    def _local_token(self, p, t):
        """My console says which pads it sampled: the head by itself, the others in answer to _ask."""
        if self.n < 2 or len(p) < 24 or p[1] >> 4 != 1:
            self.stats["odd_local_token"] += 1
            return []
        f8 = p[3]
        if self.head and self.phase in (SYNCING, WAKING):
            if f8 > self.delay:            # it cannot be further than that without anybody's pads
                self.stats["odd_local_token"] += 1
                return []
            self._open_epoch(self.epoch + 1, t)
            early, self.early = self.early, {}
            for m in early.values():
                self.on_pad(m, t)          # nothing can be finished yet: my own frames are stored below
        elif self.phase != RUN:
            self.stats["token_outside_run"] += 1
            return []
        step = (f8 - self.last) & 255 if self.last >= 0 else f8 + 1
        if step >= 128:
            self.stats["old_local_token"] += 1
            return []
        if step == 0:
            return self._still_waiting(t)
        f = self.last + step
        if self.head or self.own_check:
            self.checks[self.seat].setdefault(f, bytes(p[4:8]))
        self.ahead.setdefault(f, (bytes(p[8:16]), p[2] & 1))
        if self.head and p[1] & 15 and step > 1:
            self.ahead.setdefault(f - 1, (bytes(p[16:24]), p[2] & 1))     # its own token also has the frame before
        return self._advance(t)

    def _advance(self, t):
        """Take over my console's samples in order; ask for the next, or for the missing one."""
        out = []
        before = self.last
        while self.ahead:
            f = self.last + 1
            got = self.ahead.pop(f, None)
            if got is None:
                if max(self.ahead) - f < REMEMBERED:
                    break                  # it still knows that one: ask
                # It has forgotten it, so nobody will ever know. Any value will do that is the same for everybody.
                got = self.data[self.seat].get(f - 1) or (NO_PADS, 0)
                self.stats["made_up"] += 1
            if f < 2:
                got = (NO_PADS, got[1])    # always empty in the game; an answer can still show an older sample
            self.data[self.seat][f] = got
            self.last = f
        if self.last > before:
            self.new_t = t
            self.asked = 0
            out += self._pads_out(t)
            if self.second_copy is not None:
                self.copy_at = t + self.second_copy
        if not self.head or self.ahead:
            out += self._ask(self.last + 1, t)
        return out + self._finish(t)

    def _still_waiting(self, t):
        """My console repeated its last answer: it is blocked, waiting for the others' pads."""
        self.stats["repeats"] += 1
        out = []
        if t - self.handed_t >= self.hand_again:
            out += self._hand_over_again(t)
        if not self.head:
            # Repeating it wiped the question for the next frame it was holding, so ask again.
            out += self._ask(self.last + 1, t)
        return out

    # ------------------------------------------------------------ to my console
    def _ask(self, f, t):
        self.fed_t = t
        return [("game", bytes((PAD, 1, 0, f & 255)) + F0)]     # no entries yet, one hop left: it must answer

    def _finished(self, f):
        b = bytearray(8 + 16 * self.n)
        b[0] = PAD
        b[1] = self.n << 4                 # complete, no hops left: the console keeps it and sends nothing
        b[3] = f & 255
        b[4:8] = self.checks[0].get(f, F0)
        for s in range(self.n):
            pads, sleep = self.data[s][f]
            before = self.data[s].get(f - 1)
            if sleep:
                b[2] |= 1 << s
            b[8 + 16 * s:16 + 16 * s] = pads
            if before is not None:
                b[16 + 16 * s:24 + 16 * s] = before[0]
        return ("game", bytes(b))

    def _finish(self, t):
        out = []
        while self._have_all():
            out.append(self._finished(self.done))
            if out[-1][1][2] == (1 << self.n) - 1:
                self.ending = True
            self.handed_t = t
            self._compare(self.done)
            self.done += 1
            old = self.done - 2 * self.window - 2
            for d in self.data:
                d.pop(old, None)
            for d in self.checks:
                d.pop(old - 64, None)
        return out

    def _have_all(self):
        empty = []
        for s, d in enumerate(self.data):
            if self.done not in d:
                if s not in self.closed or self.done <= self.final[s]:
                    return False
                empty.append(s)
        for s in empty:
            self.data[s][self.done] = (NO_PADS, 1)   # it has left: nothing pressed, and ready to sleep whenever we are
        if 0 in empty and self.epoch % 2 == 0:       # even epochs are menus
            self.data[0][self.done] = (self.data[self._stand_in(empty)][self.done][0], 1)
        return True

    def _hand_over_again(self, t):
        """If my console has been given all it is waiting for, one of those packets got lost: repeat them."""
        first = max(0, self.last - (self.delay - 1))
        if self.done <= first:
            return []                      # it really is waiting for somebody
        self.handed_t = t
        self.stats["handed_over_again"] += 1
        return [self._finished(f) for f in range(first, self.done)]

    def _store(self, seat, f, pads, sleep):
        d = self.data[seat]
        if f not in d and f >= self.done:
            d[f] = (pads, sleep)

    def _compare(self, f):
        # Somebody who is gone may have had a last button that never reached the others.
        known = [None if s in self.gone else c.get(f) for s, c in enumerate(self.checks)]
        have = set(v for v in known if v is not None)
        if len(have) > 1:
            self.stats["check_differs"] += 1
            if self.desync is None:
                self.desync = (self.epoch, f, known)

    def _give(self, what, t):
        """Hand a Sleep or Awake to my console, not too often: a loading game keeps them all for later."""
        if t - self.given_t < self.give_every:
            return []
        self.given_t = t
        return [("game", what)]

    # ------------------------------------------------------------ to the other sites
    def _ask_sites(self, what, extra=b""):
        m = CTL.pack(M_CTL, self.seat << 4 | what, self.tag, self.epoch) + extra
        return [("pad", ip, m) for s, ip in enumerate(self.order) if s != self.seat and s not in self.answers and s not in self.gone]

    def _tell_driver(self, what):
        to = self.driver
        if to == self.seat:
            return []
        return [("pad", self.order[to], CTL.pack(M_CTL, self.seat << 4 | what, self.tag, self.epoch))]

    def _drive(self, t):
        """The head is gone and I am the lead: my Site does what its console did. My own console is one of the
        others and takes the same packets from me as it would have taken from the ring."""
        if self.phase == RUN:
            return self._give(GIVE_SLEEP, t) if self.ending else []
        if self.phase not in (SLEEPING, WAKING):
            return []
        if not self._all_answered():
            if t - self.drive_t < self.give_every:
                return []
            self.drive_t = t
            return self._ask_sites(SLEEP_ASK if self.phase == SLEEPING else AWAKE_ASK)
        if self.phase == SLEEPING:
            return self._give(GIVE_AWAKE, t)
        self._open_epoch(self.epoch + 1, t)          # the others follow when my first pads arrive
        return self._ask(0, t)

    def _pads_out(self, t):
        self.sent_t = t
        return self._to_all(self._pads_message(self.seat, self.last, 0))

    def _pads_message(self, seat, f, more_flags):
        mine = self.data[seat]
        count = 0
        while count < self.window and f - count in mine:
            count += 1
        frames = range(f, f - count, -1)
        ports = sleep = 0
        for k, x in enumerate(frames):
            pads, asks = mine[x]
            sleep |= asks << k
            for port in range(4):
                if pads[2 * port:2 * port + 2] != b"\0\0":
                    ports |= 1 << port
        check = self.checks[seat].get(f) if not more_flags else None
        m = bytearray(HDR.pack(M_PADS, seat << 4 | (count - 1), self.tag, self.epoch, f,
                               check if check is not None else F0, ports,
                               (F_CHECK_KNOWN if check is not None else 0) | more_flags, sleep))
        for x in frames:
            for port in range(4):
                if ports >> port & 1:
                    m += mine[x][0][2 * port:2 * port + 2]
        return bytes(m)

    def _to_all(self, m):
        return [("pad", ip, m) for s, ip in enumerate(self.order) if s != self.seat and s not in self.gone]

    # ------------------------------------------------------------ from the other sites
    def on_pad(self, m, t):
        """A message from another player's Site."""
        if len(m) >= CTL.size and m[0] == M_CTL:
            return self._control(m, t)
        if len(m) < HDR.size or m[0] != M_PADS:
            self.stats["bad_message"] += 1
            return []
        kind, sc, tag, epoch, newest, check, ports, flags, sleep = HDR.unpack_from(m)
        seat, count = sc >> 4, (sc & 15) + 1
        if flags & (F_HAVE | F_FINAL):
            return self._about_gone(m, seat, count, tag, epoch, newest, ports, flags, sleep, t)
        if tag == self.tag and seat in self.frozen:
            self.stats["from_the_gone"] += 1
            return []
        per = 2 * bin(ports & 15).count("1")
        if tag != self.tag or seat >= self.n or seat == self.seat:
            self.stats["other_session"] += 1
            return []
        if len(m) != HDR.size + per * count or newest + 1 < count or newest > 0x7FFFFFFF:
            self.stats["bad_message"] += 1
            return []
        if epoch < self.epoch:
            self.stats["old_epoch"] += 1
            return []
        out = []
        if epoch > self.epoch:
            if self.head:                  # only my own console's restart opens an epoch here
                if epoch == self.epoch + 1 and self.phase in (SYNCING, WAKING):
                    self.early[seat] = bytes(m)
                else:
                    self.stats["epoch_from_nowhere"] += 1
                return []
            if self.phase != WAKING:       # the head restarts only after my console has passed the Awake on
                self.stats["epoch_from_nowhere"] += 1
                return []
            self._open_epoch(epoch, t)
            out += self._ask(0, t)
        elif self.phase != RUN:
            return []
        self._store_all(m, seat, count, newest, ports, sleep)
        if flags & F_CHECK_KNOWN:
            self.checks[seat][newest] = bytes(check)
        return out + self._finish(t)

    def _store_all(self, m, seat, count, newest, ports, sleep):
        off = HDR.size
        for k in range(count):
            pads = bytearray(8)
            for port in range(4):
                if ports >> port & 1:
                    pads[2 * port:2 * port + 2] = m[off:off + 2]
                    off += 2
            self._store(seat, newest - k, bytes(pads), sleep >> k & 1)

    # ------------------------------------------------------------ a player leaves
    def drop(self, ip, t):
        """The room says this player is gone for good. Call it at every Site; the moments may differ."""
        ip = bytes(ip)
        if self.n < 2 or ip == self.me or ip not in self.order or self.order.index(ip) in self.gone:
            return []
        s = self.order.index(ip)
        self.gone.add(s)
        self.early.pop(s, None)
        self.stats["dropped"] += 1
        return self._settle(t)

    def _settle(self, t):
        """Repeated until everybody agrees what the last frame of each player who left was."""
        self.drop_t = t
        out = []
        for s in sorted(self.gone - self.closed):
            if self.seat == self.lead:
                self.frozen.add(s)
                have = self.haves.setdefault(s, set())
                waiting = [x for x in range(self.n) if x != self.seat and x not in self.gone and x not in have]
                if waiting:
                    m = CTL.pack(M_CTL, self.seat << 4 | DROP_ASK, self.tag, self.epoch) + bytes((s,))
                    out += [("pad", self.order[x], m) for x in waiting]
                elif self.phase in (RUN, SLEEPING):
                    # While the consoles wake up nothing is closed: that could finish a frame of the race before,
                    # and it would reach a console that has just begun anew. The next race begins with it.
                    if self.phase == SLEEPING:
                        self.stats["closed_asleep"] += 1
                    self.closed.add(s)
                    self.final[s] = self._newest(s)
                    out += self._to_all(self._last_words(s, F_FINAL)) + self._finish(t)
                else:
                    self.stats["closing_put_off"] += 1
            elif s in self.frozen:
                out.append(("pad", self.order[self.lead], self._last_words(s, F_HAVE)))
        return out

    def _newest(self, s):
        """The newest frame of that seat with nothing missing before it, -1 if there is none."""
        f = self.done - 1
        while f + 1 in self.data[s]:
            f += 1
        return f

    def _last_words(self, s, flag):
        f = self.final[s] if flag == F_FINAL else self._newest(s)
        if f < 0:
            m = HDR.pack(M_PADS, s << 4, self.tag, self.epoch, 0, F0, 0, flag | F_NONE, 0)
        else:
            m = self._pads_message(s, f, flag)
        return m + bytes((self.seat,))

    def _about_gone(self, m, s, count, tag, epoch, newest, ports, flags, sleep, t):
        per = 2 * bin(ports & 15).count("1")
        sender = m[-1]
        if tag != self.tag or s >= self.n or s == self.seat or sender >= self.n or sender in (s, self.seat):
            self.stats["other_session"] += 1
            return []
        if len(m) != HDR.size + per * count + 1 or newest + 1 < count or newest > 0x7FFFFFFF:
            self.stats["bad_message"] += 1
            return []
        if epoch != self.epoch or self.phase not in (RUN, SLEEPING):
            self.stats["old_epoch"] += 1
            return []
        if flags & F_HAVE:
            if self.seat != self.lead or s not in self.gone:
                return []
            if s in self.closed:           # it did not hear the end of it
                return [("pad", self.order[sender], self._last_words(s, F_FINAL))]
            if not flags & F_NONE:
                self._store_all(m, s, count, newest, ports, sleep)
            self.haves.setdefault(s, set()).add(sender)
            return self._settle(t)
        if s in self.closed:
            return []
        # I am the lead myself now, and this is the answer to my question: the lead before me had settled it.
        settled_before = self.seat == self.lead and self.lead_has_moved and s in self.gone and sender not in self.gone
        if sender != self.lead and not settled_before:
            return []
        if settled_before:
            self.stats["settled_before"] += 1
        self.gone.add(s)
        self.frozen.add(s)
        if not flags & F_NONE:
            self._store_all(m, s, count, newest, ports, sleep)
        self.closed.add(s)
        self.final[s] = -1 if flags & F_NONE else newest
        return (self._to_all(self._last_words(s, F_FINAL)) if settled_before else []) + self._finish(t)

    def _control(self, m, t):
        kind, sw, tag, epoch = CTL.unpack_from(m)
        seat, what = sw >> 4, sw & 15
        if what == SYNC_ASK:
            return self._sync_asked(bytes(m[CTL.size:]), tag, t)
        if tag != self.tag or self.n < 2 or seat >= self.n or seat == self.seat:
            self.stats["other_session"] += 1
            return []
        if what == SYNC_DONE:
            if self.head and self.phase == SYNCING:
                self.answers.add(seat)     # the head is given its Sync back when it next sends it
            return []
        if epoch != self.epoch:
            self.stats["old_epoch"] += 1
            return []
        if what == DROP_ASK:
            if seat == self.lead and self.phase in (RUN, SLEEPING) and len(m) == CTL.size + 1 and m[-1] < self.n and m[-1] not in (self.seat, seat):
                s = m[-1]
                self.gone.add(s)
                self.frozen.add(s)
                if s not in self.closed:
                    return [("pad", self.order[seat], self._last_words(s, F_HAVE))]
                if self.lead_has_moved:    # the lead before this one had settled it
                    self.stats["told_what_was_settled"] += 1
                    return [("pad", self.order[seat], self._last_words(s, F_FINAL))]
            return []
        if what in (SLEEP_ASK, AWAKE_ASK) and seat == self.driver:
            if what == SLEEP_ASK:
                # It asks only when every console wants to sleep, so it is right for this epoch.
                if self.phase == RUN:
                    return self._give(GIVE_SLEEP, t)
                return self._tell_driver(SLEEP_DONE)
            if self.phase == SLEEPING:
                return self._give(GIVE_AWAKE, t)
            if self.phase == WAKING:
                return self._tell_driver(AWAKE_DONE)
        elif what == SLEEP_DONE and self.seat == self.driver and self.phase == SLEEPING:
            self.answers.add(seat)
            if self.head and self._all_answered():
                return [("game", SLEEP_BACK)]
        elif what == AWAKE_DONE and self.seat == self.driver and self.phase == WAKING:
            self.answers.add(seat)
            if self.head and self._all_answered():
                return self._awake_back(t)
        return []

    def _sync_asked(self, p, asked_tag, t):
        order = sync_order(p)
        if order is None or self.me not in order or order[0] == self.me:
            self.stats["odd_sync"] += 1
            return []
        tag = sync_tag(p, self.delay)
        if tag != asked_tag:
            self.stats["other_delay"] += 1  # its game runs with another input delay
            return []
        if tag == self.tag and self.phase != IDLE:
            return self._tell_driver(SYNC_DONE)
        j = self.joining
        if j is None or j[0] != tag or t - j[2] > 1.0:
            self.joining = [tag, t, t]
            return [("game", p)]
        if t - j[1] >= self.assume_joined:
            # It answers a Sync only once, and that answer must have got lost on its way out of the game.
            self.stats["assumed_joined"] += 1
            return self._joined(p, order, tag, t)
        if t - j[2] < self.give_every:
            return []
        j[2] = t
        return [("game", p)]

    def on_net(self, p, t):
        """A game payload that came over the network as itself: only Link and Halt do."""
        k = p[0] if p else 0
        if k in (SYNC, PAD, SLEEP, AWAKE):
            self.stats["bare_race_packet"] += 1
            return []
        return [("game", bytes(p))]

    # ------------------------------------------------------------ time
    def on_tick(self, t):
        """Call this every few milliseconds."""
        out = []
        if self.n >= 2 and not self.head and self.seat == self.driver:
            out += self._drive(t)
        if self.phase not in (RUN, SLEEPING):
            return out
        if self.gone != self.closed and t - self.drop_t >= self.drop_every:
            out += self._settle(t)
        if self.last >= 0:
            if self.copy_at is not None and t >= self.copy_at:
                self.copy_at = None
                out += self._pads_out(t)
            elif t - self.sent_t >= (self.resend if self.phase == RUN else 4 * self.resend) and t - self.new_t < 10.0:
                out += self._pads_out(t)
        if self.phase == RUN:
            if (not self.head or self.ahead) and t - self.fed_t >= self.ask_again:
                self.asked += 1
                out += self._ask(self.last + 1, t)
                if self.asked >= 3 and self.delay > REMEMBERED:
                    # Perhaps it has forgotten that frame. The newest one it can have reached would tell.
                    f = self.last + self.delay
                    out.append(("game", bytes((PAD, 1, 0, f & 255)) + F0))
            if t - max(self.new_t, self.handed_t) >= 2 * self.hand_again:
                out += self._hand_over_again(t)
        return out


class FilterSite(object):
    """The game's own ring over the network, minus stray awakes. A Sync is repeated, because it is passed on once."""

    def __init__(self, my_ip, rearm=0.06, sync_every=0.030, sync_for=4.5, **ignored):
        self.me = bytes(my_ip)
        self.rearm, self.sync_every, self.sync_for = rearm, sync_every, sync_for
        self.stats = collections.Counter()
        self.desync = None
        self.phase, self.n, self.seat, self.epoch, self.last, self.done = IDLE, 0, None, 0, -1, 0
        self.awake_given = None
        self.last_local_awake = -1.0
        self.sync_out = None

    def on_local(self, p, dst_ip, t):
        k = p[0] if p else 0
        if k == LINK:
            self.phase, self.sync_out = IDLE, None
        elif k == SYNC:
            order = sync_order(p)
            if order and self.me in order and self.phase != SYNCING:
                self.n, self.seat, self.phase = len(order), order.index(self.me), SYNCING
                self.stats["sessions"] += 1
                if self.seat:
                    self.sync_out = [bytes(dst_ip), bytes(p), t + self.sync_every, t + self.sync_for]
        elif k == AWAKE:
            if self.phase != WAKING:
                self.phase, self.awake_given = WAKING, None
            self.last_local_awake = t
        elif k == SLEEP:
            self.phase = SLEEPING
        elif k == PAD and self.seat == 0 and self.phase in (SYNCING, WAKING):
            self.phase = RUN
        return [("net", bytes(dst_ip), bytes(p))]

    def on_net(self, p, t):
        k = p[0] if p else 0
        if k == PAD and self.seat and self.phase != IDLE:
            self.phase, self.sync_out = RUN, None
        elif k == AWAKE and self.n >= 2:
            if p[2] != 0:                  # on its way round: only for a console that is not racing yet
                ok = self.phase in (SLEEPING, WAKING)
            else:                          # it has been round: the head takes exactly one
                ok = self.phase == WAKING and (self.awake_given is None
                                               or self.last_local_awake > self.awake_given + self.rearm)
                if ok:
                    self.awake_given = t
            if not ok:
                self.stats["stray_awake"] += 1
                return []
        return [("game", bytes(p))]

    def on_pad(self, m, t):
        return []

    def drop(self, ip, t):
        return []

    def on_tick(self, t):
        s = self.sync_out
        if s is None or t < s[2]:
            return []
        if t >= s[3]:
            self.sync_out = None
            return []
        s[2] = t + self.sync_every
        self.stats["sync_repeats"] += 1
        return [("net", s[0], s[1])]


def make_site(mode, my_ip, **kw):
    return FilterSite(my_ip, **kw) if mode == "filter" else Site(my_ip, **kw)
