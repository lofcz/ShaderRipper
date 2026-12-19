using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ShaderRipper.Ast;
using ShaderRipper.Data;
using ShaderRipper.Emit;
using ShaderRipper.Game;

namespace ShaderRipper.Plugin.Compute
{
    /// <summary>
    /// ComputeShader -&gt; <c>.compute</c>.
    ///
    /// A compute shader is not a ShaderLab document: there is no Properties block,
    /// no render state and no pass, because the engine dispatches a kernel by name
    /// rather than drawing geometry with it.  The output form is therefore the
    /// <c>.compute</c> file Unity's compute pipeline expects -- the keyword pragmas,
    /// then one <c>[numthreads(x, y, z)]</c> entry point per kernel.
    ///
    /// The translation itself is the same DXBC route a pass takes; only the wrapper
    /// differs.  A kernel is <c>cs_5_0</c>, which the existing emitter already reads,
    /// so this class is bookkeeping: which kernel, which keywords, which platform.
    /// </summary>
    internal static class ComputeExport
    {
        /// <summary>
        /// Write one compute shader using the first variant with readable kernels.
        /// </summary>
        /// <param name="asset">The parsed ComputeShader.</param>
        /// <param name="name">The shader's own name, for log lines and notes.</param>
        /// <param name="rel">Output path relative to <paramref name="outDir"/>, as claimed.</param>
        /// <param name="outDir">Root of the export tree.</param>
        /// <param name="shaderLab">Write the deliverable; the same switch the Shader route uses.</param>
        /// <param name="origAsm">
        /// Also write each kernel's disassembly beside the <c>.compute</c>, the same
        /// way a pass does with <c>--orig-asm</c>.
        /// </param>
        /// <param name="s">Counters to add to.</param>
        public static void Export(ComputeShaderAsset asset, string name, string rel, string outDir,
                                  bool shaderLab, bool origAsm, GameExport.Stats s)
        {
            // A ComputeShader's `targetRenderer` does not use the Shader's platform
            // numbering, so an id cannot be trusted to say what the payload is.  The
            // variants are therefore tried in asset order and the first one whose
            // programs turn out to be compute DXBC is the one written.
            foreach (var candidate in asset.Variants)
            {
                var attempt = TryExport(asset, name, rel, outDir, shaderLab, origAsm, s, candidate);
                if (attempt != 0) return;
            }

            s.Skipped++;
            s.Notes.Add($"{name}: no compute variant this build can translate");
        }

        /// <summary>
        /// Translate one platform's variants.  Returns the number of kernels written,
        /// or 0 when this backend's payloads did not turn out to be compute programs
        /// -- which is how the caller learns to try the next backend.
        /// </summary>
        private static int TryExport(ComputeShaderAsset asset, string name, string rel, string outDir,
                                     bool shaderLab, bool origAsm, GameExport.Stats s,
                                     ComputeVariant chosen)
        {
            // A kernel with keyword variants appears once per variant in the asset's
            // kernel array, so the same name can occur a dozen times.  A `.compute`
            // declares each kernel once, so the first program per name is the one
            // that becomes its entry point.
            var byName = new List<ComputeKernel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var k in chosen.Kernels)
                if (seen.Add(k.Name)) byName.Add(k);

            var kernels = new List<ComputeKernelText>();
            foreach (var kernel in byName)
            {
                var text = TranslateKernel(name, kernel, s);
                if (text != null) kernels.Add(text);
            }
            if (kernels.Count == 0) return 0;

            string full = Path.Combine(outDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? outDir);

            if (origAsm)
            {
                string dir = Path.Combine(Path.GetDirectoryName(full) ?? outDir,
                                          Path.GetFileNameWithoutExtension(full));
                Directory.CreateDirectory(dir);
                foreach (var k in kernels)
                    if (k.Asm != null)
                    {
                        string stem = Path.Combine(dir, SafeName(k.Name));
                        File.WriteAllText(stem + ".orig.asm", k.Asm);
                        // The same container the pass route writes: the program as
                        // shipped, with the RDEF Unity strips rebuilt from the
                        // reflection the kernel's declarations came from.
                        File.WriteAllBytes(stem + ".orig.dxbc",
                                           k.Reflection.Complete(k.Code, "cs", k.Profile) ?? k.Code);
                    }
            }

            if (shaderLab)      // the same switch the .shader route uses: write the deliverable
            {
                GameExport.WarnIfForeign(full, name);
                File.WriteAllText(full, ShaderLab.WithoutRegisterBindings(Wrap(name, kernels, asset, chosen)));
                s.Emitted++;
                Log.Info(name, rel, Plugins.PlatformCatalog.Get(chosen.Platform).Name);
            }
            return kernels.Count;
        }

