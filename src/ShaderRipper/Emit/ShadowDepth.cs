using Antlr4.Runtime;
using System.Globalization;
using static ShaderRipper.Emit.GlslFlow;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

/// <summary>Recover Unity's platform-dependent depth operations from parsed GLSL.
/// Edits address original nodes, so unrelated expressions retain their source.</summary>
internal sealed class ShadowDepth
{
    internal enum Operation { Fog, LinearBias, CubeComparison }
    internal readonly record struct Rewrite(Operation Kind, Ref Argument);
    private readonly Dictionary<ParserRuleContext, Rewrite> _edits = new();
    public readonly HashSet<G.StatementContext> Claimed = new();
    public readonly HashSet<Ref> Varyings = new();
    public bool CubeSamples { get; private set; }
    public bool Changed => _edits.Count != 0;
    internal bool TryGet(ParserRuleContext node, out Rewrite edit) => _edits.TryGetValue(node, out edit);

    private void Replace(Assignment statement, Expr source, Operation op, Ref argument)
    {
        _edits.Add(source.Node, new Rewrite(op, argument));
        Claimed.Add(statement.Node);
    }

    public const string CubeHelper = """
        float4 _sriCubeCoord(float4 uv)
        {
        #if defined(UNITY_REVERSED_Z)
            uv.w = 1.0 - uv.w;
        #endif
            return uv;
        }

        """;

    public void Analyze(IReadOnlyList<Block> blocks, bool vertex, Func<string, string> identifier,
                        IReadOnlySet<string> varyingNames, bool cubeSampler)
    {
        string Name(string name) => identifier(name) ?? name;
        var block = blocks[0];
        var writes = block.Statements;
        var position = new Ref("gl_Position", "z");
        int clip = Array.FindIndex(writes, s => s != null && s.Target.Overlaps(position));
        Ref? depth = null;
        if (vertex && clip >= 0 && !block.MayWrite(position, 0, clip) &&
            !block.MayWrite(position, clip + 1, writes.Length))
        {
            depth = writes[clip] switch
            {
                { Target.Lanes: "", Value: Variable v } => new Ref(v.Name, "z"),
                { Target.Lanes: "z" } s => s.Value.Reference,
                _ => null
            };
        }

        for (int i = 0; i < writes.Length; ++i)
        {
            if (writes[i] is not { } s) continue;
            if (vertex)
            {
                if (depth is Ref z && s.Value.Reference == z && varyingNames.Contains(Name(s.Target.Name)) &&
                    block.Unchanged(z, i, clip) && !block.MayWrite(s.Target, i + 1, writes.Length))
                    Varyings.Add(s.Target);
                if (s.Target == position) Caster(writes, i);
            }
            if (s.Value is Binary { Op: G.PLUS, Left: var product, Right.Reference: Ref("unity_FogParams", "w") })
                Fog(product, "z", i);
            else Fog(s.Value, null, i);
        }
        if (!vertex && cubeSampler)
        {
            foreach (var scope in blocks) Cube(scope);
        }

        void Fog(Expr value, string linearLane, int index)
        {
            if (value is not Binary { Op: G.STAR, Left: var coord, Right.Reference: Ref("unity_FogParams", var lane) }
                || (linearLane != null ? lane != linearLane : lane is not ("x" or "y"))
                || coord.Reference is not Ref source) return;
            if (vertex ? source != depth || !block.Unchanged(source, index, clip)
                       : !Varyings.Contains(source) || !varyingNames.Contains(Name(source.Name)) ||
                         block.MayWrite(source, 0, index))
                return;
            Replace(writes[index], coord, Operation.Fog, source);
        }
    }

    private static bool Constant(Expr expr, double expected) =>
        expr is Literal l && double.TryParse(l.Token.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
        && n == expected;

    private void Caster(Assignment[] writes, int i)
    {
        if (i < 2 || writes[i].Value is not Binary { Op: G.PLUS,
            Left: Binary { Op: G.STAR, Left.Reference: Ref("unity_LightShadowBias", "y"), Right.Reference: Ref delta },
            Right.Reference: Ref z }) return;
        bool cube = z.Lanes == "z";
        int start = cube ? i - 2 : i - 3;
        int copy = cube ? i + 1 : i - 2;
        if (start < 0 || copy >= writes.Length ||
            writes[copy] is not { Target: Ref("gl_Position", "xyw"), Value.Reference: Ref(var pos, "xyw") } ||
            writes[start] is not { Target: var clamp, Value: Call { Name: "max",
                Args: [Unary { Op: G.DASH, Operand.Reference: Ref(var source, "w") }, var baseZ] } } ||
            pos != source || baseZ.Reference != z ||
            writes[i-1] is not { Target: var dest, Value: Binary { Op: G.PLUS,
                Left: Unary { Op: G.DASH, Operand: var negative }, Right: var positive } } ||
            dest != delta || negative.Reference != z || positive.Reference != clamp) return;

        if (cube)
        {
            if (pos != z.Name || clamp != delta || clamp.Name == pos) return;
        }
        else if (start < 3 || z.Name == pos || clamp.Name == pos || delta != new Ref(pos, "x") ||
            writes[start-3] is not { Target: var a, Value: Binary { Op: G.SLASH,
                Left.Reference: Ref("unity_LightShadowBias", "x"), Right.Reference: Ref(var w, "w") } } ||
            writes[start-2] is not { Target: var b, Value: Call { Name: "clamp", Args: [var bias, var low, var high] } } ||
            writes[start-1] is not { Target: var c, Value: Binary { Op: G.PLUS,
                Left.Reference: Ref(var p, "z"), Right: var offset } } ||
            pos != p || w != pos || a != clamp || b != clamp || bias.Reference != clamp ||
            !Constant(low, 0) || !Constant(high, 1) || c != z || offset.Reference != clamp) return;

        // Replace only the final expression. Other outputs may reuse the temporaries.
        Replace(writes[i], writes[i].Value, Operation.LinearBias, new Ref(pos));
    }

    private void Cube(Block block)
    {
        var writes = block.Statements;
        for (int i = 2; i < writes.Length; ++i)
        {
            if (writes[i] is not { Target: var d, Value: Binary { Op: G.PLUS, Left: var dist,
                    Right: Unary { Op: G.DASH, Operand.Reference: Ref("_LightProjectionParams", "x") } } } ||
                dist.Reference != d ||
                writes[i-1] is not { Target: var div, Value: Binary { Op: G.SLASH,
                    Left.Reference: Ref("_LightProjectionParams", "y"), Right: var denom } } ||
                writes[i-2] is not { Target: var mul, Value: Binary { Op: G.STAR,
                    Left: var axis, Right.Reference: Ref("_LightProjectionParams", "w") } } ||
                div != d || mul != d || denom.Reference != d || axis.Reference != d) continue;

            for (int j = i + 1; j + 1 < writes.Length; ++j)
            {
                if (writes[j] is not { } ctor || ctor.Target.Overlaps(d)) break;
                if (ctor.Value is not Call { Name: "vec4", Args: [Member { Field: "xyz" }, var depth] }
                    || depth.Reference != d || writes[j+1]?.Value is not Call { Name: "texture",
                        Args: [Variable { Name: "hlslcc_zcmp_ShadowMapTexture" }, Variable uv] } sample
                    || ctor.Target != uv.Reference) continue;
                Replace(writes[j+1], sample, Operation.CubeComparison, new Ref(uv.Name));
                CubeSamples = true;
            }
        }
    }
}
