using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Ddo.Engine.SelfTest
{
    /// <summary>Finding and fingerprinting Dolphin, checking a disc image, writing the private profile.</summary>
    internal static class DolphinTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("dolphin.version_is_read_from_the_exe_bytes", VersionFromBytes);
            t.Add("dolphin.good_install_is_accepted_and_fingerprinted", GoodInstall);
            t.Add("dolphin.too_old_or_incomplete_is_refused", BadInstalls);
            t.Add("dolphin.search_order", SearchOrder);
            t.Add("dolphin.bundled_game_settings_are_checked", BundledOverrides);
            t.Add("disc.verdicts", DiscVerdicts);
            t.Add("disc.checked_with_the_tool", DiscWithTool);
            t.Add("tool.timeout_and_cancel_stop_the_tool", ToolTimeoutAndCancel);
            t.Add("profile.files_are_written_and_locked_down", ProfileWrite);
            t.Add("profile.normal_dolphin_folder_is_only_read", ProfileSourceUntouched);
            t.Add("profile.memory_card_seed", ProfileSeed);
            t.Add("profile.no_memory_card_variant", ProfileNoCard);
            t.Add("profile.refuses_bad_requests", ProfileRefusals);
            t.Add("profile.is_a_controller_set_up", ControllerCases);
        }

        private const string PadOnKeyboard = "[GCPad1]\r\nDevice = DInput/0/Keyboard Mouse\r\n";

        /// <summary>padText null: no GCPadNew.ini. port1 null: Dolphin.ini does not mention the port.</summary>
        private static string CautionFor(string padText, string port1)
        {
            string normal = MakeNormalUserDir(padText ?? "");
            string config = Path.Combine(normal, "Config");
            if (padText == null) File.Delete(Path.Combine(config, "GCPadNew.ini"));
            File.WriteAllText(Path.Combine(config, "Dolphin.ini"), "[Core]\r\nGFXBackend = Vulkan\r\n" + (port1 == null ? "" : "SIDevice0 = " + port1 + "\r\n"));
            return ControllerCheck.Caution(Path.Combine(normal, "no private folder yet"), normal);
        }

        private static void ControllerCases()
        {
            const string xinput = "[GCPad1]\r\nDevice = SDL/0/XInput Controller #1\r\nButtons/A = `Button A`\r\nMain Stick/Up = `Left Y+`\r\n[GCPad2]\r\nDevice = DInput/0/Keyboard Mouse\r\n";
            const string keyboard = PadOnKeyboard + "Buttons/A = X\r\nButtons/Start = RETURN\r\nMain Stick/Up = UP\r\nMain Stick/Calibration = 100.00\r\n";
            Check.IsNull(CautionFor(xinput, "6"), "a controller with its buttons set");
            Check.IsNull(CautionFor(xinput, null), "port 1 not mentioned: Dolphin's default is a standard controller");
            Check.IsNull(CautionFor("[GCPad1]\r\nDevice = DSUClient/0/pad\r\nButtons/A = `Cross`\r\n", "6"), "any device that is not the keyboard");
            Check.IsNull(CautionFor("[GCPad1]\r\nDevice = WGInput/0/Pad\r\nButtons/A = `Button A`\r\n", "8"), "a steering wheel uses the same page");
            Check.Equal(ControllerCheck.KeyboardText, CautionFor(keyboard, "6"), "Dolphin's own keyboard keys");
            Check.Equal(ControllerCheck.KeyboardText, CautionFor(null, "6"), "never set up: Dolphin falls back to its keyboard keys");
            Check.Equal(ControllerCheck.KeyboardText, CautionFor(PadOnKeyboard + "Buttons/A = `DInput/0/Keyboard Mouse:X`\r\n", "6"), "the keyboard by its full name");
            Check.IsNull(CautionFor(PadOnKeyboard + "Buttons/A = `X` | `SDL/0/XInput Controller #1:Button A`\r\n", "6"), "the page says keyboard, a button says controller");
            Check.Equal(ControllerCheck.NothingText, CautionFor(PadOnKeyboard + "Main Stick/Calibration = 100.00\r\n", "6"), "no button set");
            Check.Equal(ControllerCheck.NothingText, CautionFor("[GCPad1]\r\nDevice = SDL/0/XInput Controller #1\r\nButtons/A = \r\n", "6"), "a controller chosen, but no button set");
            Check.Equal(ControllerCheck.NothingText, CautionFor("[GCPad2]\r\nDevice = SDL/0/Pad\r\nButtons/A = `Button A`\r\n", "6"), "only port 2 is set up");
            Check.Equal(ControllerCheck.NothingText, CautionFor(xinput, "0"), "port 1 is switched off");
            Check.IsNull(CautionFor(null, "12"), "a real GameCube controller on the USB adapter needs no button settings");
            Check.Equal(ControllerCheck.KeyboardText, ControllerCheck.Caution(null, null), "no Dolphin folder at all");

            // The caution is about the file the game will really use: with nothing to copy, that is the last copy.
            string user = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            Directory.CreateDirectory(Path.Combine(user, "Config"));
            File.WriteAllText(Path.Combine(Path.Combine(user, "Config"), "GCPadNew.ini"), xinput);
            Check.IsNull(ControllerCheck.Caution(user, null), "set up at an earlier start");
            Check.Equal(ControllerCheck.KeyboardText, ControllerCheck.Caution(user, MakeNormalUserDir(keyboard)), "but the player's own file wins");

            // Written into the profile's notes (they go to app.log at every start).
            ProfileRequest r = new ProfileRequest();
            r.UserDir = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            r.MacText = SlotAddress.MacText(0);
            r.NormalUserDirs = new string[] { MakeNormalUserDir(keyboard) };
            ProfileResult told = ProfileWriter.Write(r);
            Check.True(told.ControllerCopied, "the settings are copied as they are");
            Check.Equal(ControllerCheck.KeyboardText, told.ControllerCaution, "the caution is reported");
            Check.True(told.Notes.Contains(ControllerCheck.KeyboardText), "and noted");
            r.NormalUserDirs = new string[] { MakeNormalUserDir(xinput) };
            ProfileResult fine = ProfileWriter.Write(r);
            Check.IsNull(fine.ControllerCaution, "nothing to say with a controller");
            Check.Equal(0, fine.Notes.Count, "no note: " + string.Join(" ", fine.Notes.ToArray()));
        }

        private static byte[] Ascii(string text)
        {
            return Encoding.ASCII.GetBytes(text);
        }

        private static void VersionFromBytes()
        {
            Check.Equal("2612", DolphinFinder.ReadVersion(Ascii("xx\0Dolphin 5.0-12188\0yy\0Dolphin/2612\0zz")), "the update-check form wins");
            Check.Equal("5.0-21088", DolphinFinder.ReadVersion(Ascii("\0Dolphin/5.0-21088\0")), "old style numbering");
            Check.Equal("2409", DolphinFinder.ReadVersion(Ascii("\0Dolphin 5.0-12188\0\0Dolphin 2409\0")), "without the slash form the last plain one is used");
            Check.Equal("", DolphinFinder.ReadVersion(Ascii("no version in here")), "nothing to read");
            Check.Equal("", DolphinFinder.ReadVersion(Ascii("Dolphin/Emulator\0")), "a word is not a version");
            Check.Equal("", DolphinFinder.ReadVersion(Ascii("Dolphin/2612 and more text\0")), "must end right after the version");
            Check.Equal("", DolphinFinder.ReadVersion(new byte[0]), "empty file");
            Check.Equal(3, DolphinFinder.IndexOfAscii(Ascii("abcBBA_XLINK_IPdef"), "BBA_XLINK_IP", 0), "marker search");
            Check.Equal(-1, DolphinFinder.IndexOfAscii(Ascii("abcBBA_XLINK_I"), "BBA_XLINK_IP", 0), "marker cut short");
        }

        private static void GoodInstall()
        {
            string dir = Scratch.MakeDolphinFolder("dolphin", true, true, "9999");
            MemoryLog log = new MemoryLog();
            DolphinFinder finder = new DolphinFinder(Scratch.NewDir("app"), new string[0], log);
            string exe = Path.Combine(dir, "Dolphin.exe");

            DolphinFinder.Details d = finder.Check(exe);
            Check.True(d.Info.Ok, "accepted: " + d.Info.Problem);
            Check.IsNull(d.Info.Problem, "no problem text");
            Check.Equal(exe, d.Info.ExePath, "exe path");
            Check.Equal(Path.Combine(dir, "DolphinTool.exe"), d.Info.ToolPath, "tool path");
            Check.Equal("9999", d.Info.Version, "version");
            Check.True(d.Info.HasXlinkAdapter, "XLink adapter option present");
            Check.Equal(Hashing.Sha1HexOfFile(exe), d.Info.Sha1, "SHA-1 of Dolphin.exe");
            Check.Equal(40, d.Info.Sha1.Length, "40 hex digits");
            Check.Equal("AudioStretch", string.Join(",", d.UnknownSettings), "the one setting name this stand-in lacks is reported");

            // A folder is accepted in place of the exe path.
            Check.True(finder.Check(dir).Info.Ok, "folder path");
            Check.Equal(exe, finder.Check(dir).Info.ExePath, "folder path resolves to the exe");

            // A different build has a different fingerprint.
            string other = Scratch.MakeDolphinFolder("dolphin", true, true, "9998");
            DolphinInfo second = finder.Check(Path.Combine(other, "Dolphin.exe")).Info;
            Check.Equal("9998", second.Version, "other version");
            Check.NotEqual(d.Info.Sha1, second.Sha1, "other fingerprint");
        }

        private static void BadInstalls()
        {
            DolphinFinder finder = new DolphinFinder(Scratch.NewDir("app"), new string[0], null);

            string old = Scratch.MakeDolphinFolder("dolphin", false, true, "5.0");
            DolphinInfo tooOld = finder.Check(Path.Combine(old, "Dolphin.exe")).Info;
            Check.False(tooOld.Ok, "no XLink adapter option: refused");
            Check.False(tooOld.HasXlinkAdapter, "flag");
            Check.Equal(DolphinFinder.TooOldText, tooOld.Problem, "too old text");
            Check.Equal(40, tooOld.Sha1.Length, "still fingerprinted");

            string noTool = Scratch.MakeDolphinFolder("dolphin", true, false, "9999");
            string exe = Path.Combine(noTool, "Dolphin.exe");
            DolphinInfo missingTool = finder.Check(exe).Info;
            Check.False(missingTool.Ok, "no DolphinTool: refused");
            Check.Equal(DolphinFinder.NoToolText, missingTool.Problem, "no tool text");
            // The player unzips the rest: accepted without restarting the app.
            File.Copy(Scratch.FakeToolExe, Path.Combine(noTool, "DolphinTool.exe"));
            Check.True(finder.Check(exe).Info.Ok, "accepted once the tool is there");
            File.Delete(Path.Combine(noTool, "DolphinTool.exe"));
            Check.Equal(DolphinFinder.NoToolText, finder.Check(exe).Info.Problem, "and refused again when it goes");

            DolphinInfo gone = finder.Check(Path.Combine(noTool, "Nothing.exe")).Info;
            Check.False(gone.Ok, "missing file");
            Check.Equal(DolphinFinder.NoFileText, gone.Problem, "missing file text");
            Check.Equal(DolphinFinder.NoFileText, finder.Check("").Info.Problem, "empty path");
            Check.Equal(DolphinFinder.NoFileText, finder.Check(null).Info.Problem, "null path");

            string tiny = Scratch.NewDir("dolphin");
            File.WriteAllText(Path.Combine(tiny, "Dolphin.exe"), "BBA_XLINK_IP");
            Check.Equal(DolphinFinder.UnreadableText, finder.Check(Path.Combine(tiny, "Dolphin.exe")).Info.Problem, "a 12-byte file is not Dolphin");
        }

        private static void SearchOrder()
        {
            string app = Scratch.NewDir("app");
            string searchA = Scratch.NewDir("search");
            string searchB = Scratch.NewDir("search");
            DolphinFinder finder = new DolphinFinder(app, new string[] { searchA, searchB }, null);

            DolphinInfo none = finder.Locate(null, null);
            Check.False(none.Ok, "nothing anywhere");
            Check.Equal(DolphinFinder.NotFoundText, none.Problem, "not found text");

            // Only a too-old one exists: its problem is the one reported.
            string oldDir = Path.Combine(searchB, "Dolphin-old");
            Directory.CreateDirectory(oldDir);
            File.Copy(Path.Combine(Scratch.MakeDolphinFolder("src", false, true, "5.0"), "Dolphin.exe"), Path.Combine(oldDir, "Dolphin.exe"));
            Check.Equal(DolphinFinder.TooOldText, finder.Locate(null, null).Problem, "the most telling problem");

            // A good one in a "Dolphin*" folder of a search folder is found, even though a bad one comes first in the order.
            string good = Scratch.MakeDolphinFolder("src", true, true, "1111");
            string inSearch = Path.Combine(searchB, "Dolphin-x64");
            CopyDir(good, inSearch);
            DolphinInfo found = finder.Locate(null, null);
            Check.True(found.Ok, "found in a search folder");
            Check.Equal(Path.Combine(inSearch, "Dolphin.exe"), found.ExePath, "which one");

            // One beside the app beats the search folders.
            string beside = Path.Combine(app, "Dolphin-x64");
            CopyDir(Scratch.MakeDolphinFolder("src", true, true, "2222"), beside);
            Check.Equal("2222", finder.Locate(null, null).Version, "beside the app wins");

            // The remembered one beats everything.
            string remembered = Scratch.MakeDolphinFolder("src", true, true, "3333");
            Check.Equal("3333", finder.Locate(null, Path.Combine(remembered, "Dolphin.exe")).Version, "remembered path wins");
            // A remembered path that no longer exists falls through to the search.
            Check.Equal("2222", finder.Locate(null, Path.Combine(remembered, "Gone.exe")).Version, "stale remembered path is skipped");
            // An explicit pick is checked as given, with no fallback.
            DolphinInfo explicitBad = finder.Locate(Path.Combine(oldDir, "Dolphin.exe"), null);
            Check.Equal(DolphinFinder.TooOldText, explicitBad.Problem, "explicit pick gets its own verdict");

            List<string> candidates = finder.Candidates("X:\\remembered\\Dolphin.exe");
            Check.Equal("X:\\remembered\\Dolphin.exe", candidates[0], "remembered is tried first");
            Check.Equal(Path.Combine(app, "Dolphin.exe"), candidates[1], "then beside the app");
        }

        private static void CopyDir(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        }

        private static void BundledOverrides()
        {
            string dir = Scratch.MakeDolphinFolder("dolphin", true, true, "9999");
            string exe = Path.Combine(dir, "Dolphin.exe");
            Check.Equal(0, DolphinFinder.FindBundledOverrides(exe).Count, "no Sys folder");

            string gs = Path.Combine(Path.Combine(dir, "Sys"), "GameSettings");
            Directory.CreateDirectory(gs);
            File.WriteAllText(Path.Combine(gs, "GM4.ini"), "# GM4E01, GM4P01, GM4J01 - Mario Kart: Double Dash!!\r\n[Core]\r\n# Values set here will override the main Dolphin settings.\r\n[OnFrame]\r\n");
            File.WriteAllText(Path.Combine(gs, "GM4E01.ini"), "[OnFrame]\r\n[ActionReplay]\r\n[Gecko]\r\n");
            Check.Equal(0, DolphinFinder.FindBundledOverrides(exe).Count, "the settings Dolphin ships today force nothing we need");

            File.WriteAllText(Path.Combine(gs, "GM4.ini"), "[Core]\r\nEmulationSpeed = 2.0\r\nCPUThread = False\r\nSomethingElse = 1\r\n");
            List<string> found = DolphinFinder.FindBundledOverrides(exe);
            Check.Equal(2, found.Count, "two forced settings are overridden");
            Check.Contains(string.Join("; ", found.ToArray()), "EmulationSpeed", "names the setting");
            Check.Contains(string.Join("; ", found.ToArray()), "GM4.ini", "names the file");
        }

        // ---- disc -------------------------------------------------------------------------------

        private static DiscInfo Judge(int exitCode, string stdout)
        {
            return DiscChecker.Judge(new DiscInfo(), exitCode, stdout);
        }

        private static void DiscVerdicts()
        {
            DiscInfo good = Judge(0, Scratch.GoodHeader + "\r\n");
            Check.True(good.Ok, "the right disc");
            Check.Equal("GM4E01", good.GameId, "id");
            Check.Equal(0, good.Revision, "revision");
            Check.IsNull(good.Problem, "no problem");

            Check.Equal(DiscChecker.EuropeText, Judge(0, "{\"game_id\":\"GM4P01\",\"revision\":0}").Problem, "Europe");
            Check.Equal(DiscChecker.JapanText, Judge(0, "{\"game_id\":\"GM4J01\",\"revision\":0}").Problem, "Japan");
            Check.Equal(DiscChecker.OtherRegionText, Judge(0, "{\"game_id\":\"GM4K01\",\"revision\":0}").Problem, "another region");
            Check.Equal(DiscChecker.OtherGameText, Judge(0, "{\"game_id\":\"GALE01\",\"revision\":2}").Problem, "another game");
            Check.Equal(DiscChecker.WrongRevisionText(1), Judge(0, "{\"game_id\":\"GM4E01\",\"revision\":1}").Problem, "revision 1");
            Check.Contains(DiscChecker.WrongRevisionText(1), "1", "the revision text names the revision");
            Check.False(Judge(0, "{\"game_id\":\"GM4E01\"}").Ok, "no revision in the answer");
            // The real tool prints nothing and exits 0 for a file that is not a disc image.
            Check.Equal(DiscChecker.NotADiscText, Judge(0, "").Problem, "nothing printed");
            Check.Equal(DiscChecker.NotADiscText, Judge(1, "").Problem, "tool error");
            Check.Equal(DiscChecker.NotADiscText, Judge(0, "{\"internal_name\":\"x\"}").Problem, "no game id");
            Check.Equal(DiscChecker.NotADiscText, Judge(0, "garbage").Problem, "not JSON");
            Check.Equal(DiscChecker.NotADiscText, Judge(1, Scratch.GoodHeader).Problem, "a failed run is never trusted");
            Check.Equal(DiscChecker.NotADiscText, Judge(0, "{\"game_id\":\"GM4E01; rm\",\"revision\":0}").Problem, "an id with odd characters is not an id");
            Check.True(Judge(0, "some notice line\r\n" + Scratch.GoodHeader).Ok, "text before the JSON is skipped");
        }

        private static void DiscWithTool()
        {
            string dir = Scratch.NewDir("discs");
            string tool = Scratch.FakeToolExe;
            string good = Scratch.MakeFakeImage(dir, "Mario Kart (USA).rvz", Scratch.GoodHeader, -1);
            string before = Scratch.Snapshot(dir);

            DiscInfo info = DiscChecker.Verify(tool, good, 20000, null, null);
            Check.True(info.Ok, "accepted: " + info.Problem);
            Check.Equal(good, info.Path, "path kept");
            Check.Equal("GM4E01", info.GameId, "id");
            Check.Equal(0, info.Revision, "revision");
            Check.Equal("header\n", File.ReadAllText(good + ".calls"), "the tool was asked for the header, nothing else");
            File.Delete(good + ".calls");
            Check.Equal(before, Scratch.Snapshot(dir), "the image was only read");

            string europe = Scratch.MakeFakeImage(dir, "europe.iso", "{\"game_id\":\"GM4P01\",\"revision\":0}", -1);
            Check.Equal(DiscChecker.EuropeText, DiscChecker.Verify(tool, europe, 20000, null, null).Problem, "Europe");
            string rev1 = Scratch.MakeFakeImage(dir, "rev1.iso", "{\"game_id\":\"GM4E01\",\"revision\":1}", -1);
            Check.Equal(DiscChecker.WrongRevisionText(1), DiscChecker.Verify(tool, rev1, 20000, null, null).Problem, "revision 1");
            string notDisc = Path.Combine(dir, "holiday.jpg");
            File.WriteAllText(notDisc, "not a disc at all");
            Check.Equal(DiscChecker.NotADiscText, DiscChecker.Verify(tool, notDisc, 20000, null, null).Problem, "not a disc image");

            Check.Equal(DiscChecker.NoFileText, DiscChecker.Verify(tool, Path.Combine(dir, "gone.iso"), 20000, null, null).Problem, "missing image");
            Check.Equal(DiscChecker.NoFileText, DiscChecker.Verify(tool, "", 20000, null, null).Problem, "no image chosen");
            Check.Equal(DiscChecker.NeedDolphinText, DiscChecker.Verify(Path.Combine(dir, "NoTool.exe"), good, 20000, null, null).Problem, "no tool");
            Check.Equal(DiscChecker.NeedDolphinText, DiscChecker.Verify(null, good, 20000, null, null).Problem, "no Dolphin yet");
            // Something that is not a program at all where the tool should be.
            string fakeTool = Path.Combine(dir, "Broken.exe");
            File.WriteAllText(fakeTool, "not a program");
            Check.Equal(DiscChecker.ToolFailedText, DiscChecker.Verify(fakeTool, good, 20000, null, null).Problem, "tool that cannot run");
        }

        private static void ToolTimeoutAndCancel()
        {
            string dir = Scratch.NewDir("slow");
            string image = Scratch.MakeFakeImage(dir, "slow.rvz", Scratch.GoodHeader, 5);
            File.WriteAllText(image + ".slow", "30000");
            string outDir = Path.Combine(dir, "out");
            string[] args = new string[] { "extract", "-i", image, "-o", outDir, "-q" };

            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            ToolResult timedOut = ToolRunner.Run(Scratch.FakeToolExe, args, 700, null, null);
            Check.True(timedOut.Started, "started");
            Check.True(timedOut.TimedOut, "timed out");
            Check.True(watch.ElapsedMilliseconds < 10000, "did not wait for the tool to finish by itself");

            int polls = 0;
            watch.Restart();
            ToolResult cancelled = ToolRunner.Run(Scratch.FakeToolExe, args, 60000, delegate() { polls++; return polls > 3; }, null);
            Check.True(cancelled.Cancelled, "cancelled");
            Check.True(watch.ElapsedMilliseconds < 10000, "cancel is quick");
            // The tool was stopped: the half-written marker it makes first is never cleaned up by it,
            // and the folder can be deleted because nothing holds it any more.
            Check.True(Scratch.WaitUntil(delegate() { return PathLayout.DeleteTree(outDir); }, 5000), "the stopped tool no longer holds its output folder");

            File.Delete(image + ".slow");
            int ticks = 0;
            ToolResult ok = ToolRunner.Run(Scratch.FakeToolExe, args, 60000, null, delegate() { ticks++; });
            Check.True(ok.Started && !ok.TimedOut && !ok.Cancelled, "ran to the end");
            Check.Equal(0, ok.ExitCode, "exit code");
            Check.True(File.Exists(Path.Combine(Path.Combine(outDir, "sys"), "main.dol")), "output is there");

            ToolResult missing = ToolRunner.Run(Path.Combine(dir, "nothing.exe"), args, 1000, null, null);
            Check.False(missing.Started, "a missing tool is reported, not thrown");

            ToolResult err = ToolRunner.Run(Scratch.FakeToolExe, new string[] { "header", "-i", Path.Combine(dir, "no such image.rvz") }, 20000, null, null);
            Check.Equal(1, err.ExitCode, "exit code is passed on");
            Check.Contains(err.StdErr, "Unable to open disc image", "error text is captured");
        }

        // ---- profile ----------------------------------------------------------------------------

        private static string MakeNormalUserDir(string padText)
        {
            string normal = Scratch.NewDir("normal dolphin");
            string config = Path.Combine(normal, "Config");
            Directory.CreateDirectory(config);
            File.WriteAllText(Path.Combine(config, "GCPadNew.ini"), padText);
            File.WriteAllText(Path.Combine(config, "Dolphin.ini"), "[Core]\r\nGFXBackend = Vulkan\r\nSIDevice0 = 6\r\nEnableCheats = True\r\nEmulationSpeed = 0.5\r\n[General]\r\nISOPath0 = D:\\Games\r\nISOPaths = 1\r\n");
            File.WriteAllText(Path.Combine(config, "GFX.ini"), "[Settings]\r\nInternalResolution = 4\r\nShaderCompilationMode = 0\r\n");
            File.WriteAllText(Path.Combine(config, "Hotkeys.ini"), "[Hotkeys]\r\nGeneral/Toggle Pause = F10\r\nEmulation Speed/Disable Emulation Speed Limit = TAB\r\n");
            return normal;
        }

        private static void ProfileWrite()
        {
            const string pad = "[GCPad1]\r\nDevice = SDL/0/XInput Controller #1\r\nButtons/A = `Button A`\r\n";
            string normal = MakeNormalUserDir(pad);
            string user = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            // Leftovers that would beat our settings if they stayed.
            Directory.CreateDirectory(Path.Combine(user, "GameSettings"));
            File.WriteAllText(Path.Combine(Path.Combine(user, "GameSettings"), "GM4E01.ini"), "[Core]\r\nEmulationSpeed = 3.0\r\n");
            File.WriteAllText(Path.Combine(Path.Combine(user, "GameSettings"), "GALE01.ini"), "[Core]\r\n");
            Directory.CreateDirectory(Path.Combine(user, "Config"));
            File.WriteAllText(Path.Combine(Path.Combine(user, "Config"), "Dolphin.ini"), "[Core]\r\nEnableCheats = True\r\nSerialPort1 = 255\r\n");

            ProfileRequest r = new ProfileRequest();
            r.UserDir = user;
            r.MacText = SlotAddress.MacText(4);
            r.XlinkAddress = "127.0.0.1";
            r.Fullscreen = true;
            r.NormalUserDirs = new string[] { Path.Combine(normal, "missing"), user, normal };
            ProfileResult result = ProfileWriter.Write(r);

            string config = Path.Combine(user, "Config");
            Check.True(result.ControllerCopied, "controller settings copied");
            Check.Equal(normal, result.SourceUserDir, "from the first folder that has a Config (never our own)");
            Check.Equal(pad, File.ReadAllText(Path.Combine(config, "GCPadNew.ini")), "controller file is a plain copy");

            IniText ini = IniText.TryLoad(Path.Combine(config, "Dolphin.ini"));
            Check.NotNull(ini, "Dolphin.ini written");
            Check.Equal("10", ini.Get("Core", "SerialPort1"), "network adapter is the XLink one");
            Check.Equal("127.0.0.1", ini.Get("Core", "BBA_XLINK_IP"), "adapter talks to this PC only");
            Check.Equal("00:09:bf:77:01:05", ini.Get("Core", "BBA_MAC"), "adapter address of the slot");
            Check.Equal("False", ini.Get("Core", "EnableCheats"), "cheats off, whatever was there before");
            Check.Equal("1.0", ini.Get("Core", "EmulationSpeed"), "speed locked");
            Check.Equal("False", ini.Get("Core", "OverclockEnable"), "no overclock");
            Check.Equal("False", ini.Get("Core", "EnableSaveStates"), "no save states");
            Check.Equal("True", ini.Get("Core", "CPUThread"), "dual core");
            Check.Equal("8", ini.Get("Core", "SlotA"), "memory card is a folder");
            Check.Equal(Path.Combine(user, "MemoryCard"), ini.Get("Core", "GCIFolderAPathOverride"), "memory card folder is ours");
            Check.Equal("Vulkan", ini.Get("Core", "GFXBackend"), "player's video backend kept");
            Check.Equal("6", ini.Get("Core", "SIDevice0"), "player's controller type kept");
            Check.Equal("False", ini.Get("Interface", "PauseOnFocusLost"), "no pause when the window loses focus");
            Check.Equal("False", ini.Get("Interface", "ConfirmStop"), "no confirm box");
            Check.Equal("True", ini.Get("Input", "BackgroundInput"), "controller works without focus");
            Check.Equal("False", ini.Get("Analytics", "Enabled"), "no usage reporting");
            Check.Equal("True", ini.Get("Analytics", "PermissionAsked"), "no usage-reporting question");
            Check.Equal("", ini.Get("AutoUpdate", "UpdateTrack"), "no update check");
            Check.IsNull(ini.Get("General", "ISOPath0"), "the player's game folders are not carried over");

            IniText gfx = IniText.TryLoad(Path.Combine(config, "GFX.ini"));
            Check.Equal("2", gfx.Get("Settings", "ShaderCompilationMode"), "shader mode forced");
            Check.Equal("True", gfx.Get("Settings", "WaitForShadersBeforeStarting"), "shaders compiled before the race");
            Check.Equal("4", gfx.Get("Settings", "InternalResolution"), "player's resolution kept");

            IniText hot = IniText.TryLoad(Path.Combine(config, "Hotkeys.ini"));
            Check.Equal("", hot.Get("Hotkeys", "General/Toggle Pause"), "pause key unbound - the player's own binding is not copied");
            Check.Equal("", hot.Get("Hotkeys", "Emulation Speed/Disable Emulation Speed Limit"), "turbo key unbound");
            Check.Equal("", hot.Get("Hotkeys", "Save State/Save State Slot 1"), "save-state key unbound");
            Check.Equal("", hot.Get("Hotkeys", "Load State/Load State Slot 1"), "load-state key unbound");
            // Escape means "back" everywhere else in this app, and with ConfirmStop off Dolphin does not ask.
            Check.Equal("", hot.Get("Hotkeys", "General/Stop"), "Escape does not end the game");
            Check.Equal("@(Alt+RETURN)", hot.Get("Hotkeys", "General/Toggle Fullscreen"), "Alt+Enter leaves full screen");

            Check.False(File.Exists(Path.Combine(Path.Combine(user, "GameSettings"), "GM4E01.ini")), "per-game override removed");
            Check.True(File.Exists(Path.Combine(Path.Combine(user, "GameSettings"), "GALE01.ini")), "other games' files are left alone");
            Check.True(Directory.Exists(Path.Combine(user, "MemoryCard")), "memory card folder created");
            Check.Equal(Path.Combine(user, "MemoryCard"), result.MemoryCardDir, "memory card folder reported");

            // Written again for another slot (as before every launch): the slot address follows.
            r.MacText = SlotAddress.MacText(0);
            r.Fullscreen = false;
            ProfileWriter.Write(r);
            IniText again = IniText.TryLoad(Path.Combine(config, "Dolphin.ini"));
            Check.Equal("00:09:bf:77:01:01", again.Get("Core", "BBA_MAC"), "slot address updated");
            Check.Equal("False", again.Get("Display", "Fullscreen"), "window mode updated");
        }

        private static void ProfileSourceUntouched()
        {
            string normal = MakeNormalUserDir("[GCPad1]\r\nDevice = DInput/0/Keyboard Mouse\r\n");
            File.SetAttributes(Path.Combine(Path.Combine(normal, "Config"), "GCPadNew.ini"), FileAttributes.ReadOnly);
            string before = Scratch.Snapshot(normal);
            string user = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            ProfileRequest r = new ProfileRequest();
            r.UserDir = user;
            r.MacText = SlotAddress.MacText(1);
            r.NormalUserDirs = new string[] { normal };
            ProfileWriter.Write(r);
            ProfileWriter.Write(r);
            Check.Equal(before, Scratch.Snapshot(normal), "the player's normal Dolphin folder: same files, sizes, times and contents");
            Check.Equal(4, Directory.GetFiles(normal, "*", SearchOption.AllDirectories).Length, "nothing added to it");
            string copy = Path.Combine(Path.Combine(user, "Config"), "GCPadNew.ini");
            Check.True((File.GetAttributes(copy) & FileAttributes.ReadOnly) == 0, "our copy is writable so the next launch can refresh it");
            File.SetAttributes(Path.Combine(Path.Combine(normal, "Config"), "GCPadNew.ini"), FileAttributes.Normal);

            // No normal Dolphin folder at all: still a complete profile, with a note.
            string alone = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            ProfileRequest solo = new ProfileRequest();
            solo.UserDir = alone;
            solo.MacText = SlotAddress.MacText(0);
            solo.NormalUserDirs = new string[] { Path.Combine(normal, "nowhere") };
            ProfileResult result = ProfileWriter.Write(solo);
            Check.False(result.ControllerCopied, "nothing to copy");
            Check.IsNull(result.SourceUserDir, "no source");
            Check.True(result.Notes.Count > 0, "a note explains that default controls apply");
            Check.True(File.Exists(Path.Combine(Path.Combine(alone, "Config"), "Dolphin.ini")), "Dolphin.ini written anyway");
            Check.False(File.Exists(Path.Combine(Path.Combine(alone, "Config"), "GCPadNew.ini")), "no controller file invented");

            // Where the real folders would be looked for: never throws, and knows Dolphin's own rules.
            string dolphinDir = Scratch.NewDir("dolphin");
            string[] plain = ProfileWriter.NormalUserDirs(Path.Combine(dolphinDir, "Dolphin.exe"));
            Check.True(plain.Length >= 2, "several places");
            Check.Equal(Path.Combine(dolphinDir, "User"), plain[plain.Length - 1], "a User folder beside the exe is the last resort");
            File.WriteAllText(Path.Combine(dolphinDir, "portable.txt"), "");
            string[] portable = ProfileWriter.NormalUserDirs(Path.Combine(dolphinDir, "Dolphin.exe"));
            Check.Equal(Path.Combine(dolphinDir, "User"), portable[0], "a portable Dolphin keeps its settings beside the exe");
            Check.True(ProfileWriter.NormalUserDirs(null).Length >= 1, "no exe path: still an answer");
        }

        private static void ProfileSeed()
        {
            string user = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            string card = Path.Combine(user, "MemoryCard");
            string seed = Scratch.NewDir("seed");
            string emptySeed = Scratch.NewDir("seed");
            ProfileRequest r = new ProfileRequest();
            r.UserDir = user;
            r.MacText = SlotAddress.MacText(0);

            // No seed: whatever the game saved stays.
            Directory.CreateDirectory(card);
            File.WriteAllText(Path.Combine(card, "01-GM4E-MarioKart Double Dash!!.gci"), "the player's own save");
            r.SaveSeedDirs = new string[] { Path.Combine(seed, "missing"), emptySeed };
            ProfileResult none = ProfileWriter.Write(r);
            Check.Equal(0, none.SaveFilesSeeded, "nothing seeded");
            Check.Equal("the player's own save", File.ReadAllText(Path.Combine(card, "01-GM4E-MarioKart Double Dash!!.gci")), "card left alone");

            // With a seed: the card becomes exactly the seed, every time.
            File.WriteAllText(Path.Combine(seed, "01-GM4E-shared.gci"), "shared save");
            File.WriteAllText(Path.Combine(seed, "notes.txt"), "not a save");
            r.SaveSeedDirs = new string[] { emptySeed, seed };
            ProfileResult seeded = ProfileWriter.Write(r);
            Check.Equal(1, seeded.SaveFilesSeeded, "one save seeded");
            string[] files = Directory.GetFiles(card);
            Check.Equal(1, files.Length, "exactly the seed's saves are on the card");
            Check.Equal("shared save", File.ReadAllText(Path.Combine(card, "01-GM4E-shared.gci")), "seed content");

            File.WriteAllText(Path.Combine(card, "01-GM4E-shared.gci"), "changed by a session");
            ProfileWriter.Write(r);
            Check.Equal("shared save", File.ReadAllText(Path.Combine(card, "01-GM4E-shared.gci")), "reset to the seed on the next launch");
            Check.Equal("shared save", File.ReadAllText(Path.Combine(seed, "01-GM4E-shared.gci")), "the seed itself is never written");
        }

        private static void ProfileNoCard()
        {
            // The alternative the menu research asked for: no memory card in either slot.
            string user = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            ProfileRequest r = new ProfileRequest();
            r.UserDir = user;
            r.MacText = SlotAddress.MacText(0);
            r.MemoryCard = false;
            string seed = Scratch.NewDir("seed");
            File.WriteAllText(Path.Combine(seed, "01-GM4E-shared.gci"), "shared save");
            r.SaveSeedDirs = new string[] { seed };
            ProfileResult result = ProfileWriter.Write(r);
            IniText ini = IniText.TryLoad(Path.Combine(Path.Combine(user, "Config"), "Dolphin.ini"));
            Check.Equal("255", ini.Get("Core", "SlotA"), "slot A empty");
            Check.Equal("255", ini.Get("Core", "SlotB"), "slot B empty");
            Check.IsNull(ini.Get("Core", "GCIFolderAPathOverride"), "no card folder named");
            Check.False(Directory.Exists(Path.Combine(user, "MemoryCard")), "no card folder made");
            Check.Equal(0, result.SaveFilesSeeded, "nothing seeded");
            Check.Equal("10", ini.Get("Core", "SerialPort1"), "the rest of the profile is the same");
        }

        private static void ProfileRefusals()
        {
            ProfileRequest r = new ProfileRequest();
            r.UserDir = "";
            Check.Throws<ArgumentException>(delegate() { ProfileWriter.Write(r); }, "no user folder");
            string user = Path.Combine(Scratch.NewDir("data"), "dolphin-user");
            r.UserDir = user;
            r.XlinkAddress = "192.168.0.20";
            Check.Throws<ArgumentException>(delegate() { ProfileWriter.Write(r); }, "the game's network traffic may only go to this PC");
            Check.False(Directory.Exists(user), "nothing written for a refused request");
        }
    }
}
