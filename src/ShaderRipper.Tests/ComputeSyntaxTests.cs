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
    public void EmittedKernelKeepsSystemValuesWhenBindingsAreReleased()
    {
        var module = ShaderRipper.Ast.Module.Read("""
            cs_5_0
            dcl_resource_raw t0
            dcl_uav_raw u0
            dcl_input vThreadID.x
            dcl_temps 1
            dcl_thread_group 16, 1, 1
            ld_raw_indexable(raw_buffer)(mixed,mixed,mixed,mixed) r0.x, vThreadID.x, t0.xyxx
            store_raw u0.x, vThreadID.x, r0.x
            ret
            """);
        string source = HlslEmitter.Emit(module, standalone: true).Hlsl;
        var plan = ComputeHlsl.Prepare([new("Copy", "[numthreads(16, 1, 1)]", source)]);
        string body = ShaderLab.WithoutRegisterBindings("#pragma kernel Copy\n" + plan.Bodies[0]);
        Assert.That(body, Does.Contain("[numthreads(16, 1, 1)]\nvoid Copy(uint3 svThreadID : SV_DispatchThreadID)")
            .And.Contain("ByteAddressBuffer t0;").And.Not.Contain("register("));
        Assert.That(HlslTree.Parse(body).Errors, Is.Zero);
    }

    [Test]
    public void PositionalKernelsShareTheWidestDeclarationAndOnlyRenameTheEntry()
    {
        const string first = Buffer + "// void CSMain() is the entry\nvoid /*entry*/ CSMain () { float v = cb0[1].x; }";
        const string second = "cbuffer CB0 : register(b0) { float4 cb0[4]; }; void CSMain() { float v = cb0[3].x; }";
        var plan = ComputeHlsl.Prepare([
            new("First", "[numthreads(1, 2, 3)]", first),
            new("Second", "[numthreads(4, 5, 6)]", second)]);
        Assert.That(plan.Isolated, Is.False);
        Assert.That(plan.Declarations, Does.Contain("float4 cb0[4];"));
        Assert.That(plan.Bodies[0], Does.Contain("// void CSMain() is the entry")
            .And.Contain("[numthreads(1, 2, 3)]\nvoid /*entry*/ First ()").And.Not.Contain("cbuffer"));
        Assert.That(plan.Bodies[1], Does.Contain("void Second()").And.Contain("cb0[3].x"));
        Assert.That(HlslTree.Parse(plan.Declarations + "\n" + string.Join("\n", plan.Bodies)).Errors, Is.Zero);
    }

    [Test]
    public void ConflictingTypesKeepTheirOriginalSamplerAndKernelLocalBindings()
    {
        const string first = "ByteAddressBuffer t0 : register(t0); void CSMain() { t0.Load(0); }";
        const string second = """
            SamplerState sampler_t0 : register(s0);
            Texture2D t0 : register(t0);
            void CSMain() { t0.Sample(sampler_t0, float2(0,0)); }
            """;
        var plan = ComputeHlsl.Prepare([
            new("Raw", "[numthreads(1,1,1)]", first),
            new("Texture", "[numthreads(2,2,2)]", second)]);
        Assert.That(plan.Isolated, Is.True);
        Assert.That(plan.Declarations, Is.Empty);
        Assert.That(plan.Bodies[0], Does.Contain("ByteAddressBuffer t0 : register(t0);").And.Contain("void Raw()"));
        Assert.That(plan.Bodies[1], Does.Contain("void Texture()").And.Contain("t0.Sample(sampler_t0,"));
    }

    [Test]
    public void UnsplittableKernelsAndExistingAttributesArePreserved()
    {
        const string malformed = "void CSMain() { @ }";
        const string attributed = "void helper() {} [numthreads(1,2,3)] void CSMain() { helper(); }";
        var plan = ComputeHlsl.Prepare([
            new("Unknown", "[numthreads(1,1,1)]", malformed),
            new("Ready", "[numthreads(1,2,3)]", attributed)]);
        Assert.That(plan.Isolated, Is.True);
        Assert.That(plan.Bodies[0], Is.EqualTo(malformed));
        Assert.That(plan.Bodies[1], Is.EqualTo("void helper() {} [numthreads(1,2,3)] void Ready() { helper(); }"));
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
