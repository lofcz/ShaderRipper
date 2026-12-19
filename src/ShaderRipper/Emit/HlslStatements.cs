using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using H = ShaderRipper.HlslParser;
using static ShaderRipper.Emit.TransformIR;

namespace ShaderRipper.Emit;

/// <summary>Lower the supported expressions from ANTLR, then edit only the exact
/// token spans of matched assignments. Other statements and trivia stay in place.</summary>
internal sealed class HlslStatements(Func<IToken, string> alias = null)
{
    private string Name(IToken token) => alias?.Invoke(token) ?? token.Text;

    private Expr Read(ParserRuleContext node)
    {
        while (node.ChildCount == 1 && node.GetChild(0) is ParserRuleContext child)
            node = child;
        switch (node)
        {
            case H.IdentifierExprContext v:
                return new Ref(Name(v.Start));
            case H.LiteralContext n when n.Start.Type is H.INTCONSTANT or H.FLOATCONSTANT:
                return new Number(n.Start.Text);
            case H.ParenPrimaryContext p:
                return Read(p.expression());
            case H.FieldExprContext m:
                return Member(Read(m.postfixExpression()), m.IDENT().GetText());
            case H.IndexExprContext i:
                return Index(Read(i.postfixExpression()), Read(i.expression()));
            case H.UnaryOpExprContext u when u.Start.Type == H.MINUS && Read(u.unaryExpression()) is Number n:
                return new Number("-" + n.Text);
            case H.CallExprContext c when Read(c.postfixExpression()) is Ref { Lanes: "" } name:
                return Call(name.Name, c.argumentList()?.assignmentExpression().Select(Read).ToArray() ?? []);
            case H.CastExprContext c:
                return Call(c.typeSpecifier().typeName().Start.Text, [Read(c.unaryExpression())]);
            case H.AdditiveExpressionContext or H.MultiplicativeExpressionContext:
                Expr left = Read((ParserRuleContext)node.GetChild(0));
                for (int i = 1; i < node.ChildCount; i += 2)
                {
                    if (left == null || Read((ParserRuleContext)node.GetChild(i + 1)) is not Expr right)
                        return null;
                    left = ((ITerminalNode)node.GetChild(i)).Symbol.Type switch
                    {
                        H.PLUS => new Sum(left, right),
                        H.STAR => new Product(left, right),
                        _ => null
                    };
                }
                return left;
            default:
                return null;
        }
    }

    public static string Rewrite(string source, Action<Block> transform)
    {
        const string prefix = "void _body(){\n";
        var doc = HlslTree.Parse(source);
        int offset = 0;
        if (doc.Errors != 0)
        {
            doc = HlslTree.Parse(prefix + source + "\n}");
            if (doc.Errors != 0) return source;
            offset = prefix.Length;
        }

        var edits = new HlslEdits(source);
        new HlslStatements().Rewrite(doc, transform, (node, text) =>
            edits.Replace(node.Start.StartIndex - offset, node.Stop.StopIndex + 1 - offset, text));
        return edits.Apply();
    }

    // Hosts that already own the ANTLR tree supply their scoped aliases and
    // receive edits against the same source spans as their other rewrites.
    internal void Rewrite(HlslTree.Document doc, Action<Block> transform, Action<ParserRuleContext, string> replace)
    {
        var excluded = new HashSet<string>();
        var sensitive = new HashSet<string>();
        var matrices = new HashSet<string>();
        void Declare(string name, string type, bool array, bool strict)
        {
            if (name == null) return;
            if (strict) sensitive.Add(name);
            // Conservatively exclude ambiguous spellings, including shadowing by
            // a non-matrix variable or parameter in a different lexical scope.
            if (array || type is not ("float4x4" or "half4x4" or "matrix")) excluded.Add(name);
            else matrices.Add(name);
        }
        foreach (var d in doc.Nodes<H.VariableDeclaratorContext>())
        {
            string name = Name(d.IDENT().Symbol);
            var type = (d.Parent as H.CbufferMemberContext)?.fullySpecifiedType()
                    ?? (d.Parent.Parent as H.VariableDeclContext)?.fullySpecifiedType();
            if (type != null)
                Declare(name, type.typeSpecifier().Start.Text, d.LBRACK().Length != 0,
                    type.typeModifier().Any(m => m.Start.Type is H.VOLATILE or H.PRECISE or H.SHARED or H.GROUPSHARED));
        }
        foreach (var p in doc.Nodes<H.ParameterContext>())
            Declare(p.IDENT() is { } id ? Name(id.Symbol) : null, p.typeSpecifier().Start.Text, false,
                p.parameterModifier().Any(m => m.Start.Type == H.PRECISE));

        Write Lower(ParserRuleContext node)
        {
            if (node is not H.SimpleStmtContext s ||
                s.simpleStatement().expression()?.assignmentExpression() is not [var expression])
                return null;
            for (int i = node.Start.TokenIndex; i <= node.Stop.TokenIndex; i++)
            {
                var token = doc.Tokens.Get(i);
                if (token.Type is H.LINE_COMMENT or H.BLOCK_COMMENT ||
                    token.Type == H.IDENT && sensitive.Contains(Name(token))) return null;
            }
            return expression switch
            {
                H.AssignExprContext a => Assign(Read(a.unaryExpression()), Read(a.assignmentExpression())),
                H.AddAssignExprContext a => Accumulate(Read(a.unaryExpression()), Read(a.assignmentExpression())),
                _ => null
            };
        }

        foreach (var scope in doc.Nodes<H.CompoundStatementContext>())
        {
            // Include ppLine entries as barriers, even though they are not statements.
            var nodes = scope.children.OfType<ParserRuleContext>().ToArray();
            var block = new Block(nodes.Select(Lower).ToArray(), excluded, matrices);
            for (int i = 0; i < nodes.Length; i++)
                if (nodes[i] is H.SimpleStmtContext s &&
                    s.simpleStatement().declaration()?.variableDecl() is { } decl &&
                    decl.fullySpecifiedType().typeModifier().Length == 0)
                    foreach (var local in decl.variableDeclaratorList().variableDeclarator())
                        block.LocalDeclarations[Name(local.IDENT().Symbol)] = i;
            transform(block);
            foreach (var (index, text) in block.Changes) replace(nodes[index], text);
        }
    }
}
