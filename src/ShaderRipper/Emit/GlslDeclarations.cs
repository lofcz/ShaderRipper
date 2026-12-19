using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

internal sealed partial class GlslTranslator
{
    // An empty dimension and no dimension are different declarations. In GLSL
    // "vec4[3] rows[2]" makes rows an array of two arrays of three vectors.
    private readonly record struct Dimension(G.ExpressionContext Expression, int? Length)
    {
        public bool Unsized => Expression == null && Length == null;
        public string Value => Length?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                               ?? Expression?.GetText() ?? "";
    }

    private sealed record Variable(string Type, string Name, Dimension[] Shape, G.InitializerContext Value = null,
                                   int? AttributeLocation = null, string Symbol = null)
    {
        public string Dimensions => string.Concat(Shape.Select(bound => $"[{bound.Value}]"));
        public string Declarator => Name + Dimensions;
        public string Declaration => Type + " " + Declarator;
        public bool Compatible(Variable other) => Type == other.Type &&
            Shape.Select(d => d.Value).SequenceEqual(other.Shape.Select(d => d.Value));
    }

    private sealed record Aggregate(string Name, Variable[] Fields);
    private sealed record Storage(string ElementType, string Name, bool Writable);

    private readonly List<Variable> _uniforms = [];
    private readonly List<Variable> _locals = [];
    private readonly List<Aggregate> _structures = [];
    private readonly List<Aggregate> _constants = [];
    private readonly List<Storage> _storage = [];
    private readonly Dictionary<string, string> _storageAccess = new(StringComparer.Ordinal);

    private static IEnumerable<Dimension> Dimensions(ParserRuleContext declarator)
    {
        for (int i = 0; i < declarator.ChildCount; ++i)
        {
            if (declarator.GetChild(i) is not ITerminalNode { Symbol.Type: G.LBRACK }) continue;
            var expression = declarator.GetChild(i + 1) as G.ExpressionContext;
            if (expression != null && GlslSource.Integer(GlslFlow.Read(expression), out int length))
                yield return new Dimension(expression, length);
            else
                yield return new Dimension(expression, null);
        }
    }

    private Variable Declare(G.FullySpecifiedTypeContext type, ParserRuleContext syntax, string raw,
                             bool global, G.InitializerContext value = null)
    {
        string name = global ? Identifier(raw) ?? raw : raw;
        string mapped = MapType(type.typeSpecifier().typeSpecifierNonArray().GetText());
        var shape = Dimensions(syntax).Concat(Dimensions(type.typeSpecifier())).ToArray();
        if (global)
        {
            string active = raw.StartsWith("Xhlslcc_UnusedX", StringComparison.Ordinal)
                ? raw["Xhlslcc_UnusedX".Length..] : raw;
            bool packed = active.StartsWith("hlslcc_mtx4x4", StringComparison.Ordinal) && mapped == "float4";
            if (packed)
            {
                if (shape is not [{ Length: int columns }] || columns < 4 || columns % 4 != 0)
                    throw new NotSupportedException($"Invalid packed matrix extent for {raw}.");
                mapped = "float4x4";
                shape = columns == 4 ? [] : [new Dimension(null, columns / 4)];
                if (columns > 4) _packedMatrixArrays.Add(name);
            }
            if (shape.Length != 0) _arrays.Add(name);
            else if (mapped == "float4x4" && (packed || syntax is G.StructDeclaratorContext ||
                type.typeQualifier().Any(q => q.storageQualifier()?.Start.Type == G.UNIFORM)))
                _matrixColumns.Add(name);
        }
        return new Variable(mapped, name, shape, value, Symbol: raw);
    }

    private Variable[] Members(G.StructBodyContext body, bool global) =>
        body.structMember().SelectMany(field => field.structDeclaratorList().structDeclarator().Select(d =>
            Declare(field.fullySpecifiedType(), d, d.IDENT().GetText(), global))).ToArray();

    private void ReadStructDecl(G.StructDeclContext syntax)
    {
        string name = syntax.IDENT(0).GetText();
        _structures.Add(new Aggregate(name, Members(syntax.structBody(), global: false)));
        if (syntax.IDENT(1) is { } instance)
            _locals.Add(new Variable(name, instance.GetText(), []));
    }

    private void ReadBufferBlock(G.InterfaceBlockContext block)
    {
        string name = block.IDENT(0).GetText();
        string instance = block.IDENT(1)?.GetText();
        bool storage = block.BUFFER() != null;
        var fields = Members(block.structBody(), global: instance == null);
        if (!storage)
        {
            if (instance != null)
            {
                string type = name + "_t";
                _structures.Add(new Aggregate(type, fields));
                fields = [new Variable(type, instance, [])];
            }
            _constants.Add(new Aggregate(name, fields));
            return;
        }

        bool writable = !block.typeQualifier().Any(q => q.memoryQualifier()?.READONLY() != null);
        if (fields is [{ Shape: [{ Unsized: true }] } array])
        {
            _storage.Add(new Storage(array.Type, array.Name, writable));
            if (instance != null) _storageFields[(instance, array.Name)] = array.Name;
            return;
        }
        if (fields.Any(f => f.Shape.Any(s => s.Unsized)))
            throw new NotSupportedException($"Storage block {name} has a variable-length tail after fixed fields.");

        // One block instance has one record. Access its members through element
        // zero, unless this is the runtime-sized element array handled above.
        string record = name + "_t", buffer = instance ?? name;
        _structures.Add(new Aggregate(record, fields));
        _storage.Add(new Storage(record, buffer, writable));
        if (instance != null) _storageAccess[instance] = buffer + "[0]";
        else foreach (var field in fields) _storageAccess[field.Name] = $"{buffer}[0].{field.Name}";
    }

    private readonly Dictionary<(string Instance, string Field), string> _storageFields = new();

    private void ReadVariables(G.VariableDeclContext declaration)
    {
        var type = declaration.fullySpecifiedType();
        int storage = type.typeQualifier().Select(q => q.storageQualifier()?.Start.Type ?? 0)
            .FirstOrDefault(t => t is G.UNIFORM or G.IN or G.OUT or G.ATTRIBUTE or G.VARYING or G.CONST or G.SHARED);
        if (storage == G.ATTRIBUTE) storage = G.IN;
        if (storage == G.VARYING) storage = _vertex ? G.OUT : G.IN;
        int? location = GlslSource.Location(type);
        foreach (var d in declaration.declaratorList().declarator())
        {
            var field = Declare(type, d, d.IDENT().GetText(), global: true, d.initializer());
            string name = field.Name;
            switch (storage)
            {
                case G.UNIFORM:
                    _uniforms.Add(field);
                    if (TextureShapes.ContainsKey(field.Type))
                        _samplerKind[name] = field.Type;
                    break;
                case G.IN when _vertex:
                    _ins.Add(field with { AttributeLocation = location });
                    location += SlotCount(field);
                    break;
                case G.OUT when !_vertex:
                    int slot = name.StartsWith('o') && int.TryParse(name.AsSpan(1), out var target)
                        ? target : -1;
                    _outs.Add(new Target(field, location ?? slot));
                    location += SlotCount(field);
                    break;
                case G.IN:
                case G.OUT:
                    _varyings.Add(new Varying(field, d.IDENT().GetText(), location,
                        Interpolation(type), VaryingSemantic(field)));
                    location += SlotCount(field);
                    break;
                case G.CONST:
                    _globalConstants.Add(field);
                    break;
                default:
                    _locals.Add(field);
                    break;
            }
        }
    }

    private readonly List<Variable> _globalConstants = [];
}
