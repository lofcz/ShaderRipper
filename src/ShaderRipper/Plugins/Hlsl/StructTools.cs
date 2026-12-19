using System;
using System.Collections.Generic;
using System.Linq;
using ShaderRipper.Emit;

namespace ShaderRipper.Plugins.Hlsl
{
    /// <summary>One member of an HLSL interface struct.</summary>
    /// <remarks>
    /// Plain fields rather than a record so a plugin compiled against an older minor
    /// keeps working when the host adds one.
    /// </remarks>
    public sealed class StructMember
    {
        /// <summary>Declared type, e.g. <c>float4</c>.</summary>
        public string Type { get; set; }

        /// <summary>Member name.</summary>
        public string Name { get; set; }

        /// <summary>D3D semantic after the colon, e.g. <c>TEXCOORD0</c>.</summary>
        public string Semantic { get; set; }

        /// <summary>Renders one member declaration line, without indentation.</summary>
        public override string ToString() => $"{Type} {Name} : {Semantic};";
    }

    /// <summary>
    /// Structural edits on emitted HLSL text, offered to plugins.
    ///
    /// A translator that produces interface structs of its own needs the same two
    /// operations the built-in SPIR-V route does: fold a vertex-output/pixel-input
    /// pair into one struct so the stages link, and rewrite a struct's semantics from
    /// a name table when the backend only recorded location numbers.  Both live here
    /// rather than in the plugin that happens to need them first, because a second
    /// backend (Metal, WebGPU) faces exactly the same shape.
    ///
    /// Everything is a pure function of its arguments -- no static state, no file
    /// access -- so it is safe to call concurrently from any number of translators.
    /// </summary>
    public static class StructTools
    {
        /// <summary>
        /// The full text of a struct declaration, or null when the text has none.
        ///
        /// The match is on the declaration head, so a name that is a prefix of
        /// another (<c>Foo</c> and <c>FooBar</c>) is not confused for the shorter one.
        /// </summary>
        public static string ReadStruct(string hlsl, string name)
        {
            if (string.IsNullOrEmpty(hlsl) || string.IsNullOrEmpty(name)) return null;
            var doc = HlslTree.Parse(hlsl);
            var decl = HlslSyntax.Structure(doc, name);
            return decl == null ? null : doc.Text(decl);
        }

        /// <summary>
        /// Replace a struct declaration with <paramref name="replacement"/>; an empty
        /// replacement deletes it.  Returns the input unchanged when the struct is not
        /// declared.
        /// </summary>
        public static string ReplaceStruct(string hlsl, string name, string replacement)
        {
            var doc = HlslTree.Parse(hlsl);
            var decl = HlslSyntax.Structure(doc, name);
            if (decl == null) return hlsl;
            var edits = new HlslEdits(hlsl);
            edits.Replace(decl, replacement ?? "");
            return edits.Apply();
        }

        /// <summary>
        /// The members of a struct declaration, in declaration order.  Only the
        /// <c>type name : semantic;</c> shape a translator emits is understood; a
        /// member without a semantic is skipped.
        /// </summary>
        public static IReadOnlyList<StructMember> Members(string structText)
        {
            var result = new List<StructMember>();
            if (string.IsNullOrEmpty(structText)) return result;
            var doc = HlslTree.Parse(structText);
            if (doc.Errors != 0) return result;
            foreach (var member in doc.Nodes<HlslParser.StructMemberContext>())
                if (member.semantic() != null && member.variableDeclarator().LBRACK().Length == 0)
                    result.Add(new StructMember
                    {
                        Type = doc.Text(member.fullySpecifiedType()),
                        Name = member.variableDeclarator().IDENT().GetText(),
                        Semantic = member.semantic().GetText()
                    });
            return result;
        }

        /// <summary>
        /// True when the semantic is D3D's own rather than an interpolator:
        /// <c>SV_Position</c> and the render targets sit outside the attribute
        /// numbering and must not consume a slot when a table is walked positionally.
        /// </summary>
        public static bool IsSystemSemantic(string semantic) =>
            semantic == "SV_Position" ||
            semantic == "SV_Target" ||
            (semantic != null && semantic.StartsWith("SV_Target", StringComparison.Ordinal));

