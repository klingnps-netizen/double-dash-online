using System;
using System.Collections.Generic;
using System.Windows;

namespace Ddo.Ui
{
    /// <summary>What a controller, the keyboard or the mouse can ask a page to do.</summary>
    public enum NavKey
    {
        None = 0,
        Up = 1,
        Down = 2,
        Left = 3,
        Right = 4,
        /// <summary>A / Enter / Space / click.</summary>
        Accept = 5,
        /// <summary>B / Esc.</summary>
        Back = 6,
        /// <summary>X on the controller (delete a character, copy the code).</summary>
        Extra1 = 7,
        /// <summary>Y on the controller (paste, copy the invite).</summary>
        Extra2 = 8
    }

    /// <summary>Keyboard editing keys that are not navigation.</summary>
    public enum EditKey
    {
        Backspace = 0,
        Delete = 1,
        Home = 2,
        End = 3,
        Paste = 4,
        Copy = 5
    }

    public enum InputKind
    {
        Keyboard = 0,
        Pad = 1,
        Mouse = 2
    }

    /// <summary>One reading of a controller. Stick values are -1..1, up and right positive.</summary>
    public struct PadSample
    {
        public bool Connected;
        public double StickX;
        public double StickY;
        public bool Up;
        public bool Down;
        public bool Left;
        public bool Right;
        public bool A;
        public bool B;
        public bool X;
        public bool Y;
    }

    /// <summary>
    /// Turns raw controller readings into menu steps, with the rules of our Sonic P-06 online mod
    /// (DESIGN 7.2): stick and d-pad count from 0.5; a held direction repeats after 0.45 s and then
    /// every 0.12 s; A chooses and B goes back on the press, not while held; the first reading after
    /// a page change (or after the window gets focus back) is only remembered, never acted on; and
    /// nothing at all happens while the window is not focused.
    /// </summary>
    public sealed class PadRepeater
    {
        public const double Threshold = 0.5;
        public const int FirstRepeatMs = 450;
        public const int NextRepeatMs = 120;

        private readonly IClock clock;
        private bool primed;
        private NavKey held = NavKey.None;
        private long nextRepeatAt;
        private bool a;
        private bool b;
        private bool x;
        private bool y;

        public PadRepeater(IClock clock)
        {
            if (clock == null) throw new ArgumentNullException("clock");
            this.clock = clock;
        }

        /// <summary>Call when a new page or dialog appears: the next reading is ignored.</summary>
        public void Reset()
        {
            primed = false;
        }

        /// <summary>Appends the steps this reading causes to output (usually none).</summary>
        public void Update(PadSample sample, bool windowFocused, IList<NavKey> output)
        {
            if (!windowFocused || !sample.Connected)
            {
                primed = false;
                held = NavKey.None;
                return;
            }

            NavKey direction = DirectionOf(sample);
            long now = clock.NowMs;
            if (!primed)
            {
                // First reading on this page: remember what is held so it cannot fire by itself.
                primed = true;
                a = sample.A;
                b = sample.B;
                x = sample.X;
                y = sample.Y;
                held = direction;
                nextRepeatAt = now + FirstRepeatMs;
                return;
            }

            if (direction != held)
            {
                held = direction;
                if (direction != NavKey.None)
                {
                    output.Add(direction);
                    nextRepeatAt = now + FirstRepeatMs;
                }
            }
            else if (direction != NavKey.None && now >= nextRepeatAt)
            {
                output.Add(direction);
                nextRepeatAt = now + NextRepeatMs;
            }

            if (sample.A && !a) output.Add(NavKey.Accept);
            if (sample.B && !b) output.Add(NavKey.Back);
            if (sample.X && !x) output.Add(NavKey.Extra1);
            if (sample.Y && !y) output.Add(NavKey.Extra2);
            a = sample.A;
            b = sample.B;
            x = sample.X;
            y = sample.Y;
        }

        /// <summary>The one direction a reading means: d-pad first, then the stick's stronger axis.</summary>
        public static NavKey DirectionOf(PadSample sample)
        {
            if (sample.Up) return NavKey.Up;
            if (sample.Down) return NavKey.Down;
            if (sample.Left) return NavKey.Left;
            if (sample.Right) return NavKey.Right;
            double ax = Math.Abs(sample.StickX);
            double ay = Math.Abs(sample.StickY);
            if (ax < Threshold && ay < Threshold) return NavKey.None;
            if (ay >= ax) return sample.StickY > 0 ? NavKey.Up : NavKey.Down;
            return sample.StickX > 0 ? NavKey.Right : NavKey.Left;
        }
    }

    /// <summary>
    /// Where the highlight goes when the player presses a direction: pure geometry over the
    /// rectangles of the things that can be highlighted. Items in line with the current one win
    /// (nearest first); if nothing is in line, the nearest item in that general direction.
    /// </summary>
    public static class FocusGrid
    {
        /// <summary>The index of the best candidate, or -1 if there is nothing that way.</summary>
        public static int Pick(Rect from, NavKey direction, IList<Rect> candidates)
        {
            if (candidates == null || from.IsEmpty) return -1;
            int best = -1;
            double bestScore = double.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                Rect to = candidates[i];
                if (to.IsEmpty || to.Width <= 0 || to.Height <= 0) continue;
                double score;
                if (!Score(from, to, direction, out score)) continue;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }
            return best;
        }

        private static bool Score(Rect from, Rect to, NavKey direction, out double score)
        {
            score = 0;
            double along;      // gap between the facing edges, in the direction of travel
            double across;     // gap between the two items sideways (0 = they are in line)
            double offCentre;  // how far the centres are apart sideways
            double fromCx = from.Left + from.Width / 2;
            double fromCy = from.Top + from.Height / 2;
            double toCx = to.Left + to.Width / 2;
            double toCy = to.Top + to.Height / 2;

            switch (direction)
            {
                case NavKey.Right:
                    if (toCx <= fromCx + 1 || to.Left < fromCx) return false;
                    along = Math.Max(0, to.Left - from.Right);
                    across = Gap(from.Top, from.Bottom, to.Top, to.Bottom);
                    offCentre = Math.Abs(toCy - fromCy);
                    break;
                case NavKey.Left:
                    if (toCx >= fromCx - 1 || to.Right > fromCx) return false;
                    along = Math.Max(0, from.Left - to.Right);
                    across = Gap(from.Top, from.Bottom, to.Top, to.Bottom);
                    offCentre = Math.Abs(toCy - fromCy);
                    break;
                case NavKey.Down:
                    if (toCy <= fromCy + 1 || to.Top < fromCy) return false;
                    along = Math.Max(0, to.Top - from.Bottom);
                    across = Gap(from.Left, from.Right, to.Left, to.Right);
                    offCentre = Math.Abs(toCx - fromCx);
                    break;
                case NavKey.Up:
                    if (toCy >= fromCy - 1 || to.Bottom > fromCy) return false;
                    along = Math.Max(0, from.Top - to.Bottom);
                    across = Gap(from.Left, from.Right, to.Left, to.Right);
                    offCentre = Math.Abs(toCx - fromCx);
                    break;
                default:
                    return false;
            }

            if (across <= 0)
            {
                score = along + offCentre * 0.01;
            }
            else
            {
                score = 100000 + along + across * 3 + offCentre * 0.01;
            }
            return true;
        }

        private static double Gap(double a0, double a1, double b0, double b1)
        {
            if (b0 >= a1) return b0 - a1;
            if (a0 >= b1) return a0 - b1;
            return 0;
        }
    }
}
