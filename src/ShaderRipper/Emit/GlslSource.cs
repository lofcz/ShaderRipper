using Antlr4.Runtime;
using System.Globalization;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

/// <summary>One tokenization of a Unity GLSL payload. Guarded stages retain
/// source intervals in the original buffer, including comments and whitespace.</summary>
internal sealed class GlslSource
{
    internal sealed record Stage(bool Vertex, G.TranslationUnitContext Syntax)
    {
        public IEnumerable<G.VariableDeclContext> Declarations =>
            Syntax.externalItem().Select(item => item.declaration()).OfType<G.VariableDeclContext>();
    }

    internal string Text { get; }
    internal List<Stage> Stages { get; } = [];
    internal int Errors { get; private set; }

    private sealed class Diagnostics : IAntlrErrorListener<int>
    {
        public int Count;
        public void SyntaxError(TextWriter output, IRecognizer recognizer, int offendingSymbol,
                                int line, int column, string message, RecognitionException error) => Count++;
    }

    [Flags]
    private enum Target { None = 0, Vertex = 1, Fragment = 2, Both = Vertex | Fragment }

    private static Target StageGuard(string[] directive)
    {
        var symbol = directive switch
        {
            ["ifdef", var name] => name,
            ["if" or "elif", "defined", var name] => name,
            ["if" or "elif", "defined", "(", var name, ")"] => name,
            _ => null
        };
        return symbol switch
        {
            "VERTEX" => Target.Vertex,
            "FRAGMENT" => Target.Fragment,
            _ => Target.None
        };
    }

    // The grammar intentionally leaves PP lines opaque. Use its lexer again
    // on just the directive to distinguish comments, identifiers and delimiters.
    private static string[] Directive(IToken pp)
    {
        var lexer = new GlslLexer(new AntlrInputStream(pp.Text[1..]));
        lexer.RemoveErrorListeners();
        var result = new List<string>();
        for (var t = lexer.NextToken(); t.Type != TokenConstants.EOF; t = lexer.NextToken())
        {
            result.Add(t.Text);
            if (result.Count == 1 && t.Text is not ("ifdef" or "if" or "elif")) break;
            if (result.Count > 5) break;
        }
        return result.ToArray();
    }

    internal GlslSource(string source)
    {
        Text = source;
        if (string.IsNullOrWhiteSpace(source)) return;
        var lexer = new GlslLexer(new AntlrInputStream(source));
        var errors = new Diagnostics();
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(errors);

        var vertex = new List<IToken>();
        var fragment = new List<IToken>();
        var scopes = new Stack<(Target Parent, Target Taken)>();
        Target active = Target.Both, explicitStages = Target.None, inferred = Target.None;
        foreach (var token in lexer.GetAllTokens())
        {
            if (token.Type == GlslLexer.PP)
            {
                var pp = Directive(token);
                var guard = StageGuard(pp);
                switch (pp.FirstOrDefault())
                {
                    case "ifdef" or "ifndef" or "if":
                        scopes.Push((active, guard));
                        if (guard == Target.None) break;
                        active &= guard;
                        explicitStages |= active;
                        continue;
                    case "else" or "elif" when scopes.TryPeek(out var scope) && scope.Taken != Target.None:
                        scopes.Pop();
                        active = scope.Parent & ~scope.Taken & (pp[0] == "else" ? Target.Both : guard);
                        scopes.Push((scope.Parent, scope.Taken | active));
                        if (guard != Target.None) explicitStages |= active;
                        continue;
                    case "endif" when scopes.TryPop(out var outer):
                        active = outer.Parent;
                        if (outer.Taken != Target.None) continue;
                        break;
                }
            }
            if (token.Type == GlslLexer.IDENT)
            {
                if (token.Text == "main" && active != Target.Both) explicitStages |= active;
                if (token.Text == "gl_Position") inferred |= Target.Vertex;
                if (token.Text is "gl_FragColor" or "gl_FragDepth" or "gl_FragCoord" ||
                    token.Text.StartsWith("SV_Target", StringComparison.Ordinal)) inferred |= Target.Fragment;
            }
            if ((active & Target.Vertex) != 0) vertex.Add(token);
            if ((active & Target.Fragment) != 0) fragment.Add(token);
        }
        Errors = errors.Count + scopes.Count(s => s.Taken != Target.None);
        if (Errors != 0) return;
        var stages = explicitStages == Target.None ? inferred : explicitStages;
        if ((stages & Target.Vertex) != 0) Parse(vertex, true);
        if ((stages & Target.Fragment) != 0) Parse(fragment, false);
    }

