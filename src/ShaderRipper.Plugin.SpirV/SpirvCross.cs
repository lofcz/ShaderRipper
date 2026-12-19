using System;
using System.Collections.Generic;
using ShaderRipper.Plugins.Hlsl;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Silk.NET.SPIRV.Cross;

namespace ShaderRipper.Plugin.SpirV
{
    /// <summary>
    /// The SPIRV-Cross call sequence, wrapped so a failure is a null instead of an
    /// exception.
    ///
    /// The C API is used rather than the C++ interface: it has a stable ABI, so the
    /// same sequence works against whatever build of the native library is on the
    /// machine, and the handles are opaque pointers rather than vtables.  The context
    /// owns everything created from it -- the API exposes no per-compiler destroy --
    /// so one context is created per module and destroyed at the end.
    /// </summary>
    internal static unsafe class SpirvCross
    {
        private static readonly object Gate = new();
        private static Cross _api;
        private static string _loadError;

        /// <summary>The loaded API, or null when the native library is unavailable.</summary>
        public static Cross Api
        {
            get
            {
                lock (Gate)
                {
                    if (_api != null || _loadError != null) return _api;
                    try
                    {
                        // The binding loads the native library by bare name, and it
                        // probes the *entry* assembly's directory -- which belongs to
                        // the host, not to this plugin, so a plugin that ships its own
                        // native binary finds nothing.  Loading the file here by full
                        // path puts the module in the process first, after which the
                        // bare-name lookup succeeds by name alone.
                        PreloadNative();
                        _api = Cross.GetApi();
                    }
                    catch (Exception e) { _loadError = e.GetType().Name + ": " + e.Message; }
                    return _api;
                }
            }
        }

