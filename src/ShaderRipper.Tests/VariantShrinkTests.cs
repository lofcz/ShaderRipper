using System.Collections.Generic;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

public class VariantShrinkTests
{
    private static ShaderLab.VariantChain Chain()
    {
        var chain = new ShaderLab.VariantChain();
        foreach (string key in new[] { "A", "B", "C", "D" })
        {
            chain.Guards.Add($"defined({key})");
            chain.Keywords.Add(new HashSet<string> { key });
            bool extra = key is "C" or "D";
            string detail = extra ? "float offset; " : "";
            string color = extra ? "color + offset" : "color";
            chain.Bodies.Add(
                $"/* {new string('x', 500)} */ struct V {{ float4 color : COLOR0; }};\n" +
                "float4 helper(V v) { return v.color; } // helper\n" +
                detail + $"V vert(V v) {{ v.color += {(key is "B" or "D" ? 1 : 0)}; return v; }}\n" +
                $"float4 frag(V v) : SV_Target {{ return v.{color}; }} // {key}");
        }
        return chain;
    }

    [Test]
    public void SharingKeepsOriginalGuardsAndDependenciesInSourceOrder()
    {
        var chain = Chain();
        string text = VariantShrink.Compact(chain, null);
        Assert.That(text, Is.Not.Null);
        Assert.That(text.Split("struct V"), Has.Length.EqualTo(2));
        Assert.That(text.Split("V vert("), Has.Length.EqualTo(3));
        Assert.That(text.Split("// helper"), Has.Length.EqualTo(2));
        Assert.That(text.IndexOf("struct V"), Is.LessThan(text.IndexOf("float4 helper")));
        Assert.That(text.IndexOf("float offset"), Is.LessThan(text.IndexOf("V vert(")));
        Assert.That(text.IndexOf("V vert("), Is.LessThan(text.IndexOf("float4 frag")));
        Assert.That(text, Does.Contain("#elif defined(C)\n#define _SHADERRIPPER_VARIANT_INDEX 2")
            .And.Contain("#else\n#define _SHADERRIPPER_VARIANT_INDEX 0")
            .And.Contain("// A").And.Contain("// B").And.Contain("// C").And.Contain("// D"));
        Assert.That(chain.Bodies, Has.Count.EqualTo(4));
    }

    [TestCase("# ifdef F\nfloat4 optional;\n# endif\n")]
    [TestCase("#define X 0\n")]
    [TestCase("float _SHADERRIPPER_VARIANT_INDEX;\n")]
    [TestCase("float4 bad[;\n")]
    public void UncertainProgramsAreLeftForTheOriginalWriter(string prefix)
    {
        var chain = Chain();
        chain.Bodies[1] = prefix + chain.Bodies[1];
        Assert.That(VariantShrink.Compact(chain, null), Is.Null);
        Assert.That(chain.Bodies[1], Does.StartWith(prefix));
    }
}
