using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Ddo.Engine
{
    /// <summary>What a finished (or abandoned) helper program left behind.</summary>
    internal sealed class ToolResult
    {
        public bool Started;
        public bool TimedOut;
        public bool Cancelled;
        public int ExitCode = -1;
        public string StdOut = "";
        public string StdErr = "";
    }

    /// <summary>
    /// Runs DolphinTool.exe (a console program) hidden, collects what it prints, and stops it on
    /// cancel or timeout. Only ever stops the process it started, by its own handle.
    /// </summary>
    internal static class ToolRunner
    {
        /// <param name="cancel">Polled about ten times a second; true stops the tool. May be null.</param>
        /// <param name="whileRunning">Called about twice a second while the tool runs (for progress). May be null.</param>
        public static ToolResult Run(string exePath, string[] args, int timeoutMs, Func<bool> cancel, Action whileRunning)
        {
            ToolResult result = new ToolResult();
            StringBuilder outText = new StringBuilder();
            StringBuilder errText = new StringBuilder();
            Process p = new Process();
            try
            {
                ProcessStartInfo si = new ProcessStartInfo();
                si.FileName = exePath;
                si.Arguments = LaunchCommand.JoinArguments(args);
                si.UseShellExecute = false;
                si.CreateNoWindow = true;
                si.RedirectStandardOutput = true;
                si.RedirectStandardError = true;
                si.RedirectStandardInput = true;
                si.StandardOutputEncoding = Encoding.UTF8;
                si.StandardErrorEncoding = Encoding.UTF8;
                si.WorkingDirectory = Path.GetDirectoryName(exePath) ?? "";
                p.StartInfo = si;
                p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (outText) { if (outText.Length < 1 << 20) outText.AppendLine(e.Data); }
                };
                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (errText) { if (errText.Length < 1 << 20) errText.AppendLine(e.Data); }
                };
                if (!p.Start()) return result;
                result.Started = true;
                try { p.StandardInput.Close(); } catch (Exception) { }
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                Stopwatch watch = Stopwatch.StartNew();
                long lastCallback = 0;
                while (!p.WaitForExit(100))
                {
                    if (cancel != null && cancel())
                    {
                        result.Cancelled = true;
                        break;
                    }
                    if (timeoutMs > 0 && watch.ElapsedMilliseconds > timeoutMs)
                    {
                        result.TimedOut = true;
                        break;
                    }
                    if (whileRunning != null && watch.ElapsedMilliseconds - lastCallback >= 500)
                    {
                        lastCallback = watch.ElapsedMilliseconds;
                        try { whileRunning(); } catch (Exception) { }
                    }
                }
                if (result.Cancelled || result.TimedOut)
                {
                    try { if (!p.HasExited) p.Kill(); } catch (Exception) { }
                    try { p.WaitForExit(5000); } catch (Exception) { }
                }
                else
                {
                    // The parameterless call also waits for the output readers to finish.
                    p.WaitForExit();
                    result.ExitCode = p.ExitCode;
                }
            }
            catch (Exception e)
            {
                lock (errText) { errText.AppendLine(e.GetType().Name + ": " + e.Message); }
            }
            finally
            {
                try { p.Dispose(); } catch (Exception) { }
            }
            lock (outText) { result.StdOut = outText.ToString(); }
            lock (errText) { result.StdErr = errText.ToString(); }
            return result;
        }
    }

    /// <summary>Reads a disc image's header with "DolphinTool header -j" and judges it (GM4E01 revision 0 only).</summary>
    internal static class DiscChecker
    {
        public const string NoFileText = "That disc image doesn't exist any more. Choose your Mario Kart: Double Dash!! disc image again.";
        public const string NotADiscText = "That file isn't a GameCube disc image Dolphin can read. Choose your Mario Kart: Double Dash!! disc image (.rvz, .iso or .gcm).";
        public const string OtherGameText = "That disc image is a different game. Double Dash Online needs Mario Kart: Double Dash!! (USA).";
        public const string EuropeText = "This is the European version of Mario Kart: Double Dash!!. Double Dash Online needs the USA version.";
        public const string JapanText = "This is the Japanese version of Mario Kart: Double Dash!!. Double Dash Online needs the USA version.";
        public const string OtherRegionText = "This is a different regional version of Mario Kart: Double Dash!!. Double Dash Online needs the USA version.";
        public const string NeedDolphinText = "Find Dolphin first. The disc image is checked with a tool that comes with Dolphin.";
        public const string ToolFailedText = "Dolphin's disc tool didn't answer. Check Dolphin isn't blocked by your antivirus, then try again.";

        public static string WrongRevisionText(int revision)
        {
            return "This is a later release of the USA disc (revision " + revision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "). Double Dash Online needs the first USA release (revision 0).";
        }

        /// <summary>Never throws.</summary>
        public static DiscInfo Verify(string toolPath, string imagePath, int timeoutMs, Func<bool> cancel, ILog log)
        {
            DiscInfo info = new DiscInfo();
            info.Path = imagePath ?? "";
            try
            {
                if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
                {
                    info.Problem = NoFileText;
                    return info;
                }
                if (string.IsNullOrEmpty(toolPath) || !File.Exists(toolPath))
                {
                    info.Problem = NeedDolphinText;
                    return info;
                }
                ToolResult r = ToolRunner.Run(toolPath, new string[] { "header", "-j", "-i", imagePath }, timeoutMs, cancel, null);
                if (!r.Started || r.TimedOut)
                {
                    if (log != null) log.App("engine", "DolphinTool header " + (r.TimedOut ? "took too long." : "could not be started."));
                    info.Problem = ToolFailedText;
                    return info;
                }
                if (r.Cancelled)
                {
                    info.Problem = "Cancelled.";
                    return info;
                }
                return Judge(info, r.ExitCode, r.StdOut);
            }
            catch (Exception e)
            {
                if (log != null) log.App("engine", "Checking the disc image failed (" + LogSafe.Error(e) + ").");
                info.Ok = false;
                info.Problem = ToolFailedText;
                return info;
            }
        }

        /// <summary>
        /// Turns the tool's answer into a verdict. A file that is not a disc image makes the tool
        /// print nothing and still exit 0 (seen with the real tool), so "no game id" is the test.
        /// </summary>
        internal static DiscInfo Judge(DiscInfo info, int exitCode, string stdout)
        {
            JsonObject obj = null;
            string text = (stdout ?? "").Trim();
            int brace = text.IndexOf('{');
            if (brace > 0) text = text.Substring(brace);
            if (exitCode != 0 || text.Length == 0 || !Json.TryParseObject(text, out obj))
            {
                info.Problem = NotADiscText;
                return info;
            }
            string id = obj.GetString("game_id", "") ?? "";
            info.GameId = CleanId(id);
            info.Revision = obj.GetInt("revision", -1);
            if (info.GameId.Length == 0)
            {
                info.Problem = NotADiscText;
                return info;
            }
            if (!string.Equals(info.GameId, Proto.GameId, StringComparison.Ordinal))
            {
                if (info.GameId.Length == 6 && info.GameId.StartsWith("GM4", StringComparison.Ordinal))
                {
                    char region = info.GameId[3];
                    if (region == 'P') info.Problem = EuropeText;
                    else if (region == 'J') info.Problem = JapanText;
                    else info.Problem = OtherRegionText;
                }
                else
                {
                    info.Problem = OtherGameText;
                }
                return info;
            }
            if (info.Revision != Proto.GameRevision)
            {
                info.Problem = WrongRevisionText(info.Revision);
                return info;
            }
            info.Ok = true;
            info.Problem = null;
            return info;
        }

        // A game id is up to six capital letters or digits. Anything else in the tool's answer is
        // not an id at all (it is not trimmed into one).
        private static string CleanId(string id)
        {
            string t = (id ?? "").Trim();
            if (t.Length == 0 || t.Length > 6) return "";
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return "";
            }
            return t;
        }
    }
}