        /// <summary>
        /// Load this plugin's own copy of SPIRV-Cross, if it shipped one.
        ///
        /// NuGet puts the binary under <c>runtimes/&lt;rid&gt;/native</c> beside the
        /// plugin assembly.  A failure here is not reported: the binding's own probing
        /// may still succeed, and its error is the more useful one.
        /// </summary>
        private static void PreloadNative()
        {
            string assembly = typeof(SpirvCross).Assembly.Location;
            if (string.IsNullOrEmpty(assembly)) return;
            string root = Path.GetDirectoryName(assembly);
            if (string.IsNullOrEmpty(root)) return;

            string rid = RuntimeInformation.RuntimeIdentifier;
            string name = OperatingSystem.IsWindows() ? "spirv-cross.dll"
                        : OperatingSystem.IsMacOS() ? "libspirv-cross.dylib"
                        : "libspirv-cross.so";

            foreach (string candidate in new[]
                     {
                         Path.Combine(root, "runtimes", rid, "native", name),
                         Path.Combine(root, name),
                     })
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    if (NativeLibrary.TryLoad(candidate, out _)) return;
                }
                catch { }
            }
        }

        /// <summary>Why <see cref="Api"/> is null, or null when it loaded.</summary>
        public static string LoadError => _loadError;

        /// <summary>
        /// Translate one SPIR-V module to HLSL.
        ///
        /// <paramref name="names"/> supplies the resource names the module does not
        /// carry, and <paramref name="vertex"/> selects the attribute semantic table,
        /// because the two stages name their interfaces differently.
        /// Returns null when SPIRV-Cross rejects the module, with the reason in
        /// <paramref name="error"/>.
        /// </summary>
        public static string Compile(byte[] spirv, SpirvPayload names, bool vertex, out string error)
        {
            return Compile(spirv, names, vertex, null, out error);
        }

        /// <summary>
        /// Translate one SPIR-V module to HLSL, tagging a diagnostic dump with
        /// <paramref name="blobTag"/>.  See the other overload for the contract.
        /// </summary>
        public static string Compile(byte[] spirv, SpirvPayload names, bool vertex,
                                     string blobTag, out string error,
                                     IReadOnlyList<string> vertexAttributes = null,
                                     IReadOnlyList<string> vertexInterpolators = null)
        {
            error = null;
            Cross api = Api;
            if (api == null)
            {
                error = "SPIRV-Cross is unavailable (" + (LoadError ?? "unknown") + ")";
                return null;
            }
            if (spirv == null || spirv.Length < 20 || spirv.Length % 4 != 0)
            {
                error = "module is not a whole number of SPIR-V words";
                return null;
            }

            uint[] words = new uint[spirv.Length / 4];
            Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);

            Context* ctx = null;
            try
            {
                if (api.ContextCreate(&ctx) != Result.Success) { error = "ContextCreate failed"; return null; }

                ParsedIr* ir;
                if (api.ContextParseSpirv(ctx, ref words[0], (nuint)words.Length, &ir) != Result.Success)
                {
                    error = LastError(api, ctx);
                    return null;
                }

                Compiler* compiler;
                if (api.ContextCreateCompiler(ctx, Backend.Hlsl, ir, CaptureMode.Copy, &compiler) != Result.Success)
                {
                    error = LastError(api, ctx);
                    return null;
                }

                ApplyOptions(api, compiler);
                if (vertex)
                {
                    if (Environment.GetEnvironmentVariable("SHADERRIP_ATTRDBG") == "1")
                        Console.Error.WriteLine($"[attr] locations={string.Join(",", InputLocations(spirv))} table=[{string.Join(",", vertexAttributes ?? new List<string>())}]");
                    ApplyVertexAttributes(api, compiler, spirv, vertexAttributes);
                }
                else
                {
                    // The fragment's interpolators are Input variables too, and their
                    // locations are the vertex output's locations: one USC reflection
                    // table assigns both.  Applying the same GLSL-derived table maps
                    // each interpolator to the semantic the vertex wrote it under,
                    // which is what makes the stage link hold (the vertex now emits
                    // COLOR0; an unpatched fragment still declares TEXCOORD0 and
                    // Unity drops the draw).  The module's own OpName debug info --
                    // `vs_COLOR0` on the fragment side -- names the same stream, so
                    // it wins where present; the GLSL table fills the rest.
                    ApplyInterpolatorSemantics(api, compiler, spirv, vertexInterpolators);
                }

                byte* source;
                if (api.CompilerCompile(compiler, &source) != Result.Success)
                {
                    error = LastError(api, ctx);
                    return null;
                }

                string text = new string((sbyte*)source);
                text = SpirvHlsl.Rewrite(text, vertex, names?.Textures, CBufferNames(spirv, names),
                    vertexAttributes, vertexInterpolators);

                string debugDir = Environment.GetEnvironmentVariable("SHADERRIP_SPIRVDBG");
                if (!string.IsNullOrEmpty(debugDir))
                {
                    try
                    {
                        Directory.CreateDirectory(debugDir);
                        string tag = vertex ? "vs" : "ps";
                        File.WriteAllText(Path.Combine(debugDir,
                            $"{blobTag}_{tag}.hlsl"), text);
                    }
                    catch { }
                }
                return text;
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
                return null;
            }
            finally
            {
                if (ctx != null) api.ContextDestroy(ctx);
            }
        }

        private static string LastError(Cross api, Context* ctx)
        {
            try
            {
                string message = api.ContextGetLastErrorStringS(ctx);
                return string.IsNullOrEmpty(message) ? "SPIRV-Cross reported no reason" : message;
            }
            catch { return "SPIRV-Cross reported no reason"; }
        }

        /// <summary>
        /// Ask for shader model 5.0.
        ///
        /// The default is model 3, which rejects <c>roundEven</c> and the other
        /// rounding opcodes Unity's GLSL produces -- "roundEven is not supported in
        /// HLSL shader model 2/3" -- so most fragment modules fail to translate at the
        /// default.  5.0 is what the register-level output needs anyway.
        /// </summary>
        private static void ApplyOptions(Cross api, Compiler* compiler)
        {
            CompilerOptions* options;
            if (api.CompilerCreateCompilerOptions(compiler, &options) != Result.Success) return;
            api.CompilerOptionsSetUint(options, CompilerOption.HlslShaderModel, 50);
            api.CompilerOptionsSetBool(options, CompilerOption.HlslPointSizeCompat, 1);
            // Unity handles the render target convention. Keep authored
            // negations intact and ask the backend not to add another one.
            if (api.CompilerOptionsSetBool(options, CompilerOption.FlipVertexY, 0) != Result.Success)
                throw new InvalidOperationException("SPIRV-Cross could not disable the automatic Y flip.");
            api.CompilerInstallCompilerOptions(compiler, options);
        }

        /// <summary>
        /// Give the vertex inputs the semantics a mesh stream supplies.
        ///
        /// SPIR-V records only a location, and ShaderLab needs <c>POSITION</c>,
        /// <c>TEXCOORD0</c> and friends.  So each location is named explicitly, which
        /// also keeps them from shifting: SPIRV-Cross assigns its own generic
        /// <c>TEXCOORDn</c> to everything it was not told about, and naming only the
        /// first input offsets every later one by the number of names supplied.
        ///
        /// A sibling platform's table wins when there is one.  The GLSL build of the
        /// same shader spells every input's semantic in its own source
        /// (<c>in vec4 in_COLOR0;</c>), and both backends number locations in the same
        /// order, so that table is evidence and the positional guess below is not:
        /// binding location 1 to <c>TEXCOORD0</c> when the mesh streams a vertex
        /// color there is what turned every translation from a color-carrying slot
        /// into a blank render -- the fragment read a UV as its tint and multiplied
        /// by whatever lay in that stream.
        /// </summary>
        private static void ApplyVertexAttributes(Cross api, Compiler* compiler, byte[] spirv,
                                                  IReadOnlyList<string> vertexAttributes)
        {
            SortedSet<int> locations = InputLocations(spirv);
            if (locations.Count == 0) return;

            var pinned = new List<GCHandle>(locations.Count);
            var entries = new HlslVertexAttributeRemap[locations.Count];
            try
            {
                int i = 0;
                foreach (int location in locations)
                {
                    // The GLSL name list first: entry N is the declaration location N
                    // binds, and `in_COLOR0` says COLOR0 exactly.  The positional
                    // fallback only for a location the list does not cover.
                    string semantic = vertexAttributes != null &&
                                      location < vertexAttributes.Count
                        ? StructTools.SemanticOf(vertexAttributes[location]) ?? "TEXCOORD" + location
                        : location == 0 ? "POSITION" : "TEXCOORD" + (location - 1);
                    pinned.Add(GCHandle.Alloc(Encoding.ASCII.GetBytes(semantic + "\0"), GCHandleType.Pinned));
                    entries[i++] = new HlslVertexAttributeRemap
                    {
                        Location = (uint)location,
                        Semantic = (byte*)pinned[^1].AddrOfPinnedObject(),
                    };
                }

                fixed (HlslVertexAttributeRemap* p = entries)
                    api.CompilerHlslAddVertexAttributeRemap(compiler, p, (nuint)i);
            }
            finally
            {
                foreach (GCHandle handle in pinned) handle.Free();
            }
        }

        /// <summary>Every <c>Input</c> variable's location, ascending.</summary>
        private static SortedSet<int> InputLocations(byte[] spirv)
        {
            var result = new SortedSet<int>();
            uint[] words = new uint[spirv.Length / 4];
            Buffer.BlockCopy(spirv, 0, words, 0, spirv.Length);

            var inputs = new HashSet<uint>();
            var locations = new Dictionary<uint, int>();
            int at = 5;   // past the five-word header
            while (at < words.Length)
            {
                int op = (int)(words[at] & 0xFFFF);
                int wordCount = (int)(words[at] >> 16);
                if (wordCount <= 0) break;

                // OpVariable, storage class 1 = Input.
                if (op == 59 && wordCount >= 4 && words[at + 3] == 1) inputs.Add(words[at + 2]);
                // OpDecorate, decoration 30 = Location.
                if (op == 71 && wordCount >= 4 && words[at + 2] == 30) locations[words[at + 1]] = (int)words[at + 3];

                at += wordCount;
            }

            foreach (var kv in locations)
                if (inputs.Contains(kv.Key)) result.Add(kv.Value);
            return result;
        }

        /// <summary>
        /// The fragment's Input variables carry no semantic in SPIR-V -- just a
        /// location -- so SPIRV-Cross spells every interpolator TEXCOORDn and the
        /// stage link breaks against a vertex that wrote COLOR0.  The GLSL build's
        /// vertex `out` declarations are the surviving record: `vs_COLOR0` is the
        /// stream the vertex wrote, in the order the reflection table assigned
        /// locations, so declaration order maps location to semantic exactly as the
        /// attribute table does for the vertex stage.
        /// </summary>
        private static void ApplyInterpolatorSemantics(Cross api, Compiler* compiler, byte[] spirv,
                                                       IReadOnlyList<string> vertexAttributes)
        {
            SortedSet<int> locations = InputLocations(spirv);
            if (locations.Count == 0) return;

            var pinned = new List<GCHandle>(locations.Count);
            var entries = new HlslVertexAttributeRemap[locations.Count];
            try
            {
                int i = 0;
                foreach (int location in locations)
                {
                    string semantic = vertexAttributes != null &&
                                      location < vertexAttributes.Count
                        ? StructTools.SemanticOf(vertexAttributes[location]) ?? "TEXCOORD" + location
                        : "TEXCOORD" + location;
                    pinned.Add(GCHandle.Alloc(Encoding.ASCII.GetBytes(semantic + "\0"), GCHandleType.Pinned));
                    entries[i++] = new HlslVertexAttributeRemap
                    {
                        Location = (uint)location,
                        Semantic = (byte*)pinned[^1].AddrOfPinnedObject(),
                    };
                }

                fixed (HlslVertexAttributeRemap* p = entries)
                    api.CompilerHlslAddVertexAttributeRemap(compiler, p, (nuint)i);
            }
            finally
            {
                foreach (GCHandle handle in pinned) handle.Free();
            }
        }

        /// <summary>
        /// The constant-buffer names the payload recorded, keyed by the identifier
        /// SPIRV-Cross gave them.
        ///
        /// The module declares a block variable that points at a struct, and SPIRV-Cross
        /// spells the block <c>_&lt;structId&gt;_&lt;variableId&gt;</c> and each of its
        /// members <c>_&lt;variableId&gt;_m&lt;index&gt;</c>.  That is how the two tables
        /// are joined: the variable carries the descriptor the slot's register map names,
        /// and the member's <c>OpMemberDecorate</c> offset is the one the slot records
        /// for its name.
        ///
        /// A descriptor is not unique within a payload -- one shader has a parameter slot
        /// per keyword variant, and the variants do NOT agree: a shader that samples
        /// <c>_ScreenParams</c> in one branch and not another puts its first member at 0
        /// in one slot and at 16 in the next, so every name after it shifts.  Picking the
        /// first record with a matching descriptor therefore names the members from a
        /// different variant's layout, which is worse than leaving them unnamed: the
        /// names would point at the wrong bytes.  The record whose offsets actually line
        /// up with the module's is the one that belongs to it, so the candidates are
        /// scored and the best kept.
        /// </summary>
        private static Dictionary<string, string> CBufferNames(byte[] spirv, SpirvPayload names)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (names == null || names.Buffers.Count == 0) return map;

            foreach (var block in SpirvBlocks.Read(spirv).Values)
            {
                if (block.Set < 0 || block.Binding < 0) continue;

                CBufferRecord record = BestRecord(names.Buffers, block);
                if (record == null) continue;

                map[$"_{block.Struct}_{block.Variable}"] = record.Name;

                // Unity records some engine buffers with their size but no member
                // table -- `UnityPerDraw` is the common one -- so the members come
                // from the engine layout the host already carries, keyed by the row
                // each one starts at.  Only names the engine table actually has are
                // used; a row it does not describe keeps its positional name.
                foreach (var kv in block.MemberOffsets)
                {
                    CBufferMember member = record.Members.Find(m => m.Offset == kv.Value);
                    if (member != null)
                    {
                        map[$"_{block.Variable}_m{kv.Key}"] = member.Name;
                        continue;
                    }

                    var engine = Plugins.Platforms.EngineBuffers.At(record.Name, kv.Value / 16);
                    if (engine == null) continue;
                    map[$"_{block.Variable}_m{kv.Key}"] = engine.Value.Name;
                }
            }
            return map;
        }

        /// <summary>
        /// The recorded buffer that best explains this block.
        ///
        /// A descriptor alone is not enough to choose -- one payload carries a parameter
        /// slot per keyword variant and the variants disagree, so the record has to be
        /// the one whose layout the module actually has.  The test is a subset one: every
        /// member the record names must sit at an offset the module also has.  A record
        /// from a variant that shifted by a prefix fails it, because the offsets it names
        /// do not exist in this module at all, while the record that belongs to the
        /// module passes with every member it knows.
        ///
        /// The subset direction also lets a partly-recorded buffer contribute: Unity
        /// lists only <c>unity_MatrixVP</c> for <c>UnityPerFrame</c>, and naming that one
        /// member is right even though the other ten stay positional.  Requiring the
        /// module's offsets to all be covered instead threw the whole table away.
        ///
        /// Among the records that pass, the one naming the most members wins; ties go to
        /// the closer member count.  A record with NO members still names its block --
        /// Unity records <c>UnityPerDraw</c> as a size and nothing else -- so it ranks
        /// last rather than being skipped, and decides the name only when no record
        /// describes any member.  Null when nothing carries the descriptor.
        /// </summary>
        private static CBufferRecord BestRecord(List<CBufferRecord> records, SpirvBlock block)
        {
            if (block.MemberOffsets.Count == 0) return null;

            CBufferRecord best = null;
            int bestNamed = -1;
            int bestDistance = int.MaxValue;

            foreach (CBufferRecord record in records)
            {
                if (!record.HasBinding || record.Set != block.Set || record.Binding != block.Binding)
                    continue;

                bool fits = true;
                foreach (CBufferMember member in record.Members)
                {
                    if (block.MemberOffsets.ContainsValue(member.Offset)) continue;
                    fits = false;
                    break;
                }
                if (!fits) continue;

                int named = record.Members.Count;
                int distance = Math.Abs(record.Members.Count - block.MemberCount);
                if (best == null || named > bestNamed ||
                    (named == bestNamed && distance < bestDistance))
                {
                    best = record;
                    bestNamed = named;
                    bestDistance = distance;
                }
            }
            return best;
        }
    }
}
