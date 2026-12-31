using System;
using System.IO;
using System.Net;
using System.Text;

namespace Ddo.Engine
{
    /// <summary>
    /// config.json (CONTRACTS.md 11.2). A missing or damaged file gives defaults; keys this build
    /// does not know survive a load and save; writes go through a temporary file so a crash never
    /// leaves half a file.
    /// </summary>
    internal sealed class SettingsFile : ISettingsStore
    {
        private readonly object gate = new object();
        private readonly string path;
        private ILog log;

        public SettingsFile(string configFilePath, ILog logOrNull)
        {
            path = configFilePath;
            log = logOrNull ?? NullLog.Instance;
        }

        public void SetLog(ILog newLog)
        {
            log = newLog ?? NullLog.Instance;
        }

        public AppSettings Load()
        {
            lock (gate)
            {
                JsonObject obj = ReadObject();
                return FromJson(obj);
            }
        }

        public void Save(AppSettings settings)
        {
            if (settings == null) return;
            lock (gate)
            {
                try
                {
                    // Start from what is on disk so unknown keys (from a newer build) are kept.
                    JsonObject obj = ReadObject() ?? new JsonObject();
                    Fill(obj, settings);
                    WriteObject(obj);
                }
                catch (Exception e)
                {
                    log.App("engine", "Couldn't save the settings file (" + LogSafe.Error(e) + ").");
                }
            }
        }

        /// <summary>Load, change, save - as one step, so two writers cannot lose each other's change.</summary>
        public void Update(Action<AppSettings> change)
        {
            if (change == null) return;
            lock (gate)
            {
                AppSettings s = FromJson(ReadObject());
                change(s);
                Save(s);
            }
        }

        private JsonObject ReadObject()
        {
            try
            {
                if (!File.Exists(path)) return null;
                FileInfo info = new FileInfo(path);
                if (info.Length > 1024 * 1024) return null;
                string text = File.ReadAllText(path, Encoding.UTF8);
                JsonObject obj;
                if (Json.TryParseObject(text, out obj)) return obj;
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void WriteObject(JsonObject obj)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, Json.Write(obj), new UTF8Encoding(false));
            if (!NativeMethods.MoveFileEx(tmp, path, NativeMethods.MOVEFILE_REPLACE_EXISTING | NativeMethods.MOVEFILE_WRITE_THROUGH))
            {
                // Fall back to the slower two-step way.
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
        }

        internal static AppSettings FromJson(JsonObject obj)
        {
            AppSettings s = new AppSettings();
            if (obj == null) return s;
            s.PlayerName = Texts.CleanName(obj.GetString("player_name", s.PlayerName));
            s.DolphinPath = obj.GetString("dolphin_path", "") ?? "";
            s.DiscImagePath = obj.GetString("disc_image_path", "") ?? "";
            s.Fullscreen = obj.GetBool("fullscreen", s.Fullscreen);
            int port = obj.GetInt("overlay_port", s.OverlayPort);
            if (port >= 1024 && port <= 65535) s.OverlayPort = port;
            string address = obj.GetString("dolphin_port_address", s.DolphinPortAddress);
            if (IsLoopbackV4(address)) s.DolphinPortAddress = address;
            s.LastJoinText = obj.GetString("last_join_text", "") ?? "";
            if (s.LastJoinText.Length > 400) s.LastJoinText = "";
            s.DuplicateSend = obj.GetBool("duplicate_send", s.DuplicateSend);
            s.CaptureFrames = obj.GetBool("capture_frames", s.CaptureFrames);
            s.WindowFullscreen = obj.GetBool("window_fullscreen", s.WindowFullscreen);
            s.MemoryCard = obj.GetBool("memory_card", s.MemoryCard);
            return s;
        }

        internal static void Fill(JsonObject obj, AppSettings s)
        {
            obj.Set("player_name", Texts.CleanName(s.PlayerName));
            obj.Set("dolphin_path", s.DolphinPath ?? "");
            obj.Set("disc_image_path", s.DiscImagePath ?? "");
            obj.Set("fullscreen", s.Fullscreen);
            obj.Set("overlay_port", s.OverlayPort);
            obj.Set("dolphin_port_address", IsLoopbackV4(s.DolphinPortAddress) ? s.DolphinPortAddress : Proto.DolphinLoopbackAddress);
            obj.Set("last_join_text", s.LastJoinText ?? "");
            obj.Set("duplicate_send", s.DuplicateSend);
            obj.Set("capture_frames", s.CaptureFrames);
            obj.Set("window_fullscreen", s.WindowFullscreen);
            obj.Set("memory_card", s.MemoryCard);
        }

        /// <summary>True for dotted IPv4 text in 127.0.0.0/8 - the only kind of address Dolphin may be pointed at.</summary>
        internal static bool IsLoopbackV4(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string[] parts = text.Split('.');
            if (parts.Length != 4) return false;
            for (int i = 0; i < 4; i++)
            {
                int n;
                if (parts[i].Length == 0 || parts[i].Length > 3) return false;
                for (int k = 0; k < parts[i].Length; k++)
                {
                    if (parts[i][k] < '0' || parts[i][k] > '9') return false;
                }
                if (!int.TryParse(parts[i], out n) || n > 255) return false;
            }
            IPAddress ip;
            if (!IPAddress.TryParse(text, out ip)) return false;
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && IPAddress.IsLoopback(ip);
        }
    }
}
