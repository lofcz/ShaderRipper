using NUnit.Framework;
using ShaderRipper.Data;
using ShaderRipper.Emit;
using ShaderRipper.Game;

namespace ShaderRipper.Tests;

[TestFixture]
public class GrabScreenTests
{
    [Test]
    public void CaptureVisibilityBelongsToTheProgramAndEveryOwningPass()
    {
        static Pass Program(int index, int type = 6) => new()
        {
            SubPrograms = { new SubProgram { BlobIndex = index, GpuProgramType = type } }
        };
        var shader = new Shader { ParsedForm = new ParsedForm() };
        shader.ParsedForm.SubShaders.Add(new SubShader
        {
            Passes =
            {
                Program(5), new Pass { Kind = ShaderPassKind.GrabPass }, Program(2), Program(5),
                new Pass { Kind = ShaderPassKind.GrabPass, GrabTextureName = "_Screen" },
                Program(2), Program(3), Program(7)
            }
        });
        shader.ParsedForm.SubShaders.Add(new SubShader { Passes = { Program(3, 15), Program(7) } });
        var owners = GameExport.GrabPassInputs(shader, 15);
        Assert.That(owners[2], Is.EquivalentTo(new[] { "_GrabTexture" }));
        Assert.That(owners[3], Is.EquivalentTo(new[] { "_GrabTexture", "_Screen" }));
        Assert.That(owners[5], Is.Empty);
        Assert.That(owners[7], Is.Empty);
    }

    private static string Translate(string pixel, string before = "", string between = "", string after = "",
                                    string capture = "_Scene", int location = 1, string scale = "vec2(0.5, .5)",
                                    string vertexGlobals = "", string pixelGlobals = "", string[] properties = null)
    {
        var source = new GlslSource($$"""
            #ifdef VERTEX
            in vec4 in_POSITION0;
            layout(location=1) out vec4 toCamera;
            {{vertexGlobals}}
            vec4 p;
            void main()
            {
                p = in_POSITION0;
                gl_Position = p;
                {{before}}
                p.xy = (p.ww /* offset */ + p.xy);
                toCamera.zw = p.zw;
                {{between}}
                toCamera.xy = p.xy * {{scale}};
                {{after}}
                return;
            }
            #endif
            #ifdef FRAGMENT
            layout(location={{location}}) in vec4 screen;
            uniform sampler2D _Scene, _Other;
            {{pixelGlobals}}
            out vec4 SV_Target0;
            vec4 taps;
            void main()
            {
                {{pixel}}
                return;
            }
            #endif
            """);
        var result = GlslTranslator.Translate(source, properties, new HashSet<string> { capture });
        Assert.That(result.ParseErrors, Is.Zero);
        Assert.That(result.Hlsl, Is.Not.Empty);
        return result.Hlsl;
    }

    private const string Center = "taps.xy = screen.xy / screen.ww; SV_Target0 = texture(_Scene, taps.xy);";
    private const string Call = "ComputeGrabScreenPos(o0).xy";

    [Test]
    public void ScreenPositionRecoversFromProjectedPackedTaps()
    {
        var hlsl = Translate("""
            taps.xz = screen.xx;
            taps.yw = vec2(0.04, -0.02) + screen.yy;
            taps = taps / screen.wwww;
            SV_Target0 = texture(_Scene, taps.zw);
            """);
        Assert.That(hlsl, Does.Contain("#include \"UnityCG.cginc\"")
            .And.Contain("toCamera.xy = " + Call).And.Contain("toCamera.zw = p.zw;"));
        Assert.That(Translate(Center), Does.Contain(Call));
        Assert.That(Translate("SV_Target0 = texture(_Scene, screen.xy / screen.w);", scale: "0.5"), Does.Contain(Call));
        Assert.That(Translate("vec2 coords=screen.xy/screen.ww; SV_Target0=texture(_Scene,coords);"), Does.Contain(Call));
    }

    [TestCase("p.x = 2.;", "", "")]
    [TestCase("p.w = -p.w;", "", "")]
    [TestCase("", "p.y += 1.;", "")]
    [TestCase("", "gl_Position = p;", "")]
    [TestCase("", "", "toCamera.a = 2.;")]
    [TestCase("", "", "if (p.w < 0.) toCamera.y = -toCamera.y;")]
    [TestCase("", "", "gl_Position.w = 1.;")]
    [TestCase("", "", "p.x = toCamera.y;")]
    [TestCase("", "", "p.x = toCamera[1];")]
    public void ChangedPositionDoesNotRecover(string before, string between, string after) =>
        Assert.That(Translate(Center, before, between, after), Does.Not.Contain(Call));

    [TestCase("SV_Target0 = texture(_Other, screen.xy / screen.ww);")]
    [TestCase("SV_Target0 = texture(_Scene, screen.xy);")]
    [TestCase("SV_Target0 = texture(_Scene, screen.yx / screen.ww);")]
    [TestCase("SV_Target0 = texture(_Scene, screen.xy / screen.zz);")]
    [TestCase("taps.xy = screen.xy / screen.ww; taps.y = 1.; SV_Target0 = texture(_Scene, taps.xy);")]
    [TestCase("vec4 screen = taps; " + Center)]
    [TestCase("taps.xy = screen.xy / screen.ww; vec4 taps; SV_Target0 = texture(_Scene, taps.xy);")]
    [TestCase(Center + " SV_Target0.w = screen.y;")]
    [TestCase(Center + " SV_Target0 = texture(_Other, taps.xy);")]
    [TestCase("/* texture(_Scene, screen.xy / screen.ww) */ SV_Target0 = screen;")]
    public void UnrelatedAndSharedScreenCoordinatesDoNotRecover(string pixel) =>
        Assert.That(Translate(pixel), Does.Not.Contain(Call));

    [Test]
    public void RequireLinkedSampleAndExactScale()
    {
        Assert.That(Translate(Center, capture: "_GrabTexture"), Does.Not.Contain(Call));
        Assert.That(Translate(Center, location: 2), Does.Not.Contain(Call));
        Assert.That(Translate(Center, scale: "vec2(0.5,0.499)"), Does.Not.Contain(Call));
        Assert.That(Translate(Center, properties: ["_Scene"]), Does.Not.Contain(Call));
        Assert.That(Translate(Center, location: 2, vertexGlobals: "layout(location=2) out vec4 view;"),
            Does.Not.Contain(Call));
        Assert.That(Translate(Center + " saved.y = screen.y;",
            pixelGlobals: "layout(std430) buffer Results { vec4 saved; };"), Does.Not.Contain(Call));
    }
}
