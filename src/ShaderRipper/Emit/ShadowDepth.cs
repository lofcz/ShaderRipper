using Antlr4.Runtime;
using System.Globalization;
using static ShaderRipper.Emit.GlslFlow;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

/// <summary>Recover Unity's platform-dependent depth operations from parsed GLSL.
/// Edits address original nodes, so unrelated expressions retain their source.</summary>
internal sealed partial class GlslCoordinates
{
    internal enum Operation { Fog, LinearBias, CubeComparison, GrabScreen }
    internal readonly record struct Rewrite(Operation Kind, Ref Argument);
    private readonly Dictionary<ParserRuleContext, Rewrite> _edits = new();
    public readonly HashSet<G.StatementContext> Claimed = new();
    internal readonly record struct Varying(Ref Slot, string Type, int? Location);
    public readonly HashSet<Varying> Varyings = new();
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

    public void AnalyzeDepth(IReadOnlyList<Block> blocks, bool vertex, Func<string, string> identifier,
                        IReadOnlySet<string> varyingNames, bool cubeSampler)
    {
        if (blocks.Count == 0) return;
        string Name(string name) => identifier(name) ?? name;
        var block = blocks[0];
        var root = (ParserRuleContext)block.Context;
        while (root.Parent is ParserRuleContext parent) root = parent;
        if (root is not G.TranslationUnitContext unit) return;
        var variables = unit.externalItem().Select(item => item.declaration()).OfType<G.VariableDeclContext>()
            .SelectMany(d => d.declaratorList().declarator().Select(v => (Declaration: d, Variable: v)))
            .ToLookup(pair => pair.Variable.IDENT().GetText(), StringComparer.Ordinal);

        var functions = unit.externalItem().Select(item => item.functionDefinition()?.IDENT().GetText())
            .OfType<string>().ToHashSet(StringComparer.Ordinal);

        // Engine values can be supplied by an included buffer. An explicit,
        // unrelated declaration must not inherit the implicit binding.
        bool EngineVector(string name)
        {
            if (!variables.Contains(name)) return true;
            if (variables[name].ToArray() is not [var declared] || declared.Variable.LBRACK().Length != 0) return false;
            var type = declared.Declaration.fullySpecifiedType();
            return type.typeSpecifier().GetText() == "vec4" &&
                type.typeQualifier().Any(q => q.storageQualifier()?.UNIFORM() != null ||
                    q.macroQualifier()?.UNITY_UNIFORM() != null);
        }

        bool Global(ParserRuleContext occurrence, string name) => !GlslBindings.IsLocal(occurrence, name);
        bool CanRender(ParserRuleContext occurrence, string name) => Global(occurrence, name) || Name(name) == name;

        // Link by the authored stage declaration, including type and explicit location.
        // Equal mapped strings alone do not prove that two references are connected.
        Varying? InterfaceSlot(ParserRuleContext node, Ref value)
        {
            if (!Global(node, value.Name) || !varyingNames.Contains(Name(value.Name)) ||
                variables[value.Name].ToArray() is not [var declared] || declared.Variable.LBRACK().Length != 0)
                return null;
            var type = declared.Declaration.fullySpecifiedType();
            if (!type.typeQualifier().Any(q => q.storageQualifier()?.Start.Type == (vertex ? G.OUT : G.IN))) return null;
            string spelling = type.typeSpecifier().GetText();
            string lanes = value.Lanes;
            if (lanes.Length == 1) lanes = Ref.Component(lanes[0]).ToString();
            if (spelling == "float" && lanes == "x") lanes = "";
            int width = spelling switch { "float" => 1, "vec2" => 2, "vec3" => 3, "vec4" => 4, _ => 0 };
            if (width == 1 ? lanes != "" : lanes.Length != 1 || (uint)"xyzw".IndexOf(lanes[0]) >= width) return null;
            return new(new Ref(value.Name, lanes), spelling, GlslSource.Location(type));
        }

        bool SameDepth(ParserRuleContext node, Ref source, Ref expected)
        {
            if (source.Name != expected.Name) return false;
            if (source.Lanes == expected.Lanes) return true;
            if (source.Lanes.Length == 1 && expected.Lanes.Length == 1)
                return Ref.Component(source.Lanes[0]) == Ref.Component(expected.Lanes[0]);
            string lane = source.Lanes + expected.Lanes;
            if (lane.Length != 1 || Ref.Component(lane[0]) != 'x') return false;
            if (GlslBindings.Lookup(node, source.Name) is { } binding)
                return !binding.IsArray && binding.Type.typeSpecifier().GetText() == "float";
            return variables[source.Name].ToArray() is [var declared] && declared.Variable.LBRACK().Length == 0 &&
                declared.Declaration.fullySpecifiedType().typeSpecifier().GetText() == "float";
        }

        bool fogParams = EngineVector("unity_FogParams");
        bool shadowBias = EngineVector("unity_LightShadowBias") &&
            !functions.Contains("max") && !functions.Contains("clamp");
        var writes = block.Statements;
        var position = new Ref("gl_Position", "z");
        int clip = Array.FindIndex(writes, s => s != null && s.Target.Overlaps(position));
        Ref? depth = null;
        if (vertex && clip >= 0 && Global(writes[clip].Node, position.Name) &&
            writes[clip].Node is G.SimpleStmtContext output && output.simpleStatement().declaration() == null &&
            !block.MayWrite(position, 0, clip) &&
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
                if (depth is Ref z && s.Value.Reference is Ref input && SameDepth(s.Node, input, z) &&
                    s.Node is G.SimpleStmtContext statement && statement.simpleStatement().declaration() == null &&
                    InterfaceSlot(s.Node, s.Target) is { } varying &&
                    block.Unchanged(z, i, clip) && !(i < clip && s.Target.Overlaps(z)) &&
                    !block.MayWrite(s.Target, i + 1, writes.Length))
                    Varyings.Add(varying);
                if (shadowBias && s.Target == position && Global(s.Node, position.Name) && Global(s.Node, "unity_LightShadowBias"))
                    Caster(block, i, CanRender);
            }
            if (!fogParams || !Global(s.Node, "unity_FogParams")) continue;
            if (s.Value is Binary { Op: G.PLUS, Left: var product, Right.Reference: Ref("unity_FogParams", "w") })
                Fog(product, "z", i);
            else Fog(s.Value, null, i);
        }
        if (!vertex && cubeSampler && EngineVector("_LightProjectionParams") && !functions.Contains("texture"))
        {
            foreach (var scope in blocks) Cube(scope, CanRender);
        }

