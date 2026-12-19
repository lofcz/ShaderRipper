using Antlr4.Runtime;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static ShaderRipper.HlslParser;

namespace ShaderRipper.Emit;

internal static class HlslDeclarations
{
    internal sealed record Program(string Body, bool Vertex, bool Fragment, bool Model5);

    internal static Program Analyze(string source)
    {
        var doc = HlslTree.Parse(source);
        if (doc.Errors != 0) return new(source, false, false, false);
        var functions = doc.Nodes<FunctionDefinitionContext>().Where(f => f.compoundStatement() != null)
            .Select(f => f.IDENT().GetText()).ToHashSet(StringComparer.Ordinal);
        bool model5 = doc.Nodes<TypeNameContext>().Any(type => type.GetText() is
            "Texture2DMS" or "Texture2DMSArray" or "ByteAddressBuffer" or "RWByteAddressBuffer" or
            "StructuredBuffer" or "RWStructuredBuffer" or "AppendStructuredBuffer" or "ConsumeStructuredBuffer" or
            "RWTexture1D" or "RWTexture1DArray" or "RWTexture2D" or "RWTexture2DArray" or "RWTexture3D") ||
            doc.Nodes<CallExprContext>().Any(c => c.postfixExpression() is FieldExprContext field &&
                field.IDENT().GetText() == "Load");
        return new(WithoutRegisters(doc), functions.Contains("vert"), functions.Contains("frag"), model5);
    }

    private static bool Slot(string slot, string classes) =>
        slot.Length >= 2 && classes.Contains(slot[0]) && slot.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    internal static string WithoutRegisters(HlslTree.Document doc)
    {
        if (doc.Errors != 0) return doc.Source;
        var edits = new HlslEdits(doc.Source);
        foreach (var spec in doc.Nodes<RegisterSpecContext>())
        {
            var slots = spec.registerSlot();
            if (slots.Length > 2 || !Slot(slots[0].GetText(), "btsuc")) continue;
            if (slots.Length == 2 && !(slots[1].GetText() is ['s','p','a','c','e', .. var space] &&
                space.Length > 0 && space.All(char.IsAsciiDigit))) continue;
            var colon = spec.Parent switch
            {
                CbufferDeclContext cb => cb.COLON(),
                VariableDeclaratorContext variable => variable.COLON(),
                _ => null
            };
            if (colon == null) continue;
            int start = colon.Symbol.StartIndex;
            while (start > 0 && doc.Source[start - 1] is ' ' or '\t') start--;
            // Keep comments and line boundaries intact even inside register(...).
            for (int i = colon.Symbol.TokenIndex; i <= spec.Stop.TokenIndex; ++i)
            {
                var token = doc.Tokens.Get(i);
                if (token.Type is not (HlslLexer.LINE_COMMENT or HlslLexer.BLOCK_COMMENT) &&
                    !(token.Type == HlslLexer.WS && token.Text.Contains('\n'))) continue;
                edits.Replace(start, token.StartIndex, "");
                start = token.StopIndex + 1;
            }
            edits.Replace(start, spec.Stop.StopIndex + 1, "");
        }
        return edits.Apply();
    }

    internal sealed record Resource(string Type, string Name, string Register, int Offset)
    {
        public string Rename(string text, string alias) => text[..Offset] + alias + text[(Offset + Name.Length)..];
    }

    internal static Resource Binding(VariableDeclContext decl)
    {
        if (decl == null || decl.fullySpecifiedType().typeModifier().Length != 0 ||
            decl.variableDeclaratorList().variableDeclarator() is not [var variable] ||
            variable.LBRACK().Length != 0 || variable.initializer() != null ||
            variable.registerSpec()?.registerSlot() is not [var slot] || !Slot(slot.GetText(), "tsu")) return null;
        return new(decl.fullySpecifiedType().GetText(), variable.IDENT().GetText(), slot.GetText(),
            variable.Start.StartIndex - decl.Start.StartIndex);
    }

    internal static bool Lighting(VariableDeclContext decl, out string name)
    {
        name = null;
        if (decl == null || decl.variableDeclaratorList().variableDeclarator() is not [var variable] ||
            variable.registerSpec() != null || variable.initializer() != null ||
            decl.fullySpecifiedType().typeModifier().Any(m => m.UNIFORM() == null)) return false;
        name = variable.IDENT().GetText();
        string type = decl.fullySpecifiedType().typeSpecifier().GetText();
        return name == "unity_DynamicLightmap_HDR" && type is "half4" or "float4" && variable.LBRACK().Length == 0 ||
            name == "unity_WorldToShadow" && type == "float4x4" && ArraySize(variable) == 4;
    }

    private static int ArraySize(VariableDeclaratorContext variable) =>
        variable.LBRACK().Length == 1 && variable.expression() is [var length] &&
        int.TryParse(length.GetText(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;

    internal static Dictionary<(int row, int col), CbLayout.Member> Rows(CbufferDeclContext buffer, out int arrayRows)
    {
        var rows = new Dictionary<(int row, int col), CbLayout.Member>();
        arrayRows = 0;
        if (buffer.cbufferBody().ppLine().Length != 0 || buffer.registerSpec()?.registerSlot().Length != 1)
            return null;
        foreach (var member in buffer.cbufferBody().cbufferMember())
        {
            var variable = member.variableDeclarator();
            string type = member.fullySpecifiedType().typeSpecifier().GetText();
            string name = variable.IDENT().GetText();
            int size = ArraySize(variable);
            if (type == "float4" && size > 0 && name.StartsWith("cb", StringComparison.Ordinal) && Slot(name[1..], "b"))
            {
                arrayRows = Math.Max(arrayRows, size);
                if (member.packoffsetSpec() == null) continue;
            }
            if (member.packoffsetSpec()?.expression() is not { } address ||
                (variable.LBRACK().Length != 0 && size <= 0)) return null;

            // packoffset(cN) and packoffset(cN.x) both start at lane zero.
            string slot = address.Start.Text;
            if (!Slot(slot, "c") || !int.TryParse(slot.AsSpan(1), out int row)) return null;
            int col = 0;
            if (address.Start != address.Stop)
            {
                if (address.GetText() != slot + "." + address.Stop.Text || address.Stop.Text.Length != 1) return null;
                col = "xyzw".IndexOf(address.Stop.Text[0]);
                if (col < 0) return null;
            }
            bool matrix = type == "float4x4";
            rows[(row, col)] = new CbLayout.Member
            {
                Name = name, Type = matrix ? "float4" : type, Rows = matrix ? 4 : Math.Max(1, size),
                IsArray = matrix || size > 0, Matrix = matrix, Row = row, Col = col,
            };
        }
        return rows;
    }
}