        /// <summary>
        /// Rewrite the <c>: semantic</c> of the named struct's members from a
        /// positional table, leaving names and types alone.
        ///
        /// Each table entry is a declaration name in the source language
        /// (<c>in_COLOR0</c>, <c>vs_COLOR0</c>) and is mapped through
        /// <see cref="SemanticOf"/>.  System semantics are skipped and do not consume
        /// a table entry.  When the table runs out, the remaining members keep what
        /// they had -- guessing past the end would invent a binding.
        /// </summary>
        /// <param name="hlsl">Program text to rewrite.</param>
        /// <param name="structName">Struct to patch.</param>
        /// <param name="names">Source-language declaration names, in location order.</param>
        public static string PatchSemantics(string hlsl, string structName, IReadOnlyList<string> names)
        {
            if (string.IsNullOrEmpty(hlsl) || names == null || names.Count == 0) return hlsl;
            var doc = HlslTree.Parse(hlsl);
            var decl = HlslSyntax.Structure(doc, structName);
            if (decl == null || decl.structBody().ppLine().Length > 0) return hlsl;
            var edits = new HlslEdits(hlsl);
            int location = 0;
            foreach (var member in decl.structBody().structMember())
            {
                if (member.semantic() is not { } current || IsSystemSemantic(current.GetText())) continue;
                if (location >= names.Count) break;
                string semantic = SemanticOf(names[location++]);
                if (semantic != null) edits.Replace(current, semantic);
            }
            return edits.Apply();
        }

        /// <summary>
        /// The D3D semantic a source-language declaration name stands for:
        /// <c>in_POSITION0</c> / <c>vs_POSITION0</c> is POSITION, <c>in_COLOR0</c> is
        /// COLOR0, <c>vs_TEXCOORD1</c> is TEXCOORD1.  Null for a name whose stem is
        /// not one this understands, so the caller keeps the original spelling.
        /// </summary>
        public static string SemanticOf(string sourceName)
        {
            if (sourceName == null) return null;
            int separator = sourceName.IndexOf('_');
            if (separator <= 0 || sourceName[..separator] is not ("in" or "vs" or "out" or "ps")) return null;
            int end = sourceName.Length;
            while (end > separator + 1 && char.IsAsciiDigit(sourceName[end - 1])) end--;
            string stem = sourceName[(separator + 1)..end].ToUpperInvariant();
            string idx = end < sourceName.Length ? sourceName[end..] : "0";
            return stem switch
            {
                "POSITION" => "POSITION",
                "COLOR" => "COLOR" + idx,
                "NORMAL" => "NORMAL",
                "TANGENT" => "TANGENT",
                "TEXCOORD" => "TEXCOORD" + idx,
                _ => null,
            };
        }

        /// <summary>Outcome of <see cref="MergeInterface"/>.</summary>
        public sealed class InterfaceMerge
        {
            /// <summary>The rewritten vertex program, or null when no merge happened.</summary>
            public string Vertex { get; init; }

            /// <summary>The rewritten fragment program, or null when no merge happened.</summary>
            public string Fragment { get; init; }

            /// <summary>Name of the merged struct, once it exists.</summary>
            public string StructName { get; init; }

            /// <summary>True when both programs were rewritten.</summary>
            public bool Merged => Vertex != null && Fragment != null;

            /// <summary>The input pair, for a caller that wants to leave it alone.</summary>
            public static readonly InterfaceMerge Unchanged = new();
        }

