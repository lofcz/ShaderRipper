using System.Linq;
using NUnit.Framework;
using ShaderRipper.Emit;

namespace ShaderRipper.Tests;

public class GlslGuardTests
{
    private static string[] Names(GlslSource source, bool vertex) => source.Stages.Single(s => s.Vertex == vertex)
        .Declarations.SelectMany(d => d.declaratorList().declarator()).Select(d => d.IDENT().GetText()).ToArray();

    [Test]
    public void AmbiguousLocationsAreNeverBorrowedAcrossBranchesOrStages()
    {
        var source = new GlslSource("""
            #ifdef VERTEX
                #if FEATURE
                    layout(location=0) uniform sampler2D _Day;
                #else
                    UNITY_LOCATION(0) uniform sampler2D _Night;
                #endif
                layout(location=1) UNITY_LOCATION(2) uniform sampler2D _Conflicting;
                layout(location=3) uniform sampler2D _Stable;
            #else
                layout(location=0) uniform sampler2D _Pixel;
            #endif
            """);
        Assert.That(source.Errors, Is.Zero);
        var names = new GlslSource.Interface();
        names.Include(source);
        names.Include(new GlslSource("""
            #ifdef VERTEX
                UNITY_LOCATION(0) uniform sampler2D _Day;
                UNITY_LOCATION(3) uniform sampler2D _Stable;
            #endif
            """));
        Assert.That(names.VertexTextures, Has.Count.EqualTo(1));
        Assert.That(names.VertexTextures[3], Is.EqualTo("_Stable"));
        Assert.That(names.FragmentTextures[0], Is.EqualTo("_Pixel"));
    }

    [Test]
    public void UnknownFeatureDoesNotConsumeLaterStageGuards()
    {
        var source = new GlslSource("""
            uniform float sharedFirst;
            #if FEATURE
                uniform float feature;
            #elif defined(VERTEX)
                uniform float vertexOnly;
            #elif defined FRAGMENT
                uniform float pixelOnly;
            #else
                uniform float unreachable;
            #endif
            uniform float sharedLast;
            """);
        Assert.That(source.Errors, Is.Zero);
        Assert.That(Names(source, true), Is.EqualTo(new[] { "sharedFirst", "feature", "vertexOnly", "sharedLast" }));
        Assert.That(Names(source, false), Is.EqualTo(new[] { "sharedFirst", "feature", "pixelOnly", "sharedLast" }));
    }

    [Test]
    public void UnknownMiddleBranchCannotReactivateAnAlreadySelectedStage()
    {
        var source = new GlslSource("""
            #if defined VERTEX
                uniform float vertexOnly;
            #elif FEATURE && !defined(VERTEX)
                uniform float detail;
            #elif FRAGMENT == 1
                uniform float fallbackPixel;
            #else
                uniform float unreachable;
            #endif
            """);
        Assert.That(source.Errors, Is.Zero);
        Assert.That(Names(source, true), Is.EqualTo(new[] { "vertexOnly" }));
        Assert.That(Names(source, false), Is.EqualTo(new[] { "detail", "fallbackPixel" }));
    }

    [Test]
    public void MultilineDirectivesAndNestedUnknownsStayWithinTheirParent()
    {
        var source = new GlslSource("""
            #define EXAMPLE \
                #ifdef FRAGMENT
            // this is not a guard \
            #endif
            #ifndef FRAGMENT
                #if FEATURE
                    uniform float feature;
                    #ifdef FRAGMENT
                        uniform float unreachable;
                    #endif
                #endif
                uniform float vertexOnly;
            #elif !defined(VERTEX) && \
                (defined /* stage */ (FRAGMENT) || 0)
                uniform float pixelOnly;
            #endif
            #if 0
                uniform float dead;
            #endif
            uniform float commonEnd;
            """);
        Assert.That(source.Errors, Is.Zero);
        Assert.That(Names(source, true), Is.EqualTo(new[] { "feature", "vertexOnly", "commonEnd" }));
        Assert.That(Names(source, false), Is.EqualTo(new[] { "pixelOnly", "commonEnd" }));
        var vertex = source.Stages[0].Declarations.ToArray();
        Assert.That(vertex[^1].Start.TokenIndex, Is.GreaterThan(vertex[^2].Stop.TokenIndex));
        Assert.That(source.Text[vertex[^1].Start.StartIndex..(vertex[^1].Stop.StopIndex + 1)],
            Is.EqualTo("uniform float commonEnd;"));
    }

    [TestCase("#else")]
    [TestCase("#endif")]
    [TestCase("#ifdef FRAGMENT\n#else\n#elif defined(VERTEX)\n#endif")]
    [TestCase("#ifdef FRAGMENT\n#else\n#else\n#endif")]
    [TestCase("#if FEATURE\n#ifdef VERTEX\n#endif")]
    [TestCase("#if defined(VERTEX @)\n#endif")]
    [TestCase("#if defined(VERTEX) &&\n#endif")]
    [TestCase("#if defined( )\n#endif")]
    [TestCase("#if\n#endif")]
    [TestCase("#ifdef VERTEX x\n#endif")]
    [TestCase("#ifdef VERTEX\n#endif more")]
    [TestCase("#ifdef VERTEX\nvoid main(){}\n#else\nvoid main(}\n#endif")]
    [TestCase("#ifdef VERTEX\n#if UNKNOWN\nvoid main(){}\n#else\nvoid main(){}\n#endif\n#endif")]
    public void InvalidOrAmbiguousStagesPublishNoPartialBindings(string body)
    {
        var source = new GlslSource("layout(location=0) uniform sampler2D S;\n" + body);
        Assert.That(source.Errors, Is.Positive);
        Assert.That(source.Stages, Is.Empty);
        var names = new GlslSource.Interface();
        names.Include(source);
        Assert.That(names.VertexTextures, Is.Empty);
        Assert.That(names.FragmentTextures, Is.Empty);
        Assert.That(GlslTranslator.Translate(source, null).ParseErrors, Is.EqualTo(source.Errors));
    }

    [Test]
    public void InferenceUsesReferencesAndRejectsFieldAndLocalLookalikes()
    {
        var source = new GlslSource("""
            struct Data { vec4 gl_Position; };
            void main() {
                Data d; vec4 SV_Target0;
                SV_Target0 = d.gl_Position;
                SV_TargetBackup = SV_Target0;
            }
            """);
        Assert.That(source.Errors, Is.Zero);
        Assert.That(source.Stages, Is.Empty);
    }
}
