using Antlr4.Runtime.Tree;
using System.Text;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

internal sealed partial class GlslTranslator
{
    // Each stage owns a parse tree. Link declarations and generated helpers by
    // their source symbols before serializing the shared HLSL scope.
    private sealed class ProgramScope
    {
        private readonly Dictionary<string, Aggregate> _records = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, Variable>> _blocks = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Variable> _globals = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Variable> _properties = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Storage> _storage = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (Variable Symbol, GlslTranslator Stage)> _const = new(StringComparer.Ordinal);
        private readonly HashSet<string> _probes = new(StringComparer.Ordinal);
        private readonly List<Variable> _textures = [];
        private readonly SortedSet<string> _synth = new(StringComparer.Ordinal);
        private bool _include;

        private static bool SameSyntax(ITree a, ITree b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.GetType() != b.GetType() || a.ChildCount != b.ChildCount) return false;
            if (a is ITerminalNode x && b is ITerminalNode y)
                return x.Symbol.Type == y.Symbol.Type && x.Symbol.Text == y.Symbol.Text;
            for (int i = 0; i < a.ChildCount; ++i)
                if (!SameSyntax(a.GetChild(i), b.GetChild(i))) return false;
            return true;
        }

        private static void Merge(Dictionary<string, Variable> fields, Variable value)
        {
            if (!fields.TryAdd(value.Name, value) && !fields[value.Name].Compatible(value))
                throw new NotSupportedException($"Incompatible GLSL declarations of {value.Name}.");
        }

        public void Add(GlslTranslator stage)
        {
            _probes.UnionWith(ProbeVolume.Keys.Where(stage._usedNames.Contains));
            _include |= stage._usedNames.Contains("unity_StereoEyeIndex");
            foreach (var decl in stage._structures)
            {
                if (_records.TryAdd(decl.Name, decl)) continue;
                var previous = _records[decl.Name].Fields;
                if (previous.Length != decl.Fields.Length || previous.Zip(decl.Fields).Any(p =>
                    p.First.Name != p.Second.Name || !p.First.Compatible(p.Second)))
                    throw new NotSupportedException($"Incompatible GLSL structure {decl.Name}.");
            }
            foreach (var block in stage._constants)
            {
                if (!_blocks.TryGetValue(block.Name, out var fields))
                    _blocks.Add(block.Name, fields = new(StringComparer.Ordinal));
                foreach (var field in block.Fields) Merge(fields, field);
            }
            foreach (var buffer in stage._storage)
                if (!_storage.TryAdd(buffer.Name, buffer) && _storage[buffer.Name] != buffer)
                    throw new NotSupportedException($"Incompatible storage buffer {buffer.Name}.");
            foreach (var symbol in stage._globalConstants)
            {
                if (_const.TryAdd(symbol.Name, (symbol, stage))) continue;
                var prior = _const[symbol.Name].Symbol;
                if (!prior.Compatible(symbol) || !SameSyntax(prior.Value, symbol.Value))
                    throw new NotSupportedException($"Incompatible GLSL constant {symbol.Name}.");
            }
            foreach (var uniform in stage._uniforms)
            {
                if (TextureShapes.ContainsKey(uniform.Type))
                {
                    if (IncludeDeclared.Contains(uniform.Name) || ProbeVolume.ContainsKey(uniform.Name))
                        _include = true;
                    else _textures.Add(uniform);
                }
                else if (stage.IsEngineName(uniform.Name))
                {
                    _include = true;
                    Merge(_globals, uniform);
                }
                else Merge(_properties, uniform);
            }
            foreach (var (type, name) in stage.EngineBuiltins())
                _globals.TryAdd(name, new Variable(type, name, []));
        }

        private void WriteTextures(StringBuilder sb)
        {
            foreach (var group in _textures.GroupBy(v => ShadowBinding(v.Name), StringComparer.Ordinal))
            {
                // A comparison sampler and an ordinary sampler can refer to
                // the same texture object from different stages.
                var binding = group.FirstOrDefault(v => !IsShadow(v.Type)) ?? group.First();
                var shape = TextureShapes[binding.Type];
                foreach (var use in group)
                {
                    string kind = use.Type switch
                    {
                        "sampler2DShadow" when binding.Type == "sampler2D" => binding.Type,
                        "samplerCubeShadow" when binding.Type == "samplerCube" => binding.Type,
                        _ => use.Type
                    };
                    if (!binding.Compatible(use with { Type = kind }))
                        throw new NotSupportedException($"Incompatible sampler declarations of {group.Key}.");
                }
                var texture = binding with { Name = group.Key, Type = shape.ObjectType };
                sb.Append(texture.Declaration).Append(";\n");
                if (group.Any(u => IsShadow(u.Type)))
                    sb.Append("SamplerComparisonState sampler").Append(texture.Declarator).Append(";\n");
                if (!IsShadow(binding.Type) && shape.Mipmapped)
                    sb.Append("SamplerState sampler_").Append(binding.Declarator).Append(";\n");
            }
        }

