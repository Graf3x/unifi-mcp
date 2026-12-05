using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace UnifiMcp.Tests;

/// <summary>
/// Reads the part of TOML that Codex's config examples use, strictly, so a test can tell they parse. The test project has
/// no TOML package, and this is not one: tables (<c>[a.b]</c>), <c>key = value</c> lines, comments, and as values basic
/// and literal strings (one line, <c>'''</c> included), integers, booleans and inline tables of those. Anything else
/// throws <see cref="FormatException"/>: a table or key defined twice, a key that is also a table (<c>a = 1</c> then
/// <c>a.b = 2</c>, or a header for a table that dotted keys made), a control character in a string, and an escape
/// that is no Unicode scalar value.
/// </summary>
public static class MiniToml
{
    /// <summary>Each table by its dotted name ("" for keys before the first table), with its keys in order.</summary>
    public static Dictionary<string, Dictionary<string, object>> Parse(string text)
    {
        var tables = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal) { [""] = new(StringComparer.Ordinal) };
        var current = tables[""];
        var paths = new Paths();
        List<string> at = [];
        var number = 0;
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            try
            {
                if (line[0] == '[')
                {
                    var r = new Reader(line, 1);
                    var parts = r.DottedKey();
                    r.Skip();
                    r.Expect(']');
                    r.End();
                    var name = string.Join('.', parts);
                    paths.Header(parts);
                    if (!tables.TryAdd(name, current = new(StringComparer.Ordinal))) throw new FormatException($"table [{name}] is defined twice");
                    at = parts;
                    continue;
                }
                var (keyParts, value) = Line(line);
                paths.Value(at, keyParts);
                var key = string.Join('.', keyParts);
                if (!current.TryAdd(key, value)) throw new FormatException($"key {key} is set twice");
            }
            catch (FormatException e)
            {
                throw new FormatException($"line {number}: {e.Message}", e);
            }
        }
        if (tables[""].Count == 0) tables.Remove("");
        return tables;
    }

    /// <summary>One <c>key = value</c> line, which may end in a comment.</summary>
    public static (string Key, object Value) ParseLine(string line)
    {
        var (parts, value) = Line(line);
        return (string.Join('.', parts), value);
    }

    private static (List<string> Parts, object Value) Line(string line)
    {
        var r = new Reader(line.Trim(), 0);
        var parts = r.DottedKey();
        r.Skip();
        r.Expect('=');
        r.Skip();
        var value = r.Value();
        r.End();
        return (parts, value);
    }

    /// <summary>
    /// Every path defined so far and how, so a key can't also be a table: TOML's rules for headers, dotted keys and
    /// values, for one document or one inline table.
    /// </summary>
    private sealed class Paths
    {
        private enum Kind { Value, Header, Dotted, Implicit }

        private readonly Dictionary<string, Kind> _defined = new(StringComparer.Ordinal);

        private static string Path(IEnumerable<string> parts) => string.Join('\0', parts);

        /// <summary>A <c>[header]</c>: its prefixes become tables, and it may not be a value or a table already defined.</summary>
        public void Header(List<string> parts)
        {
            for (var i = 1; i < parts.Count; i++)
            {
                var prefix = Path(parts.Take(i));
                if (_defined.TryGetValue(prefix, out var kind) && kind == Kind.Value)
                    throw new FormatException($"[{string.Join('.', parts)}] goes inside a key that holds a value");
                _defined.TryAdd(prefix, Kind.Implicit);
            }
            var path = Path(parts);
            if (_defined.TryGetValue(path, out var was) && was != Kind.Implicit)
                throw new FormatException($"table [{string.Join('.', parts)}] is defined twice");
            _defined[path] = Kind.Header;
        }

        /// <summary>A key set in table <paramref name="table"/>: its dotted prefixes become tables, and it is a value.</summary>
        public void Value(List<string> table, List<string> key)
        {
            for (var i = 1; i < key.Count; i++)
            {
                var prefix = Path(table.Concat(key.Take(i)));
                if (_defined.TryGetValue(prefix, out var kind) && kind != Kind.Dotted)
                    throw new FormatException($"key {string.Join('.', key)} goes inside a key or table defined before");
                _defined[prefix] = Kind.Dotted;
            }
            if (!_defined.TryAdd(Path(table.Concat(key)), Kind.Value))
                throw new FormatException($"key {string.Join('.', key)} is set twice, or is also a table");
        }
    }

    private sealed class Reader(string s, int at)
    {
        private int _at = at;

        private bool More => _at < s.Length;
        private char Peek => s[_at];

        public void Skip() { while (More && Peek is ' ' or '\t') _at++; }

        public void Expect(char c)
        {
            if (!More || Peek != c) throw new FormatException($"expected '{c}' at column {_at + 1}");
            _at++;
        }

        /// <summary>Only blanks and a comment may follow.</summary>
        public void End()
        {
            Skip();
            if (More && Peek != '#') throw new FormatException($"unexpected '{Peek}' at column {_at + 1}");
        }

        public List<string> DottedKey()
        {
            var parts = new List<string>();
            while (true)
            {
                Skip();
                parts.Add(Key());
                Skip();
                if (!More || Peek != '.') return parts;
                _at++;
            }
        }

        private string Key()
        {
            if (More && Peek is '"' or '\'')
            {
                // Names are kept joined by dots, so a quoted key with a dot in it (["a.b"], one table) would read as
                // a.b (two). TOML allows it; this reader refuses it rather than merge the two.
                var quoted = Peek == '"' ? Basic() : Literal();
                if (quoted.Contains('.')) throw new FormatException($"a quoted key with a dot in it is not supported: {quoted}");
                return quoted;
            }
            var start = _at;
            while (More && (char.IsAsciiLetterOrDigit(Peek) || Peek is '_' or '-')) _at++;
            if (_at == start) throw new FormatException($"expected a key at column {_at + 1}");
            return s[start.._at];
        }

        public object Value()
        {
            if (!More) throw new FormatException("missing value");
            if (s.AsSpan(_at).StartsWith("'''")) return MultiLiteral();
            switch (Peek)
            {
                case '"': return Basic();
                case '\'': return Literal();
                case '{': return Inline();
            }
            var start = _at;
            while (More && Peek is not (' ' or '\t' or ',' or '}' or '#')) _at++;
            var word = s[start.._at];
            if (word is "true") return true;
            if (word is "false") return false;
            // A decimal integer: no leading zero, an underscore only between digits.
            if (Regex.IsMatch(word, "^[+-]?(0|[1-9](_?[0-9])*)$")
                && long.TryParse(word.Replace("_", "", StringComparison.Ordinal), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                return n;
            throw new FormatException($"'{word}' is not a value this reader knows (a string, an integer, a boolean or an inline table)");
        }

        private Dictionary<string, object> Inline()
        {
            Expect('{');
            var table = new Dictionary<string, object>(StringComparer.Ordinal);
            var paths = new Paths();
            Skip();
            if (More && Peek == '}') { _at++; return table; }
            while (true)
            {
                var parts = DottedKey();
                var key = string.Join('.', parts);
                Skip();
                Expect('=');
                Skip();
                paths.Value([], parts);
                if (!table.TryAdd(key, Value())) throw new FormatException($"key {key} is set twice in an inline table");
                Skip();
                if (More && Peek == ',') { _at++; Skip(); continue; }
                Expect('}');
                return table;
            }
        }

        private string Basic()
        {
            Expect('"');
            var sb = new StringBuilder();
            while (true)
            {
                if (!More) throw new FormatException("unterminated string");
                var c = s[_at++];
                if (c == '"') return sb.ToString();
                if (IsControl(c)) throw new FormatException("control character in a string");
                if (c != '\\') { sb.Append(c); continue; }
                if (!More) throw new FormatException("unterminated escape");
                var e = s[_at++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'b': sb.Append('\b'); break;
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'u' or 'U':
                        var len = e == 'u' ? 4 : 8;
                        if (_at + len > s.Length || !uint.TryParse(s.AsSpan(_at, len), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var cp))
                            throw new FormatException("bad unicode escape");
                        // Only a Unicode scalar value: no surrogate, nothing past U+10FFFF.
                        if (cp is >= 0xD800 and <= 0xDFFF or > 0x10FFFF) throw new FormatException("bad unicode escape");
                        sb.Append(char.ConvertFromUtf32((int)cp));
                        _at += len;
                        break;
                    default: throw new FormatException($"unknown escape \\{e}");
                }
            }
        }

        private string Literal()
        {
            Expect('\'');
            var end = s.IndexOf('\'', _at);
            if (end < 0) throw new FormatException("unterminated literal string");
            var text = NoControl(s[_at..end]);
            _at = end + 1;
            return text;
        }

        /// <summary>TOML allows tab in a string, and no other control character (U+0000 to U+001F, and U+007F).</summary>
        private static bool IsControl(char c) => c is (< ' ' and not '\t') or '\x7F';

        private static string NoControl(string text) =>
            text.Any(IsControl) ? throw new FormatException("control character in a string") : text;

        // On one line only. The first run of three or more quotes closes it; TOML lets one or two of them belong to the
        // text, so a run of four or five ends the text with one or two quotes, and a longer run is an error.
        private string MultiLiteral()
        {
            _at += 3;
            var end = s.IndexOf("'''", _at, StringComparison.Ordinal);
            if (end < 0) throw new FormatException("unterminated multi-line literal string (this reader takes one line)");
            var run = 0;
            while (end + run < s.Length && s[end + run] == '\'') run++;
            if (run > 5) throw new FormatException("too many quotes closing a literal string");
            var text = NoControl(s[_at..(end + run - 3)]);
            _at = end + run;
            return text;
        }
    }
}
