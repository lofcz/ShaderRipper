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

    // An unexpanded feature macro can be true or false. Only stages for
    // which a branch is definitely taken disappear from its later siblings.
    private readonly record struct Condition(Target Possible, Target Certain)
    {
        public static Condition Unknown => new(Target.Both, Target.None);
        public static Condition Known(Target target) => new(target, target);
        public Condition Negated => new(Target.Both & ~Certain, Target.Both & ~Possible);
    }

    private readonly record struct Scope(Target Parent, Target Remaining, bool HasElse);

    private static int? Evaluate(GlslFlow.Expr expression, bool vertex)
    {
        static int? StageName(string name, bool vertex) => name switch
        {
            "VERTEX" => vertex ? 1 : 0,
            "FRAGMENT" => vertex ? 0 : 1,
            _ => null
        };
        switch (expression)
        {
            case GlslFlow.Variable variable:
                return StageName(variable.Name, vertex);
            case GlslFlow.Call { Name: "defined", Args: [GlslFlow.Variable argument] }:
                return StageName(argument.Name, vertex);
            case GlslFlow.Literal literal when Integer(literal, out int number):
                return number;
            case GlslFlow.Unary { Op: G.BANG } unary:
                return Evaluate(unary.Operand, vertex) switch { null => null, 0 => 1, _ => 0 };
            case GlslFlow.Binary binary:
                int? left = Evaluate(binary.Left, vertex), right = Evaluate(binary.Right, vertex);
                if (binary.Op == G.AND_OP && (left == 0 || right == 0)) return 0;
                if (binary.Op == G.OR_OP && (left is not (null or 0) || right is not (null or 0))) return 1;
                if (left == null || right == null) return null;
                return binary.Op switch
                {
                    G.AND_OP => 1,
                    G.OR_OP => 0,
                    G.EQUAL_OP => left == right ? 1 : 0,
                    G.NEQUAL_OP => left != right ? 1 : 0,
                    _ => null
                };
            default: return null;
        }
    }

    // The outer grammar keeps macro bodies opaque. For control lines, lex
    // their operands and use the GLSL expression parser for operator precedence.
    private static (string Name, Condition Guard) Directive(IToken pp, Diagnostics errors)
    {
        var lexer = new GlslLexer(new AntlrInputStream(pp.Text[1..]));
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(errors);
        string name = lexer.NextToken().Text;
        var unknown = (name, Condition.Unknown);
        if (name is not ("ifdef" or "ifndef" or "if" or "elif" or "else" or "endif")) return unknown;

        var tokens = lexer.GetAllTokens();
        if (name is "else" or "endif")
        {
            if (tokens.Count != 0) errors.Count++;
            return unknown;
        }
        if (name is "ifdef" or "ifndef")
        {
            if (tokens is not [var identifier] || !MacroName(identifier)) { errors.Count++; return unknown; }
            var guard = identifier.Text switch
            {
                "VERTEX" => Condition.Known(Target.Vertex),
                "FRAGMENT" => Condition.Known(Target.Fragment),
                _ => Condition.Unknown
            };
            return (name, name == "ifndef" ? guard.Negated : guard);
        }
        if (tokens.Count == 0) { errors.Count++; return unknown; }

        // Normalize the two legal defined forms into one named call. Keywords
        // inside defined(...) are preprocessor names rather than GLSL types.
        var expression = new List<IToken>(tokens.Count);
        for (int i = 0; i < tokens.Count; ++i)
        {
            var token = tokens[i];
            expression.Add(token);
            if (token.Text != "defined") continue;
            bool parenthesized = i + 1 < tokens.Count && tokens[i + 1].Type == G.LPAREN;
            if (parenthesized) i++;
            if (++i >= tokens.Count || !MacroName(tokens[i])) { errors.Count++; return unknown; }
            expression.Add(new CommonToken(G.LPAREN, "("));
            expression.Add(new CommonToken(tokens[i]) { Type = G.IDENT });
            expression.Add(new CommonToken(G.RPAREN, ")"));
            if (parenthesized && (++i >= tokens.Count || tokens[i].Type != G.RPAREN))
            { errors.Count++; return unknown; }
        }
        var parser = new G(new CommonTokenStream(new ListTokenSource(expression)));
        parser.RemoveErrorListeners();
        var syntax = parser.conditionalExpression();
        if (parser.NumberOfSyntaxErrors > 0 || parser.CurrentToken.Type != TokenConstants.EOF)
        {
            errors.Count += Math.Max(1, parser.NumberOfSyntaxErrors);
            return unknown;
        }
        var condition = GlslFlow.Read(syntax);
        Target possible = Target.None, certain = Target.None;
        foreach (var target in new[] { Target.Vertex, Target.Fragment })
        {
            int? value = Evaluate(condition, target == Target.Vertex);
            if (value != 0) possible |= target;
            if (value is not (null or 0)) certain |= target;
        }
        return (name, new Condition(possible, certain));

        static bool MacroName(IToken token) => token.Text.Length > 0 &&
            (char.IsAsciiLetter(token.Text[0]) || token.Text[0] == '_') &&
            token.Text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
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
        var scopes = new Stack<Scope>();
        Target active = Target.Both, explicitStages = Target.None;
        foreach (var token in lexer.GetAllTokens())
        {
            if (token.Type == GlslLexer.PP)
            {
                var (name, condition) = Directive(token, errors);
                switch (name)
                {
                    case "ifdef" or "ifndef" or "if":
                        scopes.Push(new(active, active & ~condition.Certain, false));
                        active &= condition.Possible;
                        continue;
                    case "else" or "elif":
                        if (!scopes.TryPeek(out var scope) || scope.HasElse) { errors.Count++; continue; }
                        scopes.Pop();
                        if (name == "else") condition = Condition.Known(Target.Both);
                        active = scope.Remaining & condition.Possible;
                        scopes.Push(new(scope.Parent, scope.Remaining & ~condition.Certain, name == "else"));
                        continue;
                    case "endif":
                        if (!scopes.TryPop(out var outer)) { errors.Count++; continue; }
                        active = outer.Parent;
                        continue;
                }
            }
            else if (active != Target.Both) explicitStages |= active;
            if ((active & Target.Vertex) != 0) vertex.Add(token);
            // CommonTokenStream assigns TokenIndex. Shared tokens must not be
            // renumbered when the second stage parses a different token sequence.
            if ((active & Target.Fragment) != 0) fragment.Add(active == Target.Both ? new CommonToken(token) : token);
        }
        Errors = errors.Count + scopes.Count;
        if (Errors != 0) return;
        if (explicitStages == Target.None)
        {
            if (Parse(vertex) is not { } unit) return;
            var inferred = Infer(unit);
            if ((inferred & Target.Vertex) != 0) Stages.Add(new Stage(true, unit));
            if ((inferred & Target.Fragment) != 0) Stages.Add(new Stage(false, unit));
            return;
        }
        if ((explicitStages & Target.Vertex) != 0 && Parse(vertex) is { } vs) Stages.Add(new Stage(true, vs));
        if ((explicitStages & Target.Fragment) != 0 && Parse(fragment) is { } ps) Stages.Add(new Stage(false, ps));
        if (Errors != 0) Stages.Clear();
    }

    private G.TranslationUnitContext Parse(List<IToken> tokens)
    {
        if (tokens.Count == 0) return null;
        var parser = new G(new CommonTokenStream(new ListTokenSource(tokens)));
        parser.RemoveErrorListeners();
        var unit = parser.translationUnit();
        Errors += parser.NumberOfSyntaxErrors;
        if (parser.NumberOfSyntaxErrors != 0) return null;
        if (unit.externalItem().Count(item => item.functionDefinition() is { } fn &&
            fn.compoundStatement() != null && fn.IDENT().GetText() == "main") > 1)
        {
            Errors++;
            return null;
        }
        return unit;
    }

    private static Target Infer(G.TranslationUnitContext unit)
    {
        Target inferred = Target.None;
        var nodes = new Stack<ParserRuleContext>();
        nodes.Push(unit);
        while (nodes.TryPop(out var node))
        {
            if (node is G.IdentifierContext id)
            {
                string name = id.IDENT().GetText();
                if (GlslBindings.IsLocal(id, name)) continue;
                if (name == "gl_Position") inferred |= Target.Vertex;
                if (name is "gl_FragColor" or "gl_FragDepth" or "gl_FragCoord" ||
                    name.StartsWith("SV_Target", StringComparison.Ordinal) &&
                    name.AsSpan("SV_Target".Length).IndexOfAnyExceptInRange('0', '9') < 0)
                    inferred |= Target.Fragment;
            }
            for (int i = 0; i < node.ChildCount; ++i)
                if (node.GetChild(i) is ParserRuleContext child) nodes.Push(child);
        }
        return inferred;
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
        int? result = null;
        bool Accept(GlslFlow.Expr expression)
        {
            if (!Integer(expression, out int value) || value < 0 || (result.HasValue && result != value)) return false;
            result = value;
            return true;
        }

        foreach (var q in type.typeQualifier())
        {
            if (q.macroQualifier() is { } macro && macro.IDENT()?.GetText() == "UNITY_LOCATION" &&
                (macro.functionArgumentList()?.assignmentExpression() is not [var arg] || !Accept(GlslFlow.Read(arg))))
                return null;
            if (q.layoutQualifier() is not { } layout) continue;
            foreach (var id in layout.layoutQualifierId())
                if (id.IDENT().GetText() == "location" &&
                    (id.conditionalExpression() is not { } expr || !Accept(GlslFlow.Read(expr)))) return null;
        }
        return result;
    }

    /// <summary>Names shared with backends whose own reflection lacks them.</summary>
    internal sealed class Interface
    {
        public readonly List<string> Inputs = [];
        public readonly List<string> Interpolators = [];
        public readonly Dictionary<int, string> VertexTextures = [];
        public readonly Dictionary<int, string> FragmentTextures = [];
        private readonly HashSet<(bool Vertex, int Location)> ambiguous = [];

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
                    var key = (stage.Vertex, location);
                    if (ambiguous.Contains(key)) continue;
                    string texture = names[0].IDENT().GetText();
                    if (target.TryGetValue(location, out string previous) && previous != texture)
                    {
                        // A stripped backend cannot know which conditional declaration is active.
                        target.Remove(location);
                        ambiguous.Add(key);
                    }
                    else target[location] = texture;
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
