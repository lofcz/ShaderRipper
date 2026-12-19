using System.Linq;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

public class ShaderLabBindingTests
{
    private static string Merge(string vertex, string fragment) => string.Join("\n", ShaderLab.Merge(
        new ShaderLab.Stage { Hlsl = vertex, Entry = "vert" },
        new ShaderLab.Stage { Hlsl = fragment, Entry = "frag" }));

    private const string Vertex = """
        cbuffer Shared : register(b3) { float4 cb3[8]; };
        float4 vert() : SV_Position { return cb3[0]; }
        """;

    [TestCase("c0.x + c1.x")]
    [TestCase("c0.xy")]
    [TestCase("c2147483648.z")]
    public void UnsupportedPackOffsetsCannotDropTheOtherMembers(string offset)
    {
        string source = $"cbuffer Data : register(b1) {{ float a : packoffset(c0.x); float b : packoffset({offset}); }};";
        Assert.That(Merge(Vertex, source + "\nfloat4 frag(){ return a + b; }"), Does.Contain(source));
    }

    [Test]
    public void GuardedHelperAndEntryKeepTheirPreprocessorScope()
    {
        const string fragment = """
            # ifndef OWN_HELPER
            #define OWN_HELPER
            #ifdef MODE
            float helper() { return 1; }
            #else
            float helper() { return 2; }
            #endif
            #endif
            float4 main() : SV_Target { return helper(); }
            """;
        string text = Merge(Vertex, fragment);
        Assert.That(text, Does.Contain(fragment.Replace("main()", "frag()")));
    }

    [TestCase("#if X\nfloat a;\n#endif")]
    [TestCase("#if X\nfloat4 helper() { return 1; }")]
    [TestCase("#else\n#endif")]
    [TestCase("#if X\n#else\n#else\n#endif")]
    public void AmbiguousPreprocessorSectionsStayIntact(string section)
    {
        string source = section + "\nfloat4 frag() { return 0; }";
        Assert.That(Merge(Vertex, source), Does.Contain(source));
    }

    [TestCase("float4 frag() : SV_Target { return 1; }", "pos")]
    [TestCase("struct stage_in { float2 pos : TEXCOORD0; }; float4 frag(stage_in i) : SV_Target { return i.pos.xyxy; }", "pos_")]
    [TestCase("struct stage_in { float4 clip : SV_Position; }; float4 frag(stage_in i) : SV_Target { return i.clip; }", "clip")]
    public void SyntheticVertexAlwaysWritesOneClipPosition(string body, string position)
    {
        var pass = new ShaderLab.PassText { Chains = [new ShaderLab.VariantChain { Bodies = [body] }] };
        var sub = new ShaderLab.SubShaderText { Passes = [pass] };
        string shader = ShaderLab.Wrap("Test/Fullscreen", "", [sub], []);
        Assert.That(shader, Does.Contain($"o.{position} = float4(uv * float2("));
    }

    [Test]
    public void PreparedVariantsShareOneParseForBindingsInputsAndSections()
    {
        const string source = """
            struct stage_in { float2 coord : TEXCOORD0; }; Texture2D tex : register(t0);
            float4 frag(stage_in i) : SV_Target { return 0; }
            """;
        var program = HlslDeclarations.Analyze(source, variant: true);
        Assert.That(program.Inputs.Single(), Is.EqualTo(("float2", "coord", "TEXCOORD0")));
        Assert.That(program.Body, Is.EqualTo(ShaderLab.WithoutRegisterBindings(source)));
        Assert.That(program.Sections[2].Single(), Does.StartWith("float4 frag("));
        var malformed = HlslDeclarations.Analyze(source + "?", variant: true);
        Assert.That(malformed.Body, Is.EqualTo(source + "?"));
        Assert.That(malformed.Sections, Is.Null);
    }

    [Test]
    public void PreserveMixedAndConditionalLayoutsAsAUnit()
    {
        const string layout = """
            cbuffer Mixed : register(b2) {
                float4 first : packoffset(c0);
                float4 second /*implicit*/;
            };
            """;
        string text = Merge(Vertex, layout + "\nfloat4 frag(){ return second; }");
        Assert.That(text, Does.Contain(layout));
        Assert.That(text.Split("/*implicit*/"), Has.Length.EqualTo(2));
    }

    [Test]
    public void ResourceNamesDoNotCaptureExistingBindings()
    {
        var merged = Merge("ByteAddressBuffer tex : register(t0); float4 vert(){ return 0; }",
            "Texture2D tex : register(t0); float4 frag(float4 tex_frag){ return tex.Load(0) + tex_frag; }");
        Assert.That(merged, Does.Contain("Texture2D tex_frag_;").And.Contain("tex_frag_.Load(0) + tex_frag"));
    }

