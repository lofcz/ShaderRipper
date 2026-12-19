using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

[TestFixture]
public class GlslProgramTests
{
    static string Program(string code)
    {
        var result = GlslTranslator.Translate(code);
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Is.Not.Empty);
        return result.Hlsl;
    }

    private static void Once(string source, string token)
    {
        int position = source.IndexOf(token, StringComparison.Ordinal);
        Assert.That(position, Is.GreaterThanOrEqualTo(0), token);
        Assert.That(position, Is.EqualTo(source.LastIndexOf(token, StringComparison.Ordinal)), token);
    }

    [Test]
    public void TypedBlocksKeepSharedMembersAndAssignOneRegisterPerBlock()
    {
        string hlsl = Program("""
            #ifdef VERTEX
            layout(std140) uniform UnityPerMaterial { vec4 sharedColor, vertexTint; };
            uniform PerView { vec4 data[2]; };
            uniform vec4 extras[3];
            void main() { gl_Position = sharedColor + vertexTint + extras[1] + data[0]; }
            #endif
            #ifdef FRAGMENT
            uniform UnityPerMaterial { vec4 /* alias */ sharedColor, pixelTint; };
            uniform PerView { vec4[2] data; float scale; };
            uniform vec4 pixelOffset;
            out vec4 SV_Target0;
            void main() { SV_Target0 = sharedColor * pixelTint * scale + pixelOffset; }
            #endif
            """);
        foreach (string declaration in new[] { "cbuffer UnityPerMaterial : register(b0)", "cbuffer PerView : register(b1)",
            "float4 sharedColor;", "float4 vertexTint;", "float4 pixelTint;", "float4 extras[3];",
            "float4 data[2];", "float scale;", "float4 pixelOffset;", "float4 vert(", "float4 frag(" })
            Once(hlsl, declaration);
        Assert.That(hlsl, Does.Not.Contain(" main("));
    }

    [Test]
    public void StructFieldsDoNotReserveGlobalSlotsOrMasqueradeAsMatrixExtents()
    {
        string hlsl = Program("""
            #ifdef FRAGMENT
            struct Data { uint[14] words; vec4[2] values[3]; vec4 tint; };
            layout(std430) readonly buffer Items { Data items[]; };
            uniform vec4 tint;
            uniform vec4[0x10] hlslcc_mtx4x4_Bones;
            float prior = 3.25;
            out vec4 SV_Target0;
            void main() { SV_Target0 = items[0].values[1][0] * tint * prior + hlslcc_mtx4x4_Bones[9]; }
            #endif
            """);
        Assert.That(hlsl, Does.Contain("uint words[14];").And.Contain("float4 values[3][2];")
            .And.Contain("StructuredBuffer<Data> items;").And.Contain("float4x4 _Bones[4];")
            .And.Contain("float prior = 3.25;").And.Contain("(_Bones[2]._m01_m11_m21_m31)"));
        Assert.That(hlsl.Split("float4 tint;"), Has.Length.EqualTo(3));
    }

    [Test]
    public void TextureObjectLinksOrdinaryAndComparisonBindingsAcrossStages()
    {
        string hlsl = Program("""
            #ifdef VERTEX
            uniform sampler2DShadow hlslcc_zcmp_Depth;
            void main() { gl_Position = vec4(textureLod(hlslcc_zcmp_Depth, vec3(1), 0.0)); }
            #endif
            #ifdef FRAGMENT
            uniform sampler2D _Depth;
            out vec4 SV_Target0;
            void main() { SV_Target0 = texture(_Depth, vec2(0)); }
            #endif
            """);
        Once(hlsl, "Texture2D _Depth;");
        Once(hlsl, "SamplerState sampler__Depth;");
        Once(hlsl, "SamplerComparisonState sampler_Depth;");
        Assert.That(hlsl, Does.Not.Contain("Texture2D<float> _Depth;"));
    }

    [Test]
    public void PositionInputIsBoundOnceAndTargetsUseLayoutLocations()
    {
        string text = Program("""
            #ifdef FRAGMENT
            in vec2 vs_TEXCOORD0;
            layout(location = 3) out vec4 firstColor;
            layout(location = 1) out vec2 secondColor;
            void main() { firstColor=gl_FragCoord; secondColor=vs_TEXCOORD0; }
            #endif
            """);
        Once(text, "float4 pos : SV_POSITION;");
        Assert.That(text, Does.Contain("float4 sv_position = stage_in.pos;")
            .And.Not.Contain("sv_position : SV_Position")
            .And.Contain("float4 firstColor : SV_Target3;")
            .And.Contain("float2 secondColor : SV_Target1;")
            .And.Contain("_frag_out frag(vs_in stage_in)"));
    }

    [Test]
    public void ShapeBelongsToDeclarationsAndConsumesContiguousSlots()
    {
        string text = Program("""
            #ifdef VERTEX
            in vec2 coordinates[2];
            out vec2 texels[2];
            out vec4 tint;
            void main() { texels = coordinates; gl_Position = vec4(coordinates[0], coordinates[1]); }
            #endif
            #ifdef FRAGMENT
            in vec2[2] texels;
            in vec4 tint;
            layout(location = 1) out vec4 colors[2], extra;
            void main() { colors[0] = vec4(texels[0], texels[1]); colors[1] = tint; extra = tint; }
            #endif
            """);
        Assert.That(text, Does.Contain("float2 coordinates[2] : TEXCOORD0;")
            .And.Contain("coordinates = v.coordinates;").And.Not.Contain("v.coordinates[2]")
            .And.Contain("float2 texels[2] : TEXCOORD0;").And.Contain("float4 tint : TEXCOORD2;")
            .And.Contain("o.texels = texels;").And.Contain("float2 texels[2] = stage_in.texels;")
            .And.Contain("float4 colors[2] : SV_Target1;").And.Contain("float4 extra : SV_Target3;")
            .And.Contain("_fo.colors = colors;"));
    }

    [Test]
    public void VaryingsLinkByLocationBeforeBackendSpellingAndKeepInterpolation()
    {
        string text = Program("""
            #ifdef VERTEX
            layout(location=3) flat out uint code;
            layout(location=1) noperspective out vec2 uv;
            layout(location=2) out vec4 omitted;
            void main() { code=4u; uv=vec2(0); gl_Position=vec4(0); }
            #endif
            #ifdef FRAGMENT
            layout(location=1) noperspective centroid in vec2 lookup;
            layout(location=3) flat in uint id;
            out vec4 result;
            void main() { result=vec4(lookup, 0, float(id)); }
            #endif
            """);
        Assert.That(text, Does.Contain("nointerpolation uint code : TEXCOORD0;")
            .And.Contain("nointerpolation uint id : TEXCOORD0;")
            .And.Contain("noperspective centroid float2 lookup : TEXCOORD1;")
            .And.Contain("float2 lookup = stage_in.lookup;").And.Contain("uint id = stage_in.id;"));
        Assert.That(text.Split("float4 omitted : TEXCOORD2;"), Has.Length.EqualTo(3));
    }

    [Test]
    public void EqualHelpersAreSharedAndDifferentDefinitionsRetainStageOwnership()
    {
        string text = Program("""
            #ifdef VERTEX
            float twice(float n) { return n+n; }
            float choose(inout float x) { x += 2.0; return x; }
            void main() { float f = 1.0; gl_Position = vec4(twice(choose(f))); }
            #endif
            #ifdef FRAGMENT
            float twice(float n) { return n /* } main( */ + n; }
            float choose(inout float x) { x += 3.0; return x; }
            out vec4 SV_Target0;
            void main() { float f = 1.0; SV_Target0 = vec4(twice(choose(f))); }
            #endif
            """);
        Once(text, "float twice(float n)");
        Once(text, "float choose(inout float x)");
        Once(text, "float _sri_frag_choose(inout float x)");
        Once(text, "twice(_sri_frag_choose(f))");
        Once(text, "twice(choose(f))");
    }

    [Test]
    public void UnityProvidedLightingAndFogAreNotRedeclared()
    {
        string text = Program("""
            #ifdef FRAGMENT
            uniform vec4 unity_LightColor[8], _WorldSpaceLightPos0, unity_FogParams, unity_LightShadowBias;
            uniform UnityPerDraw { mat4 unity_ObjectToWorld; vec4 extra; };
            out vec4 SV_Target0;
            void main() { SV_Target0 = unity_LightColor[0] + _WorldSpaceLightPos0 + unity_FogParams + extra; }
            #endif
            """);
        Once(text, "#include \"UnityCG.cginc\"");
        Once(text, "float4 extra;");
        Assert.That(text, Does.Not.Contain("cbuffer UnityPerDraw")
            .And.Not.Contain("float4 unity_LightColor[").And.Not.Contain("float4 _WorldSpaceLightPos0;")
            .And.Not.Contain("float4 unity_FogParams;").And.Not.Contain("float4 unity_LightShadowBias;"));
    }

    [Test]
    public void NamedStorageAndConstantBlockAccessRespectsLocalShadows()
    {
        string text = Program("""
            #ifdef FRAGMENT
            uniform Colors { vec4 tint; } palette;
            buffer Single { uint count; } state;
            readonly buffer Many { vec4 values[]; } table;
            out vec4 SV_Target0;
            void main() {
                { Colors_t state; state.tint = vec4(1); }
                SV_Target0 = table.values[state.count] * palette.tint;
            }
            #endif
            """);
        Assert.That(text, Does.Contain("Colors_t palette;").And.Contain("RWStructuredBuffer<Single_t> state;")
            .And.Contain("StructuredBuffer<float4> values;").And.Contain("state.tint =")
            .And.Contain("values[state[0].count] * palette.tint"));
    }

    [Test]
    public void IncompatibleArrayExtentsFailBeforeEmission()
    {
        Assert.Throws<NotSupportedException>(() => GlslTranslator.Translate("""
            #ifdef VERTEX
            uniform vec4 tint[2];
            void main() { gl_Position = tint[0]; }
            #endif
            #ifdef FRAGMENT
            uniform vec4 tint[3];
            out vec4 SV_Target0;
            void main() { SV_Target0 = tint[2]; }
            #endif
            """));
    }
}
