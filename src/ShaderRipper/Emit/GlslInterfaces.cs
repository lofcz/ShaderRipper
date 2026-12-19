using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

internal sealed partial class GlslTranslator
{
    private sealed record Varying(Variable Field, string Symbol, int? Location, string Interpolation, string Semantic)
    {
        public bool Links(Varying other) => Field.Compatible(other.Field) &&
            (Location.HasValue && other.Location.HasValue ? Location == other.Location : Symbol == other.Symbol);
    }

    private sealed record Target(Variable Field, int Slot);
    private readonly List<Variable> _ins = [];
    private readonly List<Target> _outs = [];
    private readonly List<Varying> _varyings = [];
    private List<Varying> _signature;
    private int _texcoord;

    private bool HasVaryings => _varyings.Count != 0;
    private bool MultipleTargets => !_vertex && (_outs.Count > 1 || _outs.Any(t => t.Field.Shape.Length != 0));
    private string VaryingType => _vertex ? "vs_out" : "vs_in";

    // Keep each stage's source symbol. A location can link differently named
    // declarations. The field name used inside each function stays local to it.
    private void LinkInterfaces(GlslTranslator vertex)
    {
        if (!HasVaryings) return;
        var signature = new List<Varying>(vertex._varyings);
        var used = new HashSet<int>();
        foreach (var input in _varyings)
        {
            int index = vertex._varyings.FindIndex(input.Links);
            if (index < 0 || !used.Add(index)) return;
            var output = vertex._varyings[index];
            signature[index] = input with { Semantic = output.Semantic };
        }
        // Unused outputs still occupy a slot in the packed D3D signature.
        _signature = signature;
    }

    private static string Interpolation(G.FullySpecifiedTypeContext type)
    {
        bool centroid = false, sample = false, noperspective = false;
        foreach (var qualifier in type.typeQualifier())
        {
            switch (qualifier.Start.Type)
            {
                case G.FLAT: return "nointerpolation ";
                case G.CENTROID: centroid = true; break;
                case G.SAMPLE: sample = true; break;
                case G.NOPERSPECTIVE: noperspective = true; break;
            }
        }
        return (noperspective ? "noperspective " : "") + (sample ? "sample " : centroid ? "centroid " : "");
    }

    private static int SlotCount(Variable field)
    {
        int count = field.Type switch { "float4x4" => 4, "float3x3" => 3, "float2x2" => 2, _ => 1 };
        foreach (var bound in field.Shape)
        {
            if (bound.Length is not > 0) throw new NotSupportedException($"Unknown interface extent on {field.Name}.");
            count = checked(count * bound.Length.Value);
        }
        return count;
    }

    private string VaryingSemantic(Variable field)
    {
        var (stem, idx) = SemanticParts(field.Name, varying: true);
        switch (stem)
        {
            case "COLOR": return "COLOR" + (idx.Length > 0 ? idx : "0");
            case "NORMAL": return "NORMAL";
            case "TANGENT": return "TANGENT";
        }
        int start = _texcoord;
        _texcoord += SlotCount(field);
        return "TEXCOORD" + start;
    }

    private static string InitialValue(Variable field) => field.Shape.Length == 0 ? "0.0" :
        $"({field.Type}{field.Dimensions})0";

    private void EmitInterfaces()
    {
        if (_vertex && _ins.Count != 0)
        {
            _prelude.Append("struct appdata\n{\n");
            int slot = 0;
            foreach (var field in _ins)
            {
                _prelude.Append($"    {field.Declaration} : {InputSemantic(field.Name, slot)};\n");
                slot += SlotCount(field);
            }
            _prelude.Append("};\n\n");
        }
        if (HasVaryings)
        {
            _prelude.Append("struct ").Append(VaryingType).Append("\n{\n    float4 pos : SV_POSITION;\n");
            foreach (var varying in _signature ?? _varyings)
                _prelude.Append($"    {varying.Interpolation}{varying.Field.Declaration} : {varying.Semantic};\n");
            _prelude.Append("};\n\n");
        }
        if (!MultipleTargets) return;
        _prelude.Append("struct _frag_out\n{\n");
        foreach (var (field, slot) in _outs)
            _prelude.Append($"    {field.Declaration} : SV_Target{slot};\n");
        _prelude.Append("};\n\n");
    }
}
