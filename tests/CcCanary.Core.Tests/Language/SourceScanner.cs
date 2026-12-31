using System.Globalization;
using System.Text;

namespace CcCanary.Core.Tests.Language;

/// <summary>A token of a C# source: a word or one mark of the code, or a string / char literal with its escapes read. Comments are not tokens.</summary>
internal sealed record Token(bool IsLiteral, string Text, int Line, bool HasHoles = false, bool IsChar = false);

/// <summary>Just enough of a C# lexer to tell literals from code and comments (no compiler package in the tests).</summary>
internal sealed class SourceScanner
{
    private readonly string _s;
    private readonly List<Token> _tokens = new();
    private int _i;
    private int _line = 1;

    /// <summary>Set when a literal or a block comment ran into the end of the file: the scanner lost its place.</summary>
    private bool _lost;

    private SourceScanner(string source) => _s = source;

    public static (List<Token> Tokens, bool Lost) Scan(string source)
    {
        var scanner = new SourceScanner(source);
        scanner.Code(inHole: false, null);
        return (scanner._tokens, scanner._lost);
    }

    private char At(int offset) => _i + offset < _s.Length ? _s[_i + offset] : '\0';

    private char Take()
    {
        char c = At(0);
        if (c == '\n') _line++;
        _i++;
        return c;
    }

    private int Run(char c)
    {
        int n = 0;
        while (At(n) == c) n++;
        return n;
    }

    // Code until the end of the file, or (in a hole of an interpolated string) until the hole's closing brace, which is left in place.
    // A format clause after ':' is text of the surrounding literal.
    private void Code(bool inHole, StringBuilder? format)
    {
        int depth = 0;
        bool lineStart = true;
        while (_i < _s.Length)
        {
            char c = At(0);
            if (c == '\n') { Take(); lineStart = true; continue; }
            if (char.IsWhiteSpace(c)) { Take(); continue; }
            if ((c == '#' && lineStart && !inHole) || (c == '/' && At(1) == '/'))
            {
                while (_i < _s.Length && At(0) != '\n') Take();
                continue;
            }
            lineStart = false;
            if (c == '/' && At(1) == '*')
            {
                Take(); Take();
                while (_i < _s.Length && !(At(0) == '*' && At(1) == '/')) Take();
                _lost |= _i >= _s.Length;
                Take(); Take();
                continue;
            }
            if (c == '\'') { CharLiteral(); continue; }
            if (c is '"' or '$' or '@' && StringLiteral()) continue;
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                int from = _i;
                while (char.IsLetterOrDigit(At(0)) || At(0) == '_') Take();
                _tokens.Add(new Token(false, _s[from.._i], _line));
                continue;
            }
            if (inHole)
            {
                if (c == '}' && depth == 0) return;
                if (c == ':' && depth == 0 && At(1) != ':')
                {
                    while (_i < _s.Length && At(0) != '}') format!.Append(Take());
                    return;
                }
                if (c == ':' && At(1) == ':') Take();
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
            }
            _tokens.Add(new Token(false, c.ToString(), _line));
            Take();
        }
    }

    private void CharLiteral()
    {
        int line = _line;
        var text = new StringBuilder();
        Take();
        while (_i < _s.Length && At(0) != '\'')
        {
            if (At(0) == '\\') Escape(text);
            else text.Append(Take());
        }
        _lost |= _i >= _s.Length;
        Take();
        _tokens.Add(new Token(true, text.ToString(), line, IsChar: true));
    }

    private bool StringLiteral()
    {
        int prefix = 0, dollars = 0;
        bool verbatim = false;
        while (At(prefix) is '$' or '@')
        {
            if (At(prefix) == '$') dollars++;
            else verbatim = true;
            prefix++;
        }
        if (At(prefix) != '"') return false;   // @name, or a lone mark
        int line = _line, slot = _tokens.Count;
        _tokens.Add(new Token(true, "", line));
        _i += prefix;
        var text = new StringBuilder();
        bool holes = false;
        int quotes = Run('"');
        if (!verbatim && quotes >= 3)
        {
            _i += quotes;
            while (_i < _s.Length && Run('"') < quotes)
            {
                int braces = Run('{');
                if (dollars > 0 && braces >= dollars)
                {
                    for (int k = 0; k < braces - dollars; k++) text.Append(Take());
                    _i += dollars;
                    holes = true;
                    Hole(text, dollars);
                }
                else text.Append(Take());
            }
            _lost |= _i >= _s.Length;
            _i += quotes;
        }
        else
        {
            Take();
            bool closed = false;
            while (_i < _s.Length)
            {
                char c = At(0);
                if (c == '"')
                {
                    Take();
                    if (verbatim && At(0) == '"') { text.Append(Take()); continue; }
                    closed = true;
                    break;
                }
                if (c == '\\' && !verbatim) Escape(text);
                else if (dollars > 0 && c is '{' or '}' && At(1) == c) { text.Append(Take()); Take(); }
                else if (dollars > 0 && c == '{') { Take(); holes = true; Hole(text, 1); }
                else text.Append(Take());
            }
            _lost |= !closed;
        }
        _tokens[slot] = new Token(true, text.ToString(), line, holes);
        return true;
    }

    private void Hole(StringBuilder text, int closing)
    {
        var format = new StringBuilder();
        Code(inHole: true, format);
        for (int k = 0; k < closing && At(0) == '}'; k++) Take();
        text.Append("{}").Append(format);
    }

    private void Escape(StringBuilder text)
    {
        Take();
        char c = Take();
        int digits = c switch { 'u' => 4, 'U' => 8, 'x' => 4, _ => 0 };
        if (digits == 0)
        {
            text.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v', _ => c });
            return;
        }
        int value = 0, n = 0;
        while (n < digits && Uri.IsHexDigit(At(0))) { value = value * 16 + int.Parse(Take().ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture); n++; }
        if (value > 0xFFFF) text.Append(char.ConvertFromUtf32(value));
        else text.Append((char)value);
    }
}
