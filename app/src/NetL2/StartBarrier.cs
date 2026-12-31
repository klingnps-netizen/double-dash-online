using System;

namespace Ddo.NetL2
{
    /// <summary>What happened to the barrier, told to its owner (the frame switch) outside the barrier's lock.</summary>
    internal enum BarrierChange
    {
        ModeChanged = 0,
        Held = 1,
        Released = 2
    }

    /// <summary>
    /// The start barrier of CONTRACTS.md section 10. It owns the hold state and, in mode "dhcp", the
    /// one remembered address request. The frame switch asks it what to do with each request and
    /// collects the remembered request when it falls due (release, expiry, or a mode change).
    /// Thread-safe. Hold() and Release() may be called on this object or on the switch; both end up here.
    ///
    /// Two things are held, and only one of them can run out. The game waits less than half a minute for
    /// its address, so in mode "dhcp" that is given after BarrierMaxHoldMs at the latest (Expired): the game
    /// then searches by itself. Its frames stay on this PC until Release() all the same, or it would meet
    /// other early games while the room is still in the lobby. When the game leaves Online Race, or another
    /// visit begins, the address is held again like the first time.
    /// </summary>
    internal sealed class StartBarrier : IStartBarrier
    {
        private readonly object gate = new object();
        private BarrierMode mode = BarrierMode.HoldDhcp;
        /// <summary>From Hold() to Release().</summary>
        private bool armed;
        /// <summary>Armed, and the address has not been given because the time ran out.</summary>
        private bool holding;
        private long askedAtMs = -1;
        private bool answered;
        private long answeredAtMs = -1;
        /// <summary>The number (transaction id) of the DISCOVER that was answered last.</summary>
        private uint answeredId;
        /// <summary>
        /// The game has taken its address: it answers an offer with a REQUEST. A game whose player has gone back to its
        /// menus while it waited does not, and that silence is all there is to notice.
        /// </summary>
        private bool taken;
        private bool expired;
        /// <summary>The owner has been told that the game took its address early in this visit.</summary>
        private bool told;
        private byte[] pendingRequest;

        /// <summary>A DISCOVER repeated within this time is the same question again: the answer was lost.</summary>
        private const long RepeatMs = 15000;

        /// <summary>Set by the frame switch. Called after every Hold, Release and mode change, never under the lock.</summary>
        internal Action<BarrierChange> Changed;

        public BarrierMode Mode
        {
            get { lock (gate) { return mode; } }
            set
            {
                bool changed;
                lock (gate)
                {
                    changed = mode != value;
                    mode = value;
                }
                if (changed) Raise(BarrierChange.ModeChanged);
            }
        }

        public bool IsHolding { get { lock (gate) { return holding; } } }
        public long AskedAtMs { get { lock (gate) { return askedAtMs; } } }
        public bool Answered { get { lock (gate) { return answered; } } }
        public bool Expired { get { lock (gate) { return expired; } } }

        /// <summary>
        /// Arms the barrier. If the game is at this moment waiting for an address answer that was
        /// never given, that request (and the time it was first asked) is kept: forgetting it would
        /// leave the game unanswered until it happened to ask again.
        /// </summary>
        public void Hold()
        {
            lock (gate)
            {
                armed = true;
                holding = true;
                expired = false;
                told = false;
                answered = false;
                taken = false;
                if (pendingRequest == null) askedAtMs = -1;
            }
            Raise(BarrierChange.Held);
        }

        public void Release()
        {
            lock (gate)
            {
                armed = false;
                holding = false;
            }
            Raise(BarrierChange.Released);
        }

        /// <summary>Mode "dhcp" and holding: address requests are remembered, not answered.</summary>
        internal bool HoldsDhcp { get { lock (gate) { return holding && mode == BarrierMode.HoldDhcp; } } }

        /// <summary>
        /// Frames from the game towards the room are not forwarded (modes "dhcp" and "frames", from Hold() to
        /// Release(): also after the address had to be given early).
        /// </summary>
        internal bool HoldsGameFrames { get { lock (gate) { return armed && mode != BarrierMode.Off; } } }

        /// <summary>Frames from the room are not delivered to the game (mode "frames" while holding).</summary>
        internal bool HoldsPeerFrames { get { lock (gate) { return holding && mode == BarrierMode.HoldFrames; } } }

        internal bool HasPendingRequest { get { lock (gate) { return pendingRequest != null; } } }

