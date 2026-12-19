using Antlr4.Runtime;
using static ShaderRipper.HlslParser;
using ShaderRipper.Data;
using ShaderRipper.Emit;

namespace ShaderRipper.Plugin.Compute;

internal static class ComputeBufferReflection
{
    private const string Components = "xyzw";
    private const int MaxBufferSize = 65536;
    internal static int PositionalRows(CbufferDeclContext buffer, int register)
    {
        if (buffer == null || register < 0 || buffer.IDENT().GetText() != $"CB{register}" ||
            buffer.registerSpec()?.registerSlot() is not [var slot] || slot.GetText() != $"b{register}" ||
            buffer.cbufferBody().ppLine().Length != 0 ||
            buffer.cbufferBody().cbufferMember() is not [var member] ||
            member.fullySpecifiedType().GetText() != "float4" || member.packoffsetSpec() != null) return 0;
        var variable = member.variableDeclarator();
        if (variable.IDENT().GetText() != $"cb{register}" || variable.registerSpec() != null ||
            variable.initializer() != null) return 0;
        return HlslDeclarations.ArraySize(variable);
    }

    private readonly record struct Lane(string Expression, string ScalarType, int Width, int Component);

    public static (string Hlsl, bool Restored) Apply(string hlsl,
                                                     IReadOnlyDictionary<int, AssetConstantBuffer> buffers)
    {
        if (buffers.Count == 0) return (hlsl, false);
        var doc = HlslTree.Parse(hlsl);
        if (doc.Errors != 0 || doc.Nodes<PpLineContext>().Any(pp => HlslTree.Include(pp.GetText()) == null))
            return (hlsl, false);

        var reserved = doc.Tokens.GetTokens().Where(t => t.Type == IDENT)
            .Select(t => t.Text).ToHashSet(StringComparer.Ordinal);
        var reads = HlslSyntax.FreeReferences(doc).ToLookup(r => r.GetText(), StringComparer.Ordinal);
        var declarations = doc.Root.externalItem().Select(item => item.declaration()?.cbufferDecl())
            .Where(cb => cb != null).ToLookup(cb => cb.IDENT().GetText(), StringComparer.Ordinal);
        var edits = new HlslEdits(hlsl);
        bool restored = false;
        foreach (var (register, buffer) in buffers)
        {
            if (declarations[$"CB{register}"].ToArray() is not [var cb]) continue;
            int rows = PositionalRows(cb, register);
            if (rows == 0 || !TryBuildLayout(buffer, rows, reserved, out var lanes, out var members)) continue;

            // Resolve every use before committing any change to this layout.
            var replacements = new List<(ParserRuleContext Node, string Value)>();
            foreach (var reference in reads[$"cb{register}"])
            {
                if (!TryRead(reference, rows, lanes, out var node, out var value))
                {
                    replacements.Clear();
                    break;
                }
                replacements.Add((node, value));
            }
            if (replacements.Count == 0) continue;
            foreach (var (node, value) in replacements) Replace(node, value);
            Replace(cb.cbufferBody().cbufferMember(0), string.Join("\n", members).TrimStart());
            reserved.UnionWith(buffer.Members.Select(m => m.Name));
            restored = true;
        }
        return (edits.Apply(), restored);

        // Replace only syntax tokens when a span contains comments.
        void Replace(ParserRuleContext node, string value)
        {
            int start = node.Start.StartIndex;
            for (int i = node.Start.TokenIndex; i <= node.Stop.TokenIndex; ++i)
            {
                var token = doc.Tokens.Get(i);
                if (token.Type is not (LINE_COMMENT or BLOCK_COMMENT)) continue;
                edits.Replace(start, token.StartIndex, value);
                value = "";
                start = token.StopIndex + 1;
                if (token.Type == LINE_COMMENT)
                {
                    var ws = doc.Tokens.Get(i + 1);
                    if (ws.Type == WS) start = ws.StopIndex + 1;
                }
            }
            edits.Replace(start, node.Stop.StopIndex + 1, value);
        }
    }

