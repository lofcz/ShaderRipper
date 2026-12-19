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
        var vectors = new Dictionary<string, int>();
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

        foreach (var binding in GlslBindings.Locals(block.Context))
            scratch.TryAdd(Map(binding.Name), binding.StatementIndex);

        var ancestor = block.Context.Parent;
        while (ancestor != null && ancestor is not G.FunctionDefinitionContext) ancestor = ancestor.Parent;
        if (ancestor is G.FunctionDefinitionContext f && f.Parent?.Parent is G.TranslationUnitContext unit)
        {
            bool main = f.compoundStatement() == block.Context && f.IDENT().GetText() == "main";
            foreach (var item in unit.externalItem())
            {
                if (item.declaration() is not G.VariableDeclContext d) continue;
                foreach (var v in d.declaratorList().declarator())
                {
                    string id = v.IDENT().GetText();
                    if (d.fullySpecifiedType().typeSpecifier().Start.Type is G.VEC3 or G.VEC4 &&
                        v.LBRACK().Length == 0 && d.fullySpecifiedType().typeSpecifier().LBRACK() == null)
                        vectors[id] = d.fullySpecifiedType().typeSpecifier().Start.Type;
                    if (Strict(d.fullySpecifiedType())) sensitive.Add(id);
                    // Unqualified globals in main are per-invocation scratch, never shader outputs.
                    else if (main && d.fullySpecifiedType().typeQualifier().All(q => q.precisionQualifier() != null))
                        scratch.TryAdd(Map(id), -1);
                }
            }
        }

        bool Sensitive(Antlr4.Runtime.ParserRuleContext node, string id) =>
            GlslBindings.Lookup(node, id) is { } binding ? Strict(binding.Type) : sensitive.Contains(id);

        bool LocalArrayOrVector(F.Index i) => i.Receiver is F.Variable v &&
            GlslBindings.Lookup(v.Node, v.Name) is { IsMatrix: false };

        Expr Read(F.Expr e) => e switch
        {
            F.Variable v when !Sensitive(v.Node, v.Name) => new Ref(Map(v.Name)),
            F.Member m => Member(Read(m.Receiver), m.Field),
            F.Index i when !LocalArrayOrVector(i) => Index(Read(i.Receiver), Read(i.Subscript)),
            F.Literal l when l.Token.Type is G.INTCONSTANT or G.FLOATCONSTANT => new Number(l.Token.Text),
            F.Unary { Op: G.DASH, Operand: F.Literal l } => new Number("-" + l.Token.Text),
            F.Unary { Op: G.DASH } u when Read(u.Operand) is Ref r => new Negate(r),
            F.Call c => Call(c.Name, c.Args.Select(Read).ToArray()),
            F.Binary b when Read(b.Left) is Expr l && Read(b.Right) is Expr r => b.Op switch
            {
                G.PLUS => new Sum(l, r),
                G.DASH when r is Ref => new Sum(l, new Negate(r)),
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
            if (block.Statements[index] is not { } a || Sensitive(node, a.Target.Name)) return null;
            return Assign(new Ref(Map(a.Target.Name), a.Target.Lanes), Read(a.Value));
        }

        var ir = new Block(nodes.Select(Convert).ToArray(), arrayNames, matrixNames);
        if (collision) return new Result([], false, false);
        foreach (var local in scratch) ir.LocalDeclarations.Add(local.Key, local.Value);
        MatrixChain.Apply(ir, true);
        TransformTexChain.Apply(ir);
        bool Vector(int index, Ref value)
        {
            string id = names[value.Name];
            var binding = GlslBindings.Lookup(nodes[index], id);
            int kind = binding == null ? vectors.GetValueOrDefault(id) :
                binding.IsArray ? 0 : binding.Type.typeSpecifier().Start.Type;
            return kind == G.VEC4 || kind == G.VEC3 && !value.Lanes.Contains('w');
        }
        if (!names.ContainsKey("cross")) GlslCross.Apply(ir, Vector);
        return new Result(ir.Changes.ToDictionary(kv => nodes[kv.Key], kv => kv.Value),
                          ir.UsedClipPos, ir.UsedTransformTex);
    }
}
