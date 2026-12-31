using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Ddo
{
    /// <summary>Thrown by Json.Parse on malformed text.</summary>
    public sealed class JsonException : FormatException
    {
        public JsonException(string message) : base(message) { }
    }

    /// <summary>
    /// A JSON object that keeps its keys in insertion order (so the same data always writes the
    /// same text). Values are: null, bool, string, long, double, JsonObject, JsonArray.
    /// The typed getters never throw: a missing key or a wrong type gives the fallback.
    /// </summary>
    public sealed class JsonObject : IEnumerable<KeyValuePair<string, object>>
    {
        private readonly List<string> keys = new List<string>();
        private readonly Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);

        public int Count { get { return keys.Count; } }
        public IList<string> Keys { get { return keys.AsReadOnly(); } }

        /// <summary>Sets a value and returns this object, so calls can be chained.</summary>
        public JsonObject Set(string key, object value)
        {
            if (key == null) throw new ArgumentNullException("key");
            if (!map.ContainsKey(key)) keys.Add(key);
            map[key] = Json.Normalize(value);
            return this;
        }

        public bool Has(string key)
        {
            return key != null && map.ContainsKey(key);
        }

        public object Get(string key)
        {
            object value;
            if (key != null && map.TryGetValue(key, out value)) return value;
            return null;
        }

        public string GetString(string key, string fallback)
        {
            string s = Get(key) as string;
            return s ?? fallback;
        }

        public long GetLong(string key, long fallback)
        {
            object v = Get(key);
            if (v is long) return (long)v;
            if (v is double)
            {
                double d = (double)v;
                if (d >= -9.0e18 && d <= 9.0e18) return (long)d;
            }
            return fallback;
        }

        public int GetInt(string key, int fallback)
        {
            long v = GetLong(key, fallback);
            if (v < int.MinValue || v > int.MaxValue) return fallback;
            return (int)v;
        }

        public double GetDouble(string key, double fallback)
        {
            object v = Get(key);
            if (v is double) return (double)v;
            if (v is long) return (long)v;
            return fallback;
        }

        public bool GetBool(string key, bool fallback)
        {
            object v = Get(key);
            if (v is bool) return (bool)v;
            return fallback;
        }

        /// <summary>Null when missing or not an object.</summary>
        public JsonObject GetObject(string key)
        {
            return Get(key) as JsonObject;
        }

        /// <summary>Null when missing or not an array.</summary>
        public JsonArray GetArray(string key)
        {
            return Get(key) as JsonArray;
        }

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
        {
            for (int i = 0; i < keys.Count; i++)
            {
                yield return new KeyValuePair<string, object>(keys[i], map[keys[i]]);
            }
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        public override string ToString()
        {
            return Json.Write(this);
        }
    }

    /// <summary>A JSON array. Same value types as JsonObject.</summary>
    public sealed class JsonArray : List<object>
    {
        public JsonArray() { }

        public JsonArray Append(object value)
        {
            Add(Json.Normalize(value));
            return this;
        }

        public JsonObject GetObject(int index)
        {
            return index >= 0 && index < Count ? this[index] as JsonObject : null;
        }

        public string GetString(int index, string fallback)
        {
            string s = index >= 0 && index < Count ? this[index] as string : null;
            return s ?? fallback;
        }

        public int GetInt(int index, int fallback)
        {
            if (index < 0 || index >= Count) return fallback;
            object v = this[index];
            if (v is long)
            {
                long l = (long)v;
                if (l >= int.MinValue && l <= int.MaxValue) return (int)l;
            }
            return fallback;
        }

        public override string ToString()
        {
            return Json.Write(this);
        }
    }

    /// <summary>
    /// Small dependency-free JSON reader and writer. Output is compact (no spaces), keys in
    /// insertion order, text UTF-16 in memory (encode as UTF-8 on the wire).
    /// </summary>
    public static class Json
    {
        private const int MaxDepth = 32;

        /// <summary>Parses any JSON value. Throws JsonException.</summary>
        public static object Parse(string text)
        {
            if (text == null) throw new JsonException("JSON text is null");
            int pos = 0;
            object value = ReadValue(text, ref pos, 0);
            SkipSpace(text, ref pos);
            if (pos != text.Length) throw new JsonException("Unexpected text after JSON value at " + pos);
            return value;
        }

        /// <summary>Parses text that must be a JSON object. Throws JsonException.</summary>
        public static JsonObject ParseObject(string text)
        {
            JsonObject obj = Parse(text) as JsonObject;
            if (obj == null) throw new JsonException("JSON value is not an object");
            return obj;
        }

        /// <summary>Never throws. False when the text is not a JSON object.</summary>
        public static bool TryParseObject(string text, out JsonObject obj)
        {
            obj = null;
            try
            {
                obj = Parse(text) as JsonObject;
                return obj != null;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public static string Write(object value)
        {
            StringBuilder sb = new StringBuilder();
            WriteValue(sb, Normalize(value), 0);
            return sb.ToString();
        }

        /// <summary>Turns ints, enums-as-ints, dictionaries and lists into the value types JsonObject stores.</summary>
        internal static object Normalize(object value)
        {
            if (value == null || value is string || value is bool || value is long || value is double
                || value is JsonObject || value is JsonArray)
            {
                return value;
            }
            if (value is int) return (long)(int)value;
            if (value is uint) return (long)(uint)value;
            if (value is short) return (long)(short)value;
            if (value is ushort) return (long)(ushort)value;
            if (value is byte) return (long)(byte)value;
            if (value is sbyte) return (long)(sbyte)value;
            if (value is ulong)
            {
                ulong u = (ulong)value;
                if (u > long.MaxValue) throw new ArgumentException("Number too large for JSON: " + u);
                return (long)u;
            }
            if (value is float) return (double)(float)value;
            if (value is decimal) return (double)(decimal)value;
            if (value is char) return value.ToString();
            IDictionary<string, object> dict = value as IDictionary<string, object>;
            if (dict != null)
            {
                JsonObject obj = new JsonObject();
                foreach (KeyValuePair<string, object> pair in dict) obj.Set(pair.Key, pair.Value);
                return obj;
            }
            IEnumerable list = value as IEnumerable;
            if (list != null)
            {
                JsonArray arr = new JsonArray();
                foreach (object item in list) arr.Add(Normalize(item));
                return arr;
            }
            throw new ArgumentException("Type cannot be written as JSON: " + value.GetType().Name);
        }

        // ---- writer ---------------------------------------------------------------------------

        private static void WriteValue(StringBuilder sb, object value, int depth)
        {
            if (depth > MaxDepth) throw new ArgumentException("JSON value is nested too deeply");
            if (value == null) { sb.Append("null"); return; }
            if (value is string) { WriteString(sb, (string)value); return; }
            if (value is bool) { sb.Append((bool)value ? "true" : "false"); return; }
            if (value is long) { sb.Append(((long)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is double)
            {
                double d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d)) { sb.Append("null"); return; }
                string s = d.ToString("R", CultureInfo.InvariantCulture);
                sb.Append(s);
                if (s.IndexOf('.') < 0 && s.IndexOf('E') < 0 && s.IndexOf('e') < 0) sb.Append(".0");
                return;
            }
            JsonObject obj = value as JsonObject;
            if (obj != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, object> pair in obj)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, pair.Key);
                    sb.Append(':');
                    WriteValue(sb, pair.Value, depth + 1);
                }
                sb.Append('}');
                return;
            }
            JsonArray arr = value as JsonArray;
            if (arr != null)
            {
                sb.Append('[');
                for (int i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteValue(sb, Normalize(arr[i]), depth + 1);
                }
                sb.Append(']');
                return;
            }
            throw new ArgumentException("Type cannot be written as JSON: " + value.GetType().Name);
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        // ---- reader ---------------------------------------------------------------------------

        private static void SkipSpace(string t, ref int pos)
        {
            while (pos < t.Length)
            {
                char c = t[pos];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') pos++;
                else break;
            }
        }

        private static object ReadValue(string t, ref int pos, int depth)
        {
            if (depth > MaxDepth) throw new JsonException("JSON is nested too deeply");
            SkipSpace(t, ref pos);
            if (pos >= t.Length) throw new JsonException("Unexpected end of JSON");
            char c = t[pos];
            if (c == '{') return ReadObject(t, ref pos, depth);
            if (c == '[') return ReadArray(t, ref pos, depth);
            if (c == '"') return ReadString(t, ref pos);
            if (c == 't') { Expect(t, ref pos, "true"); return true; }
            if (c == 'f') { Expect(t, ref pos, "false"); return false; }
            if (c == 'n') { Expect(t, ref pos, "null"); return null; }
            if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber(t, ref pos);
            throw new JsonException("Unexpected character '" + c + "' at " + pos);
        }

        private static void Expect(string t, ref int pos, string word)
        {
            if (string.CompareOrdinal(t, pos, word, 0, word.Length) != 0)
            {
                throw new JsonException("Unexpected text at " + pos);
            }
            pos += word.Length;
        }

        private static JsonObject ReadObject(string t, ref int pos, int depth)
        {
            JsonObject obj = new JsonObject();
            pos++; // {
            SkipSpace(t, ref pos);
            if (pos < t.Length && t[pos] == '}') { pos++; return obj; }
            while (true)
            {
                SkipSpace(t, ref pos);
                if (pos >= t.Length || t[pos] != '"') throw new JsonException("Expected a key at " + pos);
                string key = ReadString(t, ref pos);
                SkipSpace(t, ref pos);
                if (pos >= t.Length || t[pos] != ':') throw new JsonException("Expected ':' at " + pos);
                pos++;
                object value = ReadValue(t, ref pos, depth + 1);
                obj.Set(key, value);
                SkipSpace(t, ref pos);
                if (pos >= t.Length) throw new JsonException("Unexpected end of JSON object");
                if (t[pos] == ',') { pos++; continue; }
                if (t[pos] == '}') { pos++; return obj; }
                throw new JsonException("Expected ',' or '}' at " + pos);
            }
        }

        private static JsonArray ReadArray(string t, ref int pos, int depth)
        {
            JsonArray arr = new JsonArray();
            pos++; // [
            SkipSpace(t, ref pos);
            if (pos < t.Length && t[pos] == ']') { pos++; return arr; }
            while (true)
            {
                arr.Add(ReadValue(t, ref pos, depth + 1));
                SkipSpace(t, ref pos);
                if (pos >= t.Length) throw new JsonException("Unexpected end of JSON array");
                if (t[pos] == ',') { pos++; continue; }
                if (t[pos] == ']') { pos++; return arr; }
                throw new JsonException("Expected ',' or ']' at " + pos);
            }
        }

        private static string ReadString(string t, ref int pos)
        {
            StringBuilder sb = new StringBuilder();
            pos++; // opening quote
            while (true)
            {
                if (pos >= t.Length) throw new JsonException("Unterminated JSON string");
                char c = t[pos++];
                if (c == '"') return sb.ToString();
                if (c != '\\')
                {
                    if (c < 0x20) throw new JsonException("Control character in JSON string at " + (pos - 1));
                    sb.Append(c);
                    continue;
                }
                if (pos >= t.Length) throw new JsonException("Unterminated JSON escape");
                char e = t[pos++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (pos + 4 > t.Length) throw new JsonException("Bad \\u escape at " + pos);
                        int code;
                        if (!int.TryParse(t.Substring(pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                        {
                            throw new JsonException("Bad \\u escape at " + pos);
                        }
                        sb.Append((char)code);
                        pos += 4;
                        break;
                    default:
                        throw new JsonException("Bad escape '\\" + e + "' at " + (pos - 1));
                }
            }
        }

        private static object ReadNumber(string t, ref int pos)
        {
            int start = pos;
            bool integral = true;
            if (t[pos] == '-') pos++;
            while (pos < t.Length)
            {
                char c = t[pos];
                if (c >= '0' && c <= '9') { pos++; continue; }
                if (c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') { integral = false; pos++; continue; }
                break;
            }
            string s = t.Substring(start, pos - start);
            if (integral)
            {
                long l;
                if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l)) return l;
            }
            double d;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            throw new JsonException("Bad number at " + start);
        }
    }
}