        void Fog(Expr value, string linearLane, int index)
        {
            if (value is not Binary { Op: G.STAR, Left: var coord, Right.Reference: Ref("unity_FogParams", var lane) }
                || (linearLane != null ? lane != linearLane : lane is not ("x" or "y"))
                || coord.Reference is not Ref source) return;
            if (!CanRender(coord.Node, source.Name)) return;
            if (vertex ? depth is not { } z || !SameDepth(coord.Node, source, z) || !block.Unchanged(source, index, clip) ||
                         index < clip && writes[index].Target.Overlaps(source)
                       : InterfaceSlot(coord.Node, source) is not { } varying || !Varyings.Contains(varying) ||
                         block.MayWrite(source, 0, index))
                return;
            Replace(writes[index], coord, Operation.Fog, source);
        }
    }

    private static bool Constant(Expr expr, double expected) =>
        expr is Literal l && double.TryParse(l.Token.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
        && n == expected;

    private void Caster(Block block, int i, Func<ParserRuleContext, string, bool> canRender)
    {
        var writes = block.Statements;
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

        if (clamp.Overlaps(z) || delta.Overlaps(z) || pos == "gl_Position" ||
            clamp.Name == "gl_Position" || z.Name == "gl_Position" ||
            !canRender(writes[i].Node, pos) ||
            !ReferenceEquals(GlslBindings.Lookup(writes[start].Node, pos), GlslBindings.Lookup(writes[i].Node, pos)) ||
            block.MayWrite(new Ref("gl_Position"), Math.Max(i, copy) + 1, writes.Length)) return;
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

    private void Cube(Block block, Func<ParserRuleContext, string, bool> canRender)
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
                div != d || mul != d || denom.Reference != d || axis.Reference != d ||
                GlslBindings.IsLocal(writes[i].Node, "_LightProjectionParams") ||
                d.Name == "_LightProjectionParams") continue;

            for (int j = i + 1; j + 1 < writes.Length; ++j)
            {
                if (writes[j] is not { } ctor || ctor.Target.Overlaps(d) ||
                    block.MayWrite(d, j, j + 1, writes[i].Node)) break;
                if (ctor.Value is not Call { Name: "vec4", Args: [Member { Field: "xyz" }, var depth] }
                    || depth.Reference != d || writes[j+1]?.Value is not Call { Name: "texture",
                        Args: [Variable { Name: "hlslcc_zcmp_ShadowMapTexture" }, Variable uv] } sample
                    || ctor.Target != uv.Reference || !canRender(uv.Node, uv.Name) ||
                    GlslBindings.IsLocal(sample.Node, "hlslcc_zcmp_ShadowMapTexture") ||
                    GlslBindings.IsLocal(sample.Node, "_ShadowMapTexture") ||
                    !ReferenceEquals(GlslBindings.Lookup(writes[i].Node, d.Name), GlslBindings.Lookup(depth.Node, d.Name)))
                    continue;
                Replace(writes[j+1], sample, Operation.CubeComparison, new Ref(uv.Name));
                CubeSamples = true;
            }
        }
    }
}