        /// <summary>Everything the stage calculation needs, read in one go.</summary>
        internal struct State
        {
            public BarrierMode Mode;
            public bool Holding;
            /// <summary>The start has not been given yet (Hold() without Release()), in a mode that holds something.</summary>
            public bool BeforeStart;
            public bool HasPending;
            public bool Answered;
            /// <summary>When the game was last given its address.</summary>
            public long AnsweredAtMs;
            /// <summary>And it took it: the last answer was not just an offer.</summary>
            public bool Taken;
        }

        internal State Read()
        {
            State s = new State();
            lock (gate)
            {
                s.Mode = mode;
                s.Holding = holding;
                s.BeforeStart = armed && mode != BarrierMode.Off;
                s.HasPending = pendingRequest != null;
                s.Answered = answered;
                s.AnsweredAtMs = answeredAtMs;
                s.Taken = taken;
            }
            return s;
        }

        /// <summary>
        /// An address request arrived from the game. True: answer it now. False: it has been
        /// remembered and will come back from TakeDue. earlyNow is set once per visit, when the game takes an
        /// address it was offered because the hold had run out: from then on it searches by itself, before the
        /// start (the caller raises the BarrierExpired warning).
        /// </summary>
        internal bool OnRequest(byte[] requestFrame, long nowMs, out bool earlyNow)
        {
            earlyNow = false;
            lock (gate)
            {
                if (askedAtMs < 0) askedAtMs = nowMs;
                if (holding && mode == BarrierMode.HoldDhcp)
                {
                    if (nowMs - askedAtMs < Proto.BarrierMaxHoldMs)
                    {
                        pendingRequest = requestFrame;
                        return false;
                    }
                    holding = false;
                    expired = true;
                }
                pendingRequest = null;
                earlyNow = AnsweredLocked(requestFrame, nowMs);
                return true;
            }
        }

        /// <summary>
        /// True when this request begins another visit to Online Race although nothing said that the last one had
        /// ended (the player went back while the game had no address yet, or the game was reset): it asks for an
        /// address with another number, or long after it was given one. The number of a repeated question stays the same.
        /// </summary>
        internal bool IsNewVisit(byte[] requestFrame, long nowMs)
        {
            uint id, before;
            if (!DhcpAnswerer.ReadDiscover(requestFrame, out id)) return false;
            lock (gate)
            {
                if (pendingRequest != null) return DhcpAnswerer.ReadDiscover(pendingRequest, out before) && before != id;
                return answered && answeredAtMs >= 0 && (id != answeredId || nowMs - answeredAtMs > RepeatMs);
            }
        }

        /// <summary>True when the game has just taken an address that it was offered because the time ran out; once per visit.</summary>
        private bool AnsweredLocked(byte[] requestFrame, long nowMs)
        {
            answered = true;
            answeredAtMs = nowMs;
            uint id;
            taken = !DhcpAnswerer.ReadDiscover(requestFrame, out id);
            if (!taken) answeredId = id;
            if (!taken || !expired || told) return false;
            told = true;
            return true;
        }

        /// <summary>
        /// The remembered request, if it should be answered now: the barrier was released, the mode
        /// no longer holds address answers, or the hold ran out. Null otherwise. earlyNow as in OnRequest.
        /// </summary>
        internal byte[] TakeDue(long nowMs, out bool earlyNow)
        {
            earlyNow = false;
            lock (gate)
            {
                if (holding && mode == BarrierMode.HoldDhcp)
                {
                    if (pendingRequest == null || askedAtMs < 0) return null;
                    if (nowMs - askedAtMs < Proto.BarrierMaxHoldMs) return null;
                    holding = false;
                    expired = true;
                }
                byte[] due = pendingRequest;
                pendingRequest = null;
                if (due != null) earlyNow = AnsweredLocked(due, nowMs);
                return due;
            }
        }

        /// <summary>
        /// The game went away, a new one attached, or its player left Online Race: nothing is remembered about it.
        /// The start is still held if it was, and the next request gets the full time again.
        /// </summary>
        internal void ForgetGame()
        {
            lock (gate)
            {
                pendingRequest = null;
                askedAtMs = -1;
                answered = false;
                answeredAtMs = -1;
                taken = false;
                told = false;
                if (!armed) return;
                holding = true;
                expired = false;
            }
        }

        private void Raise(BarrierChange change)
        {
            Action<BarrierChange> handler = Changed;
            if (handler != null) handler(change);
        }
    }
}
