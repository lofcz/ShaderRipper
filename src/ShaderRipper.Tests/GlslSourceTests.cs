using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

[TestFixture]
public class GlslSourceTests
{
    [Test]
    public void GuardedStagesUseTheirOwnTextureTablesAndSharedDeclarations()
    {
        const string input = """
            #version 430
            // #ifdef FRAGMENT
            uniform vec4 _Tint;
            # if defined ( VERTEX ) // stage
                flat out highp vec2 vs_UV;
                in highp vec4 in_POSITION0, in_COLOR0;
                #if ENABLED
                    #define NESTED 1
                #endif
                UNITY_LOCATION /* annotation */ ( 3 ) uniform sampler2D _Vertex;
                void main() { gl_Position = in_POSITION0 + _Tint; }
            # elif defined(FRAGMENT)
                layout ( binding = 1, location = 3 ) uniform highp sampler2D _Pixel;
                /* layout(location=4) uniform sampler2D _NotBound; */
                out vec4 SV_Target0;
                void main() { SV_Target0 = _Tint; }
            # endif
            """;
        var source = new GlslSource(input);
        Assert.That(source.Errors, Is.Zero);
        Assert.That(source.Stages, Has.Count.EqualTo(2));
        var names = new GlslSource.Interface();
        names.Include(source);
        Assert.That(names.Inputs, Is.EqualTo(new[] { "in_POSITION0", "in_COLOR0" }));
        Assert.That(names.Interpolators, Is.EqualTo(new[] { "vs_UV" }));
        Assert.That(names.VertexTextures, Is.EqualTo(new Dictionary<int, string> { [3] = "_Vertex" }));
        Assert.That(names.FragmentTextures, Is.EqualTo(new Dictionary<int, string> { [3] = "_Pixel" }));
        var result = GlslTranslator.Translate(source, null);
        Assert.That(result.Hlsl, Does.Contain(" vert(").And.Contain(" frag(").And.Contain("float4 _Tint;"));
    }

    [Test]
    public void IdentifierReferencesExcludeTriviaFieldsAndNamePrefixes()
    {
        var result = GlslTranslator.Translate("""
            #ifdef FRAGMENT
            // gl_FragCoord gl_SampleID bitfieldExtract( _LightColor0
            #define EXAMPLE gl_FragDepth
            struct V { vec4 unity_ProbeVolumeParams; };
            out vec4 SV_Target0;
            void main()
            {
                V v;
                vec4 gl_FragCoordCopy = v.unity_ProbeVolumeParams;
                SV_Target0 = gl_FragCoordCopy;
            }
            #endif
            """);
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Not.Contain("SV_Depth").And.Not.Contain("SV_SampleIndex")
            .And.Not.Contain("sv_position").And.Not.Contain("_sri_bitfield")
            .And.Not.Contain("_LightColor0").And.Not.Contain("UNITY_LIGHT_PROBE_PROXY_VOLUME"));
    }

    [Test]
    public void MatrixAndDepthRewritesUseNodesEvenWhenOperationsShareALine()
    {
        var result = GlslTranslator.Translate("""
            #ifdef VERTEX
            uniform vec4 hlslcc_mtx4x4_M[4];
            uniform vec4 _Tex_ST;
            uniform vec4 unity_FogParams;
            in vec4 in_POSITION0;
            out vec2 vs_TEXCOORD0;
            void main()
            {
                vec4 r; vec4 v = in_POSITION0;
                r = hlslcc_mtx4x4_M[1]*vec4(v.y); r = v.xxxx * hlslcc_mtx4x4_M[0] + r;
                r = r + hlslcc_mtx4x4_M[2] * v.zzzz; r = (hlslcc_mtx4x4_M[3] + r);
                gl_Position=r; vs_TEXCOORD0.x = r.z * unity_FogParams.x;
                vs_TEXCOORD0.y = hlslcc_mtx4x4_M /* column */ [ (2) ].y;
            }
            #endif
            """);
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Contain("r = mul(_M, float4(v.xyz, 1.0));")
            .And.Contain("UNITY_Z_0_FAR_FROM_CLIPSPACE(r.z)")
            .And.Contain("(_M._m02_m12_m22_m32).y"));
    }

    [Test]
    public void ArrayAndMatrixReadsWithTheSameFieldSpellingStayDistinct()
    {
        var result = GlslTranslator.Translate("""
            #ifdef VERTEX
            struct Data { vec4 M[4]; };
            uniform vec4 hlslcc_mtx4x4M[4];
            void main() {
                Data data; int i=1;
                gl_Position = data.M[i] + hlslcc_mtx4x4M[i];
            }
            #endif
            """);
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Contain("data.M[i] + transpose(M)[i]"));
    }

    [Test]
    public void UnguardedStageIsInferredFromAnExactBuiltinToken()
    {
        var result = GlslTranslator.Translate("void main(){ gl_Position = vec4(gl_VertexID); }");
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Contain(" vert(").And.Contain("SV_VertexID").And.Not.Contain(" frag("));
        Assert.That(new GlslSource("// #ifdef VERTEX\nfloat gl_PositionCopy;").Stages, Is.Empty);
    }

    [Test]
    public void MissingStageTerminatorAndBadTokensAreReported()
    {
        Assert.That(new GlslSource("#ifdef VERTEX\nvoid main(){}").Errors, Is.Positive);
        Assert.That(new GlslSource("#ifdef FRAGMENT\nvoid main() { @ }\n#endif").Errors, Is.Positive);
    }

    [TestCase("KEY_A", true)]
    [TestCase("KEY_A // name", false)]
    [TestCase("KEY_A\n#pragma other", false)]
    [TestCase("2_KEY_A", false)]
    [TestCase("", false)]
    public void ConditionalTargetMustBeOneIdentifier(string symbol, bool expected) =>
        Assert.That(GlslSource.IsIdentifier(symbol), Is.EqualTo(expected));
}