    [Test]
    public void LinkedStagesUseOneInterfaceAndRespectTheActualInputName()
    {
        var merged = Merge("""
            struct SPIRV_Cross_Output_vs { float4 clip : SV_Position; float2 uv : TEXCOORD0; };
            SPIRV_Cross_Output_vs vert() { SPIRV_Cross_Output_vs result; return result; }
            """, """
            struct SPIRV_Cross_Input_ps { float2 coord /*input*/ : TEXCOORD0; };
            struct SPIRV_Cross_Output_ps { float4 color : SV_Target; };
            SPIRV_Cross_Output_ps frag(SPIRV_Cross_Input_ps p) {
                SPIRV_Cross_Output_ps result;
                result.color = p.coord.xyxy;
                return result;
            }
            """);
        Assert.That(merged.Split("struct v2f"), Has.Length.EqualTo(2));
        Assert.That(merged, Does.Contain("v2f vert()").And.Contain("/*input*/")
            .And.Contain("SPIRV_Cross_Output_pixel frag(v2f p)").And.Contain("p.uv.xyxy"));
        Assert.That(HlslTree.Parse(merged).Errors, Is.Zero);
    }

    [Test]
    public void RegisterBindingsAreDeclarationNodesEvenAcrossLines()
    {
        const string prefix = """
            // Texture2D fake : register(t0);
            #define BIND : register(t1)
            /* cbuffer A : register(b0) */
            Texture2D a : register(t2, strange);
            float4 b : register(c1 + 1);
            """;
        const string source = prefix + "\nTexture2D c : /*slot*/ register(\r\n t0, space2);";
        Assert.That(ShaderLab.WithoutRegisterBindings(source), Is.EqualTo(prefix + "\nTexture2D c/*slot*/\r\n ;"));
        Assert.That(ShaderLab.WithoutRegisterBindings(source + "@"), Is.EqualTo(source + "@"));
    }

    [Test]
    public void PackedReferencesRespectParametersLocalBlocksAndLoopLifetimes()
    {
        string merged = Merge(Vertex, """
            struct S { float2 coord; };
            cbuffer Shared : register(b1) { float2 coord : packoffset(
                c2 /*row*/ . z); };
            float2 helper(float2 coord) { return coord; }
            float4 frag(S s) : SV_Target {
                // coord.gr
                float2 value = coord /*packed*/ . gr + s.coord;
                { float2 coord = value; value += coord; }
                for (int coord = 0; coord < 1; ++coord) { value += coord; }
                return float4(value, coord);
            }
            """);
        Assert.That(merged, Does.Contain("float2 helper(float2 coord) { return coord; }")
            .And.Contain("cb3[2] /*packed*/ . wz + s.coord")
            .And.Contain("float2 coord = value; value += coord;")
            .And.Contain("int coord = 0; coord < 1; ++coord").And.Contain("value += coord; }")
            .And.Contain("return float4(value, cb3[2].zw);").And.Contain("/*row*/").And.Contain("// coord.gr"));
        Assert.That(HlslTree.Parse(merged).Errors, Is.Zero);
    }

    [Test]
    public void DynamicIndicesAndTextureCoordinatesKeepNestedExpressions()
    {
        string merged = Merge(Vertex, """
            cbuffer Shared : register(b0) {
                float4 rows[3] : packoffset(c1);
                float4 _Map_ST : packoffset(c4);
                int index : packoffset(c6.x);
            };
            float4 frag(float2 uv : TEXCOORD0) : SV_Target {
                return rows[ids[index]] + TRANSFORM_TEX(
                    max(uv /*coord*/, float2(1,2)), _Map).xyxy;
            }
            """);
        Assert.That(merged, Does.Contain("cb3[1 + (ids[asint(cb3[6].x)])]")
            .And.Contain("max(uv /*coord*/, float2(1,2))).xy * cb3[4].xy")
            .And.Contain("cb3[4].zw).xyxy").And.Not.Contain("TRANSFORM_TEX("));
        Assert.That(HlslTree.Parse(merged).Errors, Is.Zero);
    }

    [Test]
    public void AliasesDoNotRewriteMacroBodiesMemberNamesOrShadowedTextures()
    {
        string merged = Merge("ByteAddressBuffer tex : register(t1); float4 vert() { return 0; }", """
            #define READ(x) tex.Load(x)
            struct Data { float tex; };
            Texture2D /*a*/ tex : register(t1);
            float helper(Data d, float tex) { return d.tex + tex; }
            [branch] float4
            main() : SV_Target { return tex.Load(0); }
            """);
        Assert.That(merged, Does.Contain("#define READ(x) tex.Load(x)")
            .And.Contain("Texture2D /*a*/ tex_frag;")
            .And.Contain("float helper(Data d, float tex) { return d.tex + tex; }")
            .And.Contain("frag() : SV_Target { return tex_frag.Load(0); }"));
    }

    [Test]
    public void TargetAndEntryDetectionIgnoreCommentsPrototypesAndCalls()
    {
        const string source = """
            // float4 vert() { return texture.Load(0); }
            float4 frag();
            float4 helper() { return frag(); }
            """;
        var analysis = HlslDeclarations.Analyze(source);
        Assert.That(analysis.Vertex || analysis.Fragment || analysis.Model5, Is.False);
        Assert.That(HlslDeclarations.Analyze("float4 frag() { return tex . Load /*data*/ (0); }").Model5, Is.True);
    }
}
