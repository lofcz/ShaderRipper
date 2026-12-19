using G = ShaderRipper.GlslParser;
using F = ShaderRipper.Emit.GlslFlow;
using static ShaderRipper.Emit.TransformIR;

namespace ShaderRipper.Emit;

/// <summary>Plan before emitting, keyed by statement identity. Empty replacements
/// suppress statements consumed by a later write in the same basic block.</summary>
internal static class GlslTransforms
{
    internal sealed record Result(Dictionary<G.StatementContext, string> Replacements,
                                  bool UsedClipPos, bool UsedTransformTex);

    public static Result Plan(F.Block block, Func<string, string> map, IEnumerable<string> arrayNames,
                              ISet<G.StatementContext> blocked, IEnumerable<string> matrixNames = null)
    {
        Expr Read(F.Expr e) => e switch
        {
            F.Variable v => new Ref(map(v.Name)),
            F.Member m => Member(Read(m.Receiver), m.Field),
            F.Index i => Index(Read(i.Receiver), Read(i.Subscript)),
            F.Literal l => new Number(l.Token.Text),
            F.Unary { Op: G.DASH, Operand: F.Literal l } => new Number("-" + l.Token.Text),
            F.Call c => Call(c.Name, c.Args.Select(Read).ToArray()),
            F.Binary b when Read(b.Left) is Expr l && Read(b.Right) is Expr r => b.Op switch
            {
                G.PLUS => new Sum(l, r),
                G.STAR => new Product(l, r),
                _ => null
            },
            _ => null
        };

        Write Convert(F.Assignment a)
        {
            if (a?.Node is not G.SimpleStmtContext s || blocked?.Contains(s) == true ||
                s.simpleStatement().expression() == null) return null;
            return Assign(new Ref(map(a.Target.Name), a.Target.Lanes), Read(a.Value));
        }

        var ir = new Block(block.Statements.Select(Convert).ToArray(), arrayNames, matrixNames);
        MatrixChain.Apply(ir, true);
        TransformTexChain.Apply(ir);
        return new Result(ir.Changes.ToDictionary(kv => block.Statements[kv.Key].Node, kv => kv.Value),
                          ir.UsedClipPos, ir.UsedTransformTex);
    }
}
