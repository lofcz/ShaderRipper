using System;
using System.Globalization;
using Antlr4.Runtime;
using static ShaderRipper.HlslLexer;

namespace ShaderRipper.Resolve;

/// <summary>One reflected buffer access. Array elements and matrix columns
/// have distinct axes, even when both use brackets in the layout table.</summary>
internal readonly record struct CbPath(string Name, int? Element = null, int? Column = null, char? Lane = null)
{
    public bool Plain => Name != null && Element == null && Column == null && Lane == null;
    public CbPath Base => this with { Column = null, Lane = null };
    public override string ToString() => Name == null ? "0.0f" : Name +
        (Element is int e ? $"[{e}]" : "") + (Column is int c ? $"[{c}]" : "") +
        (Lane is char lane ? $".{lane}" : "");

    public static CbPath Matrix(string name, int column)
    {
        var path = Parse(name);
        return path.Name != null && path.Element == null && path.Lane == null
            ? new(path.Name, path.Column, column) : default;
    }

    public static bool IsIdentifier(string text) => !string.IsNullOrEmpty(text)
        && (char.IsAsciiLetter(text[0]) || text[0] == '_')
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    // The metadata boundary accepts names, indexed rows and lane references,
    // plus the column-major swizzles used by Unity's reflection tables.
    public static CbPath Parse(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return default;
        if (IsIdentifier(raw)) return new(raw);
        var lexer = new HlslLexer(new AntlrInputStream(raw));
        lexer.RemoveErrorListeners();
        var errors = new Errors();
        lexer.AddErrorListener(errors);
        var stream = new CommonTokenStream(lexer);
        bool Take(int type)
        {
            if (stream.LA(1) != type) return false;
            stream.Consume();
            return true;
        }
        bool Index(out int? value)
        {
            value = null;
            if (!Take(LBRACK)) return true;
            string text = stream.LT(1).Text;
            if (!Take(INTCONSTANT) || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                || !Take(RBRACK)) return false;
            value = n;
            return true;
        }

        bool matrix = Take(LPAREN);
        string name = stream.LT(1).Text;
        if (!Take(IDENT) || !Index(out var first)) return default;
        int? element = null, column = first;
        char? lane = null;
        if (matrix)
        {
            if (!Take(DOT)) return default;
            string sw = stream.LT(1).Text;
            if (!Take(IDENT) || !Take(RPAREN) || sw.Length is < 8 or > 16 || sw.Length % 4 != 0) return default;
            element = first;
            if (sw[3] is < '0' or > '3') return default;
            column = sw[3] - '0';
            for (int i = 0; i < sw.Length; i += 4)
                if (sw[i] != '_' || sw[i + 1] != 'm' || sw[i + 2] != '0' + i / 4 || sw[i + 3] != sw[3])
                    return default;
        }
        else if (Take(DOT))
        {
            string sw = stream.LT(1).Text;
            if (!Take(IDENT) || sw.Length != 1 || sw[0] is not ('x' or 'y' or 'z' or 'w')) return default;
            lane = sw[0];
        }
        else if (first != null && stream.LA(1) == LBRACK)
        {
            element = first;
            if (!Index(out column)) return default;
        }
        return stream.LA(1) == TokenConstants.EOF && !errors.Any ? new(name, element, column, lane) : default;
    }

    private sealed class Errors : IAntlrErrorListener<int>
    {
        public bool Any;
        public void SyntaxError(System.IO.TextWriter output, IRecognizer recognizer, int offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e) => Any = true;
    }
}
