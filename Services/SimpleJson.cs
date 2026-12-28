using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AiUsageWidget.Services;

internal static class SimpleJson
{
    public static object? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var parser = new Parser(json!);
            return parser.ParseValue();
        }
        catch
        {
            return null;
        }
    }

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;

        public Parser(string s)
        {
            _s = s;
            _i = 0;
            // Skip optional UTF-8 BOM
            if (_s.Length > 0 && _s[0] == '\uFEFF') _i = 1;
        }

        public object? ParseValue()
        {
            SkipWs();
            if (_i >= _s.Length) return null;
            return _s[_i] switch
            {
                '{' => ParseObject(),
                '[' => ParseArray(),
                '"' => ParseString(),
                't' => ParseLiteral("true", true),
                'f' => ParseLiteral("false", false),
                'n' => ParseLiteral("null", null),
                _ => ParseNumber()
            };
        }

        private Dictionary<string, object?> ParseObject()
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            _i++; // '{'
            SkipWs();
            if (_i < _s.Length && _s[_i] == '}') { _i++; return dict; }

            while (_i < _s.Length)
            {
                SkipWs();
                var key = ParseString();
                SkipWs();
                if (_i >= _s.Length || _s[_i] != ':') throw new FormatException();
                _i++;
                var val = ParseValue();
                dict[key] = val;
                SkipWs();
                if (_i < _s.Length && _s[_i] == ',') { _i++; continue; }
                if (_i < _s.Length && _s[_i] == '}') { _i++; break; }
                throw new FormatException();
            }
            return dict;
        }

        private List<object?> ParseArray()
        {
            var list = new List<object?>();
            _i++; // '['
            SkipWs();
            if (_i < _s.Length && _s[_i] == ']') { _i++; return list; }

            while (_i < _s.Length)
            {
                list.Add(ParseValue());
                SkipWs();
                if (_i < _s.Length && _s[_i] == ',') { _i++; continue; }
                if (_i < _s.Length && _s[_i] == ']') { _i++; break; }
                throw new FormatException();
            }
            return list;
        }

        private string ParseString()
        {
            if (_i >= _s.Length || _s[_i] != '"') throw new FormatException();
            _i++;
            var sb = new StringBuilder();
            while (_i < _s.Length)
            {
                var ch = _s[_i++];
                if (ch == '"') return sb.ToString();
                if (ch == '\\')
                {
                    if (_i >= _s.Length) throw new FormatException();
                    var esc = _s[_i++];
                    switch (esc)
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
                            if (_i + 4 > _s.Length) throw new FormatException();
                            var hex = _s.Substring(_i, 4);
                            sb.Append((char)Convert.ToInt32(hex, 16));
                            _i += 4;
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
            throw new FormatException();
        }

        private object? ParseLiteral(string lit, object? value)
        {
            if (_i + lit.Length > _s.Length || string.CompareOrdinal(_s, _i, lit, 0, lit.Length) != 0)
                throw new FormatException();
            _i += lit.Length;
            return value;
        }

        private object ParseNumber()
        {
            var start = _i;
            var isFloat = false;
            if (_i < _s.Length && _s[_i] == '-') _i++;
            while (_i < _s.Length && char.IsDigit(_s[_i])) _i++;
            if (_i < _s.Length && _s[_i] == '.')
            {
                isFloat = true;
                _i++;
                while (_i < _s.Length && char.IsDigit(_s[_i])) _i++;
            }
            if (_i < _s.Length && (_s[_i] == 'e' || _s[_i] == 'E'))
            {
                isFloat = true;
                _i++;
                if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                while (_i < _s.Length && char.IsDigit(_s[_i])) _i++;
            }

            var token = _s.Substring(start, _i - start);
            if (!isFloat && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv))
                return lv;
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv))
                return dv;
            throw new FormatException();
        }

        private void SkipWs()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
        }
    }

    public static Dictionary<string, object?>? ParseObject(string? json) =>
        Parse(json) as Dictionary<string, object?>;

    public static Dictionary<string, object?>? GetObj(Dictionary<string, object?>? map, params string[] keys)
    {
        if (map is null) return null;
        foreach (var k in keys)
        {
            if (map.TryGetValue(k, out var val) && val is Dictionary<string, object?> d) return d;
        }
        return null;
    }

    public static IList? GetList(Dictionary<string, object?>? map, params string[] keys)
    {
        if (map is null) return null;
        foreach (var k in keys)
        {
            if (map.TryGetValue(k, out var val) && val is IList list) return list;
        }
        return null;
    }

    public static string? GetString(Dictionary<string, object?>? map, params string[] keys)
    {
        if (map is null) return null;
        foreach (var k in keys)
        {
            if (map.TryGetValue(k, out var val) && val is string s) return s;
        }
        return null;
    }

    public static bool? GetBool(Dictionary<string, object?>? map, params string[] keys)
    {
        if (map is null) return null;
        foreach (var k in keys)
        {
            if (map.TryGetValue(k, out var val) && val is bool b) return b;
        }
        return null;
    }

    public static double? GetDouble(Dictionary<string, object?>? map, params string[] keys)
    {
        if (map is null) return null;
        foreach (var k in keys)
        {
            if (!map.TryGetValue(k, out var val) || val is null) continue;
            try
            {
                var d = Convert.ToDouble(val, CultureInfo.InvariantCulture);
                if (!double.IsNaN(d) && !double.IsInfinity(d)) return d;
            }
            catch
            {
                // Ignore non-numeric values
            }
        }
        return null;
    }

    public static int? GetInt(Dictionary<string, object?>? map, params string[] keys)
    {
        var d = GetDouble(map, keys);
        return d.HasValue ? (int)Math.Round(d.Value) : null;
    }

    public static long? GetLong(Dictionary<string, object?>? map, params string[] keys)
    {
        if (map is null) return null;
        foreach (var k in keys)
        {
            if (!map.TryGetValue(k, out var val) || val is null) continue;
            try
            {
                return Convert.ToInt64(val, CultureInfo.InvariantCulture);
            }
            catch
            {
                // Ignore non-integer values
            }
        }
        return null;
    }

    public static string SerializePretty(object? value)
    {
        var sb = new StringBuilder(256);
        WriteValue(sb, value, 0);
        return sb.ToString();
    }

    private static void WriteValue(StringBuilder sb, object? value, int indent)
    {
        if (value is null)
        {
            sb.Append("null");
            return;
        }

        if (value is bool b)
        {
            sb.Append(b ? "true" : "false");
            return;
        }

        if (value is string s)
        {
            WriteString(sb, s);
            return;
        }

        if (value is int or long or short or byte or uint or ulong)
        {
            sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            return;
        }

        if (value is double d)
        {
            sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "0" : d.ToString("G17", CultureInfo.InvariantCulture));
            return;
        }

        if (value is float f)
        {
            sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("G9", CultureInfo.InvariantCulture));
            return;
        }

        if (value is decimal dec)
        {
            sb.Append(dec.ToString(CultureInfo.InvariantCulture));
            return;
        }

        if (value is IDictionary dict)
        {
            sb.Append('{');
            var first = true;
            foreach (DictionaryEntry entry in dict)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.AppendLine();
                AppendIndent(sb, indent + 2);
                WriteString(sb, Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "");
                sb.Append(": ");
                WriteValue(sb, entry.Value, indent + 2);
            }
            if (!first)
            {
                sb.AppendLine();
                AppendIndent(sb, indent);
            }
            sb.Append('}');
            return;
        }

        if (value is IEnumerable seq)
        {
            sb.Append('[');
            var first = true;
            foreach (var item in seq)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.AppendLine();
                AppendIndent(sb, indent + 2);
                WriteValue(sb, item, indent + 2);
            }
            if (!first)
            {
                sb.AppendLine();
                AppendIndent(sb, indent);
            }
            sb.Append(']');
            return;
        }

        WriteString(sb, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
    }

    private static void AppendIndent(StringBuilder sb, int spaces)
    {
        for (var i = 0; i < spaces; i++) sb.Append(' ');
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
    }
}

internal static class RuntimeCompat
{
    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static string ExecutablePath
    {
        get
        {
            try
            {
                var path = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path)) return path!;
            }
            catch
            {
                // Fallback to assembly location
            }
            return typeof(RuntimeCompat).Assembly.Location;
        }
    }

    public static int CurrentPid => System.Diagnostics.Process.GetCurrentProcess().Id;

    public static double Clamp(double val, double min, double max) =>
        val < min ? min : (val > max ? max : val);

    public static int Clamp(int val, int min, int max) =>
        val < min ? min : (val > max ? max : val);

    public static bool IsFinite(double val) => !double.IsNaN(val) && !double.IsInfinity(val);

    public static bool ContainsIgnoreCase(string? text, string value) =>
        text is not null && text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    public static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{path}.{CurrentPid}.tmp";
        File.WriteAllText(tmp, content, Utf8NoBom);
        if (!MoveFileEx(tmp, path, 0x1))
        {
            File.Copy(tmp, path, overwrite: true);
            try { File.Delete(tmp); } catch { }
        }
    }

    public static void TrimWorkingSet()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch
        {
            // Best-effort working set trim
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
}
