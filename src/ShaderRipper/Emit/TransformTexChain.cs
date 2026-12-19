using static ShaderRipper.Emit.TransformIR;

namespace ShaderRipper.Emit;

internal static class TransformTexChain
{
    internal static void Apply(Block block)
    {
        for (int i = 0; i < block.Statements.Length; i++)
        {
            if (block.Changes.ContainsKey(i) || block.Statements[i] is not
                { Target.Lanes.Length: 0 or 2, Value: Sum(Product(Ref uv, Ref scale), Ref offset) })
                continue;
            const string suffix = "_ST";
            if (uv.Lanes is not ("" or "xy") || scale.Lanes != "xy" || offset.Lanes != "zw" ||
                scale.Name != offset.Name || scale.Name.Length <= suffix.Length ||
                !scale.Name.EndsWith(suffix, StringComparison.Ordinal)) continue;

            block.Replace(i, i, $"TRANSFORM_TEX({uv.Name}, {scale.Name[..^suffix.Length]})");
            block.UsedTransformTex = true;
        }
    }

    public static List<string> Fold(List<string> lines)
    {
        string source = string.Join('\n', lines);
        var result = HlslStatements.Rewrite(source, Apply);
        return result == source ? null : result.Split('\n').ToList();
    }
}
