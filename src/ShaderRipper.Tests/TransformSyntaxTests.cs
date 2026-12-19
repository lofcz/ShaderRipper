using Antlr4.Runtime;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

[TestFixture]
public class TransformSyntaxTests
{
    private static GlslFlow.Block Glsl(string source)
    {
        var parser = new GlslParser(new CommonTokenStream(new GlslLexer(new AntlrInputStream("{" + source + "}"))));
        var scope = parser.compoundStatement();
        Assert.That(parser.NumberOfSyntaxErrors, Is.Zero);
        return new GlslFlow.Block(scope);
    }

    [Test]
    public void MappedColumnsAndTexturesRewriteByStatementIdentity()
    {
        var block = Glsl("""
            vec4 r;
            r = col[1]*vec4(v.y);
            r = v.xxxx * col[0] + r;
            r = r + col[2] * v.zzzz;
            r = (col[3] + r);
            uv.xy = ((coords.xy) * scale.xy) + scale.zw;
            """);
        string Map(string name) => name switch { "col" => "M", "scale" => "_Color_ST", _ => name };
        var plan = GlslTransforms.Plan(block, Map, [], null, ["M"]);
        var nodes = block.Context.statement();
        Assert.That(plan.Replacements.ContainsKey(nodes[0]), Is.False);
        Assert.That(plan.Replacements[nodes[1]], Is.Empty);
        Assert.That(plan.Replacements[nodes[2]], Is.Empty);
        Assert.That(plan.Replacements[nodes[3]], Is.Empty);
        Assert.That(plan.Replacements[nodes[4]], Is.EqualTo("r = mul(M, float4(v.xyz, 1.0));"));
        Assert.That(plan.Replacements[nodes[5]], Is.EqualTo("uv.xy = TRANSFORM_TEX(coords, _Color);"));
        Assert.That(plan.UsedTransformTex, Is.True);
        Assert.That(GlslTransforms.Plan(block, Map, ["M"], null, ["M"]).Replacements.Count, Is.EqualTo(1));
        var blocked = nodes.Skip(2).ToHashSet();
        Assert.That(GlslTransforms.Plan(block, Map, [], blocked, ["M"]).Replacements, Is.Empty);
    }

    [Test]
    public void StrictAndAmbiguousMappedGlslIdentifiersStayUnchanged()
    {
        var strict = Glsl("precise vec4 t; t = M[0] * v.x; t = M[1] * v.y + t;");
        Assert.That(GlslTransforms.Plan(strict, n => n, [], null, ["M"]).Replacements, Is.Empty);
        var names = Glsl("r.xy = uv.xy * a.xy + b.zw;");
        string Map(string name) => name is "a" or "b" ? "_Color_ST" : name;
        Assert.That(GlslTransforms.Plan(names, Map, [], null).Replacements, Is.Empty);
    }

    [Test]
    public void ProductsPreserveCommentsAndUseProjectedLanes()
    {
        const string input = """
            float4x4 M;
            void f() {
                r.yw=M[0].xy*v.xx; // keep
                /* middle */ r.yw = (r.yw) + (M[1].xy * v.yy);
                r.yw = v.zz * M[2].xy + r.yw;
                r.yw = M[3].xy * v.ww + r.yw; // tail
            }
            """;
        var text = MatrixChain.FoldText(input, false);
        Assert.That(text, Does.Contain("r.yw = mul(M, v).xy; // tail"));
        Assert.That(text, Does.Contain("// keep").And.Contain("/* middle */"));
        Assert.That(HlslTree.Parse(text).Errors, Is.Zero);
        Assert.That(MatrixChain.FoldText(text, true), Is.EqualTo(text));
    }

    [TestCase("if (c) r=x;")]
    [TestCase("outValue = r;")]
    [TestCase("r.xy += v.xy;")]
    [TestCase("#if ENABLE\n#endif")]
    [TestCase("f(r);")]
    public void NoFoldAcrossBarriers(string barrier)
    {
        string input = $"float4x4 M; void f() {{ r = M[0] * v.xxxx;\n{barrier}\nr = M[1] * v.yyyy + r; }}";
        Assert.That(MatrixChain.FoldText(input, true), Is.EqualTo(input));
    }

