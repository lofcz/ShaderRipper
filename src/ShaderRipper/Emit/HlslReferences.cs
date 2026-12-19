using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static ShaderRipper.HlslParser;

namespace ShaderRipper.Emit;

/// <summary>One stage's substitutions, resolved against the original expression tree.</summary>
internal sealed class HlslReferences
{
    internal readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, string> Slots = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, (string Buffer, int Row)> Indexed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Buffer, CbLayout.Member Member, int Width)> backed = new(StringComparer.Ordinal);

    internal void Back(string buffer, CbLayout.Member member, int width) =>
        backed[member.Name] = (buffer, member, width);

    internal string Functions(HlslTree.Document doc, string entry, HashSet<ExternalItemContext> directives)
    {
        if (directives == null) return doc.Source;
        var functions = doc.Nodes<FunctionDefinitionContext>().ToArray();
        var definitions = functions.Where(fn => fn.compoundStatement() != null).ToArray();
        var selected = definitions.FirstOrDefault(fn => fn.IDENT().GetText() == entry)
            ?? definitions.FirstOrDefault(fn => fn.IDENT().GetText() == "main")
            ?? (definitions.Length == 1 ? definitions[0] : null);
        var results = new List<string>();
        foreach (var item in doc.Root.externalItem())
        {
            if (directives.Contains(item)) results.Add(doc.Text(item));
            if (item.functionDefinition() is not { } function) continue;
            var edits = new HlslEdits(doc.Source);
            if (function.IDENT().GetText() == selected?.IDENT().GetText() && !string.IsNullOrEmpty(entry))
                edits.Replace(function.IDENT().Symbol, entry);
            var skipped = new HashSet<int>();
            foreach (var (reference, binding) in HlslSyntax.References(function))
            {
                if (binding != null || skipped.Contains(reference.Start.TokenIndex)) continue;
                string name = reference.GetText();
                var owner = reference.Parent.Parent;
                if (owner is CallExprContext call)
                {
                    if (name == "TRANSFORM_TEX") Transform(edits, call, skipped);
                    continue;
                }
                if (owner is IndexExprContext index && Slots.TryGetValue(name, out string slot))
                    edits.Replace(reference, slot);
                else if (backed.TryGetValue(name, out var storage))
                    ReadPacked(edits, reference, storage.Buffer, storage.Member, storage.Width);
                else if (Indexed.TryGetValue(name, out var array))
                    ReadArray(edits, reference, array.Buffer, array.Row, false);
                else if (Aliases.TryGetValue(name, out string alias))
                    edits.Replace(reference, alias);
            }
            results.Add(edits.Apply(function.Start.StartIndex, function.Stop.StopIndex + 1));
        }
        return string.Join("\n", results);
    }

    private void Transform(HlslEdits edits, CallExprContext call, HashSet<int> skipped)
    {
        var list = call.argumentList();
        if (list?.assignmentExpression() is not [_, var texture] ||
            texture.Start != texture.Stop || texture.Start.Type != IDENT) return;
        string name = texture.GetText() + "_ST";
        string target;
        if (backed.TryGetValue(name, out var storage)) target = $"{storage.Buffer}[{storage.Member.Row}]";
        else if (Indexed.TryGetValue(name, out var array)) target = $"{array.Buffer}[{array.Row}]";
        else if (!Aliases.TryGetValue(name, out target) || target == name) return;
        // Edit punctuation around the first argument so nested calls and their trivia survive.
        edits.Replace(call.postfixExpression(), "(");
        edits.Replace(list.COMMA(0).Symbol, $").xy * {target}.xy + ");
        edits.Replace(texture, target + ".zw");
        skipped.Add(texture.Start.TokenIndex);
    }

    private static void ReadArray(HlslEdits edits, IdentifierExprContext reference, string buffer, int row, bool matrix)
    {
        if (reference.Parent.Parent is not IndexExprContext index)
        {
            string whole = matrix
                ? "transpose(float4x4(" + string.Join(", ", Enumerable.Range(row, 4).Select(i => $"{buffer}[{i}]")) + "))"
                : $"{buffer}[{row}]";
            edits.Replace(reference, whole);
            return;
        }
        edits.Replace(reference, buffer);
        var expr = index.expression();
        if (expr.Start == expr.Stop && int.TryParse(expr.GetText(), NumberStyles.None,
            CultureInfo.InvariantCulture, out int constant))
            edits.Replace(expr, ((long)row + constant).ToString(CultureInfo.InvariantCulture));
        else if (row != 0)
        {
            edits.Replace(index.LBRACK().Symbol, $"[{row} + (");
            edits.Replace(index.RBRACK().Symbol, ")]");
        }
    }

    private static void ReadPacked(HlslEdits edits, IdentifierExprContext reference, string buffer,
        CbLayout.Member member, int width)
    {
        if (member.IsArray)
        {
            ReadArray(edits, reference, buffer, member.Row, member.Matrix);
            return;
        }
        const string xyzw = "xyzw";
        if (member.Col + width > 4) return;
        string lanes = xyzw.Substring(member.Col, width);
        string cast = member.Type.StartsWith("uint", StringComparison.Ordinal) ? "asuint("
            : member.Type.StartsWith("int", StringComparison.Ordinal) ? "asint(" : "";
        string close = cast.Length == 0 ? "" : ")";
        string access = $"{cast}{buffer}[{member.Row}]";
        if (reference.Parent.Parent is FieldExprContext field)
        {
            string swizzle = field.IDENT().GetText();
            string alphabet = swizzle.All(xyzw.Contains) ? xyzw : "rgba";
            if (swizzle.Length <= 4 && swizzle.All(c => (uint)alphabet.IndexOf(c) < width))
            {
                edits.Replace(reference, access);
                edits.Replace(field.IDENT().Symbol, string.Concat(swizzle.Select(c => lanes[alphabet.IndexOf(c)])) + close);
                return;
            }
        }
        edits.Replace(reference, access + (lanes == xyzw ? "" : "." + lanes) + close);
    }
}
