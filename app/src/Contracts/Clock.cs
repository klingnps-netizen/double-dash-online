using System;
using System.Diagnostics;
using System.Threading;

namespace Ddo
{
    /// <summary>
    /// The only source of time for protocol logic. Never call DateTime.Now, Environment.TickCount or
    /// Stopwatch directly in code that has timeouts - take an IClock so tests can fake time.
    /// </summary>
    public interface IClock
    {
        /// <summary>Milliseconds on a clock that never goes backwards. Only differences mean anything.</summary>
        long NowMs { get; }
        /// <summary>Wall-clock time, for log lines only.</summary>
        DateTime UtcNow { get; }
    }

    /// <summary>
    /// Anything with time-based behaviour (retransmits, pings, timeouts, keepalives).
    /// The owner calls Tick() often (the app: every 5 ms from one timer thread; tests: after each
    /// step of the fake clock). Implementations must not create timer threads of their own for
    /// protocol logic, and Tick() must return quickly and never block on the network.
    /// </summary>
    public interface ITickable
    {
        void Tick();
    }

    public sealed class SystemClock : IClock
    {
        private readonly Stopwatch watch = Stopwatch.StartNew();

        public long NowMs { get { return watch.ElapsedMilliseconds; } }
        public DateTime UtcNow { get { return DateTime.UtcNow; } }
    }

    /// <summary>A clock that only moves when a test says so. Thread-safe.</summary>
    public sealed class FakeClock : IClock
    {
        private long nowMs;
        private readonly DateTime start;

        public FakeClock() : this(0) { }

        public FakeClock(long startMs)
        {
            nowMs = startMs;
            start = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        public long NowMs { get { return Interlocked.Read(ref nowMs); } }
        public DateTime UtcNow { get { return start.AddMilliseconds(Interlocked.Read(ref nowMs)); } }

        public void Advance(long ms)
        {
            if (ms < 0) throw new ArgumentOutOfRangeException("ms");
            Interlocked.Add(ref nowMs, ms);
        }
    }
}
