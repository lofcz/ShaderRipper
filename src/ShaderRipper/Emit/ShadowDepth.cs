using System.Text.RegularExpressions;

namespace ShaderRipper.Emit;

// HLSLcc expands Unity's shadow helpers with the GL clip convention. Recover
// the helpers only when the projected depth and the consumer agree.
internal static class ShadowDepth
{
    private static readonly Regex NearClamp = new(
        @"^(?<indent> *)(?<clamp>\w+\.x) = max\(\(-(?<pos>\w+)\.w\), (?<z>\w+(?:\.z)?)\);$");
    private static readonly Regex Projection = new(
        @"^(?<indent> *)(?<d>\w+) = \k<d> \+ \(-_LightProjectionParams\.x\);$");
    private static readonly Regex CubeTap = new(
        @"_ShadowMapTexture\.SampleCmp\(sampler_ShadowMapTexture, \((?<uv>\w+)\)\.xyz, \(\k<uv>\)\.w\);$");

    internal static bool Fold(List<string> lines, bool vertex)
    {
        bool changed = false;
        for (int i = lines.Count - 1; i >= 0; --i)
        {
            if (vertex && lines[i].Contains("max((-")) changed |= Caster(lines, ref i);
            if (!vertex && lines[i].Contains("(-_LightProjectionParams.x)")) changed |= Cube(lines, i);
        }
        return changed;
    }

    private static bool Caster(List<string> lines, ref int i)
    {
        var m = NearClamp.Match(lines[i]);
        if (!m.Success || i + 3 >= lines.Count) return false;
        string pos = m.Groups["pos"].Value, z = m.Groups["z"].Value, clamp = m.Groups["clamp"].Value;
        bool cube = z == pos + ".z";
        string delta = cube ? clamp : pos + ".x";
        int copy = cube ? i + 3 : i + 1;
        int diff = cube ? i + 1 : i + 2;
        if (lines[copy].Trim() != $"o0.xyw = {pos}.xyw;" ||
            lines[diff].Trim() != $"{delta} = (-{z}) + {clamp};" ||
            lines[diff+1].Trim() != $"o0.z = unity_LightShadowBias.y * {delta} + {z};") return false;
        if (!cube && (i < 3 ||
            lines[i-3].Trim() != $"{clamp} = unity_LightShadowBias.x / {pos}.w;" ||
            lines[i-2].Trim() != $"{clamp} = clamp({clamp}, 0.0, 1.0);" ||
            lines[i-1].Trim() != $"{z} = {pos}.z + {clamp};")) return false;

        int start = cube ? i : i - 3;
        lines[start] = m.Groups["indent"].Value + $"o0 = UnityApplyLinearShadowBias({pos});";
        lines.RemoveRange(start + 1, i + 3 - start);
        i = start;
        return true;
    }

    private static bool Cube(List<string> lines, int i)
    {
        var m = Projection.Match(lines[i]);
        if (!m.Success || i < 2) return false;
        string d = m.Groups["d"].Value;
        if (lines[i-2].Trim() != $"{d} = {d} * _LightProjectionParams.w;" ||
            lines[i-1].Trim() != $"{d} = _LightProjectionParams.y / {d};") return false;

        // A single comparison or four offset PCF taps share this projected depth.
        int taps = 0;
        for (int j = i + 1; j + 1 < lines.Count; j += 2)
        {
            if (lines[j].Contains(" + float3(")) j++;
            if (j + 1 >= lines.Count) break;
            var sample = CubeTap.Match(lines[j+1]);
            if (!sample.Success) break;
            string uv = sample.Groups["uv"].Value;
            if (!lines[j].Trim().StartsWith($"float4 {uv} = float4(") ||
                !lines[j].EndsWith($",{d});")) break;
            lines[j+1] = lines[j+1][..sample.Index] + $"UNITY_SAMPLE_TEXCUBE_SHADOW(_ShadowMapTexture, {uv});";
            taps++;
        }
        if (taps == 0) return false;
        string indent = m.Groups["indent"].Value;
        lines.InsertRange(i + 1, new[] { "#if defined(UNITY_REVERSED_Z)", $"{indent}{d} = 1.0 - {d};", "#endif" });
        return true;
    }
}
