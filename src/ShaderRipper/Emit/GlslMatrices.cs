using System.Text;
using G = ShaderRipper.GlslParser;
using F = ShaderRipper.Emit.GlslFlow;

namespace ShaderRipper.Emit;

internal sealed partial class GlslTranslator
{
    // One GLSL column is one HLSL row in constructed values. This makes
    // m[column][row], grouped vector arguments and varying slots agree.
    private readonly record struct MatrixShape(int Columns, int Rows)
    {
        public string Type => $"float{Columns}x{Rows}";

        public static MatrixShape? From(string name) => name switch
        {
            "mat2" or "mat2x2" => new(2, 2), "mat2x3" => new(2, 3), "mat2x4" => new(2, 4),
            "mat3" or "mat3x3" => new(3, 3), "mat3x2" => new(3, 2), "mat3x4" => new(3, 4),
            "mat4" or "mat4x4" => new(4, 4), "mat4x2" => new(4, 2), "mat4x3" => new(4, 3),
            _ => null
        };

        // A scalar supplies only the diagonal. A matrix supplies its common
        // upper-left rectangle, with the remaining cells taken from identity.
        public string Construct(string value, MatrixShape? source)
        {
            if (source == this) return value;
            var elements = new List<string>();
            for (int c = 0; c < Columns; c++)
                for (int r = 0; r < Rows; r++)
                    elements.Add(source is { } s && c < s.Columns && r < s.Rows
                        ? $"{value}[{c}][{r}]"
                        : c != r ? "0.0" : source == null ? value : "1.0");
            return $"{Type}({string.Join(", ", elements)})";
        }
    }

    private MatrixConstructors _matrices;

    private static bool MatrixArgument(G.IndexExprContext access)
    {
        for (var parent = access.Parent; parent != null; parent = parent.Parent)
            if (parent is G.ConstructorCallContext ctor && MatrixShape.From(ctor.Start.Text) != null)
                return true;
        return false;
    }

    // Helpers belong to the linked program, including names used only in the
    // other stage. By-value parameters evaluate calls and subscripts once.
    private sealed class MatrixConstructors(IReadOnlyList<GlslTranslator> stages)
    {
        private readonly Dictionary<MatrixShape, string> _names = [];
        private readonly Dictionary<string, string> _columns = new(StringComparer.Ordinal);
        private readonly HashSet<(MatrixShape Target, string Source)> _signatures = [];
        private HashSet<string> _reserved;
        private readonly StringBuilder _definitions = new();
        public string Definitions => _definitions.ToString();

        private string Reserve(string stem)
        {
            _reserved ??= stages.Where(s => s._main != null).SelectMany(s => s.ReservedNames(s._main))
                .ToHashSet(StringComparer.Ordinal);
            string name = stem;
            for (int i = 1; !_reserved.Add(name); i++) name = $"{stem}_{i}";
            return name;
        }

        public string PackedColumn(string matrix, string index)
        {
            if (!_columns.TryGetValue(matrix, out var name))
            {
                name = Reserve("_sri_column");
                string i = Reserve("_sri_index");
                _definitions.Append($"float4 {name}(int {i}) {{ return transpose({matrix}[{i} / 4])[{i} % 4]; }}\n");
                _columns.Add(matrix, name);
            }
            return $"{name}({index})";
        }

        public string Convert(MatrixShape target, string argument, string sourceType)
        {
            if (!_names.TryGetValue(target, out var name))
            {
                name = Reserve($"_sri_mat{target.Columns}x{target.Rows}");
                _names.Add(target, name);
            }

            void Define(string type, string body)
            {
                if (_signatures.Add((target, type)))
                    _definitions.Append($"{target.Type} {name}({type} v) {{ return {body}; }}\n");
            }

            if (sourceType == null || Scalar(sourceType))
                Define("float", target.Construct("v", null));
            if (MatrixShape.From(sourceType) is { } from)
                Define(from.Type, target.Construct("v", from));
            else if (sourceType == null)
            {
                // A field, subscript or overload can have any valid operand
                // type. Leave that choice to HLSL's overload resolution.
                if (target == new MatrixShape(2, 2)) Define("float4", "float2x2(v)");
                for (int c = 2; c <= 4; c++)
                    for (int r = 2; r <= 4; r++)
                    {
                        var shape = new MatrixShape(c, r);
                        Define(shape.Type, target.Construct("v", shape));
                    }
            }
            return $"{name}({argument})";
        }
    }

