using System.Text.RegularExpressions;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

[TestFixture]
public class GlslLightingTests
{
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
