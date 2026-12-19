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
        public bool Overlaps(Ref other) => Name == other.Name &&
            (Lanes.Length == 0 || other.Lanes.Length == 0 || Lanes.Any(other.Lanes.Contains));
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
        public Assignment[] Statements { get; } = context.statement().Select(Assign).ToArray();

        public bool Unchanged(Ref value, int a, int b)
        {
            for (int i = Math.Min(a, b) + 1; i < Math.Max(a, b); ++i)
                if (Statements[i] is not { } write || write.Target.Overlaps(value)) return false;
            return true;
        }
    }
}
