using NUnit.Framework;
using ShaderRipper.Emit;
using ShaderRipper.Plugin.SpirV;

namespace ShaderRipper.Tests;

[TestFixture]
public sealed class SpirvHlslTests
{
    private const string Fragment = """
        static float4 _8;
        struct SPIRV_Cross_Output { float4 _8 : SV_Target0; };
        void fragment_main() { _8 = 0.0; }
        SPIRV_Cross_Output main() {
            fragment_main();
            SPIRV_Cross_Output result;
            result._8 = _8;
            return result;
        }
        """;

    [Test]
    public void NoInputStageDistinguishesOutputFieldFromGlobal()
    {
        string text = SpirvHlsl.Rewrite(Fragment, false);
        Assert.That(text, Does.Contain("struct SPIRV_Cross_Input_ps { float4 pos : SV_Position; };")
            .And.Contain("frag(SPIRV_Cross_Input_ps stage_input)")
            .And.Contain("result._8 = ps_8;").And.Not.Contain("fragment_main"));
        Assert.That(HlslTree.Parse(text).Errors, Is.Zero);
    }

    [Test]
    public void ScopeAndRegisterTokensDetermineBindings()
    {
        const string resources = """
            // _12 : register(t9) and _8
            Texture2D<float4> _12 : register /* hi */ ( t3, space0 );
            SamplerState __12_sampler : register(s3);
            cbuffer _40_7 : register(b2) { float4 _7_m0 : packoffset(c0); };
            float4 sampleTex(float2 uv) { return _12.Sample(__12_sampler, uv) * _7_m0; }
            float4 other(float4 _12) { return _12; }
            """;
        string text = SpirvHlsl.Rewrite(resources + "\n" + Fragment, false,
            new Dictionary<int, string> { [3] = "_Atlas" },
            new Dictionary<string, string> { ["_40_7"] = "Material", ["_7_m0"] = "_Color" });
        Assert.That(text, Does.Contain("// _12 : register(t9) and _8")
            .And.Contain("Texture2D<float4> _Atlas : register /* hi */ ( t3, space0 );")
            .And.Contain("_Atlas.Sample(sampler_Atlas, uv) * _Color")
            .And.Contain("cbuffer Material").And.Contain("float4 other(float4 _12) { return _12; }"));
    }

    [Test]
    public void SingleStatementBranchesReturnTheActualWrapperEpilogue()
    {
        string text = SpirvHlsl.Rewrite("""
            struct SPIRV_Cross_Input { float2 pos : TEXCOORD0; float2 pos0 : TEXCOORD1; };
            struct SPIRV_Cross_Output { float4 col : SV_Target; };
            static float4 col;
            void body ( ) { if (col.x < 0) return /* ! */ ; else col.y = 1; }
            SPIRV_Cross_Output main ( SPIRV_Cross_Input input ) {
                body /* call */ ( );
                SPIRV_Cross_Output output;
                output.col = col * 2;
                return output;
            }
            """, false, interpolators: ["vs_COLOR2", "vs_TEXCOORD4"]);
        var doc = HlslTree.Parse(text);
        Assert.That(doc.Errors, Is.Zero);
        Assert.That(doc.Nodes<HlslParser.ReturnStmtContext>().Count(), Is.EqualTo(2));
        Assert.That(doc.Nodes<HlslParser.ReturnStmtContext>().All(r => r.expression() != null), Is.True);
        Assert.That(text, Does.Contain("float4 pos1 : SV_Position;")
            .And.Contain("float2 pos : COLOR2;").And.Contain("float2 pos0 : TEXCOORD4;"));
    }

    [Test]
    public void SharedHelperWithMoreThanOneCallerRemainsCallable()
    {
        var text = SpirvHlsl.Rewrite(Fragment + "\nvoid other(){ fragment_main(); }", false);
        Assert.That(text, Does.Contain("void fragment_main()").And.Contain("void other(){ fragment_main(); }"));
    }

    [Test]
    public void MatrixRecoveryRequiresMatrixDeclarationsAndRealDataFlow()
    {
        const string product = """
            float4x4 M;
            float4 values[4];
            void transform(float4 p) {
                float4 acc;
                acc = p.yyyy * M[1]; acc = (M[0] * p.xxxx) + acc;
                acc = (M[2] * p.zzzz) + acc; acc = acc + M[3];
                acc = p.yyyy * values[1]; acc = (values[0] * p.xxxx) + acc;
                acc = (values[2] * p.zzzz) + acc; acc = acc + values[3];
            }
            """;
        var text = SpirvHlsl.Rewrite(product + "\n" + Fragment, false);
        Assert.That(text, Does.Contain("mul(M, float4(p.xyz, 1.0))")
            .And.Contain("p.yyyy * values[1]").And.Not.Contain("mul(values,"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AuthoredPositionInversionRemainsUnderShaderControl(bool negate)
    {
        const string flip = "gl_Position.y = -gl_Position.y;";
        var text = SpirvHlsl.Rewrite($$"""
            static float4 gl_Position;
            struct SPIRV_Cross_Input { float4 v : TEXCOORD0; };
            struct SPIRV_Cross_Output { float4 gl_Position : SV_Position; };
            void body() { gl_Position.x = 1; {{(negate ? flip : "")}} }
            SPIRV_Cross_Output main(SPIRV_Cross_Input input)
            {
                gl_Position = input.v;
                body();
                SPIRV_Cross_Output result;
                result.gl_Position = gl_Position;
                return result;
            }
            """, true, attributes: ["in_POSITION0"]);
        Assert.That(text, Does.Contain("float4 v : POSITION;"));
        Assert.That(text.Contains(flip, StringComparison.Ordinal), Is.EqualTo(negate));
    }

    [Test]
    public void BrokenWrapperFailsBeforeApplyingPartialRenames()
    {
        Assert.Throws<InvalidDataException>(() => SpirvHlsl.Rewrite(Fragment + "\n}", false));
    }
}
