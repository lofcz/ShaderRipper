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
    private IReadOnlySet<int> _linkedSlots;
    private int _texcoord;

    private bool HasVaryings => _varyings.Count != 0;
    private bool MultipleTargets => !_vertex && (_outs.Count > 1 || _outs.Any(t => t.Field.Shape.Length != 0));
    private string VaryingType => _vertex ? "vs_out" : "vs_in";
    private string PositionField { get; set; } = "pos";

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
        // A linked input may reuse the source name of an unused output at
        // another location. Rename only that padding field in the input struct.
        var names = _varyings.Select(v => v.Field.Name).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < signature.Count; ++i)
        {
            var unused = signature[i];
            if (used.Contains(i) || names.Add(unused.Field.Name)) continue;
            string alias = "_sri_unused" + i;
            while (!names.Add(alias)) alias += "_";
            signature[i] = unused with { Field = unused.Field with { Name = alias } };
        }
        _signature = signature;
        _linkedSlots = used;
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
        int count = field.Type switch
        {
            "float4x4" or "float4x3" or "float4x2" => 4,
            "float3x4" or "float3x3" or "float3x2" => 3,
            "float2x4" or "float2x3" or "float2x2" => 2,
            _ => 1
        };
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

    private static string InitialValue(Variable field)
    {
        if (field.Shape.Length == 0) return "0.0";
        // HLSL array casts from scalar zero are not portable. Emit one typed
        // zero per element, nesting the braces in declarator order.
        if (SlotCount(field) > 32)
            throw new NotSupportedException($"Interface array exceeds the D3D register limit: {field.Name}.");
        string value = $"({field.Type})0";
        foreach (var bound in field.Shape.Reverse())
            value = "{ " + string.Join(", ", Enumerable.Repeat(value, bound.Length.Value)) + " }";
        return value;
    }

    private static int Reserve(bool[] occupied, Variable field, int? required, int preferred = 0)
    {
        int width = SlotCount(field), last = occupied.Length - width;
        bool Free(int start) => start >= 0 && start <= last && !occupied.AsSpan(start, width).Contains(true);
        int slot = required ?? preferred;
        if (required == null && !Free(slot))
            slot = Enumerable.Range(0, occupied.Length).FirstOrDefault(Free, -1);
        if (!Free(slot))
            throw new NotSupportedException($"Overlapping or out-of-range interface slots for {field.Name}.");
        occupied.AsSpan(slot, width).Fill(true);
        return slot;
    }

    private void EmitAttributes()
    {
        // The HLSLcc semantic in a name is authoritative. Fit anonymous
        // attributes around these ranges, keeping a matrix or array together.
        var occupied = new bool[32];
        var semantics = new Dictionary<Variable, string>();
        var fallback = new Dictionary<Variable, int>();
        int slot = 0;
        foreach (var field in _ins)
        {
            string semantic = InputSemantic(field.Name, slot);
            var (stem, index) = SemanticParts(field.Name, varying: false);
            if (stem == "TEXCOORD")
            {
                Reserve(occupied, field, index.Length == 0 ? 0 : int.Parse(index));
                semantics.Add(field, semantic);
            }
            else if (!semantic.StartsWith("TEXCOORD", StringComparison.Ordinal)) semantics.Add(field, semantic);
            else fallback.Add(field, slot);
            slot = checked(slot + SlotCount(field));
        }
        foreach (var (field, preferred) in fallback.OrderBy(pair => !pair.Key.AttributeLocation.HasValue))
            semantics.Add(field, "TEXCOORD" + Reserve(occupied, field, field.AttributeLocation, preferred));

        _prelude.Append("struct appdata\n{\n");
        foreach (var field in _ins)
            _prelude.Append($"    {field.Declaration} : {semantics[field]};\n");
        _prelude.Append("};\n\n");
    }

    private void AllocateTargets()
    {
        // Bind named and explicit outputs first, even when declared after an
        // implicit output. Each array needs a contiguous range of targets.
        var occupied = new bool[8]; // D3D11 simultaneous render targets.
        foreach (int i in Enumerable.Range(0, _outs.Count).OrderBy(i => _outs[i].Slot < 0))
        {
            var (field, slot) = _outs[i];
            _outs[i] = new Target(field, Reserve(occupied, field, slot < 0 ? null : slot));
        }
    }

    // Some HLSL backends assign every element of an SV_Target array to
    // the same location. Keep indexing local and expose one semantic per leaf.
    private IEnumerable<(string Type, string Name, string Source, int Slot)> TargetFields()
    {
        foreach (var (field, slot) in _outs)
        {
            if (field.Shape.Length == 0)
            {
                yield return (field.Type, field.Name, field.Name, slot);
                continue;
            }
            if (field.Shape is not [{ Length: int count }])
                throw new NotSupportedException($"Invalid fragment output shape on {field.Name}.");
            for (int i = 0; i < count; ++i)
            {
                string name = "_sri_target" + (slot + i);
                while (_outs.Any(output => output.Field.Name == name)) name += "_";
                yield return (field.Type, name, $"{field.Name}[{i}]", slot + i);
            }
        }
    }

    private string TargetAssignments() => string.Concat(TargetFields().Select(
        field => $"    _fo.{field.Name} = {field.Source};\n"));

    private void EmitInterfaces()
    {
        if (!_vertex) AllocateTargets();
        if (_vertex && _ins.Count != 0) EmitAttributes();
        if (HasVaryings)
        {
            var fields = _signature ?? _varyings;
            while (fields.Any(v => v.Field.Name == PositionField)) PositionField += "_";
            _prelude.Append("struct ").Append(VaryingType).Append($"\n{{\n    float4 {PositionField} : SV_POSITION;\n");
            foreach (var varying in fields)
                _prelude.Append($"    {varying.Interpolation}{varying.Field.Declaration} : {varying.Semantic};\n");
            _prelude.Append("};\n\n");
        }
        if (!MultipleTargets) return;
        _prelude.Append("struct _frag_out\n{\n");
        foreach (var (type, name, _, slot) in TargetFields())
            _prelude.Append($"    {type} {name} : SV_Target{slot};\n");
        _prelude.Append("};\n\n");
    }
}
