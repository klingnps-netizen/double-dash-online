using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Ddo.Engine
{
    /// <summary>What the private Dolphin profile is built from.</summary>
    internal sealed class ProfileRequest
    {
        /// <summary>The private user folder passed to Dolphin with -u. Everything is written under it.</summary>
        public string UserDir = "";
        /// <summary>Adapter address for this room slot, e.g. "00:09:bf:77:01:03".</summary>
        public string MacText = "";
        /// <summary>Loopback address this app's Dolphin port listens on.</summary>
        public string XlinkAddress = Proto.DolphinLoopbackAddress;
        public bool Fullscreen = true;
        /// <summary>
        /// True: Escape ends the game at once (Dolphin's own default key, and ConfirmStop is off, so
        /// it does not ask). False (what the app uses): only the app ends the game.
        /// </summary>
        public bool EscapeStopsGame;
        /// <summary>
        /// True (the contract, DESIGN 7.7.6): slot A is a GCI-folder memory card this app owns.
        /// False: no memory card at all, so the game runs on its factory-default record every boot.
        /// </summary>
        public bool MemoryCard = true;
        /// <summary>The player's normal Dolphin user folder(s), in order. READ ONLY. May be empty.</summary>
        public string[] NormalUserDirs = new string[0];
        /// <summary>Folders that may hold *.gci save files every player should start from. May be empty.</summary>
        public string[] SaveSeedDirs = new string[0];
    }

    internal sealed class ProfileResult
    {
        public bool ControllerCopied;
        /// <summary>What to tell the player when no controller will drive the game (ControllerCheck), or null.</summary>
        public string ControllerCaution;
        /// <summary>The normal Dolphin folder settings were read from, or null.</summary>
        public string SourceUserDir;
        public int SaveFilesSeeded;
        public string MemoryCardDir = "";
        public readonly List<string> Notes = new List<string>();
    }

    /// <summary>
    /// Writes the private, locked-down Dolphin profile (DESIGN 7.7.5 and 7.7.6) as INI files under
    /// dolphin-user\Config, copies the player's controller settings in (read-only from their normal
    /// Dolphin folder), and owns a GCI-folder memory card.
    ///
    /// Where each key name comes from is listed in the package README. In short: section and key
    /// names were read out of the Dolphin.exe on the build PC (build 2612) and from the INI files
    /// Dolphin itself wrote there; nothing here has been confirmed by starting Dolphin.
    /// </summary>
    internal static class ProfileWriter
    {
        public const string ConfigFolder = "Config";
        public const string MemoryCardFolder = "MemoryCard";
        public const string KeyboardDevice = "DInput/0/Keyboard Mouse";

        /// <summary>EXI device numbers (Dolphin's EXIDeviceType): 8 = GCI folder, 10 = XLink Kai adapter, 255 = nothing.</summary>
        public const int SlotGciFolder = 8;
        public const int SerialPortXlink = 10;
        public const int SlotNothing = 255;
        /// <summary>GFX.ini ShaderCompilationMode: 2 = asynchronous ubershaders ("hybrid"), no compile stutter.</summary>
        public const int ShaderModeHybridUber = 2;

        // ---- Dolphin.ini -------------------------------------------------------------------------

        /// <param name="playersIni">The player's own Dolphin.ini (read-only source for the video backend and controller port types), or null.</param>
        public static IniText BuildDolphinIni(ProfileRequest r, IniText playersIni)
        {
            IniText ini = new IniText();
            // The network adapter. The same five are also passed on the command line, which wins.
            ini.Set("Core", "SerialPort1", SerialPortXlink);
            ini.Set("Core", "BBA_XLINK_IP", r.XlinkAddress);
            ini.Set("Core", "BBA_MAC", r.MacText);
            ini.Set("Core", "BBA_XLINK_CHAT_OSD", true);
            ini.Set("Core", "EnableCheats", false);
            // One slow, paused or sped-up console stalls every other console (DESIGN 7.7.5).
            ini.Set("Core", "EmulationSpeed", "1.0");
            ini.Set("Core", "OverclockEnable", false);
            ini.Set("Core", "Overclock", "1.0");
            ini.Set("Core", "VIOverclockEnable", false);
            ini.Set("Core", "CPUThread", true);
            ini.Set("Core", "SkipIPL", true);
            ini.Set("Core", "EnableSaveStates", false);
            ini.Set("Core", "AudioStretch", false);
            // The memory card: a folder of save files this app owns (DESIGN 7.7.6).
            ini.Set("Core", "SlotA", r.MemoryCard ? SlotGciFolder : SlotNothing);
            ini.Set("Core", "SlotB", SlotNothing);
            if (r.MemoryCard) ini.Set("Core", "GCIFolderAPathOverride", Path.Combine(r.UserDir, MemoryCardFolder));
            if (playersIni != null)
            {
                Carry(playersIni, ini, "Core", "GFXBackend");
                for (int i = 0; i < 4; i++)
                {
                    Carry(playersIni, ini, "Core", "SIDevice" + i.ToString(CultureInfo.InvariantCulture));
                }
            }
            ini.Set("Interface", "ConfirmStop", false);
            ini.Set("Interface", "PauseOnFocusLost", false);
            ini.Set("Interface", "UsePanicHandlers", false);
            ini.Set("Interface", "OnScreenDisplayMessages", true);
            ini.Set("Input", "BackgroundInput", true);
            ini.Set("Display", "Fullscreen", r.Fullscreen);
            ini.Set("Display", "RenderToMain", false);
            // No first-run questions and no update prompt over the game.
            ini.Set("Analytics", "Enabled", false);
            ini.Set("Analytics", "PermissionAsked", true);
            ini.Set("AutoUpdate", "UpdateTrack", "");
            ini.Set("General", "ISOPaths", 0);
            return ini;
        }

        private static void Carry(IniText from, IniText to, string section, string key)
        {
            string v = from.Get(section, key);
            if (v != null && v.Length > 0 && v.Length < 64) to.Set(section, key, v);
        }

        /// <summary>[Core] keys that must not be overridden by one of Dolphin's bundled per-game INI files.</summary>
        public static string[] ForcedCoreKeys()
        {
            return new string[]
            {
                "SerialPort1", "BBA_XLINK_IP", "BBA_MAC", "BBA_XLINK_CHAT_OSD", "EnableCheats", "EmulationSpeed",
                "OverclockEnable", "Overclock", "VIOverclockEnable", "CPUThread", "EnableSaveStates",
                "SlotA", "SlotB", "GCIFolderAPathOverride"
            };
        }

        /// <summary>
        /// Setting and hotkey names this profile relies on. The Dolphin check looks for each as text
        /// inside Dolphin.exe; a name that is not there means that build ignores that line.
        /// </summary>
        public static string[] SettingNamesToVerify()
        {
            return new string[]
            {
                "SerialPort1", "BBA_XLINK_IP", "BBA_MAC", "BBA_XLINK_CHAT_OSD", "EnableCheats", "EmulationSpeed",
                "OverclockEnable", "VIOverclockEnable", "CPUThread", "SkipIPL", "EnableSaveStates", "AudioStretch",
                "SlotA", "GCIFolderAPathOverride", "ConfirmStop", "PauseOnFocusLost", "UsePanicHandlers",
                "OnScreenDisplayMessages", "BackgroundInput", "Fullscreen", "RenderToMain", "PermissionAsked",
                "UpdateTrack", "ShaderCompilationMode", "WaitForShadersBeforeStarting",
                "Toggle Pause", "Disable Emulation Speed Limit", "Frame Advance", "Load State Slot 1",
                "Save State Slot 1", "Undo Load State", "Other State Hotkeys"
            };
        }

        // ---- GFX.ini -----------------------------------------------------------------------------

        /// <summary>The player's own graphics choices (backend options, resolution) are kept; the shader mode is forced.</summary>
        public static IniText BuildGfxIni(IniText playersGfx)
        {
            IniText ini = new IniText();
            if (playersGfx != null) ini.Overlay(playersGfx);
            ini.Set("Settings", "ShaderCompilationMode", ShaderModeHybridUber);
            ini.Set("Settings", "WaitForShadersBeforeStarting", true);
            return ini;
        }

        // ---- Hotkeys.ini -------------------------------------------------------------------------

        /// <summary>
        /// Every hotkey that could pause, slow, speed up, reset, rewind or end this console is
        /// written with an empty binding. One is kept: Alt+Enter, in and out of full screen.
        ///
        /// Escape is Dolphin's default key for "stop". It must stay unbound: ConfirmStop is off (its
        /// question would pause this console and with it everybody else's), so one press would end
        /// the game without a word, and in the app's own window Escape means "back".
        /// </summary>
        public static IniText BuildHotkeysIni(bool escapeStopsGame)
        {
            IniText ini = new IniText();
            const string s = "Hotkeys";
            ini.Set(s, "Device", KeyboardDevice);
            ini.Set(s, "General/Open", "");
            ini.Set(s, "General/Change Disc", "");
            ini.Set(s, "General/Eject Disc", "");
            ini.Set(s, "General/Refresh Game List", "");
            ini.Set(s, "General/Toggle Pause", "");
            ini.Set(s, "General/Stop", escapeStopsGame ? "ESCAPE" : "");
            ini.Set(s, "General/Reset", "");
            ini.Set(s, "General/Toggle Fullscreen", "@(Alt+RETURN)");
            ini.Set(s, "General/Take Screenshot", "");
            ini.Set(s, "General/Exit", "");
            ini.Set(s, "Emulation Speed/Decrease Emulation Speed", "");
            ini.Set(s, "Emulation Speed/Increase Emulation Speed", "");
            ini.Set(s, "Emulation Speed/Disable Emulation Speed Limit", "");
            ini.Set(s, "Frame Advance/Frame Advance", "");
            ini.Set(s, "Frame Advance/Frame Advance Decrease Speed", "");
            ini.Set(s, "Frame Advance/Frame Advance Increase Speed", "");
            ini.Set(s, "Frame Advance/Frame Advance Reset Speed", "");
            ini.Set(s, "Movie/Start Recording", "");
            ini.Set(s, "Movie/Play Recording", "");
            ini.Set(s, "Movie/Export Recording", "");
            ini.Set(s, "Movie/Read-Only Mode", "");
            for (int i = 1; i <= 10; i++) ini.Set(s, "Load State/Load State Slot " + Num(i), "");
            ini.Set(s, "Load State/Load from Selected Slot", "");
            for (int i = 1; i <= 10; i++) ini.Set(s, "Save State/Save State Slot " + Num(i), "");
            ini.Set(s, "Save State/Save to Selected Slot", "");
            for (int i = 1; i <= 10; i++) ini.Set(s, "Select State/Select State Slot " + Num(i), "");
            for (int i = 1; i <= 10; i++) ini.Set(s, "Load Last State/Load State Last " + Num(i), "");
            ini.Set(s, "Other State Hotkeys/Save Oldest State", "");
            ini.Set(s, "Other State Hotkeys/Undo Load State", "");
            ini.Set(s, "Other State Hotkeys/Undo Save State", "");
            ini.Set(s, "Other State Hotkeys/Save State", "");
            ini.Set(s, "Other State Hotkeys/Load State", "");
            ini.Set(s, "Other State Hotkeys/Increase Selected State Slot", "");
            ini.Set(s, "Other State Hotkeys/Decrease Selected State Slot", "");
            return ini;
        }

        private static string Num(int i)
        {
            return i.ToString(CultureInfo.InvariantCulture);
        }

        // ---- writing it all ----------------------------------------------------------------------

        /// <summary>
        /// Writes the profile. Called at the end of setup and again before every launch (so the
        /// lock-down holds even if a file was edited, and the slot address is current). Throws on a
        /// disk error; never writes outside r.UserDir.
        /// </summary>
        public static ProfileResult Write(ProfileRequest r)
        {
            if (string.IsNullOrEmpty(r.UserDir)) throw new ArgumentException("no user folder");
            if (!SettingsFile.IsLoopbackV4(r.XlinkAddress)) throw new ArgumentException("the Dolphin port address must be a loopback address");
            ProfileResult result = new ProfileResult();
            string config = Path.Combine(r.UserDir, ConfigFolder);
            Directory.CreateDirectory(config);

            string source = FindSource(r.UserDir, r.NormalUserDirs);
            result.SourceUserDir = source;
            IniText playersIni = null;
            IniText playersGfx = null;
            if (source != null)
            {
                string sourceConfig = Path.Combine(source, ConfigFolder);
                playersIni = IniText.TryLoad(Path.Combine(sourceConfig, "Dolphin.ini"));
                playersGfx = IniText.TryLoad(Path.Combine(sourceConfig, "GFX.ini"));
                string pad = Path.Combine(sourceConfig, ControllerCheck.PadFile);
                try
                {
                    if (File.Exists(pad))
                    {
                        string target = Path.Combine(config, ControllerCheck.PadFile);
                        File.Copy(pad, target, true);
                        File.SetAttributes(target, FileAttributes.Normal);
                        result.ControllerCopied = true;
                    }
                }
                catch (Exception e)
                {
                    result.Notes.Add("Couldn't copy the controller settings (" + LogSafe.Error(e) + ").");
                }
            }
            result.ControllerCaution = ControllerCheck.Caution(r.UserDir, source);
            if (result.ControllerCaution != null) result.Notes.Add(result.ControllerCaution);

            BuildDolphinIni(r, playersIni).Save(Path.Combine(config, "Dolphin.ini"));
            BuildGfxIni(playersGfx).Save(Path.Combine(config, "GFX.ini"));
            BuildHotkeysIni(r.EscapeStopsGame).Save(Path.Combine(config, "Hotkeys.ini"));

            // A per-game INI in the private folder would beat both the command line and Dolphin.ini.
            string gameSettings = Path.Combine(r.UserDir, "GameSettings");
            string[] gameInis = new string[] { "G.ini", "GM4.ini", "GM4E01.ini", "GM4E01r0.ini" };
            for (int i = 0; i < gameInis.Length; i++)
            {
                string f = Path.Combine(gameSettings, gameInis[i]);
                try
                {
                    if (File.Exists(f))
                    {
                        File.SetAttributes(f, FileAttributes.Normal);
                        File.Delete(f);
                        result.Notes.Add("Removed a per-game settings file from the private Dolphin folder (" + gameInis[i] + ").");
                    }
                }
                catch (Exception e)
                {
                    result.Notes.Add("Couldn't remove " + gameInis[i] + " from the private Dolphin folder (" + LogSafe.Error(e) + ").");
                }
            }

            if (r.MemoryCard)
            {
                result.MemoryCardDir = Path.Combine(r.UserDir, MemoryCardFolder);
                Directory.CreateDirectory(result.MemoryCardDir);
                result.SaveFilesSeeded = SeedMemoryCard(result.MemoryCardDir, r.SaveSeedDirs, result.Notes);
            }
            return result;
        }

        /// <summary>
        /// The player's normal Dolphin folder (read, never written): the first one that has settings
        /// and is not our own. Null when there is none.
        /// </summary>
        public static string FindSource(string privateUserDir, string[] normalUserDirs)
        {
            if (normalUserDirs == null) return null;
            for (int i = 0; i < normalUserDirs.Length; i++)
            {
                string candidate = normalUserDirs[i];
                if (string.IsNullOrEmpty(candidate)) continue;
                if (PathLayout.SamePath(candidate, privateUserDir) || PathLayout.IsInside(privateUserDir, candidate)) continue;
                try
                {
                    if (Directory.Exists(Path.Combine(candidate, ConfigFolder))) return candidate;
                }
                catch (Exception) { }
            }
            return null;
        }

        /// <summary>
        /// If a seed folder holds *.gci files, the card is reset to exactly those files, so every
        /// player starts every session from the same save (same unlocks, same options). With no seed
        /// the card is left as the game last wrote it.
        /// </summary>
        private static int SeedMemoryCard(string cardDir, string[] seedDirs, List<string> notes)
        {
            if (seedDirs == null) return 0;
            for (int i = 0; i < seedDirs.Length; i++)
            {
                string seed = seedDirs[i];
                try
                {
                    if (string.IsNullOrEmpty(seed) || !Directory.Exists(seed)) continue;
                    string[] files = Directory.GetFiles(seed, "*.gci");
                    if (files.Length == 0) continue;
                    string[] old = Directory.GetFiles(cardDir, "*.gci");
                    for (int k = 0; k < old.Length; k++)
                    {
                        File.SetAttributes(old[k], FileAttributes.Normal);
                        File.Delete(old[k]);
                    }
                    for (int k = 0; k < files.Length; k++)
                    {
                        string target = Path.Combine(cardDir, Path.GetFileName(files[k]));
                        File.Copy(files[k], target, true);
                        File.SetAttributes(target, FileAttributes.Normal);
                    }
                    return files.Length;
                }
                catch (Exception e)
                {
                    notes.Add("Couldn't prepare the shared save file (" + LogSafe.Error(e) + ").");
                    return 0;
                }
            }
            return 0;
        }

        /// <summary>
        /// Where the player's normal Dolphin keeps its settings, worked out the way Dolphin does
        /// (research/dolphin-bba.md 8.4): portable.txt beside Dolphin.exe, the registry, Documents,
        /// %APPDATA%, then a User folder beside the exe. Read-only use. Never throws.
        /// </summary>
        public static string[] NormalUserDirs(string dolphinExePath)
        {
            List<string> dirs = new List<string>();
            try
            {
                string exeDir = string.IsNullOrEmpty(dolphinExePath) ? null : Path.GetDirectoryName(dolphinExePath);
                string local = exeDir == null ? null : Path.Combine(exeDir, "User");
                if (exeDir != null && File.Exists(Path.Combine(exeDir, "portable.txt"))) dirs.Add(local);
                try
                {
                    using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\Dolphin Emulator", false))
                    {
                        if (key != null)
                        {
                            object localFlag = key.GetValue("LocalUserConfig");
                            if (local != null && localFlag is int && (int)localFlag == 1) dirs.Add(local);
                            string custom = key.GetValue("UserConfigPath") as string;
                            if (!string.IsNullOrEmpty(custom)) dirs.Add(custom);
                        }
                    }
                }
                catch (Exception) { }
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (!string.IsNullOrEmpty(docs)) dirs.Add(Path.Combine(docs, "Dolphin Emulator"));
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(roaming)) dirs.Add(Path.Combine(roaming, "Dolphin Emulator"));
                if (local != null) dirs.Add(local);
            }
            catch (Exception) { }
            return dirs.ToArray();
        }
    }
}
