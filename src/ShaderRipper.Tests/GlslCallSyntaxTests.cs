using System;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

public class GlslCallSyntaxTests
{
    private static string Fragment(string body, string declarations = "")
    {
        var result = GlslTranslator.Translate("#ifdef FRAGMENT\n" + declarations + "\nvoid main() {\n" + body + "\n}\n#endif");
        Assert.That(result.ParseErrors, Is.Zero);
        return result.Hlsl;
    }

    private const string Counters = """
        layout(std430) buffer Counters { uint counters[]; };
        layout(std430) buffer Signed { int signedCounts[]; };
        """;

    [Test]
    public void AtomicVectorLaneAndLoopBodyRetainTheOriginalDestination()
    {
        var hlsl = Fragment("""
            uint index = 0u;
            uint ticket = 0u;
            while (index < 3u) ticket = atomicAdd(lanes[index++].y, 1u);
            """, "layout(std430) buffer Pack { uvec4 lanes[]; };");
        Assert.That(hlsl, Does.Contain("while (index < 3u) {")
            .And.Contain("uint _sri_old;").And.Contain("InterlockedAdd(lanes[index++].y, 1u, _sri_old);"));
        Assert.That(hlsl.Split("index++"), Has.Length.EqualTo(2));
        Assert.That(HlslTree.Parse(hlsl).Errors, Is.Zero);
    }

    [Test]
    public void HelperOverloadsAreNotAssumedToBeIntrinsics()
    {
        var hlsl = Fragment("float v = atomicAdd(1.0, 2.0);",
            "float atomicAdd(float a, float b) { return a + b; }");
        Assert.That(hlsl, Does.Contain("float v = atomicAdd(1.0, 2.0);").And.Not.Contain("InterlockedAdd("));
    }

    [Test]
    public void AtomicsUseTheOriginalLvalueAndTheCorrectOldValueType()
    {
        string hlsl = Fragment("""
            uint _sri_old = 1u;
            uint index = 0u;
            uint ticket = atomicAdd(counters[max(index, 1u)], 2u);
            int delta = 0;
            if (ticket > 0u) delta = int(atomicAdd(signedCounts[index], -2));
            else atomicAdd(counters[index], max(1u, ticket));
            delta += int(ticket);
            """, Counters);
        Assert.That(hlsl, Does.Contain("uint _sri_old1;")
            .And.Contain("InterlockedAdd(counters[max(index, 1u)], 2u, _sri_old1);")
            .And.Contain("uint ticket = _sri_old1;")
            .And.Contain("if (ticket > 0u) {")
            .And.Contain("int _sri_old2;")
            .And.Contain("InterlockedAdd(signedCounts[index], -2, _sri_old2);")
            .And.Contain("delta = (int)(_sri_old2);")
            .And.Contain("else InterlockedAdd(counters[index], max(1u, ticket));")
            .And.Not.Contain("_sri_atomicAdd("));
        Assert.That(HlslTree.Parse(hlsl).Errors, Is.Zero);
    }

    [Test]
    public void FakeCallsAndPunctuationInCommentsDoNotCreateOperations()
    {
        string hlsl = Fragment("""
            uint value = 0u /* _sri_atomicAdd(fake, 0u)); } { */;
            value = atomicAdd(counters[0 /*, ) */], max(2u, 3u));
            """, Counters);
        Assert.That(hlsl.Split("InterlockedAdd("), Has.Length.EqualTo(2));
        Assert.That(hlsl, Does.Contain("/* _sri_atomicAdd(fake, 0u)); } { */")
            .And.Contain("InterlockedAdd(counters[0 /*, ) */], max(2u, 3u), _sri_old);"));
    }

    [TestCase("uint v = true ? atomicAdd(counters[0], 1u) : 0u;")]
    [TestCase("bool flag = false && atomicAdd(counters[1], 1u) != 0u;")]
    public void ConditionalSideEffectsAreNotHoisted(string statement) =>
        Assert.Throws<NotSupportedException>(() => Fragment(statement, Counters));

    [Test]
    public void SwizzlesAreOnlyNarrowedOnVectorReceivers()
    {
        string hlsl = Fragment("""
            vec4 packedUv = vec4(0.0);
            Data d;
            vec4 a = texture((atlas), (packedUv /* packed */ . zwxy));
            vec4 b = texture(atlas, d.xyzw);
            vec4 c = texture(atlas, packedUv.ba);
            """, "struct Data { vec4 xyzw; }; uniform sampler2D atlas;");
        Assert.That(hlsl, Does.Contain("atlas.Sample(sampler_atlas, (packedUv).zw)")
            .And.Contain("atlas.Sample(sampler_atlas, (d.xyzw).xy)"));
        Assert.That(hlsl.Split("(packedUv).zw"), Has.Length.EqualTo(3));
    }

    [Test]
    public void LocalAndFieldNamesDoNotBorrowBuiltinOrTextureBindings()
    {
        string hlsl = Fragment("""
            Data d;
            float SV_TargetBackup = d.gl_FragCoord;
            { float atlas = 1.0; vec4 local = textureLod(atlas, vec2(0), 0.0); }
            vec4 sampleValue = textureLod(atlas, vec2(0), 0.0);
            """, "struct Data { float gl_FragCoord; }; uniform sampler2D atlas;");
        Assert.That(hlsl, Does.Contain("float SV_TargetBackup = d.gl_FragCoord;").And.Contain("textureLod(atlas,"));
        Assert.That(hlsl.Split("atlas.SampleLevel("), Has.Length.EqualTo(2));
    }

    [Test]
    public void TypedLiteralsSurviveParenthesesWhitespaceAndComments()
    {
        string hlsl = Fragment("""
            int a = findMSB(- /* sign */ (2));
            uint b = bitfieldReverse((0X80000000U));
            int c = findMSB(a + 1);
            """);
        Assert.That(hlsl, Does.Contain("firstbithigh(int(- /* sign */ (2)))")
            .And.Contain("_sri_bitfieldReverse(uint((0X80000000U)))")
            .And.Contain("firstbithigh(a + 1)"));
    }

    [Test]
    public void ShadowLodUsesTheActualLiteralNode()
    {
        string hlsl = Fragment("float v = textureLod(_Shadow, vec3(0), (- /* literal */ 0.0f));",
            "uniform sampler2DShadow _Shadow;");
        Assert.That(hlsl, Does.Contain("_Shadow.SampleCmpLevelZero("));
        Assert.Throws<NotSupportedException>(() => Fragment(
            "float lod = 0.0; float v = textureLod(_Shadow, vec3(0), lod /* 0.0 */);",
            "uniform sampler2DShadow _Shadow;"));
    }
}
