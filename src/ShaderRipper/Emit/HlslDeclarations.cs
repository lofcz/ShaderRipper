using Antlr4.Runtime;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static ShaderRipper.HlslParser;

namespace ShaderRipper.Emit;

internal static class HlslDeclarations
{
    internal sealed record Program(string Body, bool Vertex, bool Fragment, bool Model5,
        string[][] Sections = null, List<(string type, string name, string sem)> Inputs = null);

    internal static List<(string type, string name, string sem)> StageInputs(HlslTree.Document doc)
    {
        var result = new List<(string, string, string)>();
        var input = HlslSyntax.Structure(doc, "stage_in");
        if (input == null) return result;
        foreach (var member in input.structBody().structMember())
            if (member.semantic() is { } semantic && member.variableDeclarator().LBRACK().Length == 0)
                result.Add((member.fullySpecifiedType().typeSpecifier().GetText(),
                    member.variableDeclarator().IDENT().GetText(), semantic.GetText()));
        return result;
    }

    internal static Program Analyze(string source, bool variant = false)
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
        bool vertex = functions.Contains("vert"), fragment = functions.Contains("frag");
        var parts = variant ? VariantShrink.Split(doc) : null;
        string body = parts == null ? WithoutRegisters(doc) : string.Concat(parts.SelectMany(section => section));
        return new(body, vertex, fragment, model5, parts, variant && !vertex && fragment ? StageInputs(doc) : null);
    }

    private static bool Slot(string slot, string classes) =>
        slot.Length >= 2 && classes.Contains(slot[0]) && slot.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    internal static string WithoutRegisters(HlslTree.Document doc)
    {
        if (doc.Errors != 0) return doc.Source;
        return WithoutRegisters(doc, doc.Root, 0, doc.Source.Length);
    }

    internal static string WithoutRegisters(HlslTree.Document doc, ParserRuleContext node, int startOffset, int endOffset)
    {
        var edits = new HlslEdits(doc.Source);
        foreach (var spec in HlslTree.Descendants<RegisterSpecContext>(node))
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
        return edits.Apply(startOffset, endOffset);
    }

    internal sealed record Resource(string Type, string Name, string Register, int Offset,
        HlslTree.Document Document, VariableDeclContext Declaration)
    {
        public string Rename(string text, string alias) => text[..Offset] + alias + text[(Offset + Name.Length)..];

        public string Unbound()
        {
            string original = Declaration.variableDeclaratorList().variableDeclarator(0).IDENT().GetText();
            string text = WithoutRegisters(Document, Declaration, Declaration.Start.StartIndex, Declaration.Stop.StopIndex + 1);
            return text[..Offset] + Name + text[(Offset + original.Length)..];
        }
    }

    internal static Resource Binding(HlslTree.Document doc, VariableDeclContext decl)
    {
        if (decl == null || decl.fullySpecifiedType().typeModifier().Length != 0 ||
            decl.variableDeclaratorList().variableDeclarator() is not [var variable] ||
            variable.LBRACK().Length != 0 || variable.initializer() != null ||
            variable.registerSpec()?.registerSlot() is not [var slot] || !Slot(slot.GetText(), "tsu")) return null;
        return new(decl.fullySpecifiedType().GetText(), variable.IDENT().GetText(), slot.GetText(),
            variable.Start.StartIndex - decl.Start.StartIndex, doc, decl);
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

    internal static int ArraySize(VariableDeclaratorContext variable) =>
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
            var value = HlslSyntax.Postfix(address);
            int col = 0;
            if (value is FieldExprContext field)
            {
                string lane = field.IDENT().GetText();
                if (lane.Length != 1 || (col = "xyzw".IndexOf(lane[0])) < 0) return null;
                value = field.postfixExpression();
            }
            if (value is not PrimaryExprContext primary || primary.primaryExpression() is not IdentifierExprContext id ||
                !Slot(id.GetText(), "c") || !int.TryParse(id.GetText().AsSpan(1), out int row)) return null;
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
