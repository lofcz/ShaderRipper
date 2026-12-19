using static ShaderRipper.Emit.GlslFlow;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

internal sealed partial class GlslTranslator
{
    private void LinkCaptures(GlslTranslator vertex, IReadOnlySet<string> captures)
    {
        if (_signature == null || Flow is not [var pixel] || vertex.Flow is not [var position]) return;
        var textures = _uniforms.Where(t => t.Type == "sampler2D" && t.Shape.Length == 0 &&
            t.Symbol == t.Name && captures.Contains(t.Name) && !_props.Contains(t.Name))
            .Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (textures.Count == 0 || _helpers.Any(f => f.IDENT().GetText() is "texture" or "texture2D")) return;
        var scratch = _locals.Where(t => t.Shape.Length == 0 && t.Type is "float" or "float2" or "float3" or "float4")
            .Select(t => t.Symbol).ToHashSet(StringComparer.Ordinal);
        foreach (int i in _linkedSlots)
        {
            var input = _signature[i];
            if (input.Field is not { Type: "float4", Shape.Length: 0 }) continue;
            vertex._coordinates.AnalyzeGrab(position, vertex._varyings[i].Symbol, pixel, input.Symbol, textures, scratch);
        }
    }
}

internal sealed partial class GlslCoordinates
{
    // Unity's GL origin is at the bottom. Re-emitting its expanded projection
    // directly in HLSL inverts the image on APIs with a top-left origin.
    public void AnalyzeGrab(Block vertex, string output, Block pixel, string input, IReadOnlySet<string> textures,
                            IReadOnlySet<string> scratch)
    {
        var writes = vertex.Statements;
        var position = new Ref("gl_Position");
        int clip = Array.FindIndex(writes, s => s != null && s.Target == position);
        if (clip < 0 || writes[clip].Value.Reference is not Ref(var source, "" or "xyzw") ||
            GlslBindings.IsLocal(writes[clip].Node, position.Name) ||
            vertex.MayWrite(position, clip + 1, writes.Length)) return;
        int tail = Array.FindIndex(writes, clip + 1, s => s?.Target == new Ref(output, "zw"));
        if (tail < 0 || writes[tail].Value.Reference != new Ref(source, "zw") ||
            GlslBindings.IsLocal(writes[tail].Node, output) ||
            !vertex.Unchanged(new Ref(source, "zw"), clip, tail) ||
            vertex.MayWrite(new Ref(output, "zw"), tail + 1, writes.Length)) return;

        int sum = Array.FindIndex(writes, clip + 1, s => s is { Target.Lanes: "xy", Value: Binary { Op: G.PLUS } add }
            && (Pair(add, source, "xy", "ww") || Pair(add, source, "ww", "xy")));
        if (sum < 0 || !vertex.Unchanged(new Ref(source), clip, sum)) return;
        int half = Array.FindIndex(writes, sum + 1, s => s?.Target == new Ref(output, "xy"));
        if (half < 0 || writes[half].Value is not Binary { Op: G.STAR } scale ||
            !(Scale(scale.Left, scale.Right) || Scale(scale.Right, scale.Left)) ||
            GlslBindings.IsLocal(writes[half].Node, output) ||
            !vertex.Unchanged(writes[sum].Target, sum, half) || !vertex.Unchanged(position, clip, half) ||
            GlslBindings.IsLocal(writes[half].Node, "o0") ||
            GlslBindings.IsLocal(writes[half].Node, "ComputeGrabScreenPos")) return;

        // A later consumer of the output might be computing an unrelated UV.
        // Account for reads through indexing and additional swizzles as well.
        for (int i = half + 1; i < writes.Length; ++i)
            if (UsesOutput(vertex.Context.statement(i))) return;

        if (SamplesCapture(pixel, input, textures, scratch))
            Replace(writes[half], scale, Operation.GrabScreen, position);

        bool UsesOutput(Antlr4.Runtime.ParserRuleContext node)
        {
            if (node is G.IdentifierContext id && id.IDENT().GetText() == output) return true;
            for (int i = 0; i < node.ChildCount; ++i)
                if (node.GetChild(i) is Antlr4.Runtime.ParserRuleContext child && UsesOutput(child)) return true;
            return false;
        }

        static bool Pair(Binary add, string name, string a, string b) =>
            add.Left.Reference == new Ref(name, a) && add.Right.Reference == new Ref(name, b);

        bool Scale(Expr value, Expr factor) => value.Reference == writes[sum].Target && (factor switch
        {
            Call { Name: "vec2", Args: [var x, var y] } => Constant(x, .5) && Constant(y, .5),
            Call { Name: "vec2", Args: [var x] } => Constant(x, .5),
            _ => Constant(factor, .5)
        });
    }

