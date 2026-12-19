using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

public class ShadowDepthTests
{
    [TestCase(true)]
    [TestCase(false)]
    public void ClampedShadowPositionRestoresPlatformBias(bool cube)
    {
        string z = cube ? "p.z" : "depth";
        string delta = cube ? "tmp.x" : "p.x";
        var lines = new List<string>();
        if (!cube)
            lines.AddRange(new[] {
                "tmp.x = unity_LightShadowBias.x / p.w;",
                "tmp.x = clamp(tmp.x, 0.0, 1.0);",
                "depth = p.z + tmp.x;"
            });
        lines.Add($"tmp.x = max((-p.w), {z});");
        if (!cube) lines.Add("o0.xyw = p.xyw;");
        lines.Add($"{delta} = (-{z}) + tmp.x;");
        lines.Add($"o0.z = unity_LightShadowBias.y * {delta} + {z};");
        if (cube) lines.Add("o0.xyw = p.xyw;");
        Assert.That(ShadowDepth.Fold(lines, true), Is.True);
        Assert.That(lines, Is.EqualTo(new[] { "o0 = UnityApplyLinearShadowBias(p);" }));
    }

    [TestCase(1)]
    [TestCase(4)]
    public void CubeTapsShareOneDepthReversal(int taps)
    {
        var lines = new List<string> {
            "d = d * _LightProjectionParams.w;",
            "d = _LightProjectionParams.y / d;",
            "d = d + (-_LightProjectionParams.x);"
        };
        for (int i = 0; i < taps; ++i)
        {
            if (taps > 1) lines.Add("v.xyz = dir.xyz + float3(0.1, 0.1, 0.1);");
            lines.Add($"float4 uv{i} = float4(v.xyz,d);");
            lines.Add($"r = _ShadowMapTexture.SampleCmp(sampler_ShadowMapTexture, (uv{i}).xyz, (uv{i}).w);");
        }
        var customDepth = lines.Select(s => s.Replace(",d);", ",other);")).ToList();
        Assert.That(ShadowDepth.Fold(customDepth, false), Is.False);
        Assert.That(ShadowDepth.Fold(lines, false), Is.True);
        Assert.That(lines.Count(s => s.Contains("UNITY_SAMPLE_TEXCUBE_SHADOW")), Is.EqualTo(taps));
        Assert.That(lines.Count(s => s.Contains("1.0 - d")), Is.EqualTo(1));
    }
}
