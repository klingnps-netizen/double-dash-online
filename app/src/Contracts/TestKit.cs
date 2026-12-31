using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Ddo
{
    /// <summary>Thrown by Check when a check fails. A test fails if it throws anything.</summary>
    public sealed class CheckFailedException : Exception
    {
        public CheckFailedException(string message) : base(message) { }
    }

    /// <summary>Assert-style checks for self-tests. Every method throws CheckFailedException on failure.</summary>
    public static class Check
    {
        public static void Fail(string what)
        {
            throw new CheckFailedException(what);
        }

        public static void True(bool condition, string what)
        {
            if (!condition) throw new CheckFailedException("expected true: " + what);
        }

        public static void False(bool condition, string what)
        {
            if (condition) throw new CheckFailedException("expected false: " + what);
        }

        public static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new CheckFailedException(what + ": expected <" + Show(expected) + "> but was <" + Show(actual) + ">");
            }
        }

        public static void NotEqual<T>(T notExpected, T actual, string what)
        {
            if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            {
                throw new CheckFailedException(what + ": did not expect <" + Show(actual) + ">");
            }
        }

        public static void IsNull(object value, string what)
        {
            if (value != null) throw new CheckFailedException(what + ": expected null but was <" + value + ">");
        }

        public static void NotNull(object value, string what)
        {
            if (value == null) throw new CheckFailedException(what + ": expected a value but was null");
        }

        public static void BytesEqual(byte[] expected, byte[] actual, string what)
        {
            if (expected == null && actual == null) return;
            if (expected == null || actual == null)
            {
                throw new CheckFailedException(what + ": one array is null");
            }
            if (expected.Length != actual.Length)
            {
                throw new CheckFailedException(what + ": length " + expected.Length + " expected, was " + actual.Length);
            }
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != actual[i])
                {
                    throw new CheckFailedException(what + ": first difference at byte " + i
                        + " (expected " + expected[i].ToString("x2") + ", was " + actual[i].ToString("x2") + ")");
                }
            }
        }

        public static void Contains(string haystack, string needle, string what)
        {
            if (haystack == null || needle == null || haystack.IndexOf(needle, StringComparison.Ordinal) < 0)
            {
                throw new CheckFailedException(what + ": <" + (haystack ?? "null") + "> does not contain <" + (needle ?? "null") + ">");
            }
        }

        /// <summary>Passes only if the action throws T (or a subclass).</summary>
        public static void Throws<T>(Action action, string what) where T : Exception
        {
            try
            {
                action();
            }
            catch (T)
            {
                return;
            }
            catch (Exception e)
            {
                throw new CheckFailedException(what + ": expected " + typeof(T).Name + " but got " + e.GetType().Name);
            }
            throw new CheckFailedException(what + ": expected " + typeof(T).Name + " but nothing was thrown");
        }

        private static string Show<T>(T value)
        {
            return value == null ? "null" : value.ToString();
        }
    }

    /// <summary>
    /// Runs named tests and prints one line each:
    ///   PASS suite.name (12 ms)
    ///   FAIL suite.name: message
    /// then "RESULT suite: 7 passed, 1 failed". Run() returns 0 when all passed, 1 otherwise -
    /// return it from Main so the build script sees failures.
    /// Arguments: any argument that does not start with '-' is a filter (run tests whose name
    /// contains it); "-list" prints the names and runs nothing.
    /// </summary>
    public sealed class TestRunner
    {
        private sealed class Entry
        {
            public string Name;
            public Action Body;
        }

        private readonly string suite;
        private readonly List<Entry> entries = new List<Entry>();

        public TestRunner(string suiteName)
        {
            suite = suiteName ?? "tests";
        }

        public void Add(string name, Action test)
        {
            if (name == null) throw new ArgumentNullException("name");
            if (test == null) throw new ArgumentNullException("test");
            Entry e = new Entry();
            e.Name = name;
            e.Body = test;
            entries.Add(e);
        }

        public int Run(string[] args)
        {
            List<string> filters = new List<string>();
            bool listOnly = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "-list") listOnly = true;
                    else if (!args[i].StartsWith("-", StringComparison.Ordinal)) filters.Add(args[i]);
                }
            }

            int passed = 0;
            int failed = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                Entry e = entries[i];
                if (!Matches(e.Name, filters)) continue;
                if (listOnly)
                {
                    Console.WriteLine(suite + "." + e.Name);
                    continue;
                }
                Stopwatch watch = Stopwatch.StartNew();
                try
                {
                    e.Body();
                    passed++;
                    Console.WriteLine("PASS " + suite + "." + e.Name + " (" + watch.ElapsedMilliseconds + " ms)");
                }
                catch (CheckFailedException ex)
                {
                    failed++;
                    Console.WriteLine("FAIL " + suite + "." + e.Name + ": " + ex.Message);
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine("FAIL " + suite + "." + e.Name + ": " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            if (listOnly) return 0;
            Console.WriteLine("RESULT " + suite + ": " + passed + " passed, " + failed + " failed");
            if (passed + failed == 0)
            {
                Console.WriteLine("FAIL " + suite + ": no tests ran");
                return 1;
            }
            return failed == 0 ? 0 : 1;
        }

        private static bool Matches(string name, List<string> filters)
        {
            if (filters.Count == 0) return true;
            for (int i = 0; i < filters.Count; i++)
            {
                if (name.IndexOf(filters[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }
    }
}
