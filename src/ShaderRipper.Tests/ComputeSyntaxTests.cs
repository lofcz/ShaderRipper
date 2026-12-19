using System.Collections.Generic;
using NUnit.Framework;
using ShaderRipper.Data;
using ShaderRipper.Emit;
using ShaderRipper.Plugin.Compute;

namespace ShaderRipper.Tests;

public class ComputeSyntaxTests
{
    private const string Buffer = "cbuffer CB0 : register ( b0 ) { float4 cb0 [2]; };\n";

    private static (string Hlsl, bool Restored) Restore(string source, string member = "Value")
    {
        var buffer = new AssetConstantBuffer { Size = 32 };
        buffer.Members.Add(new AssetCbMember { Name = member, Type = 0, Dim = 4, RowCount = 1, ArraySize = 2 });
        return ComputeBufferReflection.Apply(source, new Dictionary<int, AssetConstantBuffer> { [0] = buffer });
    }

    [Test]
    public void ReadSitesRespectScopeAndKeepComments()
    {
        const string body = """
            struct S { float4 cb0[2]; };
            float4 helper(float4 cb0) { return cb0; }
            void CSMain() {
                S s;
                // cb0[4].x and Value
                float a = cb0 /*read*/ [1].x + s.cb0[0].y;
                { float4 cb0[2]; a += cb0[1].y; }
                a += cb0[ // first
                    0].y;
            }
            """;
        var (text, restored) = Restore(Buffer + body);
        Assert.That(restored, Is.True);
        Assert.That(text, Does.Contain("Value[1].x/*read*/").And.Contain("s.cb0[0].y")
            .And.Contain("// cb0[4].x and Value").And.Contain("a += cb0[1].y").And.Contain("Value[0].y// first"));
        Assert.That(HlslTree.Parse(text).Errors, Is.Zero);
    }

    [TestCase("float v = cb0[0].x + cb0[1].zz[1];")]
    [TestCase("float v = cb0[0].x + cb0[2].x;")]
    [TestCase("float v = cb0[0].x; float w[cb0[i].x];")]
    [TestCase("float v = cb0[0].x; void f() { use(cb0); }")]
    [TestCase("float v = cb0[0].x; uint Value;")]
    [TestCase("float v = cb0[0].x; @")]
    [TestCase("#define ALIAS cb0[0].y\nfloat v = cb0[0].x;")]
    public void UnsupportedOrAmbiguousUsesCancelTheWholeBuffer(string body)
    {
        var result = Restore(Buffer + body);
        Assert.That(result, Is.EqualTo((Buffer + body, false)));
    }

    [TestCase("float value")]
    [TestCase("register")]
    [TestCase("v/*comment*/")]
    public void OnlySingleIdentifierNamesAreAccepted(string name)
    {
        const string source = Buffer + "float v = cb0[0].x;";
        Assert.That(Restore(source, name), Is.EqualTo((source, false)));
    }
}