    [TestCase("r = M[0]*v.x; r = M[1]*r.y+r;")]
    [TestCase("r = M[0]*v.x; r = M[0]*v.y+r;")]
    [TestCase("r = M[0]*v.x; r = M[1]*v.xyzw+r;")]
    [TestCase("r = M[0]*v.x; r = M[1]*v.y-r;")]
    [TestCase("r = M[0]*v.x; r = M[i++]*v.y+r;")]
    [TestCase("r = M[0]*v.x; r = M[1]*v.y+/*retain*/r;")]
    [TestCase("r = M[0]*v.x; s = M[1]*v.y+r; y=r.x;")]
    [TestCase("r = M[0]*v.x; s = M[1]*v.y+r; r.yzw=v.yzw; y=r.x;")]
    [TestCase("r.x=dot(r.xyz,M[0].xyz); r.y=dot(r.xyz,M[1].xyz); r.z=dot(r.xyz,M[2].xyz);")]
    public void AliasesUnknownWritesOrLiveIntermediatesAreRetained(string body)
    {
        string input = $"float4x4 M; void f() {{ {body} }}";
        Assert.That(MatrixChain.FoldText(input, true), Is.EqualTo(input));
    }

    [Test]
    public void AddAssignmentRequiresTheSameAccumulator()
    {
        const string product = "acc = v.yyyy*M[1]; acc = (M[0]*v.xxxx)+acc; acc += M[2]*v.zzzz;";
        const string final = "acc += M[3];";
        const string expected = "acc = mul(M, float4(v.xyz, 1.0));";
        string Fold(string end) => MatrixChain.FoldText("float4x4 M; void main(){float4 acc;" + product + end + "}", false);
        Assert.That(Fold(final), Does.Contain(expected));
        Assert.That(Fold("other += M[3];"), Does.Contain("other += M[3];").And.Not.Contain(expected));
        Assert.That(Fold("acc.xy += M[3].xy;"), Does.Contain("acc.xy += M[3].xy;"));
        var glsl = Glsl(product + final);
        var changes = GlslTransforms.Plan(glsl, n => n, [], null, ["M"]).Replacements;
        Assert.That(changes[glsl.Context.statement(3)], Is.EqualTo(expected));
        Assert.That(changes[glsl.Context.statement(2)], Is.Empty);
    }

    [Test]
    public void MatrixMetadataDoesNotOverrideNestedLocalShadowing()
    {
        var parser = new GlslParser(new CommonTokenStream(new GlslLexer(new AntlrInputStream("""
            uniform vec4 M[4];
            out vec4 o;
            vec4 r;
            void helper(vec4 M[4]) {
                r = M[0] * v.x; r += M[1] * v.y;
            }
            void main() {
                if (useLocal) {
                    vec4 M[4];
                    r = M[0] * v.x; r += M[1] * v.y;
                }
                for (vec4 M[4]; more; ) {
                    r = M[0] * v.x; r += M[1] * v.y;
                }
                r = M[0] * v.x; r += M[1] * v.y;
                r += M[2] * v.z; o = r + M[3];
            }
            """))));
        var unit = parser.translationUnit();
        Assert.That(parser.NumberOfSyntaxErrors, Is.Zero);
        var functions = unit.externalItem().Select(e => e.functionDefinition()).Where(f => f != null).ToArray();
        var main = functions[1].compoundStatement();
        var blocks = HlslTree.Descendants<GlslParser.CompoundStatementContext>(unit).ToArray();
        Assert.That(blocks.Length, Is.EqualTo(4));
        foreach (var body in blocks)
        {
            var plan = GlslTransforms.Plan(new GlslFlow.Block(body), n => n, [], null, ["M"]);
            if (body != main) Assert.That(plan.Replacements, Is.Empty);
            else Assert.That(plan.Replacements[main.statement()[^1]], Is.EqualTo("o = mul(M, float4(v.xyz, 1.0));"));
        }
    }

    [TestCase("v.y++")]
    [TestCase("(v.y = newValue)")]
    [TestCase("readAndModify(v)")]
    [TestCase("v[i++]")]
    [TestCase("c ? v.z : v.y")]
    public void SideEffectsAndConditionalWeightsPreventFolding(string weight)
    {
        string body = $"t = M[0] * v.x; t += M[1] * {weight};";
        var changes = GlslTransforms.Plan(Glsl(body), n => n, [], null, ["M"]).Replacements;
        Assert.That(changes, Is.Empty);
        string source = "float4x4 M; void f() {" + body + "}";
        Assert.That(MatrixChain.FoldText(source, true), Is.EqualTo(source));
    }

    [Test]
    public void OutputAndLiveScratchSurviveRenamedAccumulationAcrossBranches()
    {
        const string product = "r = M[0] * v.x; r += M[1] * v.y; r += M[2] * v.z; o = r + M[3];";
        foreach (string body in new[] {
            product,
            "vec4 r;" + product + "if(c) y = r;",
            "vec4 r;" + product + "touch(r);",
            "vec4 r;" + product + "o.z = r.x;",
            "vec4 r;" + product + "r.yzw = o.yzw; y = r.x;"
        })
            Assert.That(GlslTransforms.Plan(Glsl(body), n => n, [], null, ["M"]).Replacements, Is.Empty);
    }

