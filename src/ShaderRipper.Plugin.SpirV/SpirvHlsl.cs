using System.Globalization;
using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using ShaderRipper.Emit;
using ShaderRipper.Plugins.Hlsl;
using H = ShaderRipper.HlslParser;

namespace ShaderRipper.Plugin.SpirV;

/// <summary>Bind the SPIRV-Cross stage using declarations and lexical references.
/// All spans refer to the original input, including copied wrapper epilogues.</summary>
internal sealed class SpirvHlsl(HlslTree.Document doc, bool vertex)
{
    private const string Input = "SPIRV_Cross_Input", Output = "SPIRV_Cross_Output";
    private readonly string tag = vertex ? "vs" : "ps";
    private readonly string entry = vertex ? "vert" : "frag";
    private string prefix = "";
    private readonly Dictionary<string, string> globals = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (int End, string Text)> edits = new();

    internal static string Rewrite(string source, bool vertex,
        IReadOnlyDictionary<int, string> textures = null, IReadOnlyDictionary<string, string> buffers = null,
        IReadOnlyList<string> attributes = null, IReadOnlyList<string> interpolators = null)
    {
        var doc = HlslTree.Parse(source);
        if (doc.Errors != 0) throw new InvalidDataException($"SPIRV-Cross HLSL has {doc.Errors} syntax errors.");
        var stage = new SpirvHlsl(doc, vertex);
        stage.BindGlobals(textures, buffers);
        stage.Interface(Input, vertex ? attributes : interpolators);
        stage.Interface(Output, vertex ? interpolators : null);
        stage.Entry();
        // This backend emits standalone code without UnityCG macros.
        return MatrixChain.FoldText(stage.prefix + stage.Render(0, source.Length), macros: false);
    }

    private void Replace(ITerminalNode node, string value) =>
        edits[node.Symbol.StartIndex] = (node.Symbol.StopIndex + 1, value);

    private void Replace(ParserRuleContext node, string value)
    {
        int start = node.Start.StartIndex, end = node.Stop.StopIndex + 1;
        foreach (int key in edits.Keys.Where(k => k >= start && k < end).ToArray()) edits.Remove(key);
        edits[start] = (end, value);
    }

    private string Render(int start, int end)
    {
        var changes = new HlslEdits(doc.Source);
        foreach (var (position, edit) in edits)
            if (start <= position && position < end && edit.End <= end)
                changes.Replace(position, edit.End, edit.Text);
        return changes.Apply(start, end);
    }

    private string Tagged(string name) => name + "_" + tag;

    private void Interface(string name, IReadOnlyList<string> semantics)
    {
        var decl = HlslSyntax.Structure(doc, name);
        if (decl == null)
        {
            if (name == Input)
            {
                string field = vertex ? "" : "float4 pos : SV_Position;";
                prefix = $"struct {Tagged(name)} {{ {field} }};\n";
            }
            return;
        }
        Replace(decl.IDENT(), Tagged(name));
        foreach (var type in doc.Nodes<H.TypeNameContext>())
            if (type.IDENT().GetText() == name) Replace(type.IDENT(), Tagged(name));

        var body = decl.structBody();
        if (body.ppLine().Length != 0) return;
        int location = 0;
        bool position = false;
        var fields = new HashSet<string>();
        foreach (var member in body.structMember())
        {
            fields.Add(member.variableDeclarator().IDENT().GetText());
            if (member.semantic() is not { } semantic) continue;
            string current = semantic.GetText();
            if (current.Equals("SV_Position", StringComparison.OrdinalIgnoreCase)) position = true;
            if (current.StartsWith("SV_", StringComparison.OrdinalIgnoreCase)) continue;
            if (location < (semantics?.Count ?? 0) && StructTools.SemanticOf(semantics[location]) is { } known)
                Replace(semantic, known);
            location++;
        }
        if (vertex || name != Input || position) return;
        string candidate = "pos";
        for (int i = 0; fields.Contains(candidate); i++) candidate = "pos" + i;
        Replace(decl.LBRACE(), $"{{\n    float4 {candidate} : SV_Position;\n");
    }

