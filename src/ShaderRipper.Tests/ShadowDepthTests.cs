using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

public class ShadowDepthTests
{
    [TestCase("p.xy = p.yx;", "", "", 2)]
    [TestCase("p.b = p.x;", "", "", 0)]
    [TestCase("p.z += 0.1;", "", "", 0)]
    [TestCase("", "if (p.x > 0.0) { vs_TEXCOORD0 = p.w; }", "", 0)]
    [TestCase("", "gl_Position.z += 1.0;", "", 0)]
    [TestCase("", "", "if (value > 0.0) { vs_TEXCOORD0 += 1.0; }", 0)]
    [TestCase("", "", "value = vs_TEXCOORD0 * unity_FogParams.z + unity_FogParams.y;", 2)]
    public void DepthMustSurviveEveryWrite(string before, string after, string fragment, int uses)
    {
        var result = GlslTranslator.Translate($$"""
            #ifdef VERTEX
            vec4 p;
            out float vs_TEXCOORD0;
            void main()
            {
                gl_Position=p;
                {{before}}
                vs_TEXCOORD0=p.z;
                {{after}}
            }
            #endif
            #ifdef FRAGMENT
            uniform vec4 unity_FogParams;
            in float vs_TEXCOORD0;
            float value;
            out vec4 SV_Target0;
            void main()
            {
                {{fragment}}
                value=(vs_TEXCOORD0) /* depth */ * unity_FogParams.y;
                SV_Target0.x=vs_TEXCOORD0*unity_FogParams.z+unity_FogParams.w;
            }
            #endif
            """);
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl.Split("UNITY_Z_0_FAR_FROM_CLIPSPACE").Length - 1, Is.EqualTo(uses));
    }

    private static string Translate(string stage, string body)
    {
        var result = GlslTranslator.Translate($$"""
            #ifdef {{stage}}
            uniform vec4 unity_LightShadowBias;
            uniform vec4 _LightProjectionParams;
            uniform samplerCubeShadow hlslcc_zcmp_ShadowMapTexture;
            vec4 p;
            vec4 tmp;
            vec4 v;
            float depth;
            float d;
            float other;
            float r;
            void main()
            {
                {{body}}
            }
            #endif
            """);
        Assert.That(result.ParseErrors, Is.Zero);
        return result.Hlsl;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ClampedShadowPositionRestoresPlatformBias(bool cube)
    {
        string body = cube ? """
            tmp.x=max((-p.w),p.z);
            tmp.x = (-p.z)+tmp.x;
            gl_Position.z = unity_LightShadowBias.y * tmp.x + p.z;
            gl_Position.xyw = p.xyw;
            """ : """
            tmp.x=unity_LightShadowBias.x/p.w;
            tmp.x=clamp(tmp.x, 0.0, 1.0);
            depth=p.z+tmp.x;
            tmp.x=max((-p.w), /* shadow clamp */ depth);
            gl_Position.xyw=p.xyw;
            p.x=(-depth)+tmp.x;
            gl_Position.z=unity_LightShadowBias.y*p.x+depth;
            """;
        Assert.That(Translate("VERTEX", body), Does.Contain("UnityApplyLinearShadowBias(p).z"));
        Assert.That(Translate("VERTEX", body.Replace("unity_LightShadowBias.y", "unity_LightShadowBias.z")),
            Does.Not.Contain("UnityApplyLinearShadowBias"));
        Assert.That(Translate("VERTEX", body.Replace("p.w", "v.w")),
            Does.Not.Contain("UnityApplyLinearShadowBias"));
    }

    [TestCase(1)]
    [TestCase(4)]
    public void CubeTapsUseProjectedDepthOnlyWhileLive(int taps)
    {
        var lines = new List<string> {
            "d = d * _LightProjectionParams.w;",
            "d=_LightProjectionParams.y / d;",
            "d = d + (-_LightProjectionParams.x);"
        };
        for (int i = 0; i < taps; ++i)
        {
            if (taps > 1) lines.Add("v.xyz = p.xyz + vec3(0.1, 0.1, 0.1);");
            lines.Add($"vec4 uv{i}=vec4(v.xyz, /* projected */d);");
            lines.Add($"r=texture( hlslcc_zcmp_ShadowMapTexture, uv{i} );");
        }
        string body = "if(other > 0.0) {\n" + string.Join("\n", lines) + "\n}";
        string output = Translate("FRAGMENT", body);
        Assert.That(output.Split("UNITY_SAMPLE_TEXCUBE_SHADOW").Length - 1, Is.EqualTo(taps));
        Assert.That(output.Split("1.0 - uv.w").Length - 1, Is.EqualTo(1));
        foreach (var invalid in new[] {
            body.Replace("/* projected */d", "other"),
            body.Replace("_LightProjectionParams.y", "_LightProjectionParams.z"),
            body.Replace("vec4 uv0", "if (other > 1.0) { d = other; } vec4 uv0"),
            body.Replace("vec4 uv0", "d *= 0.25; vec4 uv0"),
            body.Replace("vec4 uv0", "d = other; vec4 uv0")
        })
            Assert.That(Translate("FRAGMENT", invalid), Does.Not.Contain("UNITY_SAMPLE_TEXCUBE_SHADOW"));
    }
}
