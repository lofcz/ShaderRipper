using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

public class ShadowOwnershipTests
{
    private static string Translate(string source)
    {
        var result = GlslTranslator.Translate(source);
        Assert.That(result.ParseErrors, Is.Zero);
        return result.Hlsl;
    }

    private const string Fog = "UNITY_Z_0_FAR_FROM_CLIPSPACE";

    private static string Stages(string vertex = "", string fragment = "", string after = "",
        string output = "out float vs_TEXCOORD0;", string input = "in float vs_TEXCOORD0;",
        string assign = "vs_TEXCOORD0 = p.z;", string read = "vs_TEXCOORD0") => Translate($$"""
        #ifdef VERTEX
        vec4 p;
        {{output}}
        void bump(inout vec4 arg) { arg.z += 1.0; }
        void main() {
            gl_Position = p;
            {{vertex}}
            {{assign}}
            {{after}}
        }
        #elif defined(FRAGMENT)
        uniform vec4 unity_FogParams;
        {{input}}
        out vec4 SV_Target0;
        void main() {
            {{fragment}}
            SV_Target0.x = {{read}} * unity_FogParams.y;
        }
        #endif
        """);

    [TestCase("float v = p.b++;")]
    [TestCase("float v = (p.p = 2.0);")]
    [TestCase("bump(p);")]
    [TestCase("vec4 p = vec4(0.0);")]
    [TestCase("float vs_TEXCOORD0 = 0.0;")]
    public void ClobbersAndShadowedOutputsCannotExportDepth(string statement) =>
        Assert.That(Stages(vertex: statement), Does.Not.Contain(Fog));

    [TestCase("float vs_TEXCOORD0 = 1.0;")]
    [TestCase("vec4 unity_FogParams = vec4(1.0);")]
    [TestCase("float t = ++vs_TEXCOORD0;")]
    public void FragmentBindingsMustRemainTheAuthoredInputs(string statement) =>
        Assert.That(Stages(fragment: statement), Does.Not.Contain(Fog));

    [TestCase("gl_Position.b = 0.0;")]
    [TestCase("float v = gl_Position.p++;")]
    [TestCase("gl_Position[2] += 1.0;")]
    [TestCase("if (p.x > 0.0) { gl_Position.xyz = p.xyz; }")]
    public void ClipLaneAliasesInvalidateStageTransfer(string statement) =>
        Assert.That(Stages(after: statement), Does.Not.Contain(Fog));

    [TestCase("float local = 0.1;", "local.r", "local", true)]
    [TestCase("vec4 local = vec4(0.1);", "local.x", "local", false)]
    public void ScalarAliasesRequireAScalarDeclaration(string declaration, string depth, string read, bool expect)
    {
        string hlsl = Translate($$"""
            #ifdef VERTEX
            uniform vec4 unity_FogParams;
            void main() {
                {{declaration}}
                gl_Position.z = {{depth}};
                float factor = {{read}} * unity_FogParams.y;
            }
            #endif
            """);
        Assert.That(hlsl.Contains(Fog), Is.EqualTo(expect));
    }

    [TestCase("vec4 unity_FogParams;")]
    [TestCase("uniform vec3 unity_FogParams;")]
    public void ExplicitLookalikeIsNotTheEngineFogUniform(string declaration)
    {
        var hlsl = Translate($$"""
            #ifdef VERTEX
            {{declaration}}
            void main() {
                vec4 pos = vec4(0.0);
                gl_Position = pos;
                float factor = pos.z * unity_FogParams.y;
            }
            #endif
            """);
        Assert.That(hlsl, Does.Not.Contain(Fog));
    }

    [Test]
    public void IndependentLanesAndNestedScopeDoNotKillDepth()
    {
        string hlsl = Stages("p.rg = p.gr; { vec4 p; p.z = 0.0; }",
            "{ float vs_TEXCOORD0 = 0.0; vs_TEXCOORD0 += 1.0; }", "gl_Position.xy = p.xy;",
            assign: "vs_TEXCOORD0 = p.b;");
        Assert.That(hlsl, Does.Contain(Fog + "(texcoord0)"));
    }