    [Test]
    public void ParameterShadowingAndStrictVariablesPreventUnsafeTransforms()
    {
        const string product = "t = M[0] * v.x; t = M[1] * v.y + t;";
        string shadow = "float4x4 M; void f(float4 M) {" + product + "}";
        string strict = "float4x4 M; void f() { precise float4 t;" + product + "}";
        string shared = "groupshared float4x4 M; void f() {" + product + "}";
        Assert.That(MatrixChain.FoldText(shadow, false), Is.EqualTo(shadow));
        Assert.That(MatrixChain.FoldText(strict, false), Is.EqualTo(strict));
        Assert.That(MatrixChain.FoldText(shared, false), Is.EqualTo(shared));
    }

    [Test]
    public void ComposedProductsPreserveMatrixOrderAndLiveTemporaries()
    {
        var source = new System.Text.StringBuilder("float4x4 A, B; void f() { float3 t, s;\n");
        foreach (int i in new[] { 1, 0, 2, 3 })
        {
            string dst = i == 1 ? "s.xyz" : "t.xyz";
            foreach (int j in new[] { 1, 0, 2, 3 })
            {
                string lane = new string("xyzw"[j], 3);
                string acc = j == 1 ? "" : " + " + dst;
                source.AppendLine($"{dst} = B[{i}].{lane} * A[{j}].xyz{acc};");
            }
            string scale = i == 3 ? "" : " * v." + new string("xyzw"[i], 3);
            source.AppendLine($"s.xyz = {dst}{scale}{(i == 1 ? "" : " + s.xyz")};");
        }
        string body = source.ToString();
        Assert.That(MatrixChain.FoldText(body + "}", false),
            Does.Contain("s.xyz = mul(A, mul(B, float4(v.xyz, 1.0))).xyz;"));
        Assert.That(MatrixChain.FoldText(body + "x=t.x;}", false), Does.Not.Contain("mul(A, mul(B"));
        Assert.That(MatrixChain.FoldText(body.Replace("v.yyy", "t.yyy") + "}", false),
            Does.Not.Contain("mul(A, mul(B"));
    }

    [Test]
    public void FinalScratchCanBeRemovedOnlyInItsOwnScope()
    {
        const string product = "t = M[0] * v.x; t = M[1] * v.y + t; t = M[2] * v.z + t; o = t + M[3];";
        const string prefix = "float4x4 M; void f(){ float4 t;";
        Assert.That(MatrixChain.FoldText(prefix + product + "}", false),
            Does.Contain("o = mul(M, float4(v.xyz, 1.0));"));
        string nested = prefix + "if(c) {" + product + "} x=t.x;}";
        Assert.That(MatrixChain.FoldText(nested, false), Is.EqualTo(nested));
    }

    [Test]
    public void ObjectToClipRequiresMacrosAndDeadWorldPosition()
    {
        const string body = """
            w = unity_ObjectToWorld[0] * p.x;
            w = unity_ObjectToWorld[1] * p.y + w;
            w = unity_ObjectToWorld[2] * p.z + w;
            w = unity_ObjectToWorld[3] + w;
            o = unity_MatrixVP[0] * w.x;
            o = unity_MatrixVP[1] * w.y + o;
            o = unity_MatrixVP[2] * w.z + o;
            o = unity_MatrixVP[3] * w.w + o;
            """;
        var dead = body + "\nw=v;";
        Assert.That(MatrixChain.FoldText(dead, true), Does.Contain("o = UnityObjectToClipPos(p.xyz);"));
        Assert.That(MatrixChain.FoldText(dead, false), Does.Contain("o = mul(unity_MatrixVP, w);"));
        Assert.That(MatrixChain.FoldText(body + "\ny=w.x;", true), Does.Not.Contain("UnityObjectToClipPos"));
    }

    [TestCase("r.xy = uv.yx * _A_ST.xy + _A_ST.zw;")]
    [TestCase("r.xy = uv.xy * _A_ST.xy + _B_ST.zw;")]
    [TestCase("r.xy = uv.xy * _A_ST.xy - _A_ST.zw;")]
    [TestCase("r.xy = uv.xy * _A_ST.xy + _A_ST.wz;")]
    [TestCase("r.xy = foo(uv.xy) * _A_ST.xy + _A_ST.zw;")]
    public void TextureMacroRequiresItsExactOperands(string source) =>
        Assert.That(TransformTexChain.Fold([source]), Is.Null);
}