    private enum Lane { None, X, Y, W, ProjectedX, ProjectedY, Invalid }

    // Follow screen axes through vector copies, packed taps and texel offsets.
    // The Y lane may only escape via an actual sample of the captured image.
    private static bool SamplesCapture(Block pixel, string input, IReadOnlySet<string> textures,
                                       IReadOnlySet<string> scratch)
    {
        var values = new Dictionary<(string, GlslBindings.Binding, char), Lane>
        {
            [(input, null, 'x')] = Lane.X, [(input, null, 'y')] = Lane.Y, [(input, null, 'w')] = Lane.W
        };
        bool sampled = false;
        var locals = GlslBindings.Locals(pixel.Context).ToDictionary(b => b.Name, StringComparer.Ordinal);
        if (locals.ContainsKey(input) || locals.Keys.Any(textures.Contains)) return false;
        for (int i = 0; i < pixel.Statements.Length; i++)
        {
            var write = pixel.Statements[i];
            if (write == null)
            {
                if (pixel.Context.statement(i) is G.ReturnStmtContext { ChildCount: 2 } && i == pixel.Statements.Length - 1)
                    break;
                if (pixel.Context.statement(i) is G.SimpleStmtContext s &&
                    s.simpleStatement().declaration() is G.VariableDeclContext d &&
                    d.declaratorList().declarator().All(v => v.initializer() == null)) continue;
                return false;
            }
            if (write.Target.Name == input || textures.Contains(write.Target.Name)) return false;
            var binding = locals.TryGetValue(write.Target.Name, out var local) && local.StatementIndex == i
                ? local : GlslBindings.Lookup(write.Node, write.Target.Name);
            bool temporary = binding == null ? scratch.Contains(write.Target.Name) :
                !binding.IsArray && binding.Type.typeSpecifier().Start.Text is "float" or "vec2" or "vec3" or "vec4";
            string mask = write.Target.Lanes.Length == 0 ? "xyzw" : write.Target.Lanes;
            if (mask.Length > 4) return false;
            var result = new Lane[mask.Length];
            for (int lane = 0; lane < mask.Length; lane++)
            {
                Lane value = ReadLane(write.Value, lane);
                if (value == Lane.Invalid || (value is Lane.Y or Lane.ProjectedY && !temporary))
                    return false;
                result[lane] = value;
            }
            for (int lane = 0; lane < mask.Length; lane++)
                values[(write.Target.Name, binding, Ref.Component(mask[lane]))] = result[lane];
        }
        return sampled;

        Lane ReadLane(Expr expression, int lane)
        {
            if (expression.Reference is Ref reference)
            {
                string mask = reference.Lanes;
                char key = mask.Length == 0 ? "xyzw"[lane] : mask.Length == 1 ? mask[0] :
                    lane < mask.Length ? mask[lane] : '\0';
                var binding = GlslBindings.Lookup(expression.Node, reference.Name);
                return values.GetValueOrDefault((reference.Name, binding, Ref.Component(key)));
            }
            if (expression is Literal) return Lane.None;
            if (expression is Unary unary && ReadLane(unary.Operand, lane) == Lane.None) return Lane.None;
            if (expression is Binary binary)
            {
                Lane x = ReadLane(binary.Left, lane), y = ReadLane(binary.Right, lane);
                if (x == Lane.None && y == Lane.None) return Lane.None;
                if (binary.Op == G.PLUS)
                {
                    if (x == Lane.None && y != Lane.W) return y;
                    if (y == Lane.None && x != Lane.W) return x;
                }
                if (binary.Op == G.SLASH && y == Lane.W)
                    return x switch { Lane.X => Lane.ProjectedX, Lane.Y => Lane.ProjectedY, _ => Lane.Invalid };
                return Lane.Invalid;
            }
            if (expression is Call { Name: "texture" or "texture2D", Args: [Variable sampler, var uv] })
            {
                Lane u = ReadLane(uv, 0), v = ReadLane(uv, 1);
                if (u == Lane.None && v == Lane.None) return Lane.None;
                if (!textures.Contains(sampler.Name) || u != Lane.ProjectedX || v != Lane.ProjectedY) return Lane.Invalid;
                sampled = true;
                return Lane.None;
            }
            if (expression is Call { Syntax: G.ConstructorCallContext } constructor &&
                constructor.Args.All(a => a is Literal or Unary { Operand: Literal })) return Lane.None;
            return Lane.Invalid;
        }
    }
}
