using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Antlr4.Runtime;
using Antlr4.Runtime.Tree;

namespace ShaderRipper.Emit
{
    /// <summary>
    /// GLSL -> HLSL, read with <c>Glsl.g4</c>.
    ///
    /// Unity stores the HLSLcc output for its GL platforms, so the input is already a
    /// register-style transliteration: one statement per line, <c>u_xlatN</c>
    /// temporaries, stage built-ins named <c>in_*</c>/<c>vs_*</c>/<c>gl_*</c>.  That
    /// makes a straight transliteration faithful -- the work is renaming and choosing
    /// the right sampling form, not recovering intent.
    ///
    /// The output keeps the same register-level, compilable style as the DXBC side.
    /// </summary>
    internal sealed partial class GlslTranslator
    {
        public sealed class Result
        {
            public string Hlsl = "";
            public int ParseErrors;
            public int Todo;
            public List<string> Missing = new();
        }

        private readonly string _src;
        private readonly bool _vertex;
        private readonly Dictionary<string, string> _samplerKind = new(StringComparer.Ordinal);
        private readonly HashSet<string> _matrixColumns = new(StringComparer.Ordinal);
        private readonly HashSet<string> _packedMatrixArrays = new(StringComparer.Ordinal);
        private readonly HashSet<string> _arrays = new(StringComparer.Ordinal);
        private readonly Dictionary<GlslParser.StatementContext, string> _statementEdits = new();
        /// <summary>
        /// Is this a name Unity synthesises for a texture property?
        ///
        /// A <c>2D</c> property <c>&lt;name&gt;</c> implies <c>&lt;name&gt;_ST</c>
        /// (scale/offset), <c>&lt;name&gt;_TexelSize</c> and <c>&lt;name&gt;_HDR</c>,
        /// carried in the same material constant buffer.  A payload reads them
        /// directly and they are never listed in the Properties block, so without this
        /// they stay bare globals and read zero.
        /// </summary>
        private bool IsPropertyDerived(string name)
        {
            foreach (string suffix in new[] { "_ST", "_TexelSize", "_HDR" })
            {
                if (!name.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (_props.Contains(name[..^suffix.Length])) return true;
            }
            return false;
        }

        private bool IsEngineName(string name)
        {
            if (ProbeVolume.ContainsKey(name)) return true;
            // The names in `NeedsLocalDeclaration` are engine uploads the include
            // chain does not declare.  They belong in the ENGINE branch -- not in
            // `UnityPerMaterial`, which is the buffer the MATERIAL fills -- and the
            // local declaration comes from `EngineBuiltins` below.  Putting them in
            // UnityPerMaterial made the merged file declare them twice
            // ("redefinition of 'unity_ProbeVolumeParams'").
            if (NeedsLocalDeclaration.Contains(name)) return true;
            if (_props.Contains(name)) return false;
            if (IsPropertyDerived(name)) return false;
            if (name.StartsWith("unity_", StringComparison.Ordinal)) return true;
            if (name.StartsWith("glstate_", StringComparison.Ordinal)) return true;
            return UnityEngineOnly.Contains(name);
        }

        /// <summary>
        /// Engine names Unity uploads but the default include chain does not
        /// declare.  Emitting a local copy is what the DXBC route does with an
        /// unnamed `$Globals` member, and it is the only way the name exists.
        ///
        /// `UnityCG.cginc` includes `UnityShaderVariables.cginc` (most `unity_*`
        /// matrices, `_Time`, `_ScreenParams`, `_ProjectionParams`) but NOT
        /// `UnityLightingCommon.cginc`, and it guards the probe-volume block behind
        /// `UNITY_LIGHT_PROBE_PROXY_VOLUME`, which defaults to 0.
        /// </summary>
        private static readonly HashSet<string> NeedsLocalDeclaration = new(StringComparer.Ordinal)
        {
            "_LightColor0", "_LightColor1", "_LightColor2", "_LightColor3",
            "_SpecColor", "_LightTexture0", "_LightTextureB0", "_LightMatrix0",
            "unity_WorldToLight", // AutoLight.cginc is not part of UnityCG.cginc.
            "_ShadowMapTexture", "_ShadowOffsets0", "_ShadowOffsets1",
            "_ShadowOffsets2", "_ShadowOffsets3",
            // URP-era matrices the payload references but `UnityShaderVariables`
            // never declares -- it ships `unity_MatrixV/P/VP` and the derived
            // `unity_MatrixMV/MVP`, but no inverse-VP.  Engine uploads either way,
            // so they take the local-declaration path like the light names.
            "unity_MatrixInvVP", "unity_MatrixInvP",
        };

        /// <summary>
        /// Engine-filled scalars and vectors that do not carry the `unity_` prefix.
        /// Every one of these is declared by `UnityShaderVariables.cginc` and
        /// uploaded per camera/frame by the engine.
        /// </summary>
        private static readonly HashSet<string> UnityEngineOnly = new(StringComparer.Ordinal)
        {
            "_Time", "_SinTime", "_CosTime", "_DeltaTime", "_ProjectionParams",
            "_ScreenParams", "_ZBufferParams", "_OrthoParams", "_WorldSpaceCameraPos",
            "_WorldSpaceLightPos0", "_LightColor0", "_SpecColor",
            "_LightPositionRange", "_LightProjectionParams", "_LightShadowData",
            "_LightSplitsNear", "_LightSplitsFar",
            "_LightTexture0", "_LightTextureB0", "_LightMatrix0",
            "_ShadowMapTexture", "_ShadowOffsets0", "_ShadowOffsets1",
            "_ShadowOffsets2", "_ShadowOffsets3",
            "unity_ObjectToWorld", "unity_WorldToObject",
        };

        /// <summary>
        /// Engine names <c>UnityShaderVariables.cginc</c> / <c>UnityLightingCommon.cginc</c>
        /// declare UNCONDITIONALLY, so a payload cbuffer member of the same name is a
        /// redefinition of the include's copy once <c>UnityCG.cginc</c> is included.
        ///
        /// This is deliberately a whitelist read off the include file, not "any
        /// <c>unity_</c> name": the stereo matrices live behind
        /// <c>USING_STEREO_MATRICES</c>, the probe-volume block behind
        /// <c>UNITY_LIGHT_PROBE_PROXY_VOLUME</c>, and URP-only names
        /// (<c>unity_LightData</c>) are not in the CGIncludes at all -- dropping
        /// those from the payload block left the identifier undeclared.
        /// </summary>
        private static readonly HashSet<string> IncludeDeclared = new(StringComparer.Ordinal)
        {
            // UnityPerDraw (UnityShaderVariables.cginc, no guard)
            "unity_ObjectToWorld", "unity_WorldToObject", "unity_LODFade",
            "unity_WorldTransformParams", "unity_RenderingLayer",
            // the per-frame matrices and camera block
            "unity_MatrixV", "unity_MatrixP", "unity_MatrixVP",
            "unity_MatrixInvV", "unity_MatrixMV", "unity_MatrixMVP",
            "unity_MatrixTMV", "unity_MatrixITMV",
            "glstate_matrix_projection", "glstate_matrix_transpose_modelview0",
            "unity_WorldToCamera", "unity_CameraToWorld",
            "unity_CameraProjection", "unity_CameraInvProjection",
            "unity_WorldToShadow",
            "_LightPositionRange", "_LightProjectionParams", "_LightShadowData",
            "_LightSplitsNear", "_LightSplitsFar",
            "unity_DynamicLightmap_HDR",
            // Lighting, shadow and fog declarations in UnityShaderVariables.cginc.
            "_WorldSpaceLightPos0", "unity_4LightPosX0", "unity_4LightPosY0", "unity_4LightPosZ0",
            "unity_4LightAtten0", "unity_LightColor", "unity_LightPosition", "unity_LightAtten",
            "unity_SpotDirection", "unity_OcclusionMaskSelector", "unity_ShadowSplitSpheres",
            "unity_ShadowSplitSqRadii", "unity_LightShadowBias", "unity_ShadowFadeCenterAndType",
            "unity_FogColor", "unity_FogParams", "unity_CameraWorldClipPlanes",
            // per-frame scalars and vectors
            "_Time", "_SinTime", "_CosTime", "_DeltaTime",
            "_ProjectionParams", "_ScreenParams", "_ZBufferParams", "_OrthoParams",
            "_WorldSpaceCameraPos", "unity_DeltaTime", "unity_OrthoParams",
            // UnityPerFrame (UnityShaderVariables.cginc, unconditional inside the
            // block).  `unity_StereoEyeIndex` is the one member the file guards,
            // but it guards it with USING_STEREO_MATRICES -- the branch that turns
            // the same name into a macro over a stereo array -- so the name is
            // declared on both sides of the condition and dropping it here is safe
            // either way.
            "glstate_lightmodel_ambient", "unity_AmbientSky", "unity_AmbientEquator",
            "unity_AmbientGround", "unity_IndirectSpecColor",
            "unity_StereoEyeIndex", "unity_ShadowColor",
            // spherical harmonics block (unconditional, `half4` there)
            "unity_SHAr", "unity_SHAg", "unity_SHAb",
            "unity_SHBr", "unity_SHBg", "unity_SHBb", "unity_SHC",
            // UnityShaderVariables.cginc reflection-probe block: `SpecCube0` is a
            // TextureCube via UNITY_DECLARE_TEXCUBE, the rest plain float4.
            "unity_SpecCube0", "unity_SpecCube1",
            "unity_SpecCube0_HDR", "unity_SpecCube1_HDR",
            "unity_SpecCube0_BoxMax", "unity_SpecCube0_BoxMin",
            "unity_SpecCube0_ProbePosition",
            "unity_SpecCube1_BoxMax", "unity_SpecCube1_BoxMin",
            "unity_SpecCube1_ProbePosition",
            "unity_LightmapST", "unity_DynamicLightmapST",
            "unity_ProbesOcclusion",
        };

        /// <summary>
        /// CBUFFER NAMES the include chain declares.  A payload block of the same
        /// name cannot be kept in any form -- even with disjoint members it is a
        /// "Duplicate constant buffer declaration" -- so its non-include members
        /// are demoted to plain globals at the block's position.
        /// </summary>
        private static readonly HashSet<string> IncludeCbufferNames = new(StringComparer.Ordinal)
        {
            "UnityPerDraw", "UnityPerDrawRare", "UnityPerCamera", "UnityPerCameraRare",
            "UnityPerFrame", "UnityFog", "UnityLighting", "UnityLightingOld",
            "UnityLightmaps", "UnityProbeVolume", "UnityReflectionProbes",
            "UnityShadows", "UnityStereoGlobals", "UnityStereoEyeIndex",
        };

        private readonly List<(string type, string name)> _ins = new();
        private readonly List<(string type, string name)> _outs = new();
        /// <summary>
        /// Interpolators this stage writes (vertex) or reads (fragment).
        ///
        /// The vertex payload declares them <c>out</c> and the fragment payload
        /// declares the same names <c>in</c>; after the <c>vs_foo</c> -&gt; <c>foo</c>
        /// mapping both sides spell them identically.  Treating them as plain
        /// locals -- which is what the prefix-mapping alone used to do -- leaves the
        /// fragment reading a zero-initialised variable while the vertex's value is
        /// thrown away at `return`.  On a sprite shader that is an alpha of 0, i.e.
        /// completely invisible.
        /// </summary>
        private readonly List<(string type, string name, string semantic)> _varyingOut = new();
        private readonly List<(string type, string name, string semantic)> _varyingIn = new();
        private readonly ShadowDepth _depth = new();

        /// <summary>
        /// Names the shader's Properties block declares.  A uniform in this set is a
        /// material property and has to live in `UnityPerMaterial`; anything else
        /// the engine owns is left to the include chain.
        /// </summary>
        private readonly HashSet<string> _props;

        /// <summary>
        /// This stage's body calls <c>TRANSFORM_TEX</c>, so the merged file has to
        /// define the macro.  See <see cref="TransformTexChain"/>.
        /// </summary>
        internal bool _usedTransformTex;

        /// <summary>
        /// This stage's body calls <c>UnityObjectToClipPos</c>, another macro from
        /// <c>UnityCG.cginc</c>.  A folded vertex transform spells it, and the include
        /// has to come in for it just as it does for <c>TRANSFORM_TEX</c>.
        /// </summary>
        internal bool _usedClipPos;

        /// <summary>
        /// The varying's interpolator semantic.
        ///
        /// The name usually carries the answer: HLSLcc names a varying after the D3D
        /// semantic it was fed, and the translator keeps that stem -- `vs_COLOR0`
        /// becomes `color0`, `vs_TEXCOORD1` becomes `texcoord1`.  Reading the stem
        /// back puts the colour on `COLOR0`, where Unity's sprite mesh stream feeds
        /// it; allocating `TEXCOORD0` for it instead bound the colour to the UV
        /// stream, and a fragment that multiplied by its `color0` then read zeroes
        /// where the mesh had no second UV -- fully transparent geometry.
        ///
        /// A name that says nothing (HLSLcc's `vs_1` style) falls back to positional
        /// allocation: the next TEXCOORD index this stage has not used yet, which is
        /// also what keeps two stages' lists aligned when both are positional.
        /// </summary>
        private static string VaryingSemantic(string name, List<(string type, string name, string semantic)> used)
        {
            var (stem, idx) = SemanticParts(name, varying: true);
            switch (stem)
            {
                case "COLOR": return "COLOR" + (idx.Length > 0 ? idx : "0");
                case "NORMAL": return "NORMAL";
                case "TANGENT": return "TANGENT";
            }
            // Positional fallback: the lowest TEXCOORD index no previous varying
            // took, whether by name or by allocation.
            int n = 0;
            bool taken(int i) => used.Any(v => v.semantic == "TEXCOORD" + i);
            while (taken(n)) n++;
            return "TEXCOORD" + n;
        }

        /// <summary>
        /// Every identifier the payload mentions, so engine-provided names can be
        /// declared exactly when they are used.
        /// </summary>
        private readonly HashSet<string> _usedNames = new(StringComparer.Ordinal);

        private GlslTranslator(string src, GlslSource.Stage stage, HashSet<string> props)
        {
            _src = src;
            _vertex = stage.Vertex;
            _props = props ?? new HashSet<string>(StringComparer.Ordinal);
            Read(stage.Syntax);
        }

        // Only identifier expressions use globals. Field selectors, declaration
        // labels, comments and preprocessor text do not imply an engine binding.
        private void CollectReferences(ParserRuleContext node)
        {
            if (node is GlslParser.IdentifierContext id)
            {
                string symbol = id.IDENT().GetText();
                if (GlslBindings.IsLocal(node, symbol)) return;
                _usedNames.Add(symbol);
                if (Identifier(symbol) is string mapped) _usedNames.Add(mapped);
                return;
            }
            for (int i = 0; i < node.ChildCount; ++i)
                if (node.GetChild(i) is ParserRuleContext child) CollectReferences(child);
        }

        private bool _usesInstance => _usedNames.Contains("gl_InstanceID");
        private bool _usesVertex => _usedNames.Contains("gl_VertexID");
        private bool _usesSvPosition => !_vertex && _usedNames.Contains("gl_FragCoord");
        private bool _usesSampleId => !_vertex && _usedNames.Contains("gl_SampleID");
        private bool _usesFragDepth => !_vertex && _usedNames.Contains("gl_FragDepth");

        private static readonly Dictionary<string, string> ProbeVolume = new(StringComparer.Ordinal)
        {
            ["unity_ProbeVolumeParams"] = "float4",
            ["unity_ProbeVolumeWorldToObject"] = "float4x4",
            ["unity_ProbeVolumeSizeInv"] = "float3",
            ["unity_ProbeVolumeMin"] = "float3",
            ["unity_ProbeVolumeSH"] = "Texture3D",
        };

        public static Result Translate(string glsl, ICollection<string> properties = null) =>
            Translate(new GlslSource(glsl), properties);

        internal static Result Translate(GlslSource source, ICollection<string> properties)
        {
            var result = new Result { ParseErrors = source.Errors };
            if (source.Errors > 0 || source.Stages.Count == 0) return result;
            var props = new HashSet<string>(properties ?? [], StringComparer.Ordinal);
            var stages = source.Stages.Select(stage => new GlslTranslator(source.Text, stage, props)).ToArray();
            var scope = new ProgramScope();
            foreach (var stage in stages) scope.Add(stage);
            result.Hlsl = scope.Write(stages);
            return result;
        }

        private void Read(GlslParser.TranslationUnitContext unit)
        {
            CollectReferences(unit);
            foreach (var item in unit.externalItem())
            {
                var decl = item.declaration();
                if (decl is GlslParser.VariableDeclContext v) { ReadVariables(v); continue; }
                if (decl is GlslParser.StructDeclContext sd) { ReadStructDecl(sd); continue; }
                if (decl is GlslParser.InterfaceBlockContext ib) { ReadBufferBlock(ib); continue; }
                var fn = item.functionDefinition();
                if (fn == null) continue;
                if (fn.IDENT()?.GetText() == "main") _main = fn;
                else _helpers.Add(fn);          // HLSLcc emits bitfieldExtract and friends
            }
        }

        private GlslParser.FunctionDefinitionContext _main;
        private readonly List<GlslParser.FunctionDefinitionContext> _helpers = new();
        private readonly HashSet<string> _synthHelpers = new(StringComparer.Ordinal);
        private string _stageReturn;

        /// <summary>
        /// Bodies for the GLSL built-ins HLSL lacks a spelling for, emitted once
        /// per file after the payload's own helpers.  Both int and uint overloads:
        /// the call site's argument types decide which one runs, matching GLSL's
        /// per-type built-ins without any type inference here.
        /// </summary>
        private static readonly Dictionary<string, string> SynthHelperText =
            new(StringComparer.Ordinal)
        {
            ["cubeDepth"] = ShadowDepth.CubeHelper,
            ["mix"] = MixHelpers(),
            ["mod"] = string.Concat(new[] { "float", "float2", "float3", "float4" }
                .Select(type => $"{type} _sri_mod({type} x, {type} y) {{ return x - y * floor(x / y); }}\n")
                .Concat(new[] { "float2", "float3", "float4" }
                    .Select(type => $"{type} _sri_mod({type} x, float y) {{ return x - y * floor(x / y); }}\n"))) + "\n",
            ["bitfieldInsert"] = BitfieldHelpers(insert: true),
            ["bitfieldExtract"] = BitfieldHelpers(insert: false),
            ["bitfieldReverse"] = string.Concat(new[] { "", "2", "3", "4" }.Select(suffix =>
                $"int{suffix} _sri_bitfieldReverse(int{suffix} value) {{ return asint(reversebits(asuint(value))); }}\n" +
                $"uint{suffix} _sri_bitfieldReverse(uint{suffix} value) {{ return reversebits(value); }}\n")) + "\n",
        };

        private static string MixHelpers()
        {
            var text = new StringBuilder();
            for (int width = 1; width <= 4; width++)
            {
                string suffix = width == 1 ? "" : width.ToString();
                string floats = "float" + suffix;
                text.AppendLine($"{floats} _sri_mix({floats} x, {floats} y, {floats} a) {{ return lerp(x, y, a); }}");
                if (width > 1)
                    text.AppendLine($"{floats} _sri_mix({floats} x, {floats} y, float a) {{ return lerp(x, y, a); }}");
                foreach (string baseType in new[] { "float", "int", "uint", "bool" })
                {
                    string type = baseType + suffix;
                    text.AppendLine($"{type} _sri_mix({type} x, {type} y, bool{suffix} a) {{ return a ? y : x; }}");
                }
            }
            return text.AppendLine().ToString();
        }

        private static string BitfieldHelpers(bool insert)
        {
            var text = new StringBuilder();
            for (int width = 1; width <= 4; width++)
            {
                string suffix = width == 1 ? "" : width.ToString();
                foreach (string baseType in new[] { "int", "uint" })
                {
                    string type = baseType + suffix;
                    if (insert)
                    {
                        text.AppendLine($"{type} _sri_bitfieldInsert({type} value, {type} insert, int offset, int bits)")
                            .AppendLine("{")
                            .AppendLine("    if (bits == 0) return value;")
                            .AppendLine("    uint mask = (0xffffffffu >> ((32 - bits) & 31)) << (offset & 31);")
                            .AppendLine($"    return ({type})((asuint(value) & ~mask) | ((asuint(insert) << (offset & 31)) & mask));");
                    }
                    else
                    {
                        text.AppendLine($"{type} _sri_bitfieldExtract({type} value, int offset, int bits)")
                            .AppendLine("{")
                            .AppendLine("    if (bits == 0) return 0;");
                        text.AppendLine(baseType == "int"
                            ? "    return asint(asuint(value) << ((32 - offset - bits) & 31)) >> ((32 - bits) & 31);"
                            : "    return (value >> (offset & 31)) & (0xffffffffu >> ((32 - bits) & 31));");
                    }
                    text.AppendLine("}").AppendLine();
                }
            }
            return text.ToString();
        }

        /// <summary>
        /// Engine-provided names the body references but the payload never declares.
        ///
        /// A GLSL payload is a complete translation unit for the shader, but Unity's
        /// globals arrive through the include chain when the editor compiles the file.
        /// Only the names the body actually mentions are declared here, since an unused
        /// local is an error at higher warning levels.
        /// </summary>
        private IEnumerable<(string type, string name)> EngineBuiltins()
        {
            // `gl_Layer` has no CGIncludes declaration -- it is a GLSL built-in that
            // this route has to spell out itself.
            if (_usedNames.Contains("gl_Layer"))
                yield return ("uint", "gl_Layer");

            foreach (var (type, name) in LocalEngineDecls)
                if (_usedNames.Contains(name)) yield return (type, name);
        }

        /// <summary>
        /// Engine names the default include chain does not declare, with the type
        /// the engine uploads.  Order is declaration order in the emitted file.
        /// </summary>
        private static readonly (string type, string name)[] LocalEngineDecls =
        {
            ("float4", "_LightColor0"), ("float4", "_LightColor1"),
            ("float4", "_LightColor2"), ("float4", "_LightColor3"),
            ("float4", "_SpecColor"),
            ("float4x4", "unity_WorldToLight"),
            ("float4x4", "unity_MatrixInvVP"), ("float4x4", "unity_MatrixInvP"),
        };

        // Keep function declarations, stage interfaces and entry points separate.
        // None of these sections need to be parsed again after HLSL emission.
        private void EmitHelpers()
        {
            foreach (var fn in _helpers)
            {
                string name = fn.IDENT().GetText();
                if (_sharedFunctions.Contains(name)) continue;
                var parameters = new List<string>();
                foreach (var p in fn.parameterList()?.parameterDeclaration() ?? [])
                {
                    var type = p.fullySpecifiedType();
                    var parameter = Declare(type, p, p.IDENT()?.GetText() ?? "", global: false);
                    string direction = type.typeQualifier().Select(q => q.storageQualifier()?.Start.Type)
                        .FirstOrDefault(t => t is GlslParser.OUT or GlslParser.INOUT) switch
                    {
                        GlslParser.OUT => "out ",
                        GlslParser.INOUT => "inout ",
                        _ => ""
                    };
                    parameters.Add(direction + (parameter.Name.Length == 0 ? parameter.Type : parameter.Declaration));
                }
                _prelude.Append(MapType(fn.fullySpecifiedType().typeSpecifier().typeSpecifierNonArray().GetText()))
                        .Append(' ').Append(_functionNames.GetValueOrDefault(name, name))
                        .Append('(').Append(string.Join(", ", parameters)).Append(')');
                if (fn.compoundStatement() is not { } body) _prelude.Append(";\n");
                else
                {
                    _prelude.Append("\n{\n");
                    foreach (var statement in body.statement()) WriteStatement(_prelude, statement);
                    _prelude.Append("}\n\n");
                }
            }
        }

        private bool HasVaryings => _vertex ? _varyingOut.Count != 0 : _varyingIn.Count != 0;
        private bool MultipleTargets => !_vertex && _outs.Select(o => o.name).Distinct().Count() > 1;
        private string VaryingType => _vertex ? "vs_out" : "vs_in";

        private void EmitInterfaces()
        {
            if (_vertex && _ins.Count != 0)
            {
                _prelude.Append("struct appdata\n{\n");
                for (int i = 0; i < _ins.Count; i++)
                {
                    var (type, name) = _ins[i];
                    _prelude.Append($"    {type} {name} : {InputSemantic(name, i)};\n");
                }
                _prelude.Append("};\n\n");
            }
            if (HasVaryings)
            {
                // A fragment may omit unused inputs. Keep the vertex order so
                // packed D3D registers still line up after those omissions.
                var signature = _vertex || _varyingIn.All(input =>
                    _varyingOut.Any(output => input.name == output.name && input.type == output.type))
                    ? _varyingOut : _varyingIn;
                _prelude.Append("struct ").Append(VaryingType).Append("\n{\n    float4 pos : SV_POSITION;\n");
                foreach (var field in signature)
                    _prelude.Append($"    {field.type} {field.name} : {field.semantic};\n");
                _prelude.Append("};\n\n");
            }
            if (!MultipleTargets) return;
            _prelude.Append("struct _frag_out\n{\n");
            foreach (var (type, name) in _outs.Distinct())
                _prelude.Append($"    {type} {name} : SV_Target{_targets[name]};\n");
            _prelude.Append("};\n\n");
        }

        private string EmitEntry()
        {
            bool varying = HasVaryings, mrt = MultipleTargets;
            string typeName = _vertex && varying ? VaryingType : mrt ? "_frag_out" :
                !_vertex && _outs.Count != 0 ? _outs[0].type : "float4";
            var parameters = new List<string>();
            if (_vertex)
            {
                if (_ins.Count > 0) parameters.Add("appdata v");
                if (_usesInstance) parameters.Add("uint sv_instance : SV_InstanceID");
                if (_usesVertex) parameters.Add("uint sv_vertex : SV_VertexID");
            }
            else
            {
                if (varying) parameters.Add(VaryingType + " stage_in");
                if (_usesSvPosition && !varying) parameters.Add("float4 sv_position : SV_Position");
                if (_usesSampleId) parameters.Add("uint sv_sample_index : SV_SampleIndex");
                if (_usesFragDepth) parameters.Add("out float _frag_depth : SV_Depth");
            }
            var body = new StringBuilder(typeName);
            body.Append(_vertex ? " vert(" : " frag(").Append(string.Join(", ", parameters)).Append(')');
            if (_vertex && !varying) body.Append(" : SV_Position");
            if (!_vertex && !mrt)
            {
                body.Append(" : SV_Target");
                if (_outs.Count > 0 && _targets[_outs[0].name] != 0) body.Append(_targets[_outs[0].name]);
            }
            body.Append("\n{\n");
            if (_usesInstance) body.Append("    uint gl_InstanceID = sv_instance;\n");
            if (_usesSampleId) body.Append("    int gl_SampleID = int(sv_sample_index);\n");
            if (_usesVertex) body.Append("    uint gl_VertexID = sv_vertex;\n");
            if (_usesSvPosition && varying) body.Append("    float4 sv_position = stage_in.pos;\n");
            foreach (var (type, name) in _ins) body.Append($"    {type} {name};\n");
            foreach (var (_, name) in _ins) body.Append($"    {name} = v.{name};\n");

            foreach (var local in _locals)
            {
                if (_outs.Any(output => output.name == local.Name)) continue;
                body.Append("    ").Append(local.Declaration);
                if (local.Value != null) body.Append(" = ").Append(Render(local.Value));
                else if (local.Shape.Length == 0)
                {
                    if (local.Type is "bool" or "bool2" or "bool3" or "bool4") body.Append(" = false");
                    else if (_structures.Any(s => s.Name == local.Type)) body.Append($" = ({local.Type})0");
                    else body.Append(" = 0.0");
                }
                body.Append(";\n");
            }
            if (varying)
            {
                if (_vertex)
                    foreach (var (type, name, _) in _varyingOut) body.Append($"    {type} {name} = 0.0;\n");
                else
                    foreach (var (type, name, _) in _varyingIn) body.Append($"    {type} {name} = stage_in.{name};\n");
            }
            foreach (var (type, name) in _outs.Distinct())
                if (!_usesSvPosition || name != "sv_position") body.Append($"    {type} {name} = 0.0;\n");
            if (_vertex || _outs.Count == 0) body.Append("    float4 o0 = 0.0;\n");

            _stageReturn = StageReturn(varying, mrt);
            var statements = _main?.compoundStatement()?.statement();
            if (statements != null)
            {
                var blocks = GlslFlow.Blocks(_main.compoundStatement()).ToArray();
                _depth.Analyze(blocks, _vertex, Identifier,
                    (_vertex ? _varyingOut : _varyingIn).Select(v => v.name).ToHashSet(StringComparer.Ordinal),
                    _samplerKind.TryGetValue("hlslcc_zcmp_ShadowMapTexture", out var shadow) && shadow == "samplerCubeShadow");
                if (_depth.Changed) _usedClipPos = true;
                if (_depth.CubeSamples) _synthHelpers.Add("cubeDepth");
                foreach (var block in blocks)
                {
                    var plan = GlslTransforms.Plan(block, n => Identifier(n) ?? n,
                        _arrays, _depth.Claimed, _matrixColumns);
                    foreach (var (node, text) in plan.Replacements) _statementEdits.Add(node, text);
                    _usedClipPos |= plan.UsedClipPos;
                    _usedTransformTex |= plan.UsedTransformTex;
                }
                foreach (var statement in statements) WriteStatement(body, statement);
            }
            if (statements?.LastOrDefault() is not GlslParser.ReturnStmtContext)
                Indent(body, _stageReturn);
            return body.Append("}\n\n").ToString();
        }

        private void WriteStatement(StringBuilder body, GlslParser.StatementContext statement)
        {
            string text = Render(statement);
            if (!string.IsNullOrWhiteSpace(text)) Indent(body, text);
        }

        private static void Indent(StringBuilder builder, string text)
        {
            foreach (var line in text.AsSpan().EnumerateLines())
                builder.Append("    ").Append(line).Append('\n');
        }

        private string RenderDepth(ShadowDepth.Rewrite edit)
        {
            var value = edit.Argument;
            string name = Identifier(value.Name) ?? value.Name;
            if (value.Lanes.Length > 0) name += "." + value.Lanes;
            return edit.Kind switch
            {
                ShadowDepth.Operation.Fog => $"UNITY_Z_0_FAR_FROM_CLIPSPACE({name})",
                ShadowDepth.Operation.LinearBias => $"UnityApplyLinearShadowBias({name}).z",
                ShadowDepth.Operation.CubeComparison =>
                    $"UNITY_SAMPLE_TEXCUBE_SHADOW(_ShadowMapTexture, _sriCubeCoord({name}))",
                _ => throw new ArgumentOutOfRangeException(nameof(edit))
            };
        }

        private string StageReturn(bool varying, bool mrt)
        {
            if (_vertex && varying)
                return "{\n    vs_out o;\n    o.pos = o0;\n" +
                       string.Concat(_varyingOut.Select(v => $"    o.{v.name} = {v.name};\n")) +
                       "    return o;\n}";
            if (mrt)
                return "{\n    _frag_out _fo;\n" +
                       string.Concat(_outs.Distinct().Select(o => $"    _fo.{o.name} = {o.name};\n")) +
                       "    return _fo;\n}";
            return $"return {(_vertex || _outs.Count == 0 ? "o0" : _outs[0].name)};";
        }

        /// <summary>
        /// The vertex-input semantic for a payload name.
        ///
        /// HLSLcc names its stage inputs after the D3D semantics it was fed, so the
        /// name itself carries the answer: `in_POSITION0` is POSITION, `in_COLOR0`
        /// is COLOR0, `in_TEXCOORD1` is TEXCOORD1.  Anything unrecognised falls back
        /// to a positional TEXCOORD, which is what Unity binds last.
        /// </summary>
        private static (string Stem, string Index) SemanticParts(string value, bool varying)
        {
            ReadOnlySpan<char> name = value;
            if (varying && (name.StartsWith("vs_") || name.StartsWith("ps_"))) name = name[3..];
            if (name.StartsWith("in_")) name = name[3..];
            int i = 0;
            while (i < name.Length && char.IsAsciiLetter(name[i])) ++i;
            if (i == 0 || name[i..].IndexOfAnyExceptInRange('0', '9') >= 0) return ("", "");
            return (name[..i].ToString().ToUpperInvariant(), name[i..].ToString());
        }

        private static string InputSemantic(string name, int index)
        {
            var (stem, idx) = SemanticParts(name, varying: false);
            return stem switch
            {
                "POSITION" => "POSITION",
                "NORMAL" => "NORMAL",
                "TANGENT" => "TANGENT",
                "COLOR" => "COLOR" + (idx.Length > 0 ? idx : "0"),
                "TEXCOORD" => "TEXCOORD" + (idx.Length > 0 ? idx : "0"),
                "BLENDWEIGHTS" => "BLENDWEIGHTS",
                "BLENDINDICES" => "BLENDINDICES",
                _ => "TEXCOORD" + index,
            };
        }

        private static string MapType(string gl) => gl switch
        {
            "vec2" => "float2", "vec3" => "float3", "vec4" => "float4",
            "ivec2" => "int2", "ivec3" => "int3", "ivec4" => "int4",
            "uvec2" => "uint2", "uvec3" => "uint3", "uvec4" => "uint4",
            "bvec2" => "bool2", "bvec3" => "bool3", "bvec4" => "bool4",
            "mat3" => "float3x3", "mat4" => "float4x4",
            "mat2" => "float2x2",
            _ => gl,
        };

        // ------------------------------------------------------------- rewriting

        // Visit the original tree in source order. The gaps between children
        // carry trivia, while replacements are keyed to the exact owning node.
        private string Render(ParserRuleContext node)
        {
            if (node == null) return "";
            var output = new StringBuilder();
            Write(node, output);
            return output.ToString();
        }

        private void Write(ParserRuleContext node, StringBuilder output)
        {
            if (_depth.TryGet(node, out var edit)) { output.Append(RenderDepth(edit)); return; }
            if (node is GlslParser.StatementContext st && _statementEdits.TryGetValue(st, out string replacement))
            {
                output.Append(replacement);
                return;
            }
            if (Custom(node) is string custom) { output.Append(custom); return; }

            int cursor = node.Start.StartIndex;
            for (int i = 0; i < node.ChildCount; ++i)
            {
                switch (node.GetChild(i))
                {
                    case ParserRuleContext child when child.Start != null && child.Stop != null:
                        if (child.Stop.StopIndex < child.Start.StartIndex) continue;
                        output.Append(_src, cursor, child.Start.StartIndex - cursor);
                        Write(child, output);
                        cursor = child.Stop.StopIndex + 1;
                        break;
                    case ITerminalNode terminal:
                        var token = terminal.Symbol;
                        output.Append(_src, cursor, token.StartIndex - cursor);
                        output.Append(TokenText(token, node) ?? token.Text);
                        cursor = token.StopIndex + 1;
                        break;
                }
            }
            if (cursor <= node.Stop.StopIndex)
                output.Append(_src, cursor, node.Stop.StopIndex + 1 - cursor);
        }

        // InterlockedAdd writes its previous value through an output parameter.
        // Keep the scratch and operation in the original statement's control scope.
        private readonly Dictionary<GlslParser.FunctionCallContext, string> _atomicResults = new();
        private HashSet<string> _reservedIdentifiers;

        private static GlslParser.TranslationUnitContext Unit(ParserRuleContext node)
        {
            while (node.Parent is ParserRuleContext parent) node = parent;
            return (GlslParser.TranslationUnitContext)node;
        }

        private string AtomicScratch(ParserRuleContext node)
        {
            if (_reservedIdentifiers == null)
            {
                _reservedIdentifiers = new(StringComparer.Ordinal);
                var pending = new Stack<IParseTree>();
                pending.Push(Unit(node));
                while (pending.TryPop(out var child))
                {
                    if (child is ITerminalNode { Symbol.Type: GlslLexer.IDENT } id)
                    {
                        _reservedIdentifiers.Add(id.GetText());
                        _reservedIdentifiers.Add(Identifier(id.GetText()) ?? id.GetText());
                    }
                    else for (int i = 0; i < child.ChildCount; ++i) pending.Push(child.GetChild(i));
                }
            }
            string stem = "_sri_old";
            string name = stem;
            for (int i = 1; !_reservedIdentifiers.Add(name); ++i) name = stem + i;
            return name;
        }

        private static string DeclaredType(GlslFlow.Expr expression)
        {
            if (expression is GlslFlow.Index index) return DeclaredType(index.Receiver);
            var unit = Unit(expression.Node);
            if (expression is GlslFlow.Member field)
            {
                var receiver = DeclaredType(field.Receiver);
                if (field.Field.Length == 1 && "xyzwrgbastpq".Contains(field.Field[0]))
                {
                    if (receiver is "uvec2" or "uvec3" or "uvec4") return "uint";
                    if (receiver is "ivec2" or "ivec3" or "ivec4") return "int";
                }
                var structure = unit.externalItem().Select(i => i.declaration()).OfType<GlslParser.StructDeclContext>()
                    .FirstOrDefault(d => d.IDENT(0).GetText() == receiver);
                return MemberType(structure?.structBody(), field.Field);
            }
            if (expression is not GlslFlow.Variable variable) return null;
            if (GlslBindings.Lookup(variable.Node, variable.Name) is { } binding)
                return binding.Type.typeSpecifier().Start.Text;
            foreach (var item in unit.externalItem())
            {
                if (item.declaration() is GlslParser.VariableDeclContext decl &&
                    decl.declaratorList().declarator().Any(d => d.IDENT().GetText() == variable.Name))
                    return decl.fullySpecifiedType().typeSpecifier().Start.Text;
                if (item.declaration() is GlslParser.InterfaceBlockContext block &&
                    MemberType(block.structBody(), variable.Name) is { } memberType) return memberType;
            }
            return null;

            static string MemberType(GlslParser.StructBodyContext body, string name) =>
                body?.structMember().FirstOrDefault(member => member.structDeclaratorList().structDeclarator()
                    .Any(decl => decl.IDENT().GetText() == name))?.fullySpecifiedType().typeSpecifier().Start.Text;
        }

        private string AtomicStatement(GlslParser.SimpleStatementContext statement)
        {
            var expression = statement.expression();
            var declaration = statement.declaration() as GlslParser.VariableDeclContext;
            ParserRuleContext value;
            bool discarded = false;
            if (expression?.assignmentExpression() is [GlslParser.AssignExprContext assignment])
                value = assignment.assignmentExpression();
            else if (declaration?.declaratorList().declarator() is [var variable] &&
                variable.initializer()?.assignmentExpression() is { } initializer) value = initializer;
            else if (expression?.assignmentExpression() is [var single])
            {
                value = single;
                discarded = true;
            }
            else return null;

            var expr = GlslFlow.Read(value);
            while (expr is GlslFlow.Call { Name: "uint" or "int" or "float", Args: [var operand] }) expr = operand;
            if (expr is not GlslFlow.Call { Name: "atomicAdd", Args: [var destination, _] } call ||
                _helpers.Any(helper => helper.IDENT().GetText() == call.Name)) return null;
            var arguments = Arguments(call.Syntax);
            string target = Render(arguments[0]), increment = Render(arguments[1]);
            if (discarded) return $"InterlockedAdd({target}, {increment});";

            string type = DeclaredType(destination);
            if (type is not ("uint" or "int"))
                throw new NotSupportedException("Unable to resolve the integer type of an atomicAdd destination.");
            string old = AtomicScratch(call.Syntax);
            _atomicResults[call.Syntax] = old;
            string result;
            try { result = Render(statement); }
            finally { _atomicResults.Remove(call.Syntax); }

            string sequence = $"{type} {old};\nInterlockedAdd({target}, {increment}, {old});\n{result}";
            // A declaration must remain visible to later statements in the same scope.
            bool blockDeclaration = declaration != null && statement.Parent.Parent is
                GlslParser.CompoundStatementContext or GlslParser.SwitchBodyContext;
            return blockDeclaration ? sequence : "{\n" + sequence + "\n}";
        }

        private string Custom(ParserRuleContext ctx)
        {
            switch (ctx)
            {
                case GlslParser.SimpleStmtContext simple:
                    return AtomicStatement(simple.simpleStatement());
                case GlslParser.FieldExprContext member when _storageFields.Count != 0:
                    if (GlslFlow.Read(member) is GlslFlow.Member { Receiver: GlslFlow.Variable owner, Field: var field }
                        && !GlslBindings.IsLocal(owner.Node, owner.Name)
                        && _storageFields.TryGetValue((owner.Name, field), out var alias))
                        return alias;
                    return null;
                case GlslParser.IndexExprContext access:
                {
                    if (GlslFlow.Read(access.postfixExpression()) is not GlslFlow.Variable symbol ||
                        GlslBindings.IsLocal(symbol.Node, symbol.Name)) return null;
                    string name = Identifier(symbol.Name) ?? symbol.Name;
                    bool packed = _packedMatrixArrays.Contains(name);
                    if (!packed && !_matrixColumns.Contains(name)) return null;
                    if (GlslSource.Integer(GlslFlow.Read(access.expression()), out int column) && column >= 0)
                    {
                        if (packed) return Resolve.CbResolver.MatrixColumn($"{name}[{column / 4}]", column % 4, 4);
                        if (column < 4) return Resolve.CbResolver.MatrixColumn(name, column, 4);
                    }
                    string index = Render(access.expression());
                    return packed ? $"transpose({name}[({index}) / 4])[({index}) % 4]"
                                  : $"transpose({name})[{index}]";
                }
                case GlslParser.FunctionCallContext function:
                    if (_atomicResults.TryGetValue(function, out var old)) return old;
                    return Call((GlslFlow.Call)GlslFlow.Read(function));
                // GLSL `return;` hands back whatever was written to the outputs;
                // HLSL has to name it, or the compiler rejects the path (X3507).
                case GlslParser.ReturnStmtContext r when r.expression() == null:
                    return _stageReturn;
                default: return null;
            }
        }

        private static GlslParser.AssignmentExpressionContext[] Arguments(GlslParser.FunctionCallContext function) =>
            function switch
            {
                GlslParser.NamedCallContext named => named.functionArgumentList()?.assignmentExpression() ?? [],
                GlslParser.ConstructorCallContext ctor => ctor.functionArgumentList()?.assignmentExpression() ?? [],
                _ => []
            };

        private string Call(GlslFlow.Call call)
        {
            string name = call.Name;
            if (_helpers.Any(helper => helper.IDENT().GetText() == name)) return null;
            if (name == "atomicAdd")
                throw new NotSupportedException("atomicAdd requires a standalone operation, assignment or initializer.");
            var args = Arguments(call.Syntax).Select(Render).ToList();
            string mapped = MapType(name);
            if (BuiltinTypes.Contains(mapped))
            {
                if (args.Count == 1 && (mapped.StartsWith("float", StringComparison.Ordinal) ||
                    mapped.StartsWith("int", StringComparison.Ordinal) || mapped.StartsWith("uint", StringComparison.Ordinal) ||
                    mapped.StartsWith("bool", StringComparison.Ordinal))) return $"({mapped})({args[0]})";
                return null;
            }
            if (args.Count == 1)
            {
                string value = args[0];
                switch (name)
                {
                    case "not": return $"(!({value}))";
                    case "bitCount": return $"asint(countbits(asuint({value})))";
                    case "findLSB": return $"asint(firstbitlow(asuint({value})))";
                    case "findMSB": return $"asint(firstbithigh({TypedIntegerLiteral(call.Args[0], value)}))";
                    case "bitfieldReverse":
                        _synthHelpers.Add(name);
                        return $"_sri_bitfieldReverse({TypedIntegerLiteral(call.Args[0], value)})";
                }
            }
            if ((name == "mod" && args.Count == 2) || (name == "mix" && args.Count == 3))
            {
                _synthHelpers.Add(name);
                return $"_sri_{name}({string.Join(", ", args)})";
            }
            name = name switch
            {
                "texture1D" or "texture2D" or "texture3D" or "textureCube" => "texture",
                "texture1DLod" or "texture2DLod" or "texture3DLod" or "textureCubeLod" => "textureLod",
                _ => name,
            };
            string texture = null;
            if (call.Args.FirstOrDefault() is GlslFlow.Variable symbol && !GlslBindings.IsLocal(symbol.Node, symbol.Name))
                texture = Identifier(symbol.Name) ?? symbol.Name;
            if (texture != null && (name == "texture" && args.Count == 2 || name == "textureLod" && args.Count == 3)
                && _samplerKind.TryGetValue(texture, out string comparison) && IsShadow(comparison))
            {
                if (name == "textureLod" && !ZeroLod(call.Args[2]))
                    throw new NotSupportedException("A comparison sample with nonzero or dynamic LOD cannot use SampleCmpLevelZero.");
                string method = name == "textureLod" ? "SampleCmpLevelZero" : "SampleCmp";
                string position = comparison == "sampler2DShadow" ? "xy" : "xyz";
                string depth = comparison == "sampler2DShadow" ? "z" : "w";
                string binding = ShadowBinding(texture);
                return $"{binding}.{method}(sampler{binding}, ({args[1]}).{position}, ({args[1]}).{depth})";
            }
            if (name is "texture" && args.Count is 2 or 3 && texture != null && _samplerKind.ContainsKey(texture))
            {
                string sampler = texture;
                string coord = SampleCoord(sampler, call.Args[1], args[1]);
                // Three arguments is GLSL's fragment-only bias form, which is what
                // URP's SAMPLE_TEXTURE2D_BIAS macro expands to:
                // `texture(_BaseMap, uv, _GlobalMipBias.x)`.  HLSL has no `texture`
                // function at all, so leaving it alone emitted a call that does not
                // exist -- every biased fetch in a URP shader failed to compile.
                if (args.Count == 3)
                    return $"{sampler}.SampleBias({SamplerOf(sampler)}, {coord}, {args[2]})";
                return $"{sampler}.Sample({SamplerOf(sampler)}, {coord})";
            }
            // GLSL's vector relations return a BOOLEAN VECTOR; HLSL's comparison
            // operators return one too, so the spelling carries over -- but the
            // result is consumed by `any()`/`all()`/`? :`, and a bare bool vector
            // cannot be multiplied or selected on.  Spelling the comparison as a
            // per-component 0/-1 mask is what the DXBC route does and what every
            // downstream use here expects (a `bvec` local is declared boolN, so the
            // cast is explicit and the mask is recovered where it is read).
            if (Relations.TryGetValue(name, out var op) && args.Count == 2)
                return $"(({args[0]}) {op} ({args[1]}))";

            // `any(v)` / `all(v)` exist in HLSL under the same names and take the
            // same argument, so they pass through unchanged.

            if (name == "textureLod" && args.Count == 3 && texture != null && _samplerKind.ContainsKey(texture))
                return $"{texture}.SampleLevel({SamplerOf(texture)}, {SampleCoord(texture, call.Args[1], args[1])}, {args[2]})";

            if (texture != null && _samplerKind.TryGetValue(texture, out string kind) &&
                TextureShapes.TryGetValue(kind, out var shape))
            {
                string sampler = texture;
                switch (name)
                {
                    case "textureSize" when args.Count == (shape.Mipmapped ? 2 : 1):
                        _synthHelpers.Add(kind);
                        return $"_sri_textureSize_{kind}({string.Join(", ", args)})";
                    case "textureSamples" when shape.Multisampled && args.Count == 1:
                        _synthHelpers.Add(kind);
                        return $"_sri_textureSamples_{kind}({sampler})";
                    case "texelFetch" when shape.Multisampled && args.Count == 3:
                        return $"{sampler}.Load({args[1]}, {args[2]})";
                    case "texelFetch" when !shape.Mipmapped && !shape.Multisampled && args.Count == 2:
                        return $"{sampler}.Load({args[1]})";
                    case "texelFetch" when shape.Offsets && args.Count == 3:
                        return $"{sampler}.Load(int{shape.Dimensions + 1}({args[1]}, {args[2]}))";
                    case "texelFetchOffset" when shape.Offsets && args.Count == 4:
                        return $"{sampler}.Load(int{shape.Dimensions + 1}({args[1]}, {args[2]}), {args[3]})";
                    case "textureGrad" when shape.Mipmapped && args.Count == 4:
                    case "textureGradOffset" when shape.Offsets && args.Count == 5:
                        return $"{sampler}.SampleGrad({SamplerOf(sampler)}, {SampleCoord(sampler, call.Args[1], args[1])}, {string.Join(", ", args.Skip(2))})";
                    case "textureOffset" when shape.Offsets && args.Count == 3:
                        return $"{sampler}.Sample({SamplerOf(sampler)}, {SampleCoord(sampler, call.Args[1], args[1])}, {args[2]})";
                    case "textureOffset" when shape.Offsets && args.Count == 4:
                        return $"{sampler}.SampleBias({SamplerOf(sampler)}, {SampleCoord(sampler, call.Args[1], args[1])}, {args[3]}, {args[2]})";
                    case "textureLodOffset" when shape.Offsets && args.Count == 4:
                        return $"{sampler}.SampleLevel({SamplerOf(sampler)}, {SampleCoord(sampler, call.Args[1], args[1])}, {args[2]}, {args[3]})";
                }
            }

            // GLSL bit splicing has no HLSL intrinsic.  The call goes to a
            // synthesized helper (emitted after the payload's own, so the call
            // shape survives for verify_glsl to compare); HLSL overloads pick
            // int or uint per argument type, which is what GLSL's per-type
            // built-ins did.
            if (name == "bitfieldInsert" && args.Count == 4)
            {
                _synthHelpers.Add("bitfieldInsert");
                return $"_sri_bitfieldInsert({args[0]}, {args[1]}, {args[2]}, {args[3]})";
            }
            if (name == "bitfieldExtract" && args.Count == 3)
            {
                _synthHelpers.Add("bitfieldExtract");
                return $"_sri_bitfieldExtract({args[0]}, {args[1]}, {args[2]})";
            }

            return null;
        }

        private static GlslFlow.Expr Magnitude(GlslFlow.Expr value)
        {
            while (value is GlslFlow.Unary { Op: GlslLexer.PLUS or GlslLexer.DASH } unary)
                value = unary.Operand;
            return value;
        }

        private static string TypedIntegerLiteral(GlslFlow.Expr value, string rendered) => Magnitude(value) switch
        {
            GlslFlow.Literal { Token.Type: GlslLexer.UINTCONSTANT } => $"uint({rendered})",
            GlslFlow.Literal { Token.Type: GlslLexer.INTCONSTANT } => $"int({rendered})",
            _ => rendered
        };

        private static bool ZeroLod(GlslFlow.Expr value)
        {
            var magnitude = Magnitude(value);
            if (GlslSource.Integer(magnitude, out int number)) return number == 0;
            if (magnitude is not GlslFlow.Literal { Token.Type: GlslLexer.FLOATCONSTANT } literal) return false;
            var digits = literal.Token.Text.AsSpan();
            if (digits[^1] is 'f' or 'F') digits = digits[..^1];
            return double.TryParse(digits, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double result) && result == 0;
        }

        private readonly record struct TextureShape(string ObjectType, int Dimensions,
                                                    bool Offsets = true, bool Mipmapped = true,
                                                    bool Multisampled = false);

        private static bool IsShadow(string type) => type is "sampler2DShadow" or "samplerCubeShadow";

        private static string ShadowBinding(string name) =>
            name.StartsWith("hlslcc_zcmp", StringComparison.Ordinal) ? name["hlslcc_zcmp".Length..] : name;

        private static readonly Dictionary<string, TextureShape> TextureShapes = new(StringComparer.Ordinal)
        {
            ["sampler1D"] = new("Texture1D", 1),
            ["sampler1DArray"] = new("Texture1DArray", 2),
            ["sampler2D"] = new("Texture2D", 2),
            ["sampler2DShadow"] = new("Texture2D<float>", 2),
            ["samplerCubeShadow"] = new("TextureCube<float>", 2, Offsets: false),
            ["sampler2DArray"] = new("Texture2DArray", 3),
            ["sampler3D"] = new("Texture3D", 3),
            ["samplerCube"] = new("TextureCube", 2, Offsets: false),
            ["samplerCubeArray"] = new("TextureCubeArray", 3, Offsets: false),
            ["samplerBuffer"] = new("Buffer<float4>", 1, Offsets: false, Mipmapped: false),
            ["sampler2DMS"] = new("Texture2DMS<float4>", 2, Offsets: false, Mipmapped: false, Multisampled: true),
            ["sampler2DMSArray"] = new("Texture2DMSArray<float4>", 3, Offsets: false, Mipmapped: false, Multisampled: true),
        };

        private static string TextureSizeHelper(string kind, TextureShape shape)
        {
            string type = shape.Dimensions == 1 ? "int" : $"int{shape.Dimensions}";
            string dimensions = string.Join(", ", new[] { "width", "height", "depth" }.Take(shape.Dimensions));
            string lodParameter = shape.Mipmapped ? ", int lod" : "";
            string outputs = shape.Mipmapped ? $"{dimensions}, levels"
                : shape.Multisampled ? $"{dimensions}, samples" : dimensions;
            string arguments = shape.Mipmapped ? $"lod, {outputs}" : outputs;
            string size = $"{type} _sri_textureSize_{kind}({shape.ObjectType} tex{lodParameter})\n" +
                          $"{{\n    uint {outputs};\n    tex.GetDimensions({arguments});\n" +
                          $"    return {type}({dimensions});\n}}\n\n";
            return shape.Multisampled
                ? size + $"int _sri_textureSamples_{kind}({shape.ObjectType} tex)\n" +
                  $"{{\n    uint {outputs};\n    tex.GetDimensions({arguments});\n    return int(samples);\n}}\n\n"
                : size;
        }

        /// <summary>
        /// Narrow a GLSL sample coordinate to the width an HLSL texture object takes,
        /// keeping the components the payload actually selected.
        ///
        /// HLSLcc packs two UVs into one vec4 and fetches them separately
        /// (`uv.xy` and `uv.zw`).  Rewriting both to `.xy` makes the two fetches
        /// read the same texel: the shader still compiles, but a chromatic
        /// aberration filter loses its offset and the image turns into stripes.
        /// A cube or 3D fetch keeps its three components; a sampler whose kind is
        /// unknown (one the include chain declared) is left alone rather than
        /// guessed at.
        /// </summary>
        private string SampleCoord(string sampler, GlslFlow.Expr expression, string rendered)
        {
            if (!_samplerKind.TryGetValue(sampler, out string kind) ||
                kind is not ("sampler2D" or "sampler2DArray")) return rendered;
            string lanes = kind == "sampler2DArray" ? "xyz" : "xy";
            // A struct member can itself be called xyzw. Strip a selector only
            // when the receiver is known to be a vector.
            if (expression is GlslFlow.Member field && field.Field.Length <= 4 &&
                DeclaredType(field.Receiver) is "vec2" or "vec3" or "vec4")
            {
                string alphabet = new[] { "xyzw", "rgba", "stpq" }.FirstOrDefault(set => field.Field.All(set.Contains));
                if (alphabet != null)
                {
                    string swizzle = string.Concat(field.Field.Take(lanes.Length).Select(c => "xyzw"[alphabet.IndexOf(c)]));
                    return $"({Render(field.Receiver.Node)}).{swizzle}";
                }
            }
            return $"({rendered}).{lanes}";
        }

        /// <summary>
        /// The sampler spelling for a texture at a call site.  Textures the include
        /// chain declares use the include's own sampler name
        /// (<c>samplerunity_SpecCube0</c>, no underscore); <c>unity_SpecCube1</c>
        /// is declared NOSAMPLER, and Unity's own idiom samples it through
        /// SpecCube0's sampler.
        /// </summary>
        private static string SamplerOf(string tex) =>
            tex == "unity_SpecCube1" ? "samplerunity_SpecCube0"
            : IncludeDeclared.Contains(tex) || ProbeVolume.ContainsKey(tex) ? "sampler" + tex
            : "sampler_" + tex;

        private string TokenText(IToken t, ParserRuleContext context)
        {
            switch (t.Type)
            {
                case GlslLexer.VEC2: return "float2";
                case GlslLexer.VEC3: return "float3";
                case GlslLexer.VEC4: return "float4";
                case GlslLexer.IVEC2: return "int2";
                case GlslLexer.IVEC3: return "int3";
                case GlslLexer.IVEC4: return "int4";
                case GlslLexer.UVEC2: return "uint2";
                case GlslLexer.UVEC3: return "uint3";
                case GlslLexer.UVEC4: return "uint4";
                case GlslLexer.BVEC2: return "bool2";
                case GlslLexer.BVEC3: return "bool3";
                case GlslLexer.BVEC4: return "bool4";
                case GlslLexer.MAT2: return "float2x2";
                case GlslLexer.MAT3: return "float3x3";
                case GlslLexer.MAT4: return "float4x4";
                case GlslLexer.IDENT:
                    if (context is GlslParser.FieldSelectorContext or GlslParser.DeclaratorContext or
                        GlslParser.ParameterDeclarationContext or GlslParser.StructDeclaratorContext) return null;
                    if (context is GlslParser.IdentifierContext && GlslBindings.IsLocal(context, t.Text)) return null;
                    if (context is GlslParser.IdentifierContext && _storageAccess.TryGetValue(t.Text, out var access))
                        return access;
                    if (_helpers.Any(helper => helper.IDENT().GetText() == t.Text))
                        return _functionNames.GetValueOrDefault(t.Text);
                    return Identifier(t.Text);
                default: return null;
            }
        }

        private string Identifier(string s)
        {
            // HLSLcc prefixes a copy it found unused in THIS stage with
            // `Xhlslcc_UnusedX` -- but the other stage (or another variant) may
            // still read the name, and it reads it without the prefix.  Stripping
            // the marker everywhere is what keeps the declaration and the
            // reference spelled identically; leaving it on produced a block member
            // `Xhlslcc_UnusedXunity_LightData` that no `unity_LightData` reference
            // could resolve.
            bool stripped = false;
            if (s.StartsWith("Xhlslcc_UnusedX", StringComparison.Ordinal))
            {
                s = s["Xhlslcc_UnusedX".Length..];
                stripped = true;
            }
            if (_vertex)
            {
                if (s == "gl_Position") return "o0";
                if (s.StartsWith("in_", StringComparison.Ordinal)) return s;
                if (s.StartsWith("vs_", StringComparison.Ordinal)) return s[3..].ToLowerInvariant();
            }
            else
            {
                if (s == "gl_FragDepth") return "_frag_depth";
                if (s == "gl_FragCoord") return "sv_position";
                if (s.StartsWith("vs_", StringComparison.Ordinal)) return s[3..].ToLowerInvariant();
                // `SV_TargetN` -> `oN`.  Mapping every one of them onto `o0` (which
                // is what a blanket `StartsWith(SV_Target)` did) made a
                // multi-render-target shader write all its targets into the first
                // one: `SV_Target0..3` became four stores to the same register, and
                // three of them were then dead-code-eliminated.  A merge/MRT shader
                // rendered only its first target and still compiled.
                if (s.StartsWith("SV_Target", StringComparison.Ordinal))
                {
                    string idx = s["SV_Target".Length..];
                    if (idx.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0)
                        return idx.Length == 0 ? "o0" : "o" + idx;
                }
            }
            if (s.StartsWith("hlslcc_mtx4x4", StringComparison.Ordinal)) return s["hlslcc_mtx4x4".Length..];
            // A stripped marker with no other rule still changed the name: the
            // caller's `?? raw` fallback must see the stripped spelling, or the
            // block member goes out prefixed while every reference is bare.
            if (stripped) return Renamed.TryGetValue(s, out var r) ? r : s;
            return Renamed.TryGetValue(s, out var t) ? t : null;
        }

        private static readonly Dictionary<string, string> Relations = new(StringComparer.Ordinal)
        {
            ["lessThan"] = "<", ["lessThanEqual"] = "<=",
            ["greaterThan"] = ">", ["greaterThanEqual"] = ">=",
            ["equal"] = "==", ["notEqual"] = "!=",
        };

        private static readonly HashSet<string> BuiltinTypes = new(StringComparer.Ordinal)
        {
            "void", "float", "double", "half", "int", "uint", "bool",
            "float2", "float3", "float4", "int2", "int3", "int4",
            "uint2", "uint3", "uint4", "bool2", "bool3", "bool4",
            "float2x2", "float3x3", "float4x4",
            "sampler1D", "sampler2D", "sampler3D", "samplerCube", "sampler2DArray",
        };

        private static readonly Dictionary<string, string> Renamed = new(StringComparer.Ordinal)
        {
            ["fract"] = "frac",
            ["dFdx"] = "ddx",
            ["dFdy"] = "ddy",
            ["roundEven"] = "round",
            ["inversesqrt"] = "rsqrt",
            ["intBitsToFloat"] = "asfloat",
            ["floatBitsToInt"] = "asint",
            ["floatBitsToUint"] = "asuint",
            ["uintBitsToFloat"] = "asfloat",

            // OpenVR's single-pass-stereo built-in.  Unity's own shaders read
            // `unity_StereoEyeIndex` for the same value, and that is what the
            // CGIncludes declare, so the GLSL spelling is mapped onto it rather
            // than declared locally (the engine fills it per draw call).
            ["gl_ViewID_OVR"] = "unity_StereoEyeIndex",
        };
    }
}
