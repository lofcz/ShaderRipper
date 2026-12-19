using System.Globalization;
using System.Text.Json;
using Antlr4.Runtime;
using ShaderRipper.Emit;
using ShaderRipper.Plugins;
using H = ShaderRipper.HlslParser;
using S = ShaderRipper.ShaderLabParser;

namespace ShaderRipper.Plugin.AutomatedTesting;

/// <summary>Inspect the exported shader before generating a standalone editor project.</summary>
internal sealed class ExportSyntax
{
    private readonly S.ShaderContext _root;
    public ExportedShader Shader { get; }

    private sealed class Errors(string file) : BaseErrorListener, IAntlrErrorListener<int>
    {
        public override void SyntaxError(TextWriter output, IRecognizer recognizer, IToken token, int line,
            int column, string message, RecognitionException e) =>
            throw new InvalidDataException($"{file}({line},{column}) {message}");

        public void SyntaxError(TextWriter output, IRecognizer recognizer, int token, int line,
            int column, string message, RecognitionException e) =>
            throw new InvalidDataException($"{file}({line},{column}) {message}");
    }

    public ExportSyntax(string text, string path)
    {
        var lexer = new ShaderLabLexer(new AntlrInputStream(text));
        var errors = new Errors(path);
        lexer.RemoveErrorListeners();
        lexer.AddErrorListener(errors);
        var parser = new S(new CommonTokenStream(lexer));
        parser.RemoveErrorListeners();
        parser.AddErrorListener(errors);
        _root = parser.shader();
        Shader = new ExportedShader
        {
            Name = Unquote(_root.stringLiteral()),
            Path = path,
            Properties = HlslTree.Descendants<S.PropertyDeclContext>(_root).Select(Property).ToArray()
        };
    }

    private static string Unquote(S.StringLiteralContext value) =>
        value == null ? null : JsonSerializer.Deserialize<string>(value.GetText());

