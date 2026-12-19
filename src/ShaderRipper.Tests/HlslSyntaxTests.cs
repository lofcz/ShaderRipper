using System.Linq;
using NUnit.Framework;
using ShaderRipper.Emit;
using ShaderRipper.Plugins.Hlsl;

namespace ShaderRipper.Tests;

public class HlslSyntaxTests
{
    [TestCase(" // preamble\r\nfloat x; /* gap */ float y; \r\n// end\r\n")]
    [TestCase("/* only a comment */")]
    [TestCase("#include \"header\"\n\nfloat4 f() { return 1; } // trailing\n")]
    public void PluginItemsPreserveAllTriviaExactlyOnce(string source)
    {
        var items = HlslItems.Split(source, out int errors);
        Assert.That(errors, Is.Zero);
        Assert.That(string.Concat(items.Select(item => item.Text)), Is.EqualTo(source));
    }

    [Test]
    public void SameLineItemsAndAttributesKeepTheirOwnSpans()
    {
        const string source = """
            #define EXAMPLE \
                struct Fake { float x; };
            float a; float b; [domain("tri")] float f() { [unroll(2)] for (int i=0;i<2;++i) {} return a; }
            """;
        var document = HlslTree.Parse(source);
        var items = HlslTree.Split(document);
        Assert.That(document.Errors, Is.Zero);
        Assert.That(items, Has.Count.EqualTo(4));
        Assert.That(items[1].Text, Is.EqualTo("float a;"));
        Assert.That(items[2].Text, Is.EqualTo("float b;"));
        Assert.That(items[3].Text, Does.StartWith("[domain(\"tri\")]").And.Contain("[unroll(2)]"));
    }

    [Test]
    public void StructEditsPreserveTriviaAndIgnoreLookalikes()
    {
        const string declaration = "struct V { float4 a : SV_Position; float2 b /*}*/ :\r\n TEXCOORD0; };";
        string prefix = "// " + declaration.Replace("\r\n", " ") + "\r\n";
        string source = prefix + declaration;
        Assert.That(StructTools.ReadStruct(source, "V"), Is.EqualTo(declaration));
        Assert.That(StructTools.ReplaceStruct(source, "V", ""), Is.EqualTo(prefix));
        Assert.That(StructTools.PatchSemantics(source, "V", ["vs_COLOR3"]),
            Is.EqualTo(prefix + declaration.Replace("TEXCOORD0", "COLOR3")));
        Assert.That(StructTools.ReplaceStruct(source + declaration, "V", ""), Is.EqualTo(source + declaration));
        Assert.That(StructTools.ReplaceStruct(source + "@", "V", ""), Is.EqualTo(source + "@"));
    }

    [Test]
    public void InterfaceReferencesFollowTheDeclaredTypeAndBlockScope()
    {
        const string vertex = "struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; }; V vert() { V v; return v; }";
        const string pixel = """
            struct P { float4 clip : SV_Position; float2 tex : TEXCOORD0; };
            struct Other { float2 tex; };
            float4 frag(P p, Other other) {
                // p.tex must stay
                { Other p; p.tex = other.tex; }
                return p.clip + p /*trivia*/ . tex.xyxy;
            }
            """;
        var result = StructTools.MergeInterface(vertex, pixel, "V", "P");
        Assert.That(result.Merged, Is.True);
        Assert.That(result.Fragment, Does.Contain("p.pos + p /*trivia*/ . uv.xyxy")
            .And.Contain("{ Other p; p.tex = other.tex; }").And.Contain("// p.tex must stay"));
        Assert.That(StructTools.MergeInterface(vertex, pixel.Replace("float2 tex", "float4 tex"), "V", "P").Merged, Is.False);
    }

    [Test]
    public void GuardAndIncludeRequireCompleteDirectives()
    {
        Assert.That(HlslTree.Include("# include /*file*/ \"a.cginc\" // hdr"), Is.EqualTo("a.cginc"));
        Assert.That(HlslTree.Include("# include \"a.cginc\" more"), Is.Null);
        Assert.That(ShaderLab.CoversAllStates(["defined ( A )", "! defined /*ok*/ (A)"]), Is.True);
        Assert.That(ShaderLab.CoversAllStates(["defined(A)", "defined(A) && !defined(A)"]), Is.False);
    }
}