        /// <summary>
        /// Fold a vertex-output / pixel-input struct pair into one struct so the two
        /// stages link.
        ///
        /// Unity's pixel-stage link needs the vertex's output members and the
        /// fragment's input members declared as one shape carrying
        /// <c>SV_Position</c>; a pair of separate declarations with the same bytes
        /// does not bind, and the material then draws nothing with no compile error.
        /// The two programs also name their copies independently -- the vertex calls
        /// its colour <c>vs_134</c>, the fragment <c>ps_22</c> -- so the merge keeps
        /// the vertex's spelling and rewrites the fragment's
        /// <c>parameter.&lt;name&gt;</c> accesses.
        ///
        /// The fragment normally reads a subset of what the vertex writes (a vertex
        /// program emits interpolators a keyword-off path never consumes), so the
        /// merge keeps the vertex's full member list and matches each fragment member
        /// to the vertex member with the same semantic.  It declines (returns
        /// <see cref="InterfaceMerge.Unchanged"/>) when a fragment member has no vertex
        /// counterpart: that reads an interpolator the vertex never writes, which no
        /// spelling of the merged struct could fix.
        /// </summary>
        /// <param name="vertex">Vertex program text.</param>
        /// <param name="fragment">Fragment program text.</param>
        /// <param name="vertexOutput">Name of the vertex's output struct.</param>
        /// <param name="pixelInput">Name of the pixel's input struct.</param>
        /// <param name="mergedName">Name for the merged struct.</param>
        /// <param name="parameter">Parameter name both entries use.</param>
        public static InterfaceMerge MergeInterface(string vertex, string fragment,
            string vertexOutput, string pixelInput, string mergedName = "v2f",
            string parameter = "stage_input") =>
            Merge(HlslTree.Parse(vertex), HlslTree.Parse(fragment), vertexOutput, pixelInput, mergedName, null, null);

        // A combined program shares the vertex declaration and may need a distinct pixel output type.
        internal static InterfaceMerge Merge(HlslTree.Document vs, HlslTree.Document ps, string vertexOutput,
            string pixelInput, string mergedName, string pixelOutput, string outputName)
        {
            string vertex = vs.Source;
            var vsOut = HlslSyntax.Structure(vs, vertexOutput);
            var psIn = HlslSyntax.Structure(ps, pixelInput);
            var output = pixelOutput == null ? null : HlslSyntax.Structure(ps, pixelOutput);
            if (vsOut == null || psIn == null || (pixelOutput != null && output == null) ||
                vs.Nodes<HlslParser.StructDeclContext>().Any(s => s.IDENT().GetText() == mergedName) ||
                ps.Nodes<HlslParser.StructDeclContext>().Any(s => s.IDENT().GetText() == mergedName ||
                    s.IDENT().GetText() == outputName)) return InterfaceMerge.Unchanged;

            // Conditional layouts, arrays and ambiguous semantics need preprocessor or type information.
            foreach (var decl in new[] { vsOut, psIn })
                if (decl.structBody().ppLine().Length != 0 || decl.structBody().structMember().Any(
                    m => m.semantic() == null || m.variableDeclarator().LBRACK().Length > 0))
                    return InterfaceMerge.Unchanged;

            var bySemantic = new Dictionary<string, HlslParser.StructMemberContext>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in vsOut.structBody().structMember())
                if (!bySemantic.TryAdd(m.semantic().GetText(), m)) return InterfaceMerge.Unchanged;
            var rename = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var m in psIn.structBody().structMember())
            {
                if (!bySemantic.TryGetValue(m.semantic().GetText(), out var target) ||
                    target.fullySpecifiedType().typeSpecifier().GetText() != m.fullySpecifiedType().typeSpecifier().GetText() ||
                    !rename.TryAdd(m.variableDeclarator().IDENT().GetText(), target.variableDeclarator().IDENT().GetText()))
                    return InterfaceMerge.Unchanged;
            }

            // Reuse the vertex layout including qualifiers, comments and ordering.
            var head = vsOut.IDENT().Symbol;
            string merged = vertex[vsOut.Start.StartIndex..head.StartIndex] + mergedName +
                vertex[(head.StopIndex + 1)..(vsOut.Stop.StopIndex + 1)];
            string vsText = HlslSyntax.RewriteInterface(vs, vsOut, mergedName, merged);
            var comments = ps.Tokens.GetTokens().Where(token =>
                token.TokenIndex > psIn.Start.TokenIndex && token.TokenIndex < psIn.Stop.TokenIndex &&
                token.Type is HlslLexer.LINE_COMMENT or HlslLexer.BLOCK_COMMENT).Select(token => token.Text + "\n");
            string psText = HlslSyntax.RewriteInterface(ps, psIn, mergedName,
                string.Concat(comments) + (output == null ? merged : ""), rename, output, outputName);

            return new InterfaceMerge
            {
                Vertex = vsText,
                Fragment = psText,
                StructName = mergedName,
            };
        }
    }
}
