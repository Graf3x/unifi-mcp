using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace UnifiMcp.Tests;

/// <summary>
/// Reads the part of TOML that Codex's config examples use, strictly, so a test can tell they parse. The test project has
/// no TOML package, and this is not one: tables (<c>[a.b]</c>), <c>key = value</c> lines, comments, and as values basic
/// and literal strings (one line, <c>'''</c> included), integers, booleans and inline tables of those. Anything else, a
/// repeated table or key included, throws <see cref="FormatException"/>.
/// </summary>
public static class MiniToml
{
    /// <summary>Each table by its dotted name ("" for keys before the first table), with its keys in order.</summary>
    public static Dictionary<string, Dictionary<string, object>> Parse(string text)
    {
        var tables = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal) { [""] = new(StringComparer.Ordinal) };
        var current = tables[""];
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
                    var name = string.Join('.', r.DottedKey());
                    r.Skip();
                    r.Expect(']');
                    r.End();
                    if (!tables.TryAdd(name, current = new(StringComparer.Ordinal))) throw new FormatException($"table [{name}] is defined twice");
                    continue;
                }
                var (key, value) = ParseLine(line);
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
        var r = new Reader(line.Trim(), 0);
        var key = string.Join('.', r.DottedKey());
        r.Skip();
        r.Expect('=');
        r.Skip();
        var value = r.Value();
        r.End();
        return (key, value);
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
            if (More && Peek == '"') return Basic();
            if (More && Peek == '\'') return Literal();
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
            Skip();
            if (More && Peek == '}') { _at++; return table; }
            while (true)
            {
                var key = string.Join('.', DottedKey());
                Skip();
                Expect('=');
                Skip();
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
                if (c < ' ' && c != '\t') throw new FormatException("control character in a string");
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
                        if (_at + len > s.Length || !int.TryParse(s.AsSpan(_at, len), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var cp))
                            throw new FormatException("bad unicode escape");
                        sb.Append(char.ConvertFromUtf32(cp));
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
            var text = s[_at..end];
            _at = end + 1;
            return text;
        }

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
            var text = s[_at..(end + run - 3)];
            _at = end + run;
            return text;
        }
    }
}
