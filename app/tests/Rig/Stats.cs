using System;
using System.Collections.Generic;
using System.Globalization;

namespace Ddo.Tests
{
    /// <summary>
    /// Collects delay samples (microseconds) and answers percentiles. Keeps every sample up to a
    /// limit, then keeps a uniform reservoir, so a long soak does not eat memory while min, max,
    /// mean and count stay exact.
    /// </summary>
    public sealed class DelaySeries
    {
        private readonly int limit;
        private readonly List<long> samples;
        private readonly Random random = new Random(12345);
        private long count;
        private long sum;
        private long min = long.MaxValue;
        private long max = long.MinValue;
        private bool sorted;

        public DelaySeries() : this(200000) { }

        public DelaySeries(int limit)
        {
            this.limit = Math.Max(16, limit);
            samples = new List<long>();
        }

        public long Count { get { return count; } }
        public long MinUs { get { return count == 0 ? 0 : min; } }
        public long MaxUs { get { return count == 0 ? 0 : max; } }
        public double MeanUs { get { return count == 0 ? 0 : (double)sum / count; } }

        public void Add(long valueUs)
        {
            count++;
            sum += valueUs;
            if (valueUs < min) min = valueUs;
            if (valueUs > max) max = valueUs;
            if (samples.Count < limit)
            {
                samples.Add(valueUs);
                sorted = false;
            }
            else
            {
                // reservoir sampling: each of the count samples stays with probability limit/count
                long pick = (long)(random.NextDouble() * count);
                if (pick < limit)
                {
                    samples[(int)pick] = valueUs;
                    sorted = false;
                }
            }
        }

        public void AddAll(DelaySeries other)
        {
            if (other == null) return;
            for (int i = 0; i < other.samples.Count; i++) Add(other.samples[i]);
        }

        /// <summary>Nearest-rank percentile, p in 0..100. 0 when there are no samples.</summary>
        public long PercentileUs(double p)
        {
            if (samples.Count == 0) return 0;
            if (!sorted)
            {
                samples.Sort();
                sorted = true;
            }
            if (p <= 0) return samples[0];
            if (p >= 100) return samples[samples.Count - 1];
            int rank = (int)Math.Ceiling(p / 100.0 * samples.Count);
            if (rank < 1) rank = 1;
            if (rank > samples.Count) rank = samples.Count;
            return samples[rank - 1];
        }

        /// <summary>"p50 20.0 / p95 21.0 / p99 22.0 / max 23.0 ms".</summary>
        public string Describe()
        {
            return "p50 " + Num.Ms(PercentileUs(50)) + " / p95 " + Num.Ms(PercentileUs(95)) + " / p99 " + Num.Ms(PercentileUs(99))
                + " / max " + Num.Ms(MaxUs) + " ms";
        }
    }