    private static bool Scalar(string type) => type is "float" or "int" or "uint" or "bool";

    // Global constants cannot call a synthesized function. Follow the shape
    // through constant operators and selections rather than casting a matrix
    // expression as a scalar. Unknown runtime types use overloads instead.
    private string OperandType(F.Expr operand)
    {
        switch (operand)
        {
            case F.Literal: return "float";
            case F.Variable: return DeclaredType(operand);
            case F.Unary u: return OperandType(u.Operand);
            case F.Call { Syntax: G.ConstructorCallContext } constructor: return constructor.Name;
            case F.Call call:
                var results = _helpers.Where(f => f.IDENT().GetText() == call.Name)
                    .Select(f => f.fullySpecifiedType().typeSpecifier().Start.Text).Distinct().Take(2).ToArray();
                return results.Length == 1 ? results[0] : null;
            case F.Binary b when b.Op is G.PLUS or G.DASH or G.STAR or G.SLASH:
                string left = OperandType(b.Left), right = OperandType(b.Right);
                if (Scalar(left)) return right;
                if (Scalar(right) || left == right) return left;
                return null;
            case F.Member m:
                if (m.Field.Length == 4 && OperandType(m.Receiver) is
                    "vec2" or "vec3" or "vec4" or "ivec2" or "ivec3" or "ivec4"
                    or "uvec2" or "uvec3" or "uvec4" or "bvec2" or "bvec3" or "bvec4")
                    return "vec4";
                return DeclaredType(m);
            case F.Index { Receiver: F.Variable v }:
                if (GlslBindings.Lookup(v.Node, v.Name)?.IsArray ?? _arrays.Contains(Identifier(v.Name) ?? v.Name))
                    return DeclaredType(v);
                return MatrixShape.From(DeclaredType(v)) is { Rows: 4 } ? "vec4" : null;
            case F.Unknown { Syntax: G.ConditionalExpressionContext conditional }:
                return OperandType(F.Read(conditional.assignmentExpression()));
            default: return null;
        }
    }

    private string MatrixConstructor(F.Call call, MatrixShape target, IReadOnlyList<string> args)
    {
        if (call.Args is not [var operand]) return $"{target.Type}({string.Join(", ", args)})";
        string value = args[0];
        string type = OperandType(operand);
        if (target == new MatrixShape(2, 2) && type is "vec4" or "ivec4" or "uvec4" or "bvec4")
            return $"float2x2({value})";

        var source = MatrixShape.From(type);
        if (operand is F.Variable variable && source != null &&
            !GlslBindings.IsLocal(variable.Node, variable.Name) &&
            _matrixColumns.Contains(Identifier(variable.Name) ?? variable.Name))
            value = $"transpose({value})";
        if (source == target) return $"({value})";
        if (operand is F.Literal || IsGlobalConstant(call.Syntax))
            return target.Construct($"({value})", source);
        return _matrices.Convert(target, value, source != null || Scalar(type) ? type : null);
    }

    private static bool IsGlobalConstant(G.FunctionCallContext node)
    {
        for (var parent = node.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is G.FunctionDefinitionContext) return false;
            if (parent is G.VariableDeclContext declaration &&
                declaration.fullySpecifiedType().typeQualifier().Any(q => q.storageQualifier()?.Start.Type == G.CONST))
                return declaration.Parent is G.ExternalItemContext;
        }
        return false;
    }
}
