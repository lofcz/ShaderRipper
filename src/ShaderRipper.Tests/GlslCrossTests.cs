using Antlr4.Runtime;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

[TestFixture]
public class GlslCrossTests
{
    static string[] Plan(string text, int blocked = -1, Func<string,string> map = null)
    {
        var parser = new GlslParser(new CommonTokenStream(new GlslLexer(new AntlrInputStream("{" + text + "}"))));
        var scope = parser.compoundStatement();
        Assert.That(parser.NumberOfSyntaxErrors, Is.Zero);
        var plan = GlslTransforms.Plan(new GlslFlow.Block(scope), map ?? (s => s), [],
            blocked < 0 ? null : new HashSet<GlslParser.StatementContext> { scope.statement(blocked) });
        return scope.statement().Where(plan.Replacements.ContainsKey).Select(s => plan.Replacements[s]).ToArray();
    }

    const string Vars = "vec4 a,b,t;";
    const string Pair = "t.xyz=a.xyz*b.xyz;t.xyz=a.zxy*b.yzx+(-t.xyz);";

    [Test]
    public void ReconstructsLaneOrderAndOperandRoles()
    {
        Assert.That(Plan(Vars + Pair), Is.EqualTo(new[] { "", "t.xyz = cross(a.yzx, b.zxy);" }));
        Assert.That(Plan(Vars + "t.yzw = b.yzx * a.zxy; t.yzw = b.zxy*a.yzx - t.yzw;"),
            Is.EqualTo(new[] { "", "t.yzw = cross(a.xyz, b.xyz);" }));
        Assert.That(Plan(Vars + "t.xyz=b.xyz*a.wxy; /* second */ t.xyz=(a.ywx*b.yzx) - (t.xyz);"),
            Is.EqualTo(new[] { "", "t.xyz = cross(a.xyw, b.zxy);" }));
        Assert.That(Plan(Vars + Pair, map: n => n == "a" ? "normal" : n)[1],
            Is.EqualTo("t.xyz = cross(normal.yzx, b.zxy);"));
    }

    [TestCase("t.xyz=a.xyz*b.xyz;t.xyz=a.yzx*b.yzx-t.xyz;")]
    [TestCase("t.xyz=a.xyz*b.xyz;t.xyz=a.zxy*b.yzx-t.zxy;")]
    [TestCase("t.xyz=a.xyz*b.xyz;t.xyz=a.zxy*b.yzx+t.xyz;")]
    [TestCase("t.xyz=a.xyz*b.xyz;t.xyz=a.zxy*b.xxx-t.xyz;")]
    [TestCase("t.xyz=a.xyz*b.xyz;t.xyz=b.zxy*b.yzx-t.xyz;")]
    [TestCase("t.xyz=t.xyz*b.xyz;t.xyz=t.zxy*b.yzx-t.xyz;")]
    [TestCase("t.xyz=a.xyz*b.xyz;t.w=1.;t.xyz=a.zxy*b.yzx-t.xyz;")]
    [TestCase("t.xyz=a.xyz*b.xyz;if(a.x>0.)t.xyz=a.zxy*b.yzx-t.xyz;")]
    [TestCase("t.xyz=a.xyz*b.xyz;a.xyz=a.zxy*b.yzx-t.xyz;")]
    public void RequiresExactlyTwoIndependentProductWrites(string text) =>
        Assert.That(Plan(Vars + text), Is.Empty);

    [Test]
    public void SensitiveAmbiguousAndBlockedWritesArePreserved()
    {
        Assert.That(Plan("ivec4 a,b,t;" + Pair), Is.Empty);
        Assert.That(Plan("precise vec4 a; vec4 b,t;" + Pair), Is.Empty);
        Assert.That(Plan("vec4 a,b; precise vec4 t;" + Pair), Is.Empty);
        Assert.That(Plan(Vars + Pair, blocked: 2), Is.Empty);
        Assert.That(Plan(Vars + Pair, map: n => n == "a" ? "b" : n), Is.Empty);
    }
}