    private static bool TryRead(IdentifierExprContext reference, int rows, Dictionary<int, Lane> lanes,
        out ParserRuleContext node, out string value)
    {
        node = null;
        value = null;
        if (reference.Parent.Parent is not IndexExprContext index ||
            !int.TryParse(index.expression().GetText(), out int row) || (uint)row >= rows) return false;
        node = index;
        string swizzle = Components;
        if (index.Parent is FieldExprContext field)
        {
            node = field;
            swizzle = field.IDENT().GetText();
            if (swizzle.Length > 4 || !swizzle.All(Components.Contains)) return false;
        }
        if (node.Parent is PostfixExpressionContext) return false;
        value = Read(lanes, row, swizzle);
        return value != null;
    }

    private static bool TryBuildLayout(AssetConstantBuffer buffer, int rows, HashSet<string> reserved,
                                       out Dictionary<int, Lane> lanes, out List<string> declarations)
    {
        lanes = new();
        declarations = new();
        if (buffer.Size is <= 0 or > MaxBufferSize || rows <= 0 || rows > (buffer.Size + 15) / 16)
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        int end = 0;
        foreach (var member in buffer.Members.OrderBy(m => m.Offset))
        {
            // Unity ShaderParamType for 32-bit float, signed int, and unsigned int.
            string scalar = member.Type switch { 0 => "float", 2 => "int", 5 => "uint", _ => null };
            int offset = member.Offset;
            int col = offset % 16 / 4;
            int width = member.Dim;
            bool array = member.ArraySize > 0;
            if (scalar == null || member.RowCount != 1 || width is < 1 or > 4 || member.ArraySize < 0 ||
                offset < end || offset % 4 != 0 || col + width > 4 || (array && col != 0) ||
                !HlslTree.Identifier(member.Name) || !names.Add(member.Name) || reserved.Contains(member.Name))
                return false;

            int count = array ? member.ArraySize : 1;
            long limit = (long)offset + (array ? (long)count * 16 : width * 4);
            if (limit > buffer.Size) return false;
            end = (int)limit;
            declarations.Add(CbLayout.Line(new CbLayout.Member
            {
                Name = member.Name, Type = width == 1 ? scalar : scalar + width,
                Row = offset / 16, Col = col, IsArray = array, Rows = count,
            }));

            for (int i = 0; i < count; i++)
            {
                string expression = array ? $"{member.Name}[{i}]" : member.Name;
                int firstLane = offset / 4 + i * 4;
                for (int c = 0; c < width; c++)
                    lanes.Add(firstLane + c, new Lane(expression, scalar, width, c));
            }
        }
        return declarations.Count > 0;
    }

    private static string Read(Dictionary<int, Lane> lanes, int row, string swizzle)
    {
        var selected = new Lane[swizzle.Length];
        for (int i = 0; i < selected.Length; i++)
            if (!lanes.TryGetValue(row * 4 + Components.IndexOf(swizzle[i]), out selected[i])) return null;

        // The DXBC emitter treats raw cbuffer lanes as float bits. Integer
        // declarations must preserve those bits for existing asint/asuint reads.
        static string AsFloat(Lane lane, string suffix) => lane.ScalarType == "float"
            ? lane.Expression + suffix : $"asfloat({lane.Expression}{suffix})";

        Lane first = selected[0];
        if (selected.All(lane => lane.Expression == first.Expression) && (first.Width > 1 || selected.Length == 1))
        {
            string mask = new(selected.Select(lane => Components[lane.Component]).ToArray());
            string suffix = first.Width == 1 || mask == Components[..first.Width] ? "" : "." + mask;
            return AsFloat(first, suffix);
        }

        var parts = selected.Select(lane => AsFloat(lane, lane.Width == 1 ? "" : "." + Components[lane.Component]));
        return $"float{selected.Length}({string.Join(", ", parts)})";
    }
}
