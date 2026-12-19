using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

[TestFixture]
public class GlslMatrixTests
{
    static string Translate(string glsl)
    {
        var result = GlslTranslator.Translate(glsl);
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Is.Not.Empty);
        Assert.That(HlslTree.Parse(result.Hlsl).Errors, Is.Zero, result.Hlsl);
        return result.Hlsl;
    }

    [Test]
    public void DiagonalMatchesSourceDimensions(
        [Values(2, 3, 4)] int columns, [Values(2, 3, 4)] int rows)
    {
        string type = $"mat{columns}x{rows}";
        string text = Translate($$"""
            #ifdef FRAGMENT
            out vec4 result;
            void main() {
                {{type}} m = {{type}}(2.5);
                result = vec4(m[1].xy, m[0].xy);
            }
            #endif
            """);
        var expected = from c in Enumerable.Range(0, columns)
                       from r in Enumerable.Range(0, rows)
                       select c == r ? "(2.5)" : "0.0";
        string target = $"float{columns}x{rows}";
        Assert.That(text, Does.Contain($"{target} m = {target}({string.Join(", ", expected)});"));
    }

    [Test]
    public void MatrixConversionsTruncateAndExtendFromIdentity()
    {
        string text = Translate("""
            #ifdef FRAGMENT
            out vec4 result;
            void main() {
                mat2x3 a = mat2x3(vec3(1.,2.,3.), vec3(4.,5.,6.));
                mat3x2 b = mat3x2(a);
                mat3 c = mat3(b);
                result = vec4(c[1], c[2].z);
            }
            #endif
            """);
        Assert.That(text, Does.Contain("float3x2(v[0][0], v[0][1], v[1][0], v[1][1], 0.0, 0.0)")
            .And.Contain("float3x3(v[0][0], v[0][1], 0.0, v[1][0], v[1][1], 0.0, v[2][0], v[2][1], 1.0)"));
    }

    [Test]
    public void PreserveSingleVectorAndGlobalConstantInitializers()
    {
        string text = Translate("""
            #ifdef FRAGMENT
            const mat2 a = mat2(vec4(1., 2., 3., 4.));
            const mat3 b = mat3(a);
            out vec4 result;
            void main() { result = vec4(b[0], b[2].z); }
            #endif
            """);
        Assert.That(text, Does.Contain("float2x2(float4(1., 2., 3., 4.))")
            .And.Contain("float3x3((a)[0][0], (a)[0][1], 0.0, (a)[1][0], (a)[1][1], 0.0, 0.0, 0.0, 1.0)")
            .And.Not.Contain("_sri_mat"));
    }

    [Test]
    public void ConstantOperandsRetainTheirMatrixOrVectorType()
    {
        string text = Translate("""
            #ifdef FRAGMENT
            const vec4 components = vec4(1., 2., 3., 4.);
            const mat2 a = mat2(components.wzyx);
            const mat3 b = mat3(-a + a);
            out vec4 result;
            void main() { result = vec4(b[0], b[2].z); }
            #endif
            """);
        Assert.That(text, Does.Contain("float2x2(components.wzyx)")
            .And.Contain("(-a + a)[1][1]").And.Not.Contain("_sri_mat"));
    }

    [Test]
    public void SharedHelperAvoidsCollisionsAndEvaluatesOperandsOnce()
    {
        string text = Translate("""
            #ifdef VERTEX
            in vec4 pos;
            out mat2x3 m;
            out vec2 uv;
            void main() {
                float n = pos.x;
                m = mat2x3(n++);
                uv = vec2(n);
                gl_Position = pos;
            }
            #endif
            #ifdef FRAGMENT
            in mat2x3 m;
            in vec2 uv;
            out vec4 result;
            float take(inout float x) { x += 1.; return x; }
            void main() {
                float _sri_mat2x3 = uv.x;
                mat2x3 t = mat2x3(take(_sri_mat2x3));
                result = vec4(t[0] + m[1], _sri_mat2x3);
            }
            #endif
            """);
        Assert.That(text, Does.Contain("float2x3 m : TEXCOORD0;").And.Contain("float2 uv : TEXCOORD2;")
            .And.Contain("_sri_mat2x3_1(n++)").And.Contain("_sri_mat2x3_1(take(_sri_mat2x3))"));
        foreach (string part in new[] { "n++", "take(_sri_mat2x3)", "float2x3 _sri_mat2x3_1(float v)" })
            Assert.That(text.Split(part).Length, Is.EqualTo(2), part);
    }

    [Test]
    public void MatrixArrayElementWithSideEffectKeepsItsShape()
    {
        string text = Translate("""
            #ifdef FRAGMENT
            out vec4 result;
            void main() {
                mat2 values[2]; values[0] = mat2(1.);
                int i = 0;
                mat3 m = mat3(values[i++]);
                result = vec4(m[0], float(i));
            }
            #endif
            """);
        Assert.That(text, Does.Contain("float3x3 _sri_mat3x3(float2x2 v)")
            .And.Contain("_sri_mat3x3(values[i++])"));
        Assert.That(text.Split("i++").Length, Is.EqualTo(2));
    }

    [Test]
    public void SeparateConstructedColumnsFromPackedUnityColumns()
    {
        string text = Translate("""
            #ifdef FRAGMENT
            uniform vec4 hlslcc_mtx4x4_M[4];
            uniform mat4 basis;
            out vec4 result;
            void main() {
                mat2x3 a = mat2x3(hlslcc_mtx4x4_M[0].xyz, hlslcc_mtx4x4_M[1].xyz);
                mat3 b = mat3(basis);
                mat4 basis = mat4(a);
                result = vec4(b[1], basis[0].y);
            }
            #endif
            """);
        Assert.That(text, Does.Contain("float2x3(transpose(_M)[0].xyz, transpose(_M)[1].xyz)")
            .And.Contain("_sri_mat3x3(transpose(basis))").And.Contain("float4(b[1], basis[0].y)"));
    }

    [Test]
    public void PackedColumnArrayIndexIsEvaluatedOnce()
    {
        string text = Translate("""
            #ifdef FRAGMENT
            uniform vec4 hlslcc_mtx4x4_Bones[8];
            out vec4 result;
            void main() {
                int i = 2;
                mat2x4 a = mat2x4(hlslcc_mtx4x4_Bones[i++], hlslcc_mtx4x4_Bones[5]);
                result = a[1] + a[0] * float(i);
            }
            #endif
            """);
        Assert.That(text, Does.Contain("float4x4 _Bones[2];")
            .And.Contain("float2x4(_sri_column(i++), transpose(_Bones[1])[1])")
            .And.Contain("transpose(_Bones[_sri_index / 4])[_sri_index % 4]"));
        Assert.That(text.Split("i++").Length, Is.EqualTo(2));
    }
}