        private sealed class ComputeKernelText
        {
            public string Name = "";
            public int[] ThreadGroup = Array.Empty<int>();
            public string Hlsl = "";
            public string Asm;
            /// <summary>The program's own container, what <c>--orig-asm</c> writes out.</summary>
            public byte[] Code;
            /// <summary>The profile the program was compiled for (<c>cs_5_0</c>).</summary>
            public string Profile = "";
            /// <summary>What the kernel declares, for the container's rebuilt RDEF.</summary>
            public DxbcReflection Reflection = new();
            public bool HasNamedBuffers;
            /// <summary>How many keyword variants the build made of this kernel.</summary>
            public int VariantCount = 1;
        }

        /// <summary>
        /// The kernel's reflection with the asset's own member names in place of the
        /// positional ones.
        ///
        /// A compute program carries no parameter blob, so the emitter sees
        /// `CB0 { float4 cb0[N]; }` and names it that way; the ComputeShader asset does
        /// carry the members, which is what <see cref="ComputeBufferReflection"/>
        /// rewrites the body with.  The container's RDEF has to describe the same
        /// buffer the file does, or a reader would name the rows differently from the
        /// code that reads them.
        /// </summary>
        private static DxbcReflection KernelReflection(HlslEmitter.Result emitted,
                                                       IReadOnlyDictionary<int, AssetConstantBuffer> buffers)
        {
            foreach (var (register, asset) in buffers)
            {
                var cb = emitted.Reflection.Buffers.FirstOrDefault(b => b.Register == register);
                if (cb == null || asset.Members.Count == 0) continue;

                var members = new List<DxbcReflection.Member>();
                foreach (var m in asset.Members.OrderBy(x => x.Offset))
                {
                    string scalar = m.Type switch { 0 => "float", 2 => "int", 5 => "uint", _ => null };
                    if (scalar == null || string.IsNullOrEmpty(m.Name)) continue;
                    bool array = m.ArraySize > 0;
                    int rows = m.RowCount > 1 ? m.RowCount : 1;
                    int width = Math.Clamp(m.Dim, 1, 4);
                    members.Add(new DxbcReflection.Member
                    {
                        Name = m.Name,
                        Type = array || rows > 1 ? scalar + "4" : scalar + (width > 1 ? width.ToString() : ""),
                        Offset = m.Offset,
                        Size = array ? m.ArraySize * 16 : rows > 1 ? rows * 16 : width * 4,
                        Rows = array ? m.ArraySize : rows,
                        IsArray = array || rows > 1,
                        Matrix = rows > 1,
                    });
                }
                if (members.Count == 0) continue;
                cb.Members.Clear();
                cb.Members.AddRange(members);
                DxbcReflection.FillGaps(cb);
            }
            return emitted.Reflection;
        }

        private static ComputeKernelText TranslateKernel(string shaderName, ComputeKernel kernel, GameExport.Stats s)
        {
            // A kernel is a single entry point in one `.compute` file, so the base
            // program is what gets translated.  Further programs are the same kernel
            // recompiled under keywords, and reproducing those needs the guards the
            // asset no longer stores -- the base body plus the keyword pragmas is
            // what the build's data actually supports.
            //
            // The platform is not handed in: a ComputeShader's variant table is
            // keyed by a renderer id this build does not have a table for, so which
            // variant holds the DXBC is answered by the first kernel that decodes.
            // Every failure here is silent; the caller counts what came back.
            foreach (var program in kernel.Programs)
            {
                var disassembly = BlobTool.Disassemble(program.Code);
                if (disassembly == null) continue;

                try
                {
                    var module = Module.Read(disassembly);
                    // Not a compute container: a kernel's code is cs_*, and treating
                    // anything else as one would emit a fragment body under a numthreads
                    // attribute.
                    if (module.Code.Count == 0 || module.Stage is not "cs") continue;

                    var r = HlslEmitter.Emit(module, standalone: true);
                    var (hlsl, restored) = ComputeBufferReflection.Apply(r.Hlsl, program.ConstantBuffers);
                    s.Programs++;
                    s.Disassembled++;
                    s.Translated++;
                    return new ComputeKernelText
                    {
                        Name = kernel.Name,
                        // The thread-group size comes from `dcl_thread_group`, which is
                        // what the program actually declares.  The asset's own
                        // `threadGroupSize` field read as 1,1,1 on a kernel whose
                        // disassembly says 64,1,1 -- the compiled value is authoritative.
                        ThreadGroup = module.ThreadGroup.Length == 3 ? module.ThreadGroup
                                                                     : kernel.ThreadGroupSize,
                        Hlsl = hlsl,
                        Asm = disassembly.Text,
                        Code = program.Code,
                        Profile = r.Profile,
                        Reflection = KernelReflection(r, program.ConstantBuffers),
                        HasNamedBuffers = restored,
                        VariantCount = kernel.Programs.Count,
                    };
                }
                catch (Exception e) when (e is IndexOutOfRangeException ||
                                          e is ArgumentOutOfRangeException ||
                                          e is NullReferenceException ||
                                          e is InvalidOperationException)
                {
                    // One kernel the translator cannot read must not take the whole
                    // compute shader down: the other kernels of the same asset are
                    // independent programs, and the note says which one was lost.
                    s.Skipped++;
                    s.Notes.Add($"{shaderName}/{kernel.Name}: {e.Message}");
                    continue;
                }
            }
            return null;
        }

