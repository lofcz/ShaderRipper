using ShaderRipper.Emit;
using static ShaderRipper.HlslParser;

namespace ShaderRipper.Plugin.Compute;

/// <summary>Plan a shared declaration block or one independently compiled program per kernel.</summary>
internal static class ComputeHlsl
{
    internal sealed record Kernel(string Name, string Threads, string Source, bool Named = false);
    internal sealed record Plan(bool Isolated, string Declarations, string[] Bodies);

    internal static Plan Prepare(IReadOnlyList<Kernel> kernels)
    {
        var documents = kernels.Select(k => HlslTree.Parse(k.Source)).ToArray();
        var edits = documents.Select(d => new HlslEdits(d.Source)).ToArray();
        for (int i = 0; i < documents.Length; ++i)
        {
            var doc = documents[i];
            if (doc.Errors != 0) continue;
            var entries = doc.Nodes<FunctionDefinitionContext>().Where(fn =>
                fn.IDENT().GetText() == "CSMain" && fn.compoundStatement() != null &&
                fn.fullySpecifiedType().typeSpecifier().GetText() == "void").ToArray();
            if (entries is not [var entry]) continue;

            edits[i].Replace(entry.IDENT().Symbol, kernels[i].Name);
            if (!entry.attributeSpecifier().Any(a => a.IDENT().GetText() == "numthreads"))
                edits[i].Replace(entry.Start.StartIndex, entry.Start.StartIndex, kernels[i].Threads + "\n");
        }

        string declarations = "";
        bool share = kernels.Count > 1 && kernels.All(k => !k.Named) &&
            TryShare(documents, edits, out declarations);
        return new Plan(kernels.Count > 1 && !share, share ? declarations : "",
            edits.Select(e => e.Apply()).ToArray());
    }

    private static bool TryShare(HlslTree.Document[] documents, HlslEdits[] edits, out string declarations)
    {
        declarations = "";
        var shared = new Dictionary<string, (string Text, int Rows, int Slot)>(StringComparer.Ordinal);
        var moved = new List<(int Kernel, HlslTree.Item Item)>();
        for (int i = 0; i < documents.Length; ++i)
        {
            var doc = documents[i];
            if (doc.Errors != 0 || doc.Nodes<PpLineContext>().Any()) return false;
            var items = HlslTree.Split(doc);
            if (items.Where(item => item.Kind == "func").ToArray() is not [{ Name: "CSMain" }]) return false;
            var local = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item.Kind is "func" or "semi") continue;
                string name;
                int rows = 0;
                var declaration = item.Node.declaration();
                if (declaration?.cbufferDecl() is { } cb)
                {
                    rows = ComputeBufferReflection.PositionalRows(cb, item.Register);
                    if (rows == 0) return false;
                    name = item.Name;
                }
                else if (declaration?.variableDecl()?.variableDeclaratorList().variableDeclarator() is [var variable] &&
                         variable.initializer() == null)
                {
                    name = variable.IDENT().GetText();
                }
                else return false;
                if (!local.Add(name)) return false;

                if (shared.TryGetValue(name, out var previous))
                {
                    // Incompatible resource types and samplers keep their original names and
                    // bindings through the same kernel-local defines used for named buffers.
                    if (rows == 0 || previous.Rows == 0)
                    {
                        if (previous.Text != item.Text) return false;
                    }
                    else if (previous.Slot != item.Register) return false;
                    else if (rows > previous.Rows) shared[name] = (item.Text, rows, item.Register);
                }
                else shared.Add(name, (item.Text, rows, item.Register));
                moved.Add((i, item));
            }
        }

        // Commit only after every declaration has a compatible owner.
        foreach (var (kernel, item) in moved) edits[kernel].Replace(item.Node, "");
        declarations = string.Join("\n", shared.Values.Select(item => item.Text));
        return true;
    }
}
