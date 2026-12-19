using System.Text.Json;
using NUnit.Framework;
using ShaderRipper.Plugin.AutomatedTesting;

namespace ShaderRipper.Tests;

[TestFixture]
public class AutomatedTestingSyntaxTests
{
    private static string Source(string fragment) => """
        // Shader "Decoy" {}
        Shader "Test/Render" {
            Properties {
                [Toggle] _Cutoff ("Threshold", Range(-1.5, 1)) = 1.25e-2
                [HDR] _Tint ("Tint", Color) = (0, 0.1, 0.2, 1)
                _Texture ("Image", 2D) = "white" {}
            }
            SubShader { Pass {
                HLSLPROGRAM
                #pragma fragment render
                struct Vertex { float4 tint : COLOR0; float4 pos : SV_POSITION; };
                float _Unused, _Cutoff, _Driven, _Local, unity_Globals;
                float4 render(Vertex v) : SV_Target {
        """ + fragment + """
                }
                ENDHLSL
            } }
        }
        """;

    [Test]
    public void RegenerationReadsStructuredPropertiesAndIgnoresCommentDeclarations()
    {
        var syntax = new ExportSyntax(Source("return float4(1,1,1,1);"), "Assets/Test.shader");
        Assert.That(syntax.Shader.Name, Is.EqualTo("Test/Render"));
        var props = syntax.Shader.Properties;
        Assert.That(props.Count, Is.EqualTo(3));
        Assert.That(props[0].Type, Is.EqualTo(3));
        Assert.That(props[0].DefaultValue[0], Is.EqualTo(0.0125f));
        Assert.That(props[1].DefaultValue, Is.EqualTo(new[] { 0f, .1f, .2f, 1f }));
        Assert.That(props[2].DefaultTexture, Is.EqualTo("white"));
        Assert.Throws<InvalidDataException>(() => new ExportSyntax("Shader \"Invalid\" {", "Test.shader"));
    }

    [Test]
    public void DiagnosticsRequireRealReadsAndLiteralReturns()
    {
        var literal = new ExportSyntax(Source("/* v.tint * _Driven */ return float4(-1,0,1,1);"), "Test").Analyze();
        Assert.That(literal.ClearsOnly, Is.True);
        Assert.That(literal.ReadsVertexColor, Is.False);
        Assert.That(literal.Uniforms, Is.Empty);

        var input = new ExportSyntax(Source("""
            float _Local = 1;
            return v.tint * (_Local + _Driven + _Cutoff + unity_Globals);
            """), "Test").Analyze();
        Assert.That(input.ClearsOnly, Is.False);
        Assert.That(input.ReadsVertexColor, Is.True);
        Assert.That(input.Uniforms, Is.EqualTo(new[] { "_Driven" }));

        var conditional = new ExportSyntax(Source("if (_Driven > 0) discard; return 0;"), "Test").Analyze();
        Assert.That(conditional.ClearsOnly, Is.False);
        Assert.That(conditional.ReadsVertexColor, Is.False);
    }

    [Test]
    public void EditorManifestPreservesTextureNamesAndRecordsAnalysisForTheCopiedShader()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(root.FullName, "Test.shader");
            var data = new Manifest
            {
                Tests =
                [
                    new ShaderRipper.Plugin.AutomatedTesting.TestCase
                    {
                        ShaderFile = "Assets/Test.shader",
                        Textures = new() { ["_Texture"] = "dir/{image} \"1\".png" }
                    }
                ]
            };
            JsonElement Entry()
            {
                using var doc = JsonDocument.Parse(GenerateProjectCommand.EditorManifest(data, root.FullName));
                return doc.RootElement.GetProperty("Tests")[0].Clone();
            }

            File.WriteAllText(path, Source("return v.tint * _Driven;"));
            var first = Entry();
            Assert.That(first.GetProperty("TexturePaths")[0].GetString(), Is.EqualTo("dir/{image} \"1\".png"));
            Assert.That(first.GetProperty("ReadsColor").GetBoolean(), Is.True);
            Assert.That(first.GetProperty("Uniforms")[0].GetString(), Is.EqualTo("_Driven"));
            File.WriteAllText(path, Source("return 0;"));
            var next = Entry();
            Assert.That(next.GetProperty("ShaderHash").GetString(), Is.Not.EqualTo(first.GetProperty("ShaderHash").GetString()));
            Assert.That(next.GetProperty("ClearsOnly").GetBoolean(), Is.True);
        }
        finally { root.Delete(true); }
    }
}
