using static ShaderRipper.Emit.TransformIR;

namespace ShaderRipper.Emit;

/// <summary>Reconstruct matrix products from typed column reads and consecutive
/// accumulator writes. Never move a read past a write to its source.</summary>
internal static class MatrixChain
{
    public static List<string> Fold(List<string> lines, bool macros = true) => Fold(lines, macros, out _);

    public static List<string> Fold(List<string> lines, bool macros, out bool usedClipPos)
    {
        bool clip = false;
        string result = HlslStatements.Rewrite(string.Join('\n', lines), block =>
        {
            Apply(block, macros);
            clip |= block.UsedClipPos;
        });
        usedClipPos = clip;
        return result.Split('\n').ToList();
    }

    public static string FoldText(string text, bool macros) =>
        HlslStatements.Rewrite(text, block => Apply(block, macros));

    internal static void Apply(Block block, bool macros)
    {
        for (int i = 0; i < block.Statements.Length; i++)
        {
            if (TryDots(block, i))
            {
                i += 2;
                continue;
            }
            if (TryComposition(block, i, out int end))
            {
                i = end;
                continue;
            }

            var first = ReadProduct(block, i);
            if (first == null) continue;
            if (macros && first is { Matrix: "unity_ObjectToWorld", Homogeneous: true, Lanes: "", Vector: not null } &&
                first.Target.Lanes.Length == 0 &&
                ReadProduct(block, first.End + 1) is { Matrix: "unity_MatrixVP", Lanes: "", Homogeneous: false } second &&
                second.Vector == first.Target.Name && second.Target.Lanes.Length == 0 &&
                CanElide(block, i, second.End))
            {
                block.Replace(i, second.End, $"UnityObjectToClipPos({first.Vector}.xyz)");
                block.UsedClipPos = true;
                i = second.End;
            }
            else
            {
                block.Replace(i, first.End, first.Render());
                i = first.End;
            }
        }
    }

    private static bool TryDots(Block block, int start)
    {
        if (start + 2 >= block.Statements.Length) return false;
        string dst = null, matrix = null;
        Ref vector = null;
        var lanes = new char[3];
        for (int i = start; i < start + 3; i++)
        {
            if (block.Statements[i] is not { Target: Ref { Lanes.Length: 1 } target, Value: Dot dot }) return false;
            var (v, column) = dot switch
            {
                (Ref a, Column b) => (a, b),
                (Column b, Ref a) => (a, b),
                _ => (null, null)
            };
            if (v == null || v.Lanes.Length is not (0 or 3) || column.Lanes != "xyz" || column.Index >= 3 ||
                target.Name == v.Name || target.Name == column.Matrix || !block.IsMatrix(column.Matrix))
                return false;
            dst ??= target.Name;
            matrix ??= column.Matrix;
            vector ??= v;
            if (target.Name != dst || matrix != column.Matrix || vector != v ||
                lanes[column.Index] != 0 || lanes.Contains(target.Lanes[0])) return false;
            lanes[column.Index] = target.Lanes[0];
        }
        // This is a linear transform. Any normalization belongs to subsequent code.
        block.Changes[start] = block.Changes[start + 1] = "";
        block.Changes[start + 2] = $"{dst}.{new string(lanes)} = mul({vector.Text}, (float3x3){matrix});";
        return true;
    }

    private sealed record Chain(string Matrix, string Lanes, Expr[] Weights, Ref Target, int End)
    {
        public bool Homogeneous => Weights[3] is Number { Text: "1.0" };
        public string Vector => Weights[0] is Ref v &&
            Weights[0] == new Ref(v.Name, "x") && Weights[1] == new Ref(v.Name, "y") &&
            Weights[2] == new Ref(v.Name, "z") &&
            (Homogeneous || Weights[3] == new Ref(v.Name, "w")) ? v.Name : null;

        public string Argument()
        {
            return Vector == null
                ? "float4(" + string.Join(", ", Weights.Select(w => w switch
                    { Ref v => v.Text, Number n => n.Text, _ => "0.0" })) + ")"
                : Homogeneous ? $"float4({Vector}.xyz, 1.0)" : Vector;
        }

        public string Render() => $"mul({Matrix}, {Argument()}){Suffix(Lanes)}";
    }

    // Each group evaluates one column of A * B, then scales that result by a
    // component of v. The accumulation reconstructs A * (B * v).
    private static bool TryComposition(Block block, int start, out int end)
    {
        end = start;
        var writes = block.Statements;
        if (writes[start]?.Value is not Product(Column, Column)) return false;
        string outer = null, inner = null, lanes = null;
        Ref sum = null;
        var weights = new Expr[4];
        for (int group = 0; group < 4; group++)
        {
            int at = group == 0 ? start : end + 1;
            if (ReadProduct(block, at, matrixWeights: true) is not Chain chain ||
                chain.Weights[0] is not Column source || !block.IsMatrix(source.Matrix) ||
                weights[source.Index] != null) return false;
            outer ??= chain.Matrix;
            inner ??= source.Matrix;
            lanes ??= chain.Lanes;
            if (chain.Matrix != outer || source.Matrix != inner || chain.Lanes != lanes) return false;
            for (int k = 0; k < 4; k++)
                if (chain.Weights[k] != new Column(inner, source.Index, "xyzw"[k].ToString())) return false;

            end = chain.End + 1;
            if (end >= writes.Length || writes[end] is not Write combine) return false;
            sum ??= combine.Target;
            if (sum != combine.Target || group != 0 && chain.Target.Overlaps(sum)) return false;
            var terms = Terms(combine.Value).ToList();
            if (group != 0 && !terms.Remove(sum) || terms.Count != 1) return false;
            Expr factor = terms[0] switch
            {
                Product(var a, var b) when a == chain.Target => b,
                Product(var a, var b) when b == chain.Target => a,
                Ref r when r == chain.Target => new Number("1.0"),
                _ => null
            };
            int width = lanes.Length == 0 ? 4 : lanes.Length;
            var weight = Weight(factor, width);
            if (weight == null || sum.Lanes.Length != 0 && sum.Lanes.Length != width) return false;
            weights[source.Index] = weight;
        }

        var arg = new Chain(inner, "", weights, sum, end);
        if (arg.Vector == null || !CanElide(block, start, end)) return false;
        for (int i = start; i < end; i++)
        {
            string name = writes[i].Target.Name;
            if (name == outer || name == inner || name == arg.Vector) return false;
        }
        block.Replace(start, end, $"mul({outer}, {arg.Render()}){Suffix(lanes)}");
        return true;
    }