    /// <summary>Number formatting that does not depend on the PC's regional settings.</summary>
    public static class Num
    {
        public static string Ms(long microseconds)
        {
            return (microseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        }

        public static string F1(double value)
        {
            return value.ToString("0.0", CultureInfo.InvariantCulture);
        }

        public static string F2(double value)
        {
            return value.ToString("0.00", CultureInfo.InvariantCulture);
        }

        public static string F3(double value)
        {
            return value.ToString("0.000", CultureInfo.InvariantCulture);
        }

        public static string I(long value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        public static double Percent(long part, long whole)
        {
            return whole <= 0 ? 0 : 100.0 * part / whole;
        }
    }

    /// <summary>
    /// What one fake console measured about the game-data stream from one other console:
    /// delivery, duplicates, reordering, one-way delay and the longest silence.
    /// A stream is a run of datagrams with sequence numbers 1, 2, 3 ... and a send timestamp.
    /// </summary>
    public sealed class StreamMeter
    {
        private const int WindowBits = 4096;
        private readonly ulong[] window = new ulong[WindowBits / 64];
        private long highest;
        private long lastArrivalUs = -1;

        /// <summary>Different datagrams that arrived (each sequence number counted once).</summary>
        public long Unique;
        /// <summary>Arrivals of a sequence number that had already arrived.</summary>
        public long Duplicates;
        /// <summary>Arrivals with a sequence number below the highest seen so far (late, not repeated).</summary>
        public long Reordered;
        /// <summary>Arrivals so old that the meter could not tell duplicate from late (outside its 4096 window).</summary>
        public long TooOld;
        public long HighestSequence { get { return highest; } }
        /// <summary>One-way delay of every unique arrival: receive time minus the sender's timestamp.</summary>
        public readonly DelaySeries Delay = new DelaySeries();
        /// <summary>Longest time between two arrivals in a row, in microseconds.</summary>
        public long LongestGapUs;
        public long FirstArrivalUs = -1;
        public long LastArrivalUs { get { return lastArrivalUs; } }

        public void OnArrival(long sequence, long sentUs, long nowUs)
        {
            if (sequence <= 0) return;
            if (sequence <= highest - WindowBits)
            {
                TooOld++;
                return;
            }
            if (sequence > highest)
            {
                long advance = sequence - highest;
                if (advance >= WindowBits)
                {
                    Array.Clear(window, 0, window.Length);
                }
                else
                {
                    for (long s = highest + 1; s <= sequence; s++) ClearBit(s);
                }
                highest = sequence;
            }
            else
            {
                if (GetBit(sequence))
                {
                    Duplicates++;
                    return;
                }
                Reordered++;
            }
            SetBit(sequence);
            Unique++;
            Delay.Add(nowUs - sentUs);
            if (lastArrivalUs >= 0)
            {
                long gap = nowUs - lastArrivalUs;
                if (gap > LongestGapUs) LongestGapUs = gap;
            }
            else
            {
                FirstArrivalUs = nowUs;
            }
            lastArrivalUs = nowUs;
        }

        /// <summary>Sequence numbers up to the highest seen that never arrived.</summary>
        public long MissingBelowHighest { get { return highest - Unique; } }

        private bool GetBit(long s)
        {
            int i = (int)(s % WindowBits);
            return (window[i >> 6] & (1UL << (i & 63))) != 0;
        }

        private void SetBit(long s)
        {
            int i = (int)(s % WindowBits);
            window[i >> 6] |= 1UL << (i & 63);
        }

        private void ClearBit(long s)
        {
            int i = (int)(s % WindowBits);
            window[i >> 6] &= ~(1UL << (i & 63));
        }
    }

    /// <summary>The numbers of one direction of one pair, after a run: what A sent to B and what B measured.</summary>
    public sealed class PairResult
    {
        public int From;
        public int To;
        public long Sent;
        public long Unique;
        public long Duplicates;
        public long Reordered;
        public long LongestGapUs;
        public DelaySeries Delay;

        public long Missing { get { return Sent - Unique; } }
        public double DeliveryPercent { get { return Num.Percent(Unique, Sent); } }
    }

    /// <summary>All ordered pairs of a run, with the totals scenarios assert on.</summary>
    public sealed class RunTotals
    {
        public readonly List<PairResult> Pairs = new List<PairResult>();
        public long Sent;
        public long Unique;
        public long Duplicates;
        public long Reordered;
        public long LongestGapUs;
        public readonly DelaySeries Delay = new DelaySeries();
        public double WorstPairDeliveryPercent = 100;
        public int WorstFrom = -1;
        public int WorstTo = -1;

        public long Missing { get { return Sent - Unique; } }
        public double DeliveryPercent { get { return Num.Percent(Unique, Sent); } }

        public void Add(PairResult p)
        {
            Pairs.Add(p);
            Sent += p.Sent;
            Unique += p.Unique;
            Duplicates += p.Duplicates;
            Reordered += p.Reordered;
            if (p.LongestGapUs > LongestGapUs) LongestGapUs = p.LongestGapUs;
            Delay.AddAll(p.Delay);
            if (p.Sent > 0 && p.DeliveryPercent < WorstPairDeliveryPercent)
            {
                WorstPairDeliveryPercent = p.DeliveryPercent;
                WorstFrom = p.From;
                WorstTo = p.To;
            }
        }

        public PairResult Find(int from, int to)
        {
            for (int i = 0; i < Pairs.Count; i++)
            {
                if (Pairs[i].From == from && Pairs[i].To == to) return Pairs[i];
            }
            return null;
        }

        public string Describe()
        {
            return "sent " + Num.I(Sent) + ", arrived " + Num.I(Unique) + " (" + Num.F3(DeliveryPercent) + "%), missing " + Num.I(Missing)
                + ", duplicates " + Num.I(Duplicates) + ", out of order " + Num.I(Reordered)
                + ", one-way delay " + Delay.Describe() + ", longest gap " + Num.Ms(LongestGapUs) + " ms";
        }
    }
}
