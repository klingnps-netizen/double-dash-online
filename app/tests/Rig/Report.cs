using System;
using System.Collections.Generic;
using System.Globalization;

namespace Ddo.Tests
{
    /// <summary>What the command line asked for. One set per process.</summary>
    public sealed class RigOptions
    {
        public int Seed = 20261230;
        public int Players = Proto.MaxPlayers;
        /// <summary>Full-length runs: the 10-minute soak, long live runs. Without it every scenario still runs, shortened.</summary>
        public bool Full;
        /// <summary>Simulated seconds of racing in the soak. 0 = 60 (600 with -full).</summary>
        public int SoakSeconds;
        /// <summary>Real seconds of racing in the live-socket scenarios. 0 = 6 (30 with -full).</summary>
        public int LiveSeconds;
        /// <summary>Chaos iterations. 0 = 500.</summary>
        public int ChaosIterations;
        /// <summary>Judge real-time gaps on real sockets (off by default: a busy PC makes them meaningless).</summary>
        public bool StrictTiming;
        public bool EchoLogs;
        /// <summary>Skip the scenarios that open real sockets.</summary>
        public bool NoSockets;

        public int SoakSecondsOrDefault { get { return SoakSeconds > 0 ? SoakSeconds : 600; } }
        public int LiveSecondsOrDefault { get { return LiveSeconds > 0 ? LiveSeconds : (Full ? 30 : 6); } }
        public int ChaosOrDefault { get { return ChaosIterations > 0 ? ChaosIterations : 500; } }

