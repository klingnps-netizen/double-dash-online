using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Ddo.Engine.SelfTest
{
    /// <summary>Settings, data folder, logs, INI text, command line.</summary>
    internal static class BasicTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("settings.defaults_when_missing", SettingsDefaults);
            t.Add("settings.round_trip", SettingsRoundTrip);
            t.Add("settings.unknown_keys_survive", SettingsUnknownKeys);
            t.Add("settings.damaged_file_gives_defaults", SettingsDamaged);
            t.Add("settings.bad_values_are_replaced", SettingsBadValues);
            t.Add("paths.appdata_mode", PathsAppData);
            t.Add("paths.portable_mode", PathsPortable);
            t.Add("paths.engine_portable_writes_beside_exe", EnginePortable);
            t.Add("log.rotation_keeps_previous_session", LogRotation);
            t.Add("log.line_format_and_first_line", LogFormatTest);
            t.Add("log.addresses_are_blanked", LogScrub);
            t.Add("log.stops_at_size_limit", LogCap);
            t.Add("log.second_copy_uses_numbered_file", LogSecondCopy);
            t.Add("log.never_throws_without_a_folder", LogNoFolder);
            t.Add("ini.parse_set_write", IniBasics);
            t.Add("ini.dolphin_ini_expected_text", IniDolphinExpected);
            t.Add("ini.gfx_ini_keeps_player_choices_forces_shader_mode", IniGfx);
            t.Add("ini.hotkeys_expected_text", IniHotkeys);
            t.Add("cmdline.exact_arguments", CmdExact);
            t.Add("cmdline.quoting_round_trip", CmdQuoting);
            t.Add("cmdline.refuses_non_loopback_and_bad_slot", CmdRefusals);
        }

        // ---- settings ---------------------------------------------------------------------------

        private static void SettingsDefaults()
        {
            string dir = Scratch.NewDir("settings");
            SettingsFile store = new SettingsFile(Path.Combine(dir, "config.json"), null);
            AppSettings s = store.Load();
            Check.Equal(Proto.DefaultPlayerName, s.PlayerName, "name");
            Check.Equal("", s.DolphinPath, "dolphin path");
            Check.Equal("", s.DiscImagePath, "disc path");
            Check.True(s.Fullscreen, "fullscreen default");
            Check.Equal(Proto.OverlayPortFirst, s.OverlayPort, "overlay port");
            Check.Equal("127.0.0.1", s.DolphinPortAddress, "dolphin port address");
            Check.True(s.DuplicateSend, "duplicate send default");
            Check.False(s.CaptureFrames, "capture default");
            Check.False(File.Exists(Path.Combine(dir, "config.json")), "loading must not create the file");
        }

        private static void SettingsRoundTrip()
        {
            string dir = Scratch.NewDir("settings");
            string file = Path.Combine(dir, "config.json");
            SettingsFile store = new SettingsFile(file, null);
            AppSettings s = new AppSettings();
            s.PlayerName = "Ann";
            s.DolphinPath = "C:\\Games\\Dolphin x64\\Dolphin.exe";
            s.DiscImagePath = "D:\\Discs\\game \"usa\".rvz";
            s.Fullscreen = false;
            s.OverlayPort = 47825;
            s.DolphinPortAddress = "127.0.0.12";
            s.LastJoinText = "XFGV-9Z91-KBXX";
            s.DuplicateSend = false;
            s.CaptureFrames = true;
            s.WindowFullscreen = true;
            s.MemoryCard = false;
            store.Save(s);

            AppSettings r = new SettingsFile(file, null).Load();
            Check.Equal(s.PlayerName, r.PlayerName, "name");
            Check.Equal(s.DolphinPath, r.DolphinPath, "dolphin path");
            Check.Equal(s.DiscImagePath, r.DiscImagePath, "disc path");
            Check.Equal(s.Fullscreen, r.Fullscreen, "fullscreen");
            Check.Equal(s.OverlayPort, r.OverlayPort, "overlay port");
            Check.Equal(s.DolphinPortAddress, r.DolphinPortAddress, "port address");
            Check.Equal(s.LastJoinText, r.LastJoinText, "join text");
            Check.Equal(s.DuplicateSend, r.DuplicateSend, "duplicate send");
            Check.Equal(s.CaptureFrames, r.CaptureFrames, "capture");
            Check.Equal(s.WindowFullscreen, r.WindowFullscreen, "window full screen");
            Check.Equal(s.MemoryCard, r.MemoryCard, "memory card switch");
            Check.True(new AppSettings().MemoryCard, "memory card is on unless switched off");
            Check.False(new AppSettings().WindowFullscreen, "the window starts windowed");

            // The file uses exactly the key names of CONTRACTS.md 11.2.
            JsonObject obj = Json.ParseObject(File.ReadAllText(file));
            string[] keys = new string[] { "player_name", "dolphin_path", "disc_image_path", "fullscreen", "overlay_port",
                "dolphin_port_address", "last_join_text", "duplicate_send", "capture_frames", "window_fullscreen", "memory_card" };
            for (int i = 0; i < keys.Length; i++) Check.True(obj.Has(keys[i]), "key " + keys[i]);
            Check.Equal(keys.Length, obj.Count, "number of keys");
            Check.False(File.Exists(file + ".tmp"), "no temporary file left");

            // Update is load + change + save in one step.
            store.Update(delegate(AppSettings x) { x.PlayerName = "Ben"; });
            Check.Equal("Ben", store.Load().PlayerName, "updated name");
            Check.Equal(47825, store.Load().OverlayPort, "other values kept by update");
        }

        private static void SettingsUnknownKeys()
        {
            string dir = Scratch.NewDir("settings");
            string file = Path.Combine(dir, "config.json");
            File.WriteAllText(file, "{\"player_name\":\"Ann\",\"future_thing\":{\"a\":[1,2,3]},\"volume\":7}");
            SettingsFile store = new SettingsFile(file, null);
            AppSettings s = store.Load();
            Check.Equal("Ann", s.PlayerName, "name");
            s.PlayerName = "Cat";
            store.Save(s);
            JsonObject obj = Json.ParseObject(File.ReadAllText(file));
            Check.Equal("Cat", obj.GetString("player_name", ""), "name saved");
            Check.Equal(7, obj.GetInt("volume", -1), "unknown number kept");
            Check.NotNull(obj.GetObject("future_thing"), "unknown object kept");
            Check.Equal(3, obj.GetObject("future_thing").GetArray("a").Count, "unknown array kept");
        }

        private static void SettingsDamaged()
        {
            string dir = Scratch.NewDir("settings");
            string file = Path.Combine(dir, "config.json");
            File.WriteAllText(file, "{\"player_name\":\"Ann\", this is not json");
            SettingsFile store = new SettingsFile(file, null);
            AppSettings s = store.Load();
            Check.Equal(Proto.DefaultPlayerName, s.PlayerName, "defaults from a damaged file");
            s.PlayerName = "Dee";
            store.Save(s);
            Check.Equal("Dee", store.Load().PlayerName, "saving over a damaged file works");

            File.WriteAllText(file, "[1,2,3]");
            Check.Equal(Proto.DefaultPlayerName, store.Load().PlayerName, "an array is not settings");
            File.WriteAllBytes(file, new byte[0]);
            Check.Equal(Proto.DefaultPlayerName, store.Load().PlayerName, "an empty file is not settings");
        }

        private static void SettingsBadValues()
        {
            string dir = Scratch.NewDir("settings");
            string file = Path.Combine(dir, "config.json");
            File.WriteAllText(file, "{\"player_name\":\"  A very long name that goes on and on  \",\"overlay_port\":70000,"
                + "\"dolphin_port_address\":\"8.8.8.8\",\"fullscreen\":\"yes\",\"dolphin_path\":5}");
            AppSettings s = new SettingsFile(file, null).Load();
            Check.True(s.PlayerName.Length <= Proto.MaxNameLength, "name is cut to the limit");
            Check.Equal(Proto.OverlayPortFirst, s.OverlayPort, "impossible port replaced");
            Check.Equal("127.0.0.1", s.DolphinPortAddress, "a non-loopback address is never accepted");
            Check.True(s.Fullscreen, "wrong type gives the default");
            Check.Equal("", s.DolphinPath, "wrong type gives the default path");

            Check.True(SettingsFile.IsLoopbackV4("127.0.0.1"), "127.0.0.1");
            Check.True(SettingsFile.IsLoopbackV4("127.0.0.18"), "127.0.0.18");
            Check.False(SettingsFile.IsLoopbackV4("192.168.1.5"), "private address");
            Check.False(SettingsFile.IsLoopbackV4("localhost"), "a name");
            Check.False(SettingsFile.IsLoopbackV4("127.1"), "short form");
            Check.False(SettingsFile.IsLoopbackV4("::1"), "IPv6");
            Check.False(SettingsFile.IsLoopbackV4(""), "empty");
        }

        // ---- data folder ------------------------------------------------------------------------

        private static void PathsAppData()
        {
            string exeDir = Scratch.NewDir("app");
            string appData = Scratch.NewDir("appdata");
            AppPaths p = PathLayout.Build(exeDir, appData);
            Check.False(p.Portable, "not portable");
            Check.Equal(exeDir, p.ExeDir, "exe dir");
            Check.Equal(Path.Combine(appData, "DoubleDashOnline"), p.DataDir, "data dir");
            Check.Equal(Path.Combine(p.DataDir, "config.json"), p.ConfigFile, "config");
            Check.Equal(Path.Combine(p.DataDir, "game"), p.GameDir, "game");
            Check.Equal(Path.Combine(p.DataDir, "dolphin-user"), p.DolphinUserDir, "dolphin user");
            Check.Equal(Path.Combine(p.DataDir, "logs"), p.LogsDir, "logs");
            Check.Equal(Path.Combine(p.DataDir, "temp"), p.TempDir, "temp");
            Check.False(Directory.Exists(p.DataDir), "building paths creates nothing");

            // The real default: under the real %APPDATA%, and never Dolphin's own folder.
            AppPaths real = PathLayout.Build(exeDir, null);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            Check.Equal(Path.Combine(roaming, "DoubleDashOnline"), real.DataDir, "default data dir");
            Check.False(PathLayout.IsInside(Path.Combine(roaming, "Dolphin Emulator"), real.DolphinUserDir), "private Dolphin folder is not Dolphin's own");
        }

        private static void PathsPortable()
        {
            string exeDir = Scratch.NewDir("app");
            string appData = Scratch.NewDir("appdata");
            File.WriteAllBytes(Path.Combine(exeDir, "portable.txt"), new byte[0]);
            AppPaths p = PathLayout.Build(exeDir, appData);
            Check.True(p.Portable, "portable");
            Check.Equal(exeDir, p.DataDir, "data beside the exe");
            Check.Equal(Path.Combine(exeDir, "config.json"), p.ConfigFile, "config beside the exe");
            Check.Equal(Path.Combine(exeDir, "game"), p.GameDir, "game beside the exe");
            Check.Equal(Path.Combine(exeDir, "logs"), p.LogsDir, "logs beside the exe");
        }

        private static void EnginePortable()
        {
            string exeDir = Scratch.NewDir("app");
            string appData = Scratch.NewDir("appdata");
            File.WriteAllBytes(Path.Combine(exeDir, "portable.txt"), new byte[0]);
            EngineOptions o = new EngineOptions();
            o.AppDataRoot = appData;
            o.DolphinSearchDirs = new string[0];
            using (EngineCore engine = new EngineCore(exeDir, new FakeClock(), o))
            {
                engine.Log.App("test", "Hello.");
                AppSettings s = engine.SettingsStore.Load();
                s.PlayerName = "Eve";
                engine.SettingsStore.Save(s);
            }
            Check.True(File.Exists(Path.Combine(exeDir, "config.json")), "config beside the exe");
            Check.True(File.Exists(Path.Combine(Path.Combine(exeDir, "logs"), "app.log")), "log beside the exe");
            Check.Equal(0, Directory.GetFileSystemEntries(appData).Length, "nothing written to the app-data folder in portable mode");
        }

        // ---- logs -------------------------------------------------------------------------------

        /// <summary>The lines of a log file that its writer still holds open.</summary>
        private static string[] LiveLines(string path)
        {
            return Scratch.ReadShared(path).Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static void LogRotation()
        {
            string logs = Path.Combine(Scratch.NewDir("logs"), "logs");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "app.log"), "session two app");
            File.WriteAllText(Path.Combine(logs, "app.previous.log"), "session one app");
            File.WriteAllText(Path.Combine(logs, "online.log"), "session two online");

            using (FileLog log = new FileLog(logs, new FakeClock(), FileLog.MaxFileBytes, false))
            {
                log.App("engine", "Third session.");
                log.Online("rooms", "Player 3 joined.");
                log.Flush();
            }
            Check.Equal("session two app", File.ReadAllText(Path.Combine(logs, "app.previous.log")), "previous app log is the last session");
            Check.Equal("session two online", File.ReadAllText(Path.Combine(logs, "online.previous.log")), "previous online log is the last session");
            string app = File.ReadAllText(Path.Combine(logs, "app.log"));
            string online = File.ReadAllText(Path.Combine(logs, "online.log"));
            Check.Contains(app, "Third session.", "new app log");
            Check.True(app.IndexOf("session two", StringComparison.Ordinal) < 0, "new app log starts empty");
            Check.Contains(online, "Player 3 joined.", "new online log");
            Check.True(online.IndexOf("Third session", StringComparison.Ordinal) < 0, "channels do not mix");
            Check.Equal(4, Directory.GetFiles(logs).Length, "exactly four files");

            // A third start: the second session's files become the previous ones.
            using (FileLog log = new FileLog(logs, new FakeClock(), FileLog.MaxFileBytes, false))
            {
                log.Flush();
            }
            Check.Contains(File.ReadAllText(Path.Combine(logs, "app.previous.log")), "Third session.", "rotated again");
        }

        private static void LogFormatTest()
        {
            string logs = Path.Combine(Scratch.NewDir("logs"), "logs");
            using (FileLog log = new FileLog(logs, new FakeClock(), FileLog.MaxFileBytes, false))
            {
                log.Write(LogChannel.Online, "rooms", "Player 2 and Player 5 are connected directly (round trip 24 ms).");
                log.Write(LogChannel.App, "engine", "Line one\r\nline two");
                log.Flush();
                string[] online = LiveLines(log.PathOf(LogChannel.Online));
                Check.Equal(2, online.Length, "header + one line");
                Check.Contains(online[0], "Double Dash Online " + Proto.AppVersion, "first line names the app version");
                Check.Contains(online[0], "protocol " + Proto.ProtocolVersion, "first line names the protocol version");
                Check.True(Regex.IsMatch(online[0], "\\d{4}-\\d{2}-\\d{2}"), "first line has the date");
                Check.True(Regex.IsMatch(online[1], "^\\d\\d:\\d\\d:\\d\\d\\.\\d{3} \\[rooms\\] Player 2 and Player 5 are connected directly \\(round trip 24 ms\\)\\.$"),
                    "line format: " + online[1]);
                string[] app = LiveLines(log.PathOf(LogChannel.App));
                Check.Equal(2, app.Length, "one event is one line even with line breaks in it");
            }
        }

        private static void LogScrub()
        {
            Check.Equal("Connected to [address removed] now.", FileLog.ScrubAddresses("Connected to 203.0.113.5 now."), "plain address");
            Check.Equal("At [address removed]:47820.", FileLog.ScrubAddresses("At 192.168.1.20:47820."), "address with a port");
            Check.Equal("[address removed]", FileLog.ScrubAddresses("10.77.1.3"), "whole line");
            Check.Equal("Version 1.0.0 of the patch.", FileLog.ScrubAddresses("Version 1.0.0 of the patch."), "three-part versions stay");
            Check.Equal("Build 10.0.26300.1.5 here.", FileLog.ScrubAddresses("Build 10.0.26300.1.5 here."), "longer dotted numbers stay");
            Check.Equal("Value 300.1.2.3 is odd.", FileLog.ScrubAddresses("Value 300.1.2.3 is odd."), "numbers over 255 are not addresses");
            Check.Equal("Round trip 24 ms.", FileLog.ScrubAddresses("Round trip 24 ms."), "ordinary numbers stay");
            Check.Equal("a [address removed] b [address removed].", FileLog.ScrubAddresses("a 1.2.3.4 b 5.6.7.8."), "two addresses");

            string logs = Path.Combine(Scratch.NewDir("logs"), "logs");
            using (FileLog log = new FileLog(logs, new FakeClock(), FileLog.MaxFileBytes, false))
            {
                log.Online("overlay", "Host is at 198.51.100.7.");
                log.Flush();
                string text = Scratch.ReadShared(log.PathOf(LogChannel.Online));
                Check.True(text.IndexOf("198.51.100.7", StringComparison.Ordinal) < 0, "an address never reaches the file");
                Check.Contains(text, "[address removed]", "blanked instead");
            }
        }

        private static void LogCap()
        {
            string logs = Path.Combine(Scratch.NewDir("logs"), "logs");
            using (FileLog log = new FileLog(logs, new FakeClock(), 2000, false))
            {
                for (int i = 0; i < 200; i++) log.App("engine", "Filling line number " + i + " with some words.");
                log.Flush();
                for (int i = 0; i < 50; i++) log.App("engine", "More after the limit " + i + ".");
                log.Flush();
                string path = log.PathOf(LogChannel.App);
                long length = new FileInfo(path).Length;
                Check.True(length <= 2000 + 200, "file stopped near the limit (was " + length + ")");
                string[] lines = LiveLines(path);
                Check.Contains(lines[lines.Length - 1], "size limit", "last line says why it stopped");
                // The other file is not affected.
                log.Online("rooms", "Still writing here.");
                log.Flush();
                Check.Contains(Scratch.ReadShared(log.PathOf(LogChannel.Online)), "Still writing here.", "online log still works");
            }
        }

        private static void LogSecondCopy()
        {
            string logs = Path.Combine(Scratch.NewDir("logs"), "logs");
            using (FileLog first = new FileLog(logs, new FakeClock(), FileLog.MaxFileBytes, false))
            using (FileLog second = new FileLog(logs, new FakeClock(), FileLog.MaxFileBytes, false))
            {
                first.App("engine", "From the first copy.");
                second.App("engine", "From the second copy.");
                first.Flush();
                second.Flush();
                Check.Equal("app.log", Path.GetFileName(first.PathOf(LogChannel.App)), "first copy's file");
                Check.Equal("app.2.log", Path.GetFileName(second.PathOf(LogChannel.App)), "second copy's file");
                Check.Contains(Scratch.ReadShared(second.PathOf(LogChannel.App)), "From the second copy.", "second copy wrote its own file");
            }
            Check.Contains(File.ReadAllText(Path.Combine(logs, "app.log")), "From the first copy.", "first copy's log is intact");
        }

        private static void LogNoFolder()
        {
            string dir = Scratch.NewDir("logs");
            string blocker = Path.Combine(dir, "logs");
            File.WriteAllText(blocker, "a file where the folder should be");
            using (FileLog log = new FileLog(blocker, new FakeClock(), FileLog.MaxFileBytes, false))
            {
                log.App("engine", "Nowhere to go.");
                log.Online("rooms", null);
                log.Write((LogChannel)99, null, null);
                log.Flush();
                Check.IsNull(log.PathOf(LogChannel.App), "no file could be opened");
            }
            // And with the writer thread running, start to finish.
            string logs = Path.Combine(Scratch.NewDir("logs"), "logs");
            FileLog threaded = new FileLog(logs, new SystemClock());
            threaded.App("engine", "Written by the background thread.");
            string path = threaded.PathOf(LogChannel.App);
            bool seen = Scratch.WaitUntil(delegate()
            {
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (StreamReader r = new StreamReader(fs))
                    {
                        return r.ReadToEnd().IndexOf("background thread", StringComparison.Ordinal) >= 0;
                    }
                }
                catch (IOException) { return false; }
            }, 3000);
            threaded.Dispose();
            threaded.App("engine", "After dispose: ignored.");
            Check.True(seen, "the writer thread flushed the line within three seconds");
        }

        // ---- INI --------------------------------------------------------------------------------

        private static void IniBasics()
        {
            IniText ini = IniText.Parse("; comment\r\n[Core]\r\nA = 1\r\nB=two words \r\n\r\n# other\r\n[Empty]\r\n[core]\r\nC =\r\nA = 3\r\njunk line\r\n");
            Check.Equal("3", ini.Get("Core", "A"), "later value wins, sections merge without regard to case");
            Check.Equal("two words", ini.Get("CORE", "b"), "trimmed value, case-blind lookup");
            Check.Equal("", ini.Get("Core", "C"), "empty value is a value");
            Check.IsNull(ini.Get("Core", "D"), "missing key");
            Check.IsNull(ini.Get("Nope", "A"), "missing section");
            Check.True(ini.HasSection("Empty"), "empty section kept");
            Check.Equal("[Core]\r\nA = 3\r\nB = two words\r\nC = \r\n[Empty]\r\n", ini.Write(), "written form");
            ini.Set("New", "K", "v\r\ninjected = 1");
            Check.Equal("v  injected = 1", ini.Get("New", "K"), "a value cannot add a line");
            ini.Remove("Core", "b");
            Check.IsNull(ini.Get("Core", "B"), "removed");

            string dir = Scratch.NewDir("ini");
            string file = Path.Combine(dir, "x.ini");
            ini.Save(file);
            Check.Equal(ini.Write(), File.ReadAllText(file), "saved text");
            Check.Equal(ini.Write(), IniText.TryLoad(file).Write(), "load gives the same document");
            Check.IsNull(IniText.TryLoad(Path.Combine(dir, "missing.ini")), "missing file gives null");
            byte[] raw = File.ReadAllBytes(file);
            Check.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF, "no byte-order mark");
        }

        private static void IniDolphinExpected()
        {
            ProfileRequest r = new ProfileRequest();
            r.UserDir = "C:\\Data\\DoubleDashOnline\\dolphin-user";
            r.MacText = SlotAddress.MacText(2);
            r.XlinkAddress = "127.0.0.1";
            r.Fullscreen = true;
            string expected =
                "[Core]\r\n" +
                "SerialPort1 = 10\r\n" +
                "BBA_XLINK_IP = 127.0.0.1\r\n" +
                "BBA_MAC = 00:09:bf:77:01:03\r\n" +
                "BBA_XLINK_CHAT_OSD = True\r\n" +
                "EnableCheats = False\r\n" +
                "EmulationSpeed = 1.0\r\n" +
                "OverclockEnable = False\r\n" +
                "Overclock = 1.0\r\n" +
                "VIOverclockEnable = False\r\n" +
                "CPUThread = True\r\n" +
                "SkipIPL = True\r\n" +
                "EnableSaveStates = False\r\n" +
                "AudioStretch = False\r\n" +
                "SlotA = 8\r\n" +
                "SlotB = 255\r\n" +
                "GCIFolderAPathOverride = C:\\Data\\DoubleDashOnline\\dolphin-user\\MemoryCard\r\n" +
                "[Interface]\r\n" +
                "ConfirmStop = False\r\n" +
                "PauseOnFocusLost = False\r\n" +
                "UsePanicHandlers = False\r\n" +
                "OnScreenDisplayMessages = True\r\n" +
                "[Input]\r\n" +
                "BackgroundInput = True\r\n" +
                "[Display]\r\n" +
                "Fullscreen = True\r\n" +
                "RenderToMain = False\r\n" +
                "[Analytics]\r\n" +
                "Enabled = False\r\n" +
                "PermissionAsked = True\r\n" +
                "[AutoUpdate]\r\n" +
                "UpdateTrack = \r\n" +
                "[General]\r\n" +
                "ISOPaths = 0\r\n";
            Check.Equal(expected, ProfileWriter.BuildDolphinIni(r, null).Write(), "Dolphin.ini");

            // With the player's own Dolphin.ini: only the video backend and controller port types are carried over.
            IniText players = IniText.Parse("[Core]\nGFXBackend = Vulkan\nSIDevice0 = 12\nSIDevice2 = 6\nEmulationSpeed = 2.0\nEnableCheats = True\nSerialPort1 = 255\nSlotA = 1\n"
                + "[Interface]\nPauseOnFocusLost = True\n[General]\nISOPath0 = D:\\Games\nISOPaths = 1\n");
            r.Fullscreen = false;
            r.XlinkAddress = "127.0.0.13";
            IniText merged = ProfileWriter.BuildDolphinIni(r, players);
            Check.Equal("Vulkan", merged.Get("Core", "GFXBackend"), "video backend carried over");
            Check.Equal("12", merged.Get("Core", "SIDevice0"), "controller port type carried over");
            Check.Equal("6", merged.Get("Core", "SIDevice2"), "controller port type carried over (port 3)");
            Check.IsNull(merged.Get("Core", "SIDevice1"), "nothing invented");
            Check.Equal("1.0", merged.Get("Core", "EmulationSpeed"), "speed stays locked");
            Check.Equal("False", merged.Get("Core", "EnableCheats"), "cheats stay off");
            Check.Equal("10", merged.Get("Core", "SerialPort1"), "adapter stays ours");
            Check.Equal("8", merged.Get("Core", "SlotA"), "memory card stays ours");
            Check.Equal("False", merged.Get("Interface", "PauseOnFocusLost"), "no pause on focus loss");
            Check.Equal("False", merged.Get("Display", "Fullscreen"), "window mode when asked");
            Check.Equal("127.0.0.13", merged.Get("Core", "BBA_XLINK_IP"), "test-instance address");
            Check.IsNull(merged.Get("General", "ISOPath0"), "the player's game folders are not copied");
            Check.Equal("0", merged.Get("General", "ISOPaths"), "no game list");
        }

        private static void IniGfx()
        {
            Check.Equal("[Settings]\r\nShaderCompilationMode = 2\r\nWaitForShadersBeforeStarting = True\r\n",
                ProfileWriter.BuildGfxIni(null).Write(), "GFX.ini with nothing to start from");
            IniText players = IniText.Parse("[Enhancements]\nPostProcessingShader = \n[Settings]\nShaderCompilationMode = 0\nInternalResolution = 3\nWaitForShadersBeforeStarting = False\n[Hardware]\nVSync = True\n");
            string expected =
                "[Enhancements]\r\n" +
                "PostProcessingShader = \r\n" +
                "[Settings]\r\n" +
                "ShaderCompilationMode = 2\r\n" +
                "InternalResolution = 3\r\n" +
                "WaitForShadersBeforeStarting = True\r\n" +
                "[Hardware]\r\n" +
                "VSync = True\r\n";
            Check.Equal(expected, ProfileWriter.BuildGfxIni(players).Write(), "GFX.ini from the player's own");
        }

        private static void IniHotkeys()
        {
            StringBuilder e = new StringBuilder();
            e.Append("[Hotkeys]\r\n");
            e.Append("Device = DInput/0/Keyboard Mouse\r\n");
            e.Append("General/Open = \r\n");
            e.Append("General/Change Disc = \r\n");
            e.Append("General/Eject Disc = \r\n");
            e.Append("General/Refresh Game List = \r\n");
            e.Append("General/Toggle Pause = \r\n");
            e.Append("General/Stop = \r\n");
            e.Append("General/Reset = \r\n");
            e.Append("General/Toggle Fullscreen = @(Alt+RETURN)\r\n");
            e.Append("General/Take Screenshot = \r\n");
            e.Append("General/Exit = \r\n");
            e.Append("Emulation Speed/Decrease Emulation Speed = \r\n");
            e.Append("Emulation Speed/Increase Emulation Speed = \r\n");
            e.Append("Emulation Speed/Disable Emulation Speed Limit = \r\n");
            e.Append("Frame Advance/Frame Advance = \r\n");
            e.Append("Frame Advance/Frame Advance Decrease Speed = \r\n");
            e.Append("Frame Advance/Frame Advance Increase Speed = \r\n");
            e.Append("Frame Advance/Frame Advance Reset Speed = \r\n");
            e.Append("Movie/Start Recording = \r\n");
            e.Append("Movie/Play Recording = \r\n");
            e.Append("Movie/Export Recording = \r\n");
            e.Append("Movie/Read-Only Mode = \r\n");
            for (int i = 1; i <= 10; i++) e.Append("Load State/Load State Slot " + i + " = \r\n");
            e.Append("Load State/Load from Selected Slot = \r\n");
            for (int i = 1; i <= 10; i++) e.Append("Save State/Save State Slot " + i + " = \r\n");
            e.Append("Save State/Save to Selected Slot = \r\n");
            for (int i = 1; i <= 10; i++) e.Append("Select State/Select State Slot " + i + " = \r\n");
            for (int i = 1; i <= 10; i++) e.Append("Load Last State/Load State Last " + i + " = \r\n");
            e.Append("Other State Hotkeys/Save Oldest State = \r\n");
            e.Append("Other State Hotkeys/Undo Load State = \r\n");
            e.Append("Other State Hotkeys/Undo Save State = \r\n");
            e.Append("Other State Hotkeys/Save State = \r\n");
            e.Append("Other State Hotkeys/Load State = \r\n");
            e.Append("Other State Hotkeys/Increase Selected State Slot = \r\n");
            e.Append("Other State Hotkeys/Decrease Selected State Slot = \r\n");
            IniText locked = ProfileWriter.BuildHotkeysIni(false);
            Check.Equal(e.ToString(), locked.Write(), "Hotkeys.ini");
            Check.Equal(e.ToString().Replace("General/Stop = ", "General/Stop = ESCAPE"), ProfileWriter.BuildHotkeysIni(true).Write(), "Escape can be made to end the game");
            Check.False(new ProfileRequest().EscapeStopsGame, "but it does not unless somebody asks for it");
            Check.False(new EngineOptions().EscapeStopsGame, "and the app does not ask");
            // Everything that could pause, slow, speed up, reset, rewind or end the game is unbound.
            IList<string> keys = locked.KeysOf("Hotkeys");
            int bound = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] == "Device") continue;
                if (locked.Get("Hotkeys", keys[i]).Length > 0) bound++;
            }
            Check.Equal(1, bound, "only full-screen toggle keeps a key");
        }

        // ---- command line -----------------------------------------------------------------------

        private static void CmdExact()
        {
            GameLaunch launch = new GameLaunch();
            launch.Slot = 2;
            string[] args = LaunchCommand.BuildArguments("C:\\Users\\Someone\\AppData\\Roaming\\DoubleDashOnline\\dolphin-user",
                "C:\\Users\\Someone\\AppData\\Roaming\\DoubleDashOnline\\game\\sys\\main.dol", launch);
            string[] expected = new string[]
            {
                "-u", "C:\\Users\\Someone\\AppData\\Roaming\\DoubleDashOnline\\dolphin-user",
                "-b",
                "-e", "C:\\Users\\Someone\\AppData\\Roaming\\DoubleDashOnline\\game\\sys\\main.dol",
                "-C", "Dolphin.Core.SerialPort1=10",
                "-C", "Dolphin.Core.BBA_XLINK_IP=127.0.0.1",
                "-C", "Dolphin.Core.BBA_MAC=00:09:bf:77:01:03",
                "-C", "Dolphin.Core.BBA_XLINK_CHAT_OSD=True",
                "-C", "Dolphin.Core.EnableCheats=False",
                "-C", "Dolphin.Display.Fullscreen=True"
            };
            Check.Equal(string.Join("\n", expected), string.Join("\n", args), "arguments");
            Check.Equal("-u C:\\Users\\Someone\\AppData\\Roaming\\DoubleDashOnline\\dolphin-user -b -e C:\\Users\\Someone\\AppData\\Roaming\\DoubleDashOnline\\game\\sys\\main.dol"
                + " -C Dolphin.Core.SerialPort1=10 -C Dolphin.Core.BBA_XLINK_IP=127.0.0.1 -C Dolphin.Core.BBA_MAC=00:09:bf:77:01:03"
                + " -C Dolphin.Core.BBA_XLINK_CHAT_OSD=True -C Dolphin.Core.EnableCheats=False -C Dolphin.Display.Fullscreen=True",
                LaunchCommand.JoinArguments(args), "command-line tail");

            // Every slot gets its own adapter address; host is slot 0.
            for (int slot = 0; slot < 8; slot++)
            {
                launch.Slot = slot;
                launch.Fullscreen = false;
                launch.DolphinPortAddress = "127.0.0." + (10 + slot);
                string[] a = LaunchCommand.BuildArguments("u", "g", launch);
                Check.Equal("Dolphin.Core.BBA_MAC=00:09:bf:77:01:0" + (slot + 1), a[10], "adapter address of slot " + slot);
                Check.Equal("Dolphin.Core.BBA_XLINK_IP=127.0.0." + (10 + slot), a[8], "port address of slot " + slot);
                Check.Equal("Dolphin.Display.Fullscreen=False", a[16], "window mode");
            }
        }

        [DllImport("shell32.dll", SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string commandLine, out int argCount);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        private static string[] SplitLikeWindows(string commandLine)
        {
            int count;
            IntPtr argv = CommandLineToArgvW(commandLine, out count);
            if (argv == IntPtr.Zero) throw new InvalidOperationException("CommandLineToArgvW failed");
            try
            {
                string[] result = new string[count];
                for (int i = 0; i < count; i++) result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
                return result;
            }
            finally
            {
                LocalFree(argv);
            }
        }

        private static void CmdQuoting()
        {
            Check.Equal("plain", LaunchCommand.JoinArguments(new string[] { "plain" }), "no quotes when not needed");
            Check.Equal("\"two words\"", LaunchCommand.JoinArguments(new string[] { "two words" }), "space");
            Check.Equal("\"\"", LaunchCommand.JoinArguments(new string[] { "" }), "empty");
            Check.Equal("\"C:\\a b\\\\\"", LaunchCommand.JoinArguments(new string[] { "C:\\a b\\" }), "trailing backslash before the closing quote is doubled");
            Check.Equal("C:\\a\\b\\", LaunchCommand.JoinArguments(new string[] { "C:\\a\\b\\" }), "backslashes alone need nothing");
            Check.Equal("\"say \\\"hi\\\"\"", LaunchCommand.JoinArguments(new string[] { "say \"hi\"" }), "quotes");

            // Windows itself must split our command line back into exactly what we meant.
            string[][] cases = new string[][]
            {
                new string[] { "-u", "C:\\Users\\Two Words\\App Data\\dolphin-user", "-b", "-e", "D:\\My Games\\game\\sys\\main.dol" },
                new string[] { "C:\\ends with slash\\", "next" },
                new string[] { "a\"b", "c\\\"d", "e\\\\", "" , "tab\there" },
                new string[] { "-C", "Dolphin.Core.BBA_MAC=00:09:bf:77:01:08" },
                new string[] { "C:\\Users\\J\u00fcrgen \u5c71\u7530\\dolphin-user" }
            };
            for (int i = 0; i < cases.Length; i++)
            {
                string exe = "C:\\Program Files\\Dolphin x64\\Dolphin.exe";
                string line = LaunchCommand.FullCommandLine(exe, cases[i]);
                string[] back = SplitLikeWindows(line);
                Check.Equal(cases[i].Length + 1, back.Length, "argument count of case " + i + " (" + line + ")");
                Check.Equal(exe, back[0], "program of case " + i);
                for (int k = 0; k < cases[i].Length; k++) Check.Equal(cases[i][k], back[k + 1], "argument " + k + " of case " + i);
            }
        }

        private static void CmdRefusals()
        {
            GameLaunch launch = new GameLaunch();
            launch.Slot = 8;
            Check.Throws<ArgumentException>(delegate() { LaunchCommand.BuildArguments("u", "g", launch); }, "slot 8");
            launch.Slot = -1;
            Check.Throws<ArgumentException>(delegate() { LaunchCommand.BuildArguments("u", "g", launch); }, "slot -1");
            launch.Slot = 0;
            launch.DolphinPortAddress = "192.168.1.10";
            Check.Throws<ArgumentException>(delegate() { LaunchCommand.BuildArguments("u", "g", launch); }, "home-network address");
            launch.DolphinPortAddress = "example.com";
            Check.Throws<ArgumentException>(delegate() { LaunchCommand.BuildArguments("u", "g", launch); }, "a host name");
            launch.DolphinPortAddress = "127.0.0.1 -C Dolphin.Core.EnableCheats=True";
            Check.Throws<ArgumentException>(delegate() { LaunchCommand.BuildArguments("u", "g", launch); }, "smuggled option");
            launch.DolphinPortAddress = "127.0.0.1";
            Check.Throws<ArgumentException>(delegate() { LaunchCommand.BuildArguments("", "g", launch); }, "no user folder");
            Check.Throws<ArgumentNullException>(delegate() { LaunchCommand.BuildArguments("u", "g", null); }, "no launch");
        }
    }
}