    private void Parse(List<IToken> tokens, bool vertex)
    {
        if (tokens.Count == 0) return;
        var parser = new G(new CommonTokenStream(new ListTokenSource(tokens)));
        parser.RemoveErrorListeners();
        var unit = parser.translationUnit();
        Errors += parser.NumberOfSyntaxErrors;
        if (parser.NumberOfSyntaxErrors == 0) Stages.Add(new Stage(vertex, unit));
    }

    internal static bool IsIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        var lexer = new GlslLexer(new AntlrInputStream(value));
        lexer.RemoveErrorListeners();
        var token = lexer.NextToken();
        return token.Type == GlslLexer.IDENT && token.Text == value;
    }

    internal static bool Integer(GlslFlow.Expr expr, out int value)
    {
        value = 0;
        if (expr is not GlslFlow.Literal { Token: var token } ||
            token.Type is not (GlslLexer.INTCONSTANT or GlslLexer.UINTCONSTANT)) return false;
        var digits = token.Text.AsSpan();
        if (token.Type == GlslLexer.UINTCONSTANT) digits = digits[..^1];
        return digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(digits[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)
            : int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    internal static int? Location(G.FullySpecifiedTypeContext type)
    {
        foreach (var q in type.typeQualifier())
        {
            if (q.macroQualifier() is { } macro && macro.IDENT()?.GetText() == "UNITY_LOCATION" &&
                macro.functionArgumentList()?.assignmentExpression() is [var arg] &&
                Integer(GlslFlow.Read(arg), out int location) && location >= 0) return location;
            if (q.layoutQualifier() is not { } layout) continue;
            foreach (var id in layout.layoutQualifierId())
                if (id.IDENT().GetText() == "location" && id.conditionalExpression() is { } expr &&
                    Integer(GlslFlow.Read(expr), out int value) && value >= 0) return value;
        }
        return null;
    }

    /// <summary>Names shared with backends whose own reflection lacks them.</summary>
    internal sealed class Interface
    {
        public readonly List<string> Inputs = [];
        public readonly List<string> Interpolators = [];
        public readonly Dictionary<int, string> VertexTextures = [];
        public readonly Dictionary<int, string> FragmentTextures = [];

        internal void Include(GlslSource source)
        {
            foreach (var stage in source.Stages)
            foreach (var declaration in stage.Declarations)
            {
                var type = declaration.fullySpecifiedType();
                var storage = type.typeQualifier().Select(q => q.storageQualifier()?.Start.Type)
                    .FirstOrDefault(t => t is GlslLexer.IN or GlslLexer.OUT or GlslLexer.UNIFORM);
                var names = declaration.declaratorList().declarator();
                if (storage == GlslLexer.UNIFORM)
                {
                    if (type.typeSpecifier().typeSpecifierNonArray().Start.Type != GlslLexer.SAMPLER2D ||
                        Location(type) is not int location || names.Length != 1) continue;
                    var target = stage.Vertex ? VertexTextures : FragmentTextures;
                    target.TryAdd(location, names[0].IDENT().GetText());
                }
                else if (stage.Vertex)
                {
                    foreach (var d in names)
                    {
                        string name = d.IDENT().GetText();
                        if (storage == GlslLexer.IN && name.StartsWith("in_", StringComparison.Ordinal) &&
                            !Inputs.Contains(name)) Inputs.Add(name);
                        if (storage == GlslLexer.OUT && name.StartsWith("vs_", StringComparison.Ordinal) &&
                            !Interpolators.Contains(name)) Interpolators.Add(name);
                    }
                }
            }
        }
    }
}