    private static ExportedProperty Property(S.PropertyDeclContext declaration)
    {
        string name = declaration.propertyName().GetText();
        int id = declaration.propertyType().Start.Text.ToLowerInvariant() switch
        {
            "color" => 0,
            "vector" => 1,
            "int" or "integer" or "float" => 2,
            "range" => 3,
            _ => 4
        };
        var value = declaration.propertyValue();
        if (id == 4)
            return new ExportedProperty { Name = name, Type = id, DefaultTexture = Unquote(value.stringLiteral()) };

        var components = value.valueList()?.valueToken() ?? [value.valueToken()];
        var numbers = new float[4];
        if (components.Length > numbers.Length) throw new InvalidDataException($"Too many values for {name}");
        for (int i = 0; i < components.Length; i++)
            if (!float.TryParse(components[i]?.GetText(), NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]))
                throw new InvalidDataException($"Invalid default for {name}");
        return new ExportedProperty { Name = name, Type = id, DefaultValue = numbers };
    }

    internal sealed record Diagnostics(string[] Uniforms, bool ReadsVertexColor, bool ClearsOnly);

    public Diagnostics Analyze()
    {
        var uniforms = new SortedSet<string>(StringComparer.Ordinal);
        var properties = Shader.Properties.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        bool color = false, literal = true, found = false;
        foreach (var program in HlslTree.Descendants<S.ProgramBlockContext>(_root))
        {
            string token = program.Start.Text;
            if (!token.StartsWith("HLSLPROGRAM", StringComparison.Ordinal) ||
                !token.EndsWith("ENDHLSL", StringComparison.Ordinal)) return null;
            var doc = HlslTree.Parse(token["HLSLPROGRAM".Length..^"ENDHLSL".Length]);
            if (doc.Errors != 0) return null;
            var globals = new HashSet<string>();
            foreach (var item in doc.Root.externalItem())
            {
                if (item.declaration()?.variableDecl() is not { } v) continue;
                var type = v.fullySpecifiedType();
                if (type.typeModifier().Any(m => m.Start.Type is H.CONST or H.STATIC) ||
                    type.typeSpecifier().Start.Text is not ("float" or "float2" or "float3" or "float4" or
                        "half" or "half2" or "half3" or "half4" or "fixed" or "fixed2" or "fixed3" or "fixed4"
                        or "int" or "uint" or "bool")) continue;
                foreach (var variable in v.variableDeclaratorList().variableDeclarator())
                {
                    string name = variable.IDENT().GetText();
                    if (variable.initializer() == null && variable.LBRACK().Length == 0 &&
                        !properties.Contains(name) && !name.StartsWith("unity_", StringComparison.Ordinal) &&
                        !name.StartsWith("glstate_", StringComparison.Ordinal)) globals.Add(name);
                }
            }

            var entries = FragmentEntries(doc);
            bool hasFragment = false;
            foreach (var function in doc.Nodes<H.FunctionDefinitionContext>())
            {
                if (function.compoundStatement() is not { } body) continue;
                bool fragment = entries.Contains(function.IDENT().GetText());
                foreach (var (reference, binding) in HlslSyntax.References(function))
                {
                    if (binding == null && globals.Contains(reference.GetText())) uniforms.Add(reference.GetText());
                    if (fragment && binding is H.ParameterContext parameter)
                        color |= ColorInput(doc, parameter, reference);
                }
                if (!fragment) continue;
                hasFragment = found = true;
                literal &= body.statement() is [H.ReturnStmtContext ret] && body.ppLine().Length == 0 &&
                           ret.expression() != null && Literal(ret.expression());
            }
            if (!hasFragment) literal = false;
        }
        return new Diagnostics(uniforms.ToArray(), color, found && literal);
    }

    private static HashSet<string> FragmentEntries(HlslTree.Document doc)
    {
        var result = new HashSet<string>();
        foreach (var pp in doc.Nodes<H.PpLineContext>())
        {
            var lexer = new HlslLexer(new AntlrInputStream(pp.Start.Text[1..]));
            lexer.RemoveErrorListeners();
            var tokens = new CommonTokenStream(lexer);
            if (tokens.LT(1).Text == "pragma" && tokens.LT(2).Text == "fragment" && tokens.LA(3) == H.IDENT)
                result.Add(tokens.LT(3).Text);
        }
        return result;
    }

    private static bool ColorInput(HlslTree.Document doc, H.ParameterContext p, H.IdentifierExprContext reference)
    {
        static bool IsColor(H.SemanticContext s) =>
            s?.Start.Text.ToUpperInvariant() is "COLOR" or "COLOR0" or "COLOR1" or "COLOR2" or "COLOR3";
        if (p.parameterModifier().Any(m => m.Start.Type == H.OUT)) return false;
        if (IsColor(p.semantic())) return true;
        if (reference.Parent.Parent is not H.FieldExprContext field) return false;
        var structure = HlslSyntax.Structure(doc, p.typeSpecifier().Start.Text);
        return structure?.structBody().structMember().Any(m => IsColor(m.semantic()) &&
            m.variableDeclarator().IDENT().GetText() == field.IDENT().GetText()) == true;
    }

    private static bool Literal(ParserRuleContext node)
    {
        while (node.ChildCount == 1 && node.GetChild(0) is ParserRuleContext child) node = child;
        return node switch
        {
            H.LiteralContext => true,
            H.ParenPrimaryContext p => Literal(p.expression()),
            H.UnaryOpExprContext u when u.Start.Type is H.MINUS or H.PLUS => Literal(u.unaryExpression()),
            H.CallExprContext call when call.postfixExpression() is H.PrimaryExprContext name &&
                name.primaryExpression() is H.IdentifierExprContext &&
                name.Start.Text is "float4" or "half4" or "fixed4" => call.argumentList() is { } args &&
                    args.assignmentExpression().All(Literal),
            _ => false
        };
    }
}
