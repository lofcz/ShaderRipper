using System.Text.RegularExpressions;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

[TestFixture]
public class GlslLightingTests
{
    [Test]
    public void OnlyClipDepthFogReceivesPlatformDepthConversion()
    {
        var result = GlslTranslator.Translate("""
            #ifdef VERTEX
            uniform vec4 unity_FogParams;
            in vec4 in_POSITION0;
            out float vs_TEXCOORD0;
            out float vs_TEXCOORD1;
            out float vs_TEXCOORD2;
            out float vs_TEXCOORD3;
            vec4 u_xlat0;
            void main()
            {
                u_xlat0 = in_POSITION0;
                gl_Position = u_xlat0;
                u_xlat0.xy = in_POSITION0.yx;
                vs_TEXCOORD0 = u_xlat0.z;
                vs_TEXCOORD1 = in_POSITION0.y;
                vs_TEXCOORD2 = u_xlat0.z * unity_FogParams.z + unity_FogParams.w;
                u_xlat0.xyz = in_POSITION0.zyx;
                vs_TEXCOORD3 = u_xlat0.z;
            }
            #endif
            #ifdef FRAGMENT
            uniform vec4 unity_FogParams;
            in float vs_TEXCOORD0;
            in float vs_TEXCOORD1;
            in float vs_TEXCOORD3;
            out vec4 SV_Target0;
            void main()
            {
                SV_Target0.x = vs_TEXCOORD0 * unity_FogParams.y;
                SV_Target0.y = vs_TEXCOORD1 * unity_FogParams.y;
                SV_Target0.z = vs_TEXCOORD3 * unity_FogParams.y;
            }
            #endif
            """);
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Contain("UNITY_Z_0_FAR_FROM_CLIPSPACE(u_xlat0.z) * unity_FogParams.z"));
        Assert.That(result.Hlsl, Does.Contain("UNITY_Z_0_FAR_FROM_CLIPSPACE(texcoord0) * unity_FogParams.y"));
        Assert.That(result.Hlsl, Does.Contain("= texcoord1 * unity_FogParams.y"));
        Assert.That(result.Hlsl, Does.Contain("= texcoord3 * unity_FogParams.y"));
    }

    [Test]
    public void FragmentPreservesUnusedVertexOutputsAndRegisterOrder()
    {
        var result = GlslTranslator.Translate("""
            #ifdef VERTEX
            out vec4 vs_COLOR0;
            out vec4 vs_COLOR1;
            out vec2 vs_TEXCOORD0;
            void main()
            {
                gl_Position = vec4(0.0);
                vs_COLOR0 = vec4(0.0);
                vs_COLOR1 = vec4(1.0);
                vs_TEXCOORD0 = vec2(0.0);
            }
            #endif
            #ifdef FRAGMENT
            in vec2 vs_TEXCOORD0;
            in vec4 vs_COLOR0;
            out vec4 SV_Target0;
            void main() { SV_Target0 = vs_COLOR0 * vs_TEXCOORD0.x; }
            #endif
            """);

        Assert.That(result.ParseErrors, Is.Zero);
        string fields(string name) => Regex.Match(result.Hlsl, @"struct " + name + @"\s*\{([^}]+)\}").Groups[1].Value;
        Assert.That(fields("vs_in"), Does.Contain("COLOR1"));
        Assert.That(fields("vs_in"), Is.EqualTo(fields("vs_out")));
    }

    [Test]
    public void MatrixArrayKeepsTheMatrixAndColumnIndices()
    {
        var result = GlslTranslator.Translate("""
            #ifdef VERTEX
            uniform vec4 hlslcc_mtx4x4_Bones[16];
            void main()
            {
                gl_Position = hlslcc_mtx4x4_Bones[9];
            }
            #endif
            """);

        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Contain("float4x4 _Bones[4];"));
        Assert.That(result.Hlsl, Does.Contain("_Bones[2]._m01_m11_m21_m31"));
    }

    [TestCase("sampler2DShadow", "Texture2D", "textureLod(hlslcc_zcmp_ShadowMapTexture, uv, 0.0)",
        "SampleCmpLevelZero(sampler_ShadowMapTexture, (uv).xy, (uv).z)")]
    [TestCase("samplerCubeShadow", "TextureCube", "texture(hlslcc_zcmp_ShadowMapTexture, uv)",
        "SampleCmp(sampler_ShadowMapTexture, (uv).xyz, (uv).w)")]
    public void ComparisonSamplerRecoversBindingAndDepth(string type, string texture, string call, string hlsl)
    {
        var result = GlslTranslator.Translate($$"""
            #ifdef FRAGMENT
            uniform {{type}} hlslcc_zcmp_ShadowMapTexture;
            out vec4 SV_Target0;
            void main()
            {
                vec4 uv = vec4(0.0);
                SV_Target0.x = {{call}};
            }
            #endif
            """);

        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Contain(texture + "<float> _ShadowMapTexture;"));
        Assert.That(result.Hlsl, Does.Contain("SamplerComparisonState sampler_ShadowMapTexture;"));
        Assert.That(result.Hlsl, Does.Contain("_ShadowMapTexture." + hlsl));
        Assert.That(result.Hlsl, Does.Not.Contain("hlslcc_zcmp"));
    }

    [Test]
    public void ComparisonAndOrdinarySamplerShareOneTexture()
    {
        var result = GlslTranslator.Translate("""
            #ifdef FRAGMENT
            uniform sampler2D _Depth;
            uniform sampler2DShadow hlslcc_zcmp_Depth;
            out vec4 SV_Target0;
            void main()
            {
                SV_Target0 = texture(_Depth, vec2(0.0));
                SV_Target0.x = texture(hlslcc_zcmp_Depth, vec3(0.0));
            }
            #endif
            """);

        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(Regex.Matches(result.Hlsl, @"Texture2D.* _Depth;").Count, Is.EqualTo(1));
        Assert.That(result.Hlsl, Does.Contain("_Depth.Sample(sampler__Depth,"));
        Assert.That(result.Hlsl, Does.Contain("_Depth.SampleCmp(sampler_Depth,"));
    }

    [Test]
    public void ComparisonSamplerNeverSilentlyChangesLod()
    {
        Assert.Throws<NotSupportedException>(() => GlslTranslator.Translate("""
            #ifdef FRAGMENT
            uniform sampler2DShadow _Shadow;
            out vec4 SV_Target0;
            void main()
            {
                SV_Target0.x = textureLod(_Shadow, vec3(0.0), 2.0);
            }
            #endif
            """));
    }

    [Test]
    public void ProbeVolumeUsesTheTierSelectedByUnityCg()
    {
        var result = GlslTranslator.Translate("""
            #ifdef VERTEX
            uniform vec4 unity_ProbeVolumeParams;
            void main()
            {
                gl_Position = unity_ProbeVolumeParams;
            }
            #endif
            #ifdef FRAGMENT
            uniform vec4 unity_ProbeVolumeParams;
            uniform sampler3D unity_ProbeVolumeSH;
            out vec4 SV_Target0;
            void main()
            {
                SV_Target0 = texture(unity_ProbeVolumeSH, unity_ProbeVolumeParams.xyz);
            }
            #endif
            """);

        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Match(@"(?s)UnityCG\.cginc.*#if !UNITY_LIGHT_PROBE_PROXY_VOLUME\s+float4 unity_ProbeVolumeParams;\s+Texture3D unity_ProbeVolumeSH;\s+SamplerState samplerunity_ProbeVolumeSH;\s+#endif"));
        Assert.That(result.Hlsl, Does.Contain("unity_ProbeVolumeSH.Sample(samplerunity_ProbeVolumeSH,"));
        Assert.That(Regex.Matches(result.Hlsl, @"float4 unity_ProbeVolumeParams;").Count, Is.EqualTo(1));
    }

    [TestCase("uniform vec4 _LightPositionRange; uniform vec4 _LightShadowData;")]
    [TestCase("layout(std140) uniform UnityLighting { vec4 _LightPositionRange; }; layout(std140) uniform UnityShadows { vec4 _LightShadowData; };")]
    public void LightingGlobalsRespectUnityCgDeclarations(string lighting)
    {
        var result = GlslTranslator.Translate($$"""
            #ifdef VERTEX
            uniform vec4 hlslcc_mtx4x4unity_WorldToLight[4];
            void main()
            {
                gl_Position = hlslcc_mtx4x4unity_WorldToLight[0];
            }
            #endif
            #ifdef FRAGMENT
            {{lighting}}
            uniform vec4 hlslcc_mtx4x4unity_WorldToLight[4];
            out vec4 SV_Target0;
            void main()
            {
                SV_Target0 = _LightPositionRange + _LightShadowData + hlslcc_mtx4x4unity_WorldToLight[1];
            }
            #endif
            """);

        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Does.Contain("UnityCG.cginc"));
        Assert.That(Regex.Matches(result.Hlsl, @"float4x4\s+unity_WorldToLight;").Count, Is.EqualTo(1));
        foreach (var name in new[] { "_LightPositionRange", "_LightShadowData" })
        {
            Assert.That(result.Hlsl, Does.Contain(name));
            Assert.That(result.Hlsl, Does.Not.Contain("float4 " + name + ";"));
        }
    }
}
