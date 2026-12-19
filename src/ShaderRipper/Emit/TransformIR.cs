namespace ShaderRipper.Emit;

/// <summary>Side-effect free subset shared by both syntax trees. A null statement is
/// a barrier, including writes through an alias and calls with unknown effects.</summary>
internal static class TransformIR
{
    internal abstract record Expr;
    internal sealed record Ref(string Name, string Lanes = "") : Expr
    {
        public string Text => Name + Suffix(Lanes);
        public bool Writable => Lanes.Distinct().Count() == Lanes.Length && Swizzle(Lanes);
        public bool Overlaps(Ref other) => Name == other.Name &&
            (Lanes.Length == 0 || other.Lanes.Length == 0 || Lanes.Any(other.Lanes.Contains));
    }
    internal sealed record Column(string Matrix, int Index, string Lanes = "") : Expr;
    internal sealed record Number(string Text) : Expr;
    internal sealed record Sum(Expr Left, Expr Right) : Expr;
    internal sealed record Negate(Expr Value) : Expr;
    internal sealed record Product(Expr Left, Expr Right) : Expr;
    internal sealed record Dot(Expr Left, Expr Right) : Expr;
    internal sealed record Splat(int Width, Expr Value) : Expr;
    internal sealed record Write(Ref Target, Expr Value);

    internal static string Suffix(string lanes) => lanes.Length == 0 ? "" : "." + lanes;
    internal static bool Swizzle(string lanes) => lanes.Length <= 4 && lanes.All("xyzw".Contains);

    internal static Expr Member(Expr receiver, string field) => !Swizzle(field) ? null : receiver switch
    {
        Ref { Lanes: "" } v => v with { Lanes = field },
        Column { Lanes: "" } c => c with { Lanes = field },
        _ => null
    };

    internal static Expr Index(Expr receiver, Expr index) =>
        receiver is Ref { Lanes: "" } v && index is Number n &&
        int.TryParse(n.Text, out int i) && i is >= 0 and <= 3 ? new Column(v.Name, i) : null;

    internal static Expr Call(string name, Expr[] args) => (name, args) switch
    {
        ("dot", [Expr a, Expr b]) => new Dot(a, b),
        ("float2" or "vec2", [Expr a]) => new Splat(2, a),
        ("float3" or "vec3", [Expr a]) => new Splat(3, a),
        ("float4" or "vec4", [Expr a]) => new Splat(4, a),
        _ => null
    };

    internal static Write Assign(Expr target, Expr value) =>
        target is Ref { Writable: true } v && value != null ? new Write(v, value) : null;

    internal static Write Accumulate(Expr target, Expr value) =>
        value == null ? null : Assign(target, new Sum(target, value));

    internal sealed class Block(Write[] statements, IEnumerable<string> arrays, IEnumerable<string> matrices)
    {
        private readonly HashSet<string> _arrays = new(arrays, StringComparer.Ordinal);
        private readonly HashSet<string> _matrices = new(matrices ?? [], StringComparer.Ordinal);
        public Write[] Statements { get; } = statements;
        public Dictionary<string, int> LocalDeclarations { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, string> Changes { get; } = new();
        public bool UsedClipPos;
        public bool UsedTransformTex;

        public bool IsMatrix(string name) => !_arrays.Contains(name) &&
            (_matrices.Contains(name) || UnityIncludes.IsMatrixMember(name) ||
             name is "unity_ObjectToWorld" or "unity_WorldToObject" or "unity_MatrixVP");

        public void Replace(int start, int end, string expression)
        {
            for (int i = start; i < end; i++) Changes[i] = "";
            Changes[end] = Statements[end].Target.Text + " = " + expression + ";";
        }
    }
}
