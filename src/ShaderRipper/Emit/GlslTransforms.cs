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
        var sensitive = new HashSet<string>();
        var scratch = new Dictionary<string, int>();
        var names = new Dictionary<string, string>();
        bool collision = false;
        string Map(string id)
        {
            string emitted = map(id);
            if (!names.TryAdd(emitted, id) && names[emitted] != id) collision = true;
            return emitted;
        }

        static bool Strict(G.FullySpecifiedTypeContext type) =>
            type.typeQualifier().Any(q => q.Start.Type is G.PRECISE or G.VOLATILE or G.SHARED or G.COHERENT);

        void Observe(G.DeclarationContext declaration, int? localAt)
        {
            if (declaration is not G.VariableDeclContext d) return;
            foreach (var v in d.declaratorList().declarator())
            {
                string id = v.IDENT().GetText();
                if (Strict(d.fullySpecifiedType())) sensitive.Add(id);
                else if (localAt is int index &&
                         d.fullySpecifiedType().typeQualifier().All(q => q.precisionQualifier() != null))
                    scratch.TryAdd(Map(id), index);
            }
        }

        for (var scope = (Antlr4.Runtime.ParserRuleContext)block.Context; scope != null;
             scope = scope.Parent as Antlr4.Runtime.ParserRuleContext)
        {
            if (scope is G.CompoundStatementContext body)
            {
                var statements = body.statement();
                for (int i = 0; i < statements.Length; i++)
                    if (statements[i] is G.SimpleStmtContext s)
                        Observe(s.simpleStatement().declaration(), body == block.Context ? i : null);
            }
            if (scope is G.FunctionDefinitionContext f)
            {
                foreach (var p in f.parameterList()?.parameterDeclaration() ?? [])
                    if (Strict(p.fullySpecifiedType())) sensitive.Add(p.IDENT()?.GetText());
                // Unqualified globals in main are per-invocation scratch, never shader outputs.
                bool main = f.compoundStatement() == block.Context && f.IDENT().GetText() == "main";
                if (f.Parent?.Parent is G.TranslationUnitContext unit)
                    foreach (var item in unit.externalItem()) Observe(item.declaration(), main ? -1 : null);
                break;
            }
        }

        Expr Read(F.Expr e) => e switch
        {
            F.Variable v when !sensitive.Contains(v.Name) => new Ref(Map(v.Name)),
            F.Member m => Member(Read(m.Receiver), m.Field),
            F.Index i => Index(Read(i.Receiver), Read(i.Subscript)),
            F.Literal l when l.Token.Type is G.INTCONSTANT or G.FLOATCONSTANT => new Number(l.Token.Text),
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

        var nodes = block.Context.statement();
        Write Convert(G.StatementContext node, int index)
        {
            if (node is not G.SimpleStmtContext s || blocked?.Contains(s) == true ||
                s.simpleStatement().expression() is not { } expression) return null;
            if (expression.assignmentExpression() is [G.AddAssignExprContext add])
                return Accumulate(Read(F.Read(add.unaryExpression())), Read(F.Read(add.assignmentExpression())));
            if (block.Statements[index] is not { } a || sensitive.Contains(a.Target.Name)) return null;
            return Assign(new Ref(Map(a.Target.Name), a.Target.Lanes), Read(a.Value));
        }

        var ir = new Block(nodes.Select(Convert).ToArray(), arrayNames, matrixNames);
        if (collision) return new Result([], false, false);
        foreach (var local in scratch) ir.LocalDeclarations.Add(local.Key, local.Value);
        MatrixChain.Apply(ir, true);
        TransformTexChain.Apply(ir);
        return new Result(ir.Changes.ToDictionary(kv => nodes[kv.Key], kv => kv.Value),
                          ir.UsedClipPos, ir.UsedTransformTex);
    }
}