        public static RigOptions Parse(string[] args)
        {
            RigOptions o = new RigOptions();
            if (args == null) return o;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "-full") o.Full = true;
                else if (a == "-strict-timing") o.StrictTiming = true;
                else if (a == "-echo-logs") o.EchoLogs = true;
                else if (a == "-no-sockets") o.NoSockets = true;
                else if (a.StartsWith("-seed=", StringComparison.Ordinal)) o.Seed = Number(a, o.Seed);
                else if (a.StartsWith("-players=", StringComparison.Ordinal)) o.Players = Math.Max(2, Math.Min(Proto.MaxPlayers, Number(a, o.Players)));
                else if (a.StartsWith("-soak-seconds=", StringComparison.Ordinal)) o.SoakSeconds = Number(a, 0);
                else if (a.StartsWith("-live-seconds=", StringComparison.Ordinal)) o.LiveSeconds = Number(a, 0);
                else if (a.StartsWith("-chaos=", StringComparison.Ordinal)) o.ChaosIterations = Number(a, 0);
            }
            return o;
        }

        private static int Number(string argument, int fallback)
        {
            int at = argument.IndexOf('=');
            int value;
            if (at > 0 && int.TryParse(argument.Substring(at + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return value;
            return fallback;
        }
    }

    /// <summary>
    /// The lines one scenario prints. Every check prints its own line with its numbers:
    ///   PASS rig.scenario.check: numbers
    ///   FAIL rig.scenario.check: numbers
    ///   INFO rig.scenario: something measured but not judged
    /// Finish() throws if any check failed, which makes the test runner print the scenario's FAIL line.
    /// </summary>
    public sealed class Scn
    {
        private readonly string name;
        private readonly List<string> failed = new List<string>();
        private readonly bool quiet;
        private int passed;

        public readonly RigOptions Options;

        public Scn(string name, RigOptions options) : this(name, options, false) { }

        /// <summary>A quiet scenario prints nothing: the rig uses it to run a scenario against a deliberately broken package and see which checks catch it.</summary>
        public Scn(string name, RigOptions options, bool quiet)
        {
            this.name = name;
            this.quiet = quiet;
            Options = options ?? new RigOptions();
        }

        public string[] FailedChecks { get { return failed.ToArray(); } }

        public bool HasFailed(string check)
        {
            return failed.Contains(check);
        }

        public int Passed { get { return passed; } }
        public int Failed { get { return failed.Count; } }

        public void Info(string text)
        {
            if (!quiet) Console.WriteLine("INFO rig." + name + ": " + text);
        }

        public bool Check(string check, bool ok, string numbers)
        {
            if (!quiet) Console.WriteLine((ok ? "PASS rig." : "FAIL rig.") + name + "." + check + ": " + numbers);
            if (ok) passed++;
            else failed.Add(check);
            return ok;
        }

        public bool Equal(string check, long expected, long actual)
        {
            return Check(check, expected == actual, "expected " + Num.I(expected) + ", got " + Num.I(actual));
        }

        public bool Equal(string check, long expected, long actual, string what)
        {
            return Check(check, expected == actual, what + ": expected " + Num.I(expected) + ", got " + Num.I(actual));
        }

        public bool AtMost(string check, long actual, long limit, string unit)
        {
            return Check(check, actual <= limit, Num.I(actual) + " " + unit + " (limit " + Num.I(limit) + ")");
        }

        public bool AtLeast(string check, long actual, long floor, string unit)
        {
            return Check(check, actual >= floor, Num.I(actual) + " " + unit + " (at least " + Num.I(floor) + ")");
        }

        public bool Between(string check, double actual, double low, double high, string unit)
        {
            return Check(check, actual >= low && actual <= high, Num.F2(actual) + " " + unit + " (expected " + Num.F2(low) + " to " + Num.F2(high) + ")");
        }

        /// <summary>A step the scenario cannot go on without. Prints the line and stops the scenario if it failed.</summary>
        public void Must(string check, string problemOrNull)
        {
            if (problemOrNull == null)
            {
                Check(check, true, "ok");
                return;
            }
            Check(check, false, problemOrNull);
            Finish();
        }

        public void Finish()
        {
            if (failed.Count == 0) return;
            string list = string.Join(", ", failed.ToArray());
            if (list.Length > 300) list = list.Substring(0, 300) + "...";
            throw new CheckFailedException(failed.Count + " of " + (failed.Count + passed) + " checks failed: " + list);
        }

        // ---- checks every scenario ends with -------------------------------------------------------------

        /// <summary>
        /// Nothing escaped from a package, nothing was sent off this PC, no console was handed a frame
        /// it should never see, and no log line contains an address or a room code.
        /// </summary>
        public void CleanWorld(RigWorld world, string[] secretsThatMustNotBeLogged)
        {
            string[] faults = RigFaults.Take();
            Check("no_exceptions_escaped", faults.Length == 0, faults.Length == 0 ? "0" : faults.Length + ", first: " + faults[0]);
            if (world.Network != null) Equal("nothing_sent_to_foreign_address", 0, world.Network.ForeignCount);
            Equal("nothing_sent_off_this_pc", 0, world.RefusedOutsideSends);
            long unexpected = 0, conflicts = 0, checksum = 0, corrupt = 0, spoofed = 0;
            bool disconnected = false;
            RigStack[] all = world.Stacks;
            int leaks = 0;
            string firstLeak = null;
            for (int i = 0; i < all.Length; i++)
            {
                FakeDolphin d = all[i].Game;
                if (d != null)
                {
                    unexpected += d.UnexpectedFrames;
                    conflicts += d.AddressConflicts;
                    checksum += d.ChecksumErrors;
                    corrupt += d.DescriptionCorrupt;
                    spoofed += d.SpoofedData;
                    if (d.SawDisconnected) disconnected = true;
                }
                string[] lines = all[i].Log.Snapshot();
                for (int k = 0; k < lines.Length; k++)
                {
                    string why = LeakIn(lines[k], all, secretsThatMustNotBeLogged);
                    if (why == null) continue;
                    leaks++;
                    if (firstLeak == null) firstLeak = why;
                }
            }
            Check("consoles_saw_only_clean_frames", unexpected == 0 && conflicts == 0 && checksum == 0 && corrupt == 0 && spoofed == 0,
                "unexpected=" + unexpected + " address_conflicts=" + conflicts + " bad_checksums=" + checksum + " corrupt_downloads=" + corrupt + " spoofed=" + spoofed);
            Check("app_never_told_dolphin_disconnected", !disconnected, disconnected ? "a console received 'disconnected' (kills the real adapter)" : "0");
            Check("logs_hold_no_address_or_code", leaks == 0, leaks == 0 ? "0 lines" : leaks + " lines, first kind: " + firstLeak);
        }

        private static string LeakIn(string line, RigStack[] stacks, string[] secrets)
        {
            if (line == null) return null;
            for (int i = 0; i < stacks.Length; i++)
            {
                if (line.IndexOf(stacks[i].Address.ToString(), StringComparison.Ordinal) >= 0) return "a player's address";
            }
            if (secrets != null)
            {
                for (int i = 0; i < secrets.Length; i++)
                {
                    string s = secrets[i];
                    if (string.IsNullOrEmpty(s)) continue;
                    if (line.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return "a room code or invite";
                    string bare = s.Replace("-", "");
                    if (bare.Length >= 8 && line.IndexOf(bare, StringComparison.OrdinalIgnoreCase) >= 0) return "a room code or invite";
                }
            }
            return null;
        }

        public static string[] Secrets(RoomCreated created)
        {
            if (created == null) return new string[0];
            return new string[] { created.Code, created.Invite };
        }
    }
}
