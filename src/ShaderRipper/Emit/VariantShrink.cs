using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ShaderRipper.Emit;

/// <summary>
/// Share whole HLSL items without changing their order or interpreting their bindings.
/// A single evaluation of the original guards chooses every span, including fallback.
/// </summary>
internal static class VariantShrink
{
    private const string BodySelector = "_SHADERRIPPER_VARIANT_BODY";
    private const string ItemSelector = "_SHADERRIPPER_VARIANT_INDEX";

    internal static string Compact(ShaderLab.VariantChain chain, string synth,
        IReadOnlyDictionary<string, HlslDeclarations.Program> programs = null)
    {
        if (chain.Bodies.Count < 4) return null;
        var unique = new Dictionary<string, int>(StringComparer.Ordinal);
        var bodies = new List<string>();
        var indices = new List<int>();
        var parsed = new List<string[][]>();
        foreach (string source in chain.Bodies)
        {
            if (string.IsNullOrEmpty(source)) return null;
            var program = programs == null ? HlslDeclarations.Analyze(source, variant: true) : programs[source];
            if (program.Sections == null) return null;
            if (!unique.TryGetValue(program.Body, out int index))
            {
                unique[program.Body] = index = bodies.Count;
                bodies.Add(program.Body);
                parsed.Add(program.Sections);
            }
            indices.Add(index);
        }

        StringBuilder best = null;
        if (bodies.Count < indices.Count)
        {
            var whole = Select(chain, BodySelector, indices);
            for (int i = 0; i < bodies.Count; ++i)
            {
                whole.Append(i == 0 ? "#if " : "#elif ").Append(BodySelector).Append(" == ").Append(i).Append('\n');
                if (synth != null) whole.AppendLine(synth);
                whole.AppendLine(bodies[i]);
            }
            whole.Append("#endif\n#undef ").Append(BodySelector);
            best = whole;
        }

        if (synth == null)
        {
            var branches = indices.Select(i => parsed[i]).ToArray();
            var items = Select(chain, ItemSelector, Enumerable.Range(0, indices.Count).ToArray());
            for (int section = 0; section < 3; section++)
                WriteSection(items, branches.Select(p => p[section]).ToArray());
            items.Append("#undef ").Append(ItemSelector);
            if (items.Length < chain.Bodies.Sum(body => (long)body.Length) &&
                (best == null || items.Length < best.Length)) best = items;
        }

        return best?.ToString();
    }

    private static StringBuilder Select(ShaderLab.VariantChain chain, string selector, IReadOnlyList<int> values)
    {
        var result = new StringBuilder();
        for (int i = 0; i < values.Count; i++)
        {
            string guard = i < chain.Guards.Count && chain.Guards[i].Length > 0 ? chain.Guards[i] : "1";
            result.Append(i == 0 ? "#if " : "#elif ").Append(guard).Append('\n');
            result.Append("#define ").Append(selector).Append(' ').Append(values[i]).Append('\n');
        }
        return result.Append("#else\n#define ").Append(selector).Append(" 0\n#endif\n");
    }

    // Vertex and fragment entry points provide stable boundaries when declarations
    // differ in count. Each section is still an ordered list of complete source spans.
    internal static string[][] Split(HlslTree.Document doc)
    {
        string body = doc.Source;
        if (doc.Errors != 0 || doc.Nodes<HlslParser.PpLineContext>().Any(pp => HlslTree.Include(pp.GetText()) == null) ||
            doc.Tokens.GetTokens().Any(t => t.Type == HlslLexer.IDENT && t.Text is BodySelector or ItemSelector)) return null;
        var items = doc.Root.externalItem();
        if (items.Length == 0) return null;
        List<string>[] parts = [[], [], []];
        int section = 0;
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i].functionDefinition() is { } fn && fn.compoundStatement() != null)
            {
                if (section == 0 && fn.IDENT().GetText() == "vert") section = 1;
                if (fn.IDENT().GetText() == "frag") section = 2;
            }
            int start = i == 0 ? 0 : items[i].Start.StartIndex;
            int end = i + 1 == items.Length ? body.Length : items[i + 1].Start.StartIndex;
            // Each gap belongs to the preceding item, including trailing comments.
            parts[section].Add(HlslDeclarations.WithoutRegisters(doc, items[i], start, end));
        }
        return parts.Select(p => p.ToArray()).ToArray();
    }

    private static void WriteSection(StringBuilder output, string[][] branches)
    {
        // Group by exact text at each position. When two adjacent columns split the
        // branches the same way, one guard covers the whole run. No item is moved.
        int count = branches.Max(branch => branch.Length);
        int start = 0;
        int[] previous = null;
        for (int pos = 0; pos < count; ++pos)
        {
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            var current = new int[branches.Length];
            for (int i = 0; i < branches.Length; ++i)
            {
                string text = pos < branches[i].Length ? branches[i][pos] : "";
                ids.TryAdd(text, ids.Count);
                current[i] = ids[text];
            }
            if (previous != null && !previous.SequenceEqual(current))
            {
                WriteRun(output, branches, start, pos, previous);
                start = pos;
            }
            previous = current;
        }
        if (previous != null) WriteRun(output, branches, start, count, previous);
    }

    private static void WriteRun(StringBuilder output, string[][] branches, int start, int end, int[] ids)
    {
        // Put the largest group last, where #else needs no list of branch numbers.
        var groups = Enumerable.Range(0, ids.Length).GroupBy(i => ids[i]).OrderBy(g => g.Count()).ToArray();
        for (int i = 0; i < groups.Length; ++i)
        {
            if (groups.Length > 1)
            {
                if (i == groups.Length - 1) output.Append("#else\n");
                else
                {
                    output.Append(i == 0 ? "#if " : "#elif ");
                    output.AppendJoin(" || ", groups[i].Select(index => $"{ItemSelector} == {index}"));
                    output.Append('\n');
                }
            }
            var parts = branches[groups[i].First()];
            for (int j = start; j < Math.Min(end, parts.Length); j++) output.Append(parts[j]);
            if (output[^1] != '\n') output.Append('\n');
        }
        if (groups.Length > 1) output.Append("#endif\n");
    }
}
