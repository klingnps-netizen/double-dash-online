using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Ddo.Engine
{
    /// <summary>
    /// A small INI document in the form Dolphin reads and writes: "[Section]" lines and
    /// "Key = Value" lines. Sections and keys keep the order they were added in, so the same input
    /// always writes the same text. Comments and lines without "=" are dropped on reading.
    /// Section and key names are matched without regard to case (as Dolphin does).
    /// </summary>
    internal sealed class IniText
    {
        private sealed class Section
        {
            public string Name;
            public readonly List<string> Keys = new List<string>();
            public readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private readonly List<Section> sections = new List<Section>();

        public static IniText Parse(string text)
        {
            IniText ini = new IniText();
            if (text == null) return ini;
            Section current = null;
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (i == 0 && line[0] == '\uFEFF') line = line.Substring(1).Trim();
                if (line.Length == 0) continue;
                char first = line[0];
                if (first == '#' || first == ';' || first == '$' || first == '*') continue;
                if (first == '[')
                {
                    int close = line.IndexOf(']');
                    if (close > 1) current = ini.GetOrAdd(line.Substring(1, close - 1).Trim());
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0 || current == null) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();
                if (key.Length == 0) continue;
                SetIn(current, key, value);
            }
            return ini;
        }

        /// <summary>Never throws: a missing or unreadable file gives null.</summary>
        public static IniText TryLoad(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                FileInfo info = new FileInfo(path);
                if (info.Length > 4 * 1024 * 1024) return null;
                return Parse(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Exception)
            {
                return null;
            }
        }

        public IniText Set(string section, string key, string value)
        {
            SetIn(GetOrAdd(section), key, value ?? "");
            return this;
        }

        public IniText Set(string section, string key, bool value)
        {
            return Set(section, key, value ? "True" : "False");
        }

        public IniText Set(string section, string key, int value)
        {
            return Set(section, key, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>Null when the section or key is missing.</summary>
        public string Get(string section, string key)
        {
            Section s = Find(section);
            if (s == null) return null;
            string value;
            return s.Values.TryGetValue(key, out value) ? value : null;
        }

        public bool Has(string section, string key)
        {
            return Get(section, key) != null;
        }

        public bool HasSection(string section)
        {
            return Find(section) != null;
        }

        public IList<string> KeysOf(string section)
        {
            Section s = Find(section);
            return s == null ? new List<string>() : new List<string>(s.Keys);
        }

        public void Remove(string section, string key)
        {
            Section s = Find(section);
            if (s == null) return;
            if (s.Values.Remove(key))
            {
                for (int i = 0; i < s.Keys.Count; i++)
                {
                    if (string.Equals(s.Keys[i], key, StringComparison.OrdinalIgnoreCase))
                    {
                        s.Keys.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        /// <summary>Every key of 'other' is set here, replacing what was there.</summary>
        public IniText Overlay(IniText other)
        {
            if (other == null) return this;
            for (int i = 0; i < other.sections.Count; i++)
            {
                Section s = other.sections[i];
                for (int k = 0; k < s.Keys.Count; k++) Set(s.Name, s.Keys[k], s.Values[s.Keys[k]]);
            }
            return this;
        }

        /// <summary>"[Section]" then "Key = Value" per line, CR LF line ends, no blank lines.</summary>
        public string Write()
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < sections.Count; i++)
            {
                Section s = sections[i];
                sb.Append('[').Append(s.Name).Append("]\r\n");
                for (int k = 0; k < s.Keys.Count; k++)
                {
                    sb.Append(s.Keys[k]).Append(" = ").Append(s.Values[s.Keys[k]]).Append("\r\n");
                }
            }
            return sb.ToString();
        }

        /// <summary>Writes through a temporary file so a crash never leaves half a file. Throws on failure.</summary>
        public void Save(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, Write(), new UTF8Encoding(false));
            if (!NativeMethods.MoveFileEx(tmp, path, NativeMethods.MOVEFILE_REPLACE_EXISTING))
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                File.Move(tmp, path);
            }
        }

        private Section Find(string name)
        {
            if (name == null) return null;
            for (int i = 0; i < sections.Count; i++)
            {
                if (string.Equals(sections[i].Name, name, StringComparison.OrdinalIgnoreCase)) return sections[i];
            }
            return null;
        }

        private Section GetOrAdd(string name)
        {
            Section s = Find(name);
            if (s != null) return s;
            s = new Section();
            s.Name = name;
            sections.Add(s);
            return s;
        }

        private static void SetIn(Section s, string key, string value)
        {
            if (!s.Values.ContainsKey(key)) s.Keys.Add(key);
            s.Values[key] = Clean(value);
        }

        // A value can never smuggle in a second line.
        private static string Clean(string value)
        {
            if (value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0) return value;
            return value.Replace("\r", " ").Replace("\n", " ");
        }
    }
}