        /// <summary>
        /// Assemble the <c>.compute</c> document: pragmas, then every kernel.
        ///
        /// A <c>.compute</c> file has no ShaderLab around it, so the per-kernel bodies
        /// are concatenated with their own <c>[numthreads]</c> attribute and the pragma
        /// block up top.
        ///
        /// Positional declarations can be shared. Reflected buffers are scoped to
        /// their kernel because different kernels can bind different layouts at b0.
        /// </summary>
        private static string Wrap(string name, List<ComputeKernelText> kernels,
                                   ComputeShaderAsset asset, ComputeVariant variant)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("// Reconstructed compute shader by ShaderRipper\n");
            sb.Append("// backend: ").Append(Plugins.PlatformCatalog.Get(variant.Platform).Name)
              .Append(" / ").Append(variant.Platform).Append('\n');

            if (asset.LocalKeywords.Count > 0)
                sb.Append("#pragma multi_compile_local __ ")
                  .Append(string.Join(" ", asset.LocalKeywords)).Append('\n');
            if (asset.GlobalKeywords.Count > 0)
                sb.Append("#pragma multi_compile __ ")
                  .Append(string.Join(" ", asset.GlobalKeywords)).Append('\n');
            // Unity's compute pipeline dispatches by kernel name, and the name only
            // exists for it if a `#pragma kernel` line declares it.  One line per
            // kernel, before any body.
            var plan = ComputeHlsl.Prepare(kernels.Select(k => new ComputeHlsl.Kernel(
                SafeName(k.Name), Threads(k), k.Hlsl, k.HasNamedBuffers)).ToList());
            bool separateKernels = plan.Isolated;
            string kernelDefine = "SHADERRIPPER_KERNEL_";
            if (separateKernels)
                while (asset.LocalKeywords.Concat(asset.GlobalKeywords)
                            .Any(keyword => keyword.StartsWith(kernelDefine, StringComparison.Ordinal)))
                    kernelDefine += "_";
            for (int i = 0; i < kernels.Count; i++)
            {
                sb.Append("#pragma kernel ").Append(SafeName(kernels[i].Name));
                if (separateKernels) sb.Append(' ').Append(kernelDefine).Append(i);
                sb.Append('\n');
            }
            sb.Append('\n');

            if (plan.Declarations.Length > 0) sb.Append(plan.Declarations).Append("\n\n");
            for (int i = 0; i < plan.Bodies.Length; ++i)
            {
                if (separateKernels) sb.Append("#if defined(").Append(kernelDefine).Append(i).Append(")\n");
                sb.Append(plan.Bodies[i]).Append('\n');
                if (separateKernels) sb.Append("#endif\n\n");
            }
            return sb.ToString();
        }

        /// <summary>The <c>[numthreads(x, y, z)]</c> attribute a kernel declared.</summary>
        private static string Threads(ComputeKernelText k) =>
            "[numthreads(" +
            string.Join(", ", k.ThreadGroup.Length == 3 ? k.ThreadGroup : new[] { 1, 1, 1 }) +
            ")]";

        /// <summary>An HLSL identifier derived from a kernel name.</summary>
        private static string SafeName(string name)
        {
            var sb = new System.Text.StringBuilder(name.Length + 1);
            for (int i = 0; i < (name ?? "").Length; i++)
            {
                char c = name[i];
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            }
            string s = sb.ToString();
            if (s.Length == 0) s = "Kernel";
            if (char.IsDigit(s[0])) s = "K" + s;
            return s;
        }
    }
}