    [Test]
    public void VaryingIdentityIncludesTypeLocationAndSelectedLane()
    {
        Assert.That(Stages(output: "layout(location=0) out float vs_TEXCOORD0;",
            input: "layout(location=1) in float vs_TEXCOORD0;"), Does.Not.Contain(Fog));
        Assert.That(Stages(input: "in vec4 vs_TEXCOORD0;", read: "vs_TEXCOORD0.x"), Does.Not.Contain(Fog));
        string Sample(string lane) => Stages(output: "out vec4 vs_TEXCOORD0;", input: "in vec4 vs_TEXCOORD0;",
            assign: "vs_TEXCOORD0.b = p.z;", read: "vs_TEXCOORD0." + lane);
        Assert.That(Sample("z"), Does.Contain(Fog));
        Assert.That(Sample("x"), Does.Not.Contain(Fog));
    }

    [Test]
    public void PreClipFogWriteCannotReplaceItsOwnDepth()
    {
        string hlsl = Translate("""
            #ifdef VERTEX
            uniform vec4 unity_FogParams;
            void main() {
                vec4 p = vec4(1.0);
                p.b = p.z * unity_FogParams.y;
                gl_Position = p;
            }
            #endif
            """);
        Assert.That(hlsl, Does.Not.Contain(Fog));
    }

    private static string Caster(string before, string depth, string after) => Translate($$"""
        #ifdef VERTEX
        uniform vec4 unity_LightShadowBias;
        vec4 p;
        vec4 tmp;
        float z;
        void main() {
            {{before}}
            tmp.x = unity_LightShadowBias.x / p.w;
            tmp.x = clamp(tmp.x, 0.0, 1.0);
            {{depth}} = p.z + tmp.x;
            tmp.x = max(-p.w, {{depth}});
            gl_Position.xyw = p.xyw;
            p.x = -{{depth}} + tmp.x;
            gl_Position.z = unity_LightShadowBias.y * p.x + {{depth}};
            {{after}}
        }
        #endif
        """);

    [TestCase("vec4 unity_LightShadowBias;", "z", "", false)]
    [TestCase("", "tmp.r", "", false)]
    [TestCase("", "tmp.x", "", false)]
    [TestCase("", "z", "gl_Position.a = 1.0;", false)]
    [TestCase("", "z", "gl_Position.z *= 2.0;", false)]
    [TestCase("", "tmp.y", "", true)]
    [TestCase("", "z", "", true)]
    public void BiasSourceAndOutputMustSurviveTheFinalStep(string before, string depth, string after, bool expect) =>
        Assert.That(Caster(before, depth, after).Contains("UnityApplyLinearShadowBias(p).z"), Is.EqualTo(expect));

    [TestCase("vec4 _LightProjectionParams;", "", false)]
    [TestCase("samplerCubeShadow hlslcc_zcmp_ShadowMapTexture;", "", false)]
    [TestCase("", "float unrelated = d++;", false)]
    [TestCase("", "float unrelated = (d = 1.0);", false)]
    [TestCase("", "float unrelated = 0.25;", true)]
    public void CubeCoordinatesRequireLiveProjectionAndGlobalSampler(string before, string inner, bool expect)
    {
        var output = Translate($$"""
            #ifdef FRAGMENT
            uniform vec4 _LightProjectionParams;
            uniform samplerCubeShadow hlslcc_zcmp_ShadowMapTexture;
            void main() {
                {{before}}
                float d = 2.0;
                vec4 v = vec4(1.0);
                d = d * _LightProjectionParams.w;
                d = _LightProjectionParams.y / d;
                d = d + (-_LightProjectionParams.x);
                {{inner}}
                vec4 coord = vec4(v.xyz, d);
                float r = texture(hlslcc_zcmp_ShadowMapTexture, coord);
            }
            #endif
            """);
        Assert.That(output.Contains("UNITY_SAMPLE_TEXCUBE_SHADOW"), Is.EqualTo(expect));
    }
}