    private void BindGlobals(IReadOnlyDictionary<int, string> textures, IReadOnlyDictionary<string, string> buffers)
    {
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        var declarations = new List<ITerminalNode>();
        var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in doc.Root.externalItem())
        {
            if (item.declaration()?.cbufferDecl() is { } buffer)
            {
                declarations.Add(buffer.IDENT());
                declarations.AddRange(buffer.cbufferBody().cbufferMember().Select(m => m.variableDeclarator().IDENT()));
            }
            if (item.declaration()?.variableDecl() is not { } declaration) continue;
            foreach (var variable in declaration.variableDeclaratorList().variableDeclarator())
            {
                declarations.Add(variable.IDENT());
                var slots = variable.registerSpec()?.registerSlot();
                if (slots is not [var slot, ..] || slot.IDENT() is not { } identifier || slot.ASSIGN() != null) continue;
                string symbol = identifier.GetText();
                if (symbol[0] is not ('s' or 't') || !int.TryParse(symbol.AsSpan(1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int index)) continue;
                string key = variable.IDENT().GetText();
                if (textures != null && textures.TryGetValue(index, out var texture))
                    mapped[key] = symbol[0] == 's' ? "sampler" + texture : texture;
                else if (symbol[0] == 's' && key.StartsWith("__", StringComparison.Ordinal) &&
                    key.EndsWith("_sampler", StringComparison.Ordinal) && key.Length > 10 &&
                    uint.TryParse(key.AsSpan(2, key.Length - 10), NumberStyles.None, CultureInfo.InvariantCulture, out uint id))
                    mapped[key] = $"sampler_{tag}_{id}";
            }
        }

        foreach (var declaration in declarations)
        {
            string key = declaration.GetText();
            if (buffers != null && buffers.TryGetValue(key, out string binding)) mapped[key] = binding;
            else if (!mapped.ContainsKey(key) && Generated(key))
                mapped[key] = tag + "_" + (key[0] == '_' ? key[1..] : key);
            if (!mapped.ContainsKey(key)) occupied.Add(key);
        }
        foreach (var declaration in declarations)
        {
            string key = declaration.GetText();
            if (!mapped.TryGetValue(key, out string requested)) continue;
            if (!globals.TryGetValue(key, out string target))
            {
                target = requested;
                for (int n = 2; !occupied.Add(target); n++) target = requested + "_" + n;
                globals[key] = target;
            }
            Replace(declaration, target);
        }

        foreach (var function in doc.Nodes<H.FunctionDefinitionContext>())
        foreach (var (reference, binding) in HlslSyntax.References(function))
            if (binding == null && globals.TryGetValue(reference.GetText(), out string target))
                Replace(reference.IDENT(), target);
        foreach (var item in doc.Root.externalItem())
            if (item.declaration() is { } declaration)
                foreach (var reference in HlslTree.Descendants<H.IdentifierExprContext>(declaration))
                    if (globals.TryGetValue(reference.GetText(), out var target)) Replace(reference.IDENT(), target);
    }

    // Only declaration identifiers are inspected for compiler-owned naming conventions.
    private static bool Generated(string name) => name.Length >= 2 && name[0] == '_' && char.IsAsciiDigit(name[1])
        || name.StartsWith("u_xlat", StringComparison.Ordinal)
        || name.StartsWith("in_", StringComparison.Ordinal) || name.StartsWith("out_", StringComparison.Ordinal);

    private static ParserRuleContext Unwrap(ParserRuleContext node)
    {
        while (true)
        {
            if (node is H.ParenPrimaryContext p) node = p.expression();
            else if (node?.ChildCount == 1 && node.GetChild(0) is ParserRuleContext child) node = child;
            else return node;
        }
    }

    private static string Call(H.StatementContext statement) =>
        statement is H.SimpleStmtContext s && Unwrap(s.simpleStatement().expression()) is H.CallExprContext call
        && call.argumentList() == null && Unwrap(call.postfixExpression()) is H.IdentifierExprContext id
            ? id.GetText() : null;

