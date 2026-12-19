using NUnit.Framework;
using ShaderRipper.Ast;
using ShaderRipper.Emit;
using ShaderRipper.Resolve;

namespace ShaderRipper.Tests;

[TestFixture]
public class DxbcParsingTests
{
    [Test]
    public void DoubleWordsComeFromLiteralNodesAndKeepSourceSpans()
    {
        const string asm = "// d(3.0L)\ncs_5_0\ndadd r0.xyzw, d (1.5l, -2.0L), d ( 1e-2 )\nret\n";
        var m = Module.Read(asm);
        Assert.That(m.Source, Is.EqualTo(asm));
        Assert.That(m.Code[0].Args[1].LitBits, Is.EqualTo(new uint[] { 0, 0x3ff80000, 0, 0xc0000000 }));
        Assert.That(m.Code[0].Args[2].LitBits, Is.EqualTo(new uint[] { 0x47ae147b, 0x3f847ae1, 0x47ae147b, 0x3f847ae1 }));
    }

    [Test]
    public void AddressesKeepTheBaseLaneAndOffsetSeparateFromStaticRows()
    {
        var m = Module.Read("vs_5_0\nadd x0[r1.z+2].x, CB1[r2.x + 0x19].x, icb [ r3 .y + 3 ].x\nmov o0, v[0]\nret\n");
        var args = m.Code[0].Args;
        Assert.That(args[0].Relative, Is.EqualTo(new Operand.Address(RegKind.R, 1, "r1", 'z', 2)));
        Assert.That(args[1].Kind, Is.EqualTo(RegKind.Cb));
        Assert.That(args[1].Relative, Is.EqualTo(new Operand.Address(RegKind.R, 2, "r2", 'x', 25)));
        Assert.That(args[1].Row, Is.EqualTo(-1));
        Assert.That(args[2].Relative, Is.EqualTo(new Operand.Address(RegKind.R, 3, "r3", 'y', 3)));
        Assert.That(m.Code[1].Args[1].Indexed, Is.True);
        Assert.That(m.Code[1].Args[1].Row, Is.Zero);
    }

    [Test]
    public void SaturateAppliesBeforeMirroringAndNeverToTemporaryCopies()
    {
        string hlsl = HlslEmitter.Emit(Module.Read("""
            cs_5_0
            dcl_temps 2
            dcl_thread_group 1, 1, 1
            iadd r0.x, l(3), l(2)
            mul_sat r0.y, r1.y, r1.y
            sincos_sat r0.z, r0.w, r0.xyzw
            ret
            """)).Hlsl;
        Assert.That(hlsl, Does.Contain("r0.y = saturate(r1.y * r1.y);"));
        Assert.That(hlsl, Does.Contain("r0.z = saturate(sin("));
        Assert.That(hlsl, Does.Contain("r0.w = saturate(cos("));
        Assert.That(hlsl, Does.Not.Contain("i0.x = asint(r0.x)"));
        foreach (char lane in "yzw")
        {
            int write = hlsl.IndexOf($"r0.{lane} = saturate(", System.StringComparison.Ordinal);
            int mirror = hlsl.IndexOf($"i0.{lane} = asint(r0.{lane});", System.StringComparison.Ordinal);
            Assert.That(mirror, Is.GreaterThan(write));
        }
    }

    [Test]
    public void BufferPathsKeepArrayElementColumnAndComponentDistinct()
    {
        Assert.That(CbPath.Parse("( X[ 7 ] /* column 1 */ ._m01_m11_m21_m31 )"),
            Is.EqualTo(new CbPath("X", Element: 7, Column: 1)));
        Assert.That(CbPath.Parse("X[7][1]"), Is.EqualTo(new CbPath("X", Element: 7, Column: 1)));
        Assert.That(CbPath.Parse("X[2].z"), Is.EqualTo(new CbPath("X", Column: 2, Lane: 'z')));
    }

    [TestCase("(X._m01_m12)")]
    [TestCase("(X._m01_m21)")]
    [TestCase("(X._m04_m14)")]
    [TestCase("X[2 + 1]")]
    [TestCase("X[1].xx")]
    [TestCase("X[1]@")]
    [TestCase("X[1] trailing")]
    [TestCase("X[999999999999999999]")]
    public void InvalidBufferReferencesCannotBind(string raw)
    {
        Assert.That(CbPath.Parse(raw).Name, Is.Null);
    }

    [Test]
    public void StandaloneAliasesRenameMembersInsideConstructorsWithoutRenamingSwizzles()
    {
        var m = Module.Read("""
            ps_5_0
            dcl_constantbuffer CB0[1], immediateIndexed
            dcl_constantbuffer CB1[1], immediateIndexed
            dcl_output o0.xyzw
            add o0, cb0[0].xyzw, cb1[0].xyzw
            ret
            """);
        var cb = CbResolver.Resolve(m, [], null);
        for (int i = 0; i < 2; i++)
        {
            cb.CompExpr[(i, 0, 0)] = CbPath.Parse("x.x");
            cb.CompExpr[(i, 0, 1)] = CbPath.Parse("x.y");
            cb.CompExpr[(i, 0, 2)] = CbPath.Parse("_Extra");
        }
        var layout = CbLayout.Build(m, cb, standalone: true);
        Assert.That(layout.Row(1, 0), Does.Contain("x_cb1.x, x_cb1.y, _Extra_cb1"));
        Assert.That(layout.Slice(1, 0, "xy"), Is.EqualTo("x_cb1.xy"));
    }

    [Test]
    public void ResourceShapesAndOpcodeModifiersUseOnlyTheirOwnTokens()
    {
        var m = Module.Read("""
            ps_5_0
            dcl_resource_texture2d (structured, texturecube, uint, float) t0
            dcl_resource_texture2darrayms(4) (float,float,float,float) t1
            resinfo_indexable(texture2d)(other_uint,float,float,float) r0.x, l(0), t0
            resinfo_indexable(texture2d)(float,float,float,float)_uint r0.y, l(0), t0
            sample_c_lz_sat_indexable(texture2d)(float,float,float,float) r0.x, r1.xy, t0, s0, r1.z
            ret
            """);
        Assert.That(m.ParseErrors, Is.Zero);
        Assert.That(m.Decls[0].Structured, Is.False);
        Assert.That(m.Decls[0].Dimension, Is.EqualTo(2));
        Assert.That(m.Decls[1].Dimension, Is.EqualTo(5));
        Assert.That(m.Decls[1].Ms, Is.True);
        Assert.That(m.Code[0].Result, Is.EqualTo(QueryResult.Float));
        Assert.That(m.Code[1].Result, Is.EqualTo(QueryResult.UInt));
        Assert.That(m.Code[2].Opcode, Is.EqualTo("sample_c_lz"));
        Assert.That(m.Code[2].Saturate, Is.True);
    }

    [Test]
    public void SparseSignatureMasksStayInTheirOwnSection()
    {
        var m = Module.Read("// Input signature:\n// TEXCOORD 2 x  w 0 NONE float x  w\n" +
            "// Output signature:\n// SV_Target 0 xyzw 0 TARGET float\n// unrelated\n// BAD 0 x 1 NONE float x\nps_5_0\nret\n");
        Assert.That(m.InputSig[0].Mask, Is.EqualTo("xw"));
        Assert.That(m.InputSig[0].Used, Is.EqualTo("xw"));
        Assert.That(m.OutputSig, Has.Count.EqualTo(1));
        Assert.That(m.OutputSig[0].Name, Is.EqualTo("SV_Target"));
    }
}