    private static IEnumerable<Expr> Terms(Expr value)
    {
        if (value is Sum sum)
        {
            foreach (var term in Terms(sum.Left)) yield return term;
            foreach (var term in Terms(sum.Right)) yield return term;
        }
        else yield return value;
    }

    private static Expr Weight(Expr scalar, int width)
    {
        if (scalar is Splat s)
        {
            if (s.Width != width) return null;
            scalar = s.Value;
        }
        if (scalar is Number n) return n;
        if (scalar is not Ref v || v.Lanes.Length == 0 ||
            v.Lanes.Length != 1 && v.Lanes.Length != width ||
            !v.Lanes.All(c => c == v.Lanes[0])) return null;
        return v with { Lanes = v.Lanes[..1] };
    }

    private static bool Broadcast(Column c) => c.Lanes.Length > 0 && c.Lanes.All(l => l == c.Lanes[0]);

    private static Chain ReadProduct(Block block, int start, bool matrixWeights = false)
    {
        var writes = block.Statements;
        string matrix = null, lanes = null;
        Expr[] weights = new Expr[4];
        int count = 0;
        var prior = new List<Ref>();
        for (int i = start; i < writes.Length && writes[i] is Write write; i++)
        {
            var terms = Terms(write.Value).ToList();
            if (i > start && !terms.Remove(prior[^1])) break;
            if (terms.Count == 0 || terms.Count + count > 4) break;
            foreach (var term in terms)
            {
                var (column, factor) = term switch
                {
                    Product(Column a, Column b) when Broadcast(a) => (b, a),
                    Product(Column c, var x) => (c, x),
                    Product(var x, Column c) => (c, x),
                    Column c => (c, new Number("1.0")),
                    _ => (null, null)
                };
                if (column == null || !block.IsMatrix(column.Matrix)) return null;
                matrix ??= column.Matrix;
                lanes ??= column.Lanes;
                int width = lanes.Length == 0 ? 4 : lanes.Length;
                Expr w = matrixWeights
                    ? factor is Column col && Broadcast(col) && (col.Lanes.Length == width || col.Lanes.Length == 1)
                        ? col with { Lanes = col.Lanes[..1] } : null
                    : Weight(factor, width);
                if (matrix != column.Matrix || lanes != column.Lanes || weights[column.Index] != null ||
                    write.Target.Name == matrix || write.Target.Lanes.Length != 0 && write.Target.Lanes.Length != width ||
                    w == null || w is Ref r && prior.Any(r.Overlaps))
                    return null;
                weights[column.Index] = w;
                count++;
            }
            prior.Add(write.Target);
            if (count == 4 || i + 1 == writes.Length || writes[i + 1]?.Value is not Sum next ||
                !Terms(next).Contains(write.Target)) break;
        }
        if (count < 2) return null;
        int end = start + prior.Count - 1;
        if (!CanElide(block, start, end)) return null;
        return new Chain(matrix, lanes, weights, prior[^1], end);
    }

    private static bool Reads(Expr expr, Ref register) => expr switch
    {
        Ref v => register.Overlaps(v),
        Column c => c.Matrix == register.Name,
        Splat s => Reads(s.Value, register),
        Sum s => Reads(s.Left, register) || Reads(s.Right, register),
        Product p => Reads(p.Left, register) || Reads(p.Right, register),
        Dot d => Reads(d.Left, register) || Reads(d.Right, register),
        Number => false,
        _ => true
    };

    // The replacement writes only the final destination. Each other written
    // lane must be overwritten before any observation or unknown control flow.
    private static bool CanElide(Block block, int start, int end)
    {
        var writes = block.Statements;
        for (int i = start; i < end; i++)
        {
            var v = writes[i].Target;
            string live = v.Lanes.Length == 0 ? "xyzw" : v.Lanes;
            for (int j = end; live.Length != 0 && j < writes.Length; j++)
            {
                if (writes[j] is not Write w || j > end && Reads(w.Value, new Ref(v.Name, live))) return false;
                if (v.Name == w.Target.Name)
                    live = w.Target.Lanes == "" ? "" : string.Concat(live.Except(w.Target.Lanes));
            }
            if (live.Length != 0 && (!block.LocalDeclarations.TryGetValue(v.Name, out int decl) || decl >= start))
                return false;
        }
        return true;
    }
}
