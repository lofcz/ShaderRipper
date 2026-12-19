using static ShaderRipper.Emit.TransformIR;

namespace ShaderRipper.Emit;

/// <summary>Recover the determinant from two adjacent writes. The negative
/// product is A.zxy * B.yzx and the positive one A.yzx * B.zxy.
/// Infer A and B from the lanes instead of assuming register order.</summary>
internal static class GlslCross
{
    static string Left(string lanes) => lanes[1..] + lanes[0];
    static string Right(string lanes) => lanes[^1] + lanes[..^1];

    internal static void Apply(Block block, Func<int, Ref, bool> isVector)
    {
        for (int i = 0; i + 1 < block.Statements.Length; ++i)
        {
            if (block.Changes.ContainsKey(i) || block.Changes.ContainsKey(i + 1) ||
                block.Statements[i] is not { Target: var dst, Value: Product(Ref a, Ref b) } ||
                block.Statements[i + 1] is not { Target: var next, Value: Sum(Product(Ref c, Ref d), Negate(Ref neg)) } ||
                next != dst || neg != dst || dst.Lanes.Length != 3 ||
                !block.LocalDeclarations.TryGetValue(dst.Name, out int declaration) || declaration >= i ||
                a.Name == b.Name || dst.Name == a.Name || dst.Name == b.Name ||
                !Permutation(a.Lanes) || !Permutation(b.Lanes) ||
                !isVector(i, dst) || !isVector(i, a) || !isVector(i, b)) continue;

            if (c.Name == b.Name) (c, d) = (d, c);
            if (c.Name != a.Name || d.Name != b.Name) continue;
            if (c.Lanes == Left(a.Lanes)) (a, b, c, d) = (b, a, d, c);
            if (c.Lanes != Right(a.Lanes) || d.Lanes != Left(b.Lanes)) continue;
            block.Replace(i, i + 1, $"cross({a.Name}.{Left(a.Lanes)}, {b.Name}.{Right(b.Lanes)})");
        }
    }

    static bool Permutation(string lanes) =>
        lanes.Length == 3 && Swizzle(lanes) && lanes.Distinct().Count() == 3;
}