        private void WriteBuffers(StringBuilder sb)
        {
            bool Included(string name) => _include && (IncludeDeclared.Contains(name) || _probes.Contains(name));
            var owned = new Dictionary<string, Variable>(StringComparer.Ordinal);
            foreach (var fields in _blocks.Values)
                foreach (var v in fields.Values)
                    if (!Included(v.Name)) Merge(owned, v);

            _blocks.TryGetValue("UnityPerMaterial", out var material);
            foreach (var field in _properties.Values)
                if (!owned.ContainsKey(field.Name)) Merge(material ?? _globals, field);

            int register = 0;
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, members) in _blocks)
            {
                var kept = members.Values.Where(v => !Included(v.Name) && emitted.Add(v.Name)).ToArray();
                if (kept.Length == 0) continue;
                if (_include && IncludeCbufferNames.Contains(name))
                {
                    // The include owns this block. Only its extra fields need
                    // explicit declarations, kept outside the reserved block.
                    foreach (var member in kept) sb.Append(member.Declaration).Append(";\n");
                    continue;
                }
                sb.Append("cbuffer ").Append(name).Append(" : register(b").Append(register++).Append(")\n{\n");
                foreach (var member in kept) sb.Append("    ").Append(member.Declaration).Append(";\n");
                sb.Append("};\n");
            }
            foreach (var field in _globals.Values)
                if (!Included(field.Name) && !emitted.Contains(field.Name))
                    sb.Append(field.Declaration).Append(";\n");
            foreach (var buffer in _storage.Values)
            {
                if (buffer.Writable) sb.Append("RW");
                sb.Append("StructuredBuffer<").Append(buffer.ElementType).Append("> ")
                    .Append(buffer.Name).Append(";\n");
            }
        }

        public string Write(IReadOnlyList<GlslTranslator> stages, IReadOnlySet<string> captures)
        {
            var bodies = new StringBuilder();
            var matrices = new MatrixConstructors(stages);
            var helpers = new Dictionary<string, G.FunctionDefinitionContext[]>(StringComparer.Ordinal);
            var vertex = stages.FirstOrDefault(stage => stage._vertex);
            if (vertex != null)
                foreach (var fragment in stages.Where(stage => !stage._vertex))
                {
                    fragment.LinkInterfaces(vertex);
                    if (captures is { Count: > 0 }) fragment.LinkCaptures(vertex, captures);
                }
            foreach (var stage in stages)
            {
                stage._matrices = matrices;
                if (!stage._vertex && vertex != null)
                    stage._coordinates.Varyings.UnionWith(vertex._coordinates.Varyings);
                foreach (var group in stage._helpers.GroupBy(fn => fn.IDENT().GetText(), StringComparer.Ordinal))
                {
                    var functions = group.ToArray();
                    if (helpers.TryAdd(group.Key, functions)) continue;
                    var previous = helpers[group.Key];
                    if (previous.Length == functions.Length &&
                        previous.Zip(functions).All(p => SameSyntax(p.First, p.Second)))
                        stage._sharedFunctions.Add(group.Key);
                    else
                        stage._functionNames[group.Key] = "_sri_frag_" + group.Key;
                }
                stage.EmitHelpers();
                stage.EmitInterfaces();
                bodies.Append(stage.EmitEntry());
                _include |= stage._usedClipPos || stage._usedTransformTex;
                _synth.UnionWith(stage._synthHelpers);
            }

            var sb = new StringBuilder("// translated from GLSL by ShaderRipper\n");
            sb.Append("// grammar -> statements -> HLSL, register level\n\n");
            _include |= _probes.Count != 0;
            if (_include) sb.Append("#include \"UnityCG.cginc\"\n\n");
            if (_probes.Count > 0)
            {
                sb.Append("#if !UNITY_LIGHT_PROBE_PROXY_VOLUME\n");
                foreach (var (name, type) in ProbeVolume)
                    if (_probes.Contains(name)) sb.Append(type).Append(' ').Append(name).Append(";\n");
                if (_probes.Contains("unity_ProbeVolumeSH"))
                    sb.Append("SamplerState samplerunity_ProbeVolumeSH;\n");
                sb.Append("#endif\n");
            }
            foreach (var (symbol, stage) in _const.Values)
            {
                sb.Append("static const ").Append(symbol.Declaration);
                if (symbol.Value != null) sb.Append(" = ").Append(stage.Render(symbol.Value));
                sb.Append(";\n");
            }
            foreach (var structure in _records.Values)
            {
                sb.Append("struct ").Append(structure.Name).Append("\n{\n");
                foreach (var field in structure.Fields) sb.Append("    ").Append(field.Declaration).Append(";\n");
                sb.Append("};\n");
            }
            WriteBuffers(sb);
            WriteTextures(sb);
            sb.Append(matrices.Definitions);
            foreach (var helper in _synth)
                if (SynthHelperText.TryGetValue(helper, out string text)) sb.Append(text);
                else if (TextureShapes.TryGetValue(helper, out var shape)) sb.Append(TextureSizeHelper(helper, shape));
            foreach (var stage in stages) sb.Append(stage._prelude);
            return sb.Append('\n').Append(bodies).ToString();
        }
    }

    private readonly HashSet<string> _sharedFunctions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _functionNames = new(StringComparer.Ordinal);
    private readonly StringBuilder _prelude = new();
}