    private void Entry()
    {
        var functions = doc.Nodes<H.FunctionDefinitionContext>().Where(f => f.compoundStatement() != null).ToList();
        var wrapper = functions.SingleOrDefault(f => f.IDENT().GetText() is "main" ||
            f.IDENT().GetText() == entry && f.fullySpecifiedType().typeSpecifier().GetText() == Output);
        if (wrapper == null || wrapper.fullySpecifiedType().typeSpecifier().GetText() != Output)
            throw new InvalidDataException("SPIRV-Cross stage has no supported output wrapper.");
        Replace(wrapper.IDENT(), entry);
        if (wrapper.parameterList() == null)
            Replace(wrapper.LPAREN(), $"({Tagged(Input)} stage_input");

        var body = wrapper.compoundStatement();
        if (body.ppLine().Length != 0) return;
        var statements = body.statement();
        foreach (var statement in statements)
        {
            if (Call(statement) is not { } callee) continue;
            var candidates = functions.Where(f => f.IDENT().GetText() == callee &&
                f.fullySpecifiedType().GetText() == "void" && f.parameterList() == null).ToArray();
            if (candidates is not [var helper] || helper.Start.TokenIndex >= wrapper.Start.TokenIndex ||
                doc.Nodes<H.IdentifierExprContext>().Count(id => id.GetText() == callee) != 1) continue;

            var inner = helper.compoundStatement();
            if (statements.LastOrDefault() is not H.ReturnStmtContext { } last || last.expression() == null ||
                HlslTree.Descendants<H.PpLineContext>(inner).Any()) continue;
            var exits = HlslTree.Descendants<H.ReturnStmtContext>(inner).ToArray();
            if (exits.Any(e => e.expression() != null)) continue;

            // Moving the output epilogue inside a nested scope is safe only
            // when its original bindings cannot be captured by helper locals.
            int after = statement.Stop.StopIndex + 1;
            var reads = HlslTree.Descendants<H.IdentifierExprContext>(body)
                .Where(x => x.Start.StartIndex >= after).Select(x => x.GetText()).ToHashSet();
            if (exits.Length > 0 && HlslTree.Descendants<H.VariableDeclaratorContext>(inner)
                .Any(local => reads.Contains(local.IDENT().GetText()))) continue;

            if (vertex) RemovePositionFlip(inner);
            string epilogue = Render(after, body.Stop.StartIndex);
            foreach (var exit in exits) Replace(exit, "{ " + epilogue + "\n}");
            // Keep the helper's scope, so declarations cannot shadow wrapper locals.
            string block = Render(inner.Start.StartIndex, inner.Stop.StopIndex + 1);
            Replace(statement, block);
            Replace(helper, "");
            return;
        }
    }

    // Only the terminal store to the stage's built-in position may be
    // cancelled. Negations in user expressions or branches stay intact.
    private void RemovePositionFlip(H.CompoundStatementContext body)
    {
        static bool PositionY(ParserRuleContext node) =>
            Unwrap(node) is H.FieldExprContext field && field.IDENT().GetText() == "y" &&
            Unwrap(field.postfixExpression()) is H.IdentifierExprContext id && id.GetText() == "gl_Position";
        var list = body.statement();
        int i = list.Length - 1;
        if (i >= 0 && list[i] is H.ReturnStmtContext) i--;
        if (i < 0 || list[i] is not H.SimpleStmtContext last ||
            Unwrap(last.simpleStatement().expression()) is not H.AssignExprContext assignment ||
            !PositionY(assignment.unaryExpression()) ||
            Unwrap(assignment.assignmentExpression()) is not H.UnaryOpExprContext minus ||
            minus.Start.Type != H.MINUS || !PositionY(minus.unaryExpression())) return;
        if (HlslTree.Descendants<H.VariableDeclaratorContext>(body)
            .Any(local => local.IDENT().GetText() == "gl_Position")) return;
        var output = HlslSyntax.Structure(doc, Output);
        if (output?.structBody().structMember().Any(m => m.variableDeclarator().IDENT().GetText() == "gl_Position" &&
            string.Equals(m.semantic()?.GetText(), "SV_Position", StringComparison.OrdinalIgnoreCase)) == true)
            Replace(last, "");
    }
}
