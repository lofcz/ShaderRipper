using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

/// <summary>Typed view of the existing ANTLR tree. Every expression retains
/// its original node, which also serves as its identity during emission.</summary>
internal static class GlslFlow
{
    internal readonly record struct Ref(string Name, string Lanes = "")
    {
        private static char Component(char c) => c switch
        {
            'r' or 's' => 'x', 'g' or 't' => 'y', 'b' or 'p' => 'z', 'a' or 'q' => 'w', _ => c
        };
        public bool Overlaps(Ref other) => Name == other.Name &&
            (Lanes.Length == 0 || other.Lanes.Length == 0 ||
             Lanes.Any(a => other.Lanes.Any(b => Component(a) == Component(b))));
    }

    internal abstract record Expr(ParserRuleContext Node)
    {
        public virtual Ref? Reference => null;
    }

    internal sealed record Variable(G.IdentifierContext Syntax, string Name) : Expr(Syntax)
    {
        public override Ref? Reference => new Ref(Name);
    }

    internal sealed record Member(G.FieldExprContext Syntax, Expr Receiver, string Field) : Expr(Syntax)
    {
        public override Ref? Reference => Receiver is Variable v ? new Ref(v.Name, Field) : null;
    }

    internal sealed record Literal(G.LiteralExprContext Syntax, IToken Token) : Expr(Syntax);
    internal sealed record Unary(G.UnaryOpExprContext Syntax, int Op, Expr Operand) : Expr(Syntax);
    internal sealed record Binary(ParserRuleContext Syntax, int Op, Expr Left, Expr Right) : Expr(Syntax);
    internal sealed record Call(G.FunctionCallContext Syntax, string Name, Expr[] Args) : Expr(Syntax);
    internal sealed record Index(G.IndexExprContext Syntax, Expr Receiver, Expr Subscript) : Expr(Syntax);
    internal sealed record Unknown(ParserRuleContext Syntax) : Expr(Syntax);

    public static Expr Read(ParserRuleContext node)
    {
        // The precedence rules wrap pass-through operands in single-child contexts.
        while (node.ChildCount == 1 && node.GetChild(0) is ParserRuleContext child &&
               node is not G.LiteralExprContext)
            node = child;

        static Expr[] Args(G.FunctionArgumentListContext args) =>
            args?.assignmentExpression().Select(Read).ToArray() ?? Array.Empty<Expr>();

        switch (node)
        {
            case G.ParenExprContext p: return Read(p.expression());
            case G.IdentifierContext v: return new Variable(v, v.IDENT().GetText());
            case G.FieldExprContext m: return new Member(m, Read(m.postfixExpression()), m.fieldSelector().IDENT().GetText());
            case G.LiteralExprContext l: return new Literal(l, l.Start);
            case G.IndexExprContext i: return new Index(i, Read(i.postfixExpression()), Read(i.expression()));
            case G.UnaryOpExprContext u: return new Unary(u, u.Start.Type, Read(u.unaryExpression()));
            case G.NamedCallContext c: return new Call(c, c.IDENT().GetText(), Args(c.functionArgumentList()));
            case G.ConstructorCallContext c: return new Call(c, c.typeSpecifierNonArray().Start.Text, Args(c.functionArgumentList()));
            case G.MultiplicativeExpressionContext or G.AdditiveExpressionContext or G.ShiftExpressionContext
                or G.RelationalExpressionContext or G.EqualityExpressionContext or G.AndExpressionContext
                or G.ExclusiveOrExpressionContext or G.InclusiveOrExpressionContext or G.LogicalAndExpressionContext
                or G.LogicalOrExpressionContext:
                // ANTLR represents a left-associative chain as alternating operands and operators.
                Expr left = Read((ParserRuleContext)node.GetChild(0));
                for (int j = 1; j < node.ChildCount; j += 2)
                    left = new Binary(node, ((ITerminalNode)node.GetChild(j)).Symbol.Type, left,
                                      Read((ParserRuleContext)node.GetChild(j + 1)));
                return left;
            default: return new Unknown(node);
        }
    }

    internal record Assignment(G.StatementContext Node, Ref Target, Expr Value);

    // Blocks share original syntax node identities across analysis passes.
    // Branches are traversed separately and also remain barriers in their parent.
    internal static IEnumerable<Block> Blocks(ParserRuleContext node)
    {
        if (node is G.CompoundStatementContext body) yield return new Block(body);
        for (int i = 0; i < node.ChildCount; i++)
        {
            if (node.GetChild(i) is not ParserRuleContext child ||
                child is G.SimpleStmtContext or G.ExpressionContext or G.ReturnStmtContext) continue;
            foreach (var nested in Blocks(child)) yield return nested;
        }
    }

    private static Assignment Assign(G.StatementContext statement)
    {
        if (statement is not G.SimpleStmtContext s) return null;
        var simple = s.simpleStatement();
        if (simple.expression()?.assignmentExpression() is [G.AssignExprContext a] &&
            Read(a.unaryExpression()).Reference is Ref target)
            return new Assignment(statement, target, Read(a.assignmentExpression()));
        if (simple.declaration() is G.VariableDeclContext v &&
            v.declaratorList().declarator() is [var d] && d.initializer()?.assignmentExpression() is { } value)
            return new Assignment(statement, new Ref(d.IDENT().GetText()), Read(value));
        return null;
    }

    /// <summary>A null entry is a flow barrier, including branches and unknown writes.</summary>
    internal sealed class Block(G.CompoundStatementContext context)
    {
        public G.CompoundStatementContext Context { get; } = context;
        public Assignment[] Statements { get; } = context.statement().Select(Assign).ToArray();

        public bool Unchanged(Ref value, int a, int b)
        {
            for (int i = Math.Min(a, b) + 1; i < Math.Max(a, b); ++i)
                if (Statements[i] is not { } write || write.Target.Overlaps(value)) return false;
            return true;
        }

        // Include conditional and compound writes when proving that a value
        // survives to a stage boundary. An indexed destination may alias any lane.
        public bool MayWrite(Ref value, int start, int end)
        {
            for (int i = start; i < end; i++)
                if (Statements[i] is { } assignment
                        ? assignment.Target.Overlaps(value) || Writes(assignment.Value.Node, value)
                        : Writes(Context.statement(i), value)) return true;
            return false;
        }

        private static bool Writes(ParserRuleContext node, Ref value)
        {
            if (node is G.DeclaratorContext d && d.IDENT().GetText() == value.Name) return true;
            if (node is G.AssignmentExpressionContext and not G.CondExprContext or G.PostfixIncExprContext
                or G.PrefixIncExprContext)
            {
                var target = (ParserRuleContext)node.GetChild(node is G.PrefixIncExprContext ? 1 : 0);
                if (Read(target).Reference is not Ref lhs || lhs.Overlaps(value)) return true;
            }
            for (int i = 0; i < node.ChildCount; i++)
                if (node.GetChild(i) is ParserRuleContext child && Writes(child, value)) return true;
            return false;
        }
    }
}
