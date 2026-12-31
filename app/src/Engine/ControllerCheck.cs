using System;
using System.Collections.Generic;
using System.IO;

namespace Ddo.Engine
{
    /// <summary>
    /// What will control the game? The private profile copies Port 1 from the player's normal Dolphin
    /// (ProfileWriter), so a Dolphin in which nobody ever set up a controller means a race with
    /// Dolphin's keyboard keys, or with nothing at all. This says so in words for the player.
    ///
    /// Reads only. Never throws. It cannot tell whether the controller is plugged in.
    /// </summary>
    internal static class ControllerCheck
    {
        public const string KeyboardText =
            "No controller is set up in Dolphin, so the game will use the keyboard. Open Dolphin, choose Controllers and set up Port 1.";
        public const string NothingText =
            "No controller is set up in Dolphin, so nothing will control the game. Open Dolphin, choose Controllers and set up Port 1.";

        public const string PadFile = "GCPadNew.ini";
        private const string PadSection = "GCPad1";
        private const string KeyboardName = "Keyboard Mouse";

        // What is plugged into a port ([Core] SIDevice0), from the table in Dolphin.exe build 2612.
        private const string StandardController = "6";
        private const string UsbAdapter = "12";
        /// <summary>Standard controller, steering wheel, dance mat, bongos: driven by the button settings in PadFile.</summary>
        private static readonly string[] MappedKinds = new string[] { StandardController, "8", "9", "10" };

        /// <summary>
        /// Null when Port 1 has a controller, else what to tell the player.
        /// privateUserDir: the profile the game runs with. normalUserDir: the player's own Dolphin folder, or null.
        /// </summary>
        public static string Caution(string privateUserDir, string normalUserDir)
        {
            try
            {
                IniText dolphin = Load(normalUserDir, "Dolphin.ini");
                string kind = dolphin == null ? null : dolphin.Get("Core", "SIDevice0");
                if (string.IsNullOrEmpty(kind)) kind = StandardController;
                // Real GameCube controllers on the USB adapter need no button settings.
                if (kind == UsbAdapter) return null;
                if (Array.IndexOf(MappedKinds, kind) < 0) return NothingText;

                // With no file to copy, the one from an earlier start is still used.
                IniText pad = Load(normalUserDir, PadFile) ?? Load(privateUserDir, PadFile);
                // No file at all: Dolphin falls back to its built-in keyboard keys.
                return pad == null ? KeyboardText : Judge(pad);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Judge(IniText pad)
        {
            bool pageIsKeyboard = IsKeyboard(pad.Get(PadSection, "Device"));
            bool keyboardMapped = false;
            IList<string> keys = pad.KeysOf(PadSection);
            for (int i = 0; i < keys.Count; i++)
            {
                string control = pad.Get(PadSection, keys[i]);
                if (!Drives(keys[i]) || string.IsNullOrEmpty(control)) continue;
                if (!pageIsKeyboard || NamesAnotherDevice(control)) return null;
                keyboardMapped = true;
            }
            return keyboardMapped ? KeyboardText : NothingText;
        }

        /// <summary>A button or a direction of the stick. The section also keeps plain numbers, such as "Main Stick/Calibration".</summary>
        private static bool Drives(string key)
        {
            if (key.StartsWith("Buttons/", StringComparison.OrdinalIgnoreCase)) return true;
            string[] stick = new string[] { "Main Stick/Up", "Main Stick/Down", "Main Stick/Left", "Main Stick/Right" };
            for (int i = 0; i < stick.Length; i++)
            {
                if (string.Equals(key, stick[i], StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// A control may be written with its own device in front, e.g. `SDL/0/XInput Controller #1:Button A`,
        /// which beats the device the page is set to.
        /// </summary>
        private static bool NamesAnotherDevice(string control)
        {
            string[] parts = control.Split('`');
            for (int i = 1; i < parts.Length; i += 2)
            {
                int colon = parts[i].LastIndexOf(':');
                if (colon <= 0) continue;
                string device = parts[i].Substring(0, colon);
                if (device.IndexOf('/') > 0 && !IsKeyboard(device)) return true;
            }
            return false;
        }

        /// <summary>No device at all counts as the keyboard: that is what Dolphin starts with.</summary>
        private static bool IsKeyboard(string device)
        {
            return string.IsNullOrEmpty(device) || device.Trim().EndsWith(KeyboardName, StringComparison.OrdinalIgnoreCase);
        }

        private static IniText Load(string userDir, string file)
        {
            if (string.IsNullOrEmpty(userDir)) return null;
            return IniText.TryLoad(Path.Combine(Path.Combine(userDir, ProfileWriter.ConfigFolder), file));
        }
    }
}
