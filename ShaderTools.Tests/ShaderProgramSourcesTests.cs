using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderProgramSourcesTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ShaderTools.ProgramSources"));
    private static readonly string Entry = Path.Combine(Root, "forward.frag");
    private static readonly string Camera = Path.Combine(Root, "camera.glsl");
    private static readonly string Tail = Path.Combine(Root, "local.glsl");

    [Theory]
    [InlineData("// included in the distribution\nfloat included;\n", false)]
    [InlineData("/* logo \\\r\n  #include \"sample.glsl\"\r\n*/\nvoid main() {}", false)]
    [InlineData("#extension GL_GOOGLE_include_directive: require\n#define A \\\n  2", false)]
    [InlineData("#line 2 \"#include\"\n// #include \"comment.glsl\"", false)]
    [InlineData("#define included 1\nint includeCount;", false)]
    [InlineData("# include \"header.glsl\"", true)]
    [InlineData("/* ignored */ # /* name */ include <lib.glsl>", true)]
    [InlineData("#if 0\n#include HEADER\n#endif", true)]
    [InlineData("#inc\\\nlude HEADER", true)]
    [InlineData("#inc\\\r\nlu\\\r\nde HEADER", true)]
    [InlineData("/* comment *\\\n/ #include HEADER", true)]
    [InlineData("// comment \\\n#include HEADER", true)]
    [InlineData("#include", true)]
    public void IncludeGuardChecksDirectivesEvenAfterLineSplicing(string text, bool expected)
    {
        var recipe = ShaderProgramSources.Parse(new JArray("forward.frag"), Root, Entry);
        Assert.Equal(expected, recipe.Compose(_ => "#version 460\n" + text).MayHaveIncludes);
    }

    [Fact]
    public void ProjectsOnlyUniqueSourceLinesAcrossOverlappingSlices()
    {
        var recipe = ShaderProgramSources.Parse(JArray.Parse("""
            [{"text":"#version 460"},{"file":"forward.frag","fromLine":2,"toLine":3},
             {"file":"FORWARD.FRAG","fromLine":3,"toLine":4}]
            """), Root, Entry);
        var program = recipe.Compose(_ => "// omitted\nfloat x;\nfloat y;\nfloat z;");
        Assert.True(program.Contains(Entry.ToUpperInvariant()));
        Assert.False(program.Contains(Camera));
        Assert.False(program.TryProject(Camera, 1, out _));
        Assert.False(program.TryProject(Entry, 0, out _));
        Assert.True(program.TryProject(Entry.ToUpperInvariant(), 1, out int first));
        Assert.Equal(1, first);
        Assert.False(program.TryProject(Entry, 2, out int ambiguous));
        Assert.Equal(-1, ambiguous);
        AssertOrigin(program, 2, Entry, 2);
        AssertOrigin(program, 3, Path.Combine(Root, "FORWARD.FRAG"), 2);
        Assert.True(program.TryProject(Entry, 3, out int last));
        Assert.Equal(4, last);
        Assert.False(program.TryProject(Entry, int.MinValue, out _));
        Assert.False(program.TryProject(Entry, int.MaxValue, out _));
    }

    [Fact]
    public void PreferredPartRoundTripsWithoutChangingTheAssembledSource()
    {
        var catalog = ShaderProgramSources.Parse(JArray.Parse("""
            [{"text":"#version 460"},{"file":"forward.frag","toLine":3},
             {"file":"forward.frag","fromLine":2,"toLine":4},{"file":"forward.frag","fromLine":3,"toLine":5},
             {"file":"forward.frag","fromLine":6}]
            """), Root, Entry);
        Assert.Equal(new[] { 1, 2, 3 }, catalog.RepeatedParts.Select(p => p.Index));
        Assert.Throws<ArgumentException>(() => catalog.WithPreferredPart(Entry, 0));
        Assert.Throws<ArgumentException>(() => catalog.WithPreferredPart(Entry, 4));
        Assert.Throws<ArgumentException>(() => catalog.WithPreferredPart(Camera, 2));

        var chosen = catalog.WithPreferredPart(Entry.ToUpperInvariant(), 3);
        var wire = chosen.ToJson();
        Assert.True((bool)wire[3]["preferred"]!);
        var replay = ShaderProgramSources.Parse(wire, Root, Entry);
        var preferred = Assert.Single(replay.RepeatedParts, p => p.Preferred);
        Assert.Equal((Entry, 3, 3, (int?)5), (preferred.FilePath, preferred.Index, preferred.FromLine, preferred.ToLine));
        Assert.True(JToken.DeepEquals(wire, replay.ToJson()));
        Assert.True(JToken.DeepEquals(catalog.ToJson(), replay.WithPreferredPart(Entry, null).ToJson()));

        const string text = "a\nb\nc\nd\ne\nf";
        var program = replay.Compose(_ => text);
        Assert.Equal(catalog.Compose(_ => text).Text, program.Text);
        Assert.False(program.TryProject(Entry, 2, out _));
        foreach (int line in new[] { 3, 5, 7 }) { AssertOrigin(program, line, Entry, 2); }
    }

    [Theory]
    [InlineData("""[{"file":"forward.frag","preferred":true},{"file":"FORWARD.FRAG","preferred":true}]""")]
    [InlineData("""[{"file":"forward.frag","preferred":true,"toLine":2},{"file":"forward.frag","fromLine":3}]""")]
    [InlineData("""["forward.frag",{"file":"forward.frag","preferred":"true"}]""")]
    [InlineData("""["forward.frag",{"file":"forward.frag","preferred":1}]""")]
    [InlineData("""["forward.frag",{"file":"forward.frag","preferred":null}]""")]
    public void RejectsConflictingDisjointOrMalformedPreferences(string json) =>
        Assert.Throws<ArgumentException>(() => ShaderProgramSources.Parse(JArray.Parse(json), Root, Entry));

    [Fact]
    public void MapsRangesOnlyWithinOnePartEvenWhenAdjacentSlicesShareAFile()
    {
        var recipe = ShaderProgramSources.Parse(JArray.Parse("""
            [{"text":"#version 460"},{"file":"forward.frag","fromLine":2,"toLine":3},
             {"file":"forward.frag","fromLine":4},"camera.glsl"]
            """), Root, Entry);
        var program = recipe.Compose(path => path == Entry ? "a\nb\nc\nd\ne" : "f");
        Assert.True(program.TryMapRange(3, 4, out string file, out int start));
        Assert.Equal(Entry, file);
        Assert.Equal(3, start);
        Assert.False(program.TryMapRange(0, 1, out _, out _));
        Assert.False(program.TryMapRange(2, 3, out _, out _));
        Assert.False(program.TryMapRange(4, 5, out _, out _));
        Assert.False(program.TryMapRange(2, 1, out _, out _));
        Assert.False(program.TryMapRange(3, int.MaxValue, out _, out _));
    }

    [Fact]
    public void SharedEofPositionBelongsToTheNextFileUntilTypingAddsALine()
    {
        var recipe = ShaderProgramSources.Parse(new JArray(Camera, Entry), Root, Entry);
        ShaderProgramText Snapshot(string camera) => recipe.Compose(path => path == Camera ? camera : "void main() {}\n");
        var before = Snapshot("// 🌊\r\n");
        Assert.False(before.TryProject(Camera, 1, out _));
        AssertOrigin(before, 1, Entry, 0);
        Assert.True(before.TryProject(Entry, 1, out int finalEof));
        Assert.Equal(2, finalEof);

        var after = Snapshot("// 🌊\r\nfloat v;");
        Assert.True(after.TryProject(Camera, 1, out int inserted));
        Assert.Equal(1, inserted);
        AssertOrigin(after, 1, Camera, 1);
        AssertOrigin(after, 2, Entry, 0);
    }

    [Fact]
    public void PhysicalProbePreservesOriginalSnapshotAndLineBoundaries()
    {
        const string text = "#version 460\r\n #line 100 8\r\n// 🌊\n#line 1\nint x;";
        var program = ShaderProgramSources.Parse(new JArray(Entry), Root, Entry).Compose(_ => text);
        Assert.Equal("#version 460\r\n            \r\n// 🌊\n       \nint x;", program.PhysicalLineProbe());
        Assert.Equal(text, program.Text);
    }

    [Theory]
    [InlineData("#line MACRO")]
    [InlineData("#line 20\n#include \"file.glsl\"")]
    [InlineData("#line 20\nint i = __LINE__;")]
    [InlineData("#line 20\nint i = __FILE__;")]
    [InlineData("#line 20\n#define JOIN(a,b) a##b")]
    public void SkipsAmbiguousOrObservableLineDirectives(string text)
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry), Root, Entry).Compose(_ => text);
        Assert.Null(program.PhysicalLineProbe());
    }

    [Fact]
    public void ComposesGeneratedVersionSharedSourceStageAndPostMainSourceInOrder()
    {
        var recipe = ShaderProgramSources.Parse(JArray.Parse("""
            [{"text":"#version 460 core\r\n#define OUTDOOR\r\n"},"camera.glsl","forward.frag","local.glsl"]
            """), Root, Entry);
        var sources = new Dictionary<string, string>
        {
            [Camera] = "vec3 P; // 🐻\r\n\r\n",
            [Entry] = "void main() { shade(); }",
            [Tail] = "void shade() {}\n"
        };

        ShaderProgramText result = recipe.Compose(path => sources[path]);

        Assert.Equal(new[] { Camera, Entry, Tail }, recipe.Files);
        Assert.Equal("#version 460 core\r\n#define OUTDOOR\r\nvec3 P; // 🐻\r\n\r\nvoid main() { shade(); }\nvoid shade() {}\n", result.Text);
        Assert.False(result.HasLineDirectives);
        Assert.False(result.TryMap(-1, out _, out _));
        Assert.False(result.TryMap(0, out _, out _));
        Assert.False(result.TryMap(1, out _, out _));
        AssertOrigin(result, 2, Camera, 0);
        AssertOrigin(result, 3, Camera, 1);
        AssertOrigin(result, 4, Entry, 0);
        AssertOrigin(result, 5, Tail, 0);
        AssertOrigin(result, 6, Tail, 1);
        Assert.False(result.TryMap(7, out _, out _));
    }

    [Fact]
    public void RoundTripsAbsolutePathsAndReadsEachFileOnceForRepeatedSlices()
    {
        var recipe = ShaderProgramSources.Parse(JArray.Parse("""
            [{"file":"forward.frag","toLine":1},{"text":"#define BAND_COUNT 8u"},"camera.glsl",
             {"file":"forward.frag","fromLine":3}]
            """), Root, Entry);
        JArray wire = recipe.ToJson();
        var replay = ShaderProgramSources.Parse(wire, Path.GetDirectoryName(Root)!, Entry);
        List<string> reads = [];

        ShaderProgramText result = replay.Compose(path =>
        {
            reads.Add(path);
            return path == Entry ? "#version 460 core\r\n// inserted source follows\r\n# if BAND_COUNT == 8u\n#endif" : "// chosen camera\n";
        });

        Assert.Equal(Entry, (string?)wire[0]!["file"]);
        Assert.Equal(Camera, (string?)wire[2]);
        Assert.True(JToken.DeepEquals(wire, replay.ToJson()));
        Assert.Equal(new[] { Entry, Camera }, reads);
        Assert.Equal("#version 460 core\r\n#define BAND_COUNT 8u\n// chosen camera\n# if BAND_COUNT == 8u\n#endif", result.Text);
        AssertOrigin(result, 0, Entry, 0);
        Assert.False(result.TryMap(1, out _, out _));
        AssertOrigin(result, 2, Camera, 0);
        AssertOrigin(result, 3, Entry, 2);
        AssertOrigin(result, 4, Entry, 3);
    }

    [Fact]
    public void PreservesPhysicalPositionsWithDirectivesAndGeneratedGaps()
    {
        var recipe = ShaderProgramSources.Parse(JArray.Parse("""
            [{"text":"#version 460 core\n\n"},"forward.frag","camera.glsl"]
            """), Root, Entry);
        const string stage = "// #line 100\r\n/*\r\n#line 300\r\n*/\r\n# line 1 43\r\nfloat v = @;";
        ShaderProgramText result = recipe.Compose(path => path == Entry ? stage : "vec3 P;");

        Assert.True(result.HasLineDirectives);
        Assert.Contains(stage, result.Text);
        Assert.False(result.TryMap(1, out _, out _));
        AssertOrigin(result, 6, Entry, 4);
        AssertOrigin(result, 7, Entry, 5);
        AssertOrigin(result, 8, Camera, 0);
        Assert.False(recipe.Compose(path => path == Entry ? "/*\n#line 400\n*/\n#linearity 2" : "// #line 1").HasLineDirectives);
    }

    [Fact]
    public void KeepsEmptyEditedPartsAndDoesNotMergeLineEndingsAcrossTheBoundary()
    {
        var recipe = ShaderProgramSources.Parse(new JArray("camera.glsl", "forward.frag", "local.glsl"), Root, Entry);
        var sources = new Dictionary<string, string> { [Camera] = "head\r", [Entry] = "\ntail", [Tail] = "" };
        ShaderProgramText result = recipe.Compose(path => sources[path]);

        Assert.Equal("head\r\n\ntail\n", result.Text);
        AssertOrigin(result, 0, Camera, 0);
        AssertOrigin(result, 1, Entry, 0);
        AssertOrigin(result, 2, Entry, 1);
        AssertOrigin(result, 3, Tail, 0);
    }

    [Fact]
    public void LeavesTheEofAfterATruncatedSliceUnmapped()
    {
        var recipe = ShaderProgramSources.Parse(JArray.Parse("""
            [{"file":"forward.frag","fromLine":2,"toLine":2}]
            """), Root, Entry);
        ShaderProgramText result = recipe.Compose(_ => "// before\r\nfloat á;\r\n// after\r\n");

        Assert.Equal("float á;\r\n", result.Text);
        AssertOrigin(result, 0, Entry, 1);
        Assert.False(result.TryMap(1, out _, out _));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[1, \"forward.frag\"]")]
    [InlineData("[null, \"forward.frag\"]")]
    [InlineData("[\"\", \"forward.frag\"]")]
    [InlineData("[\"bad\\u0000.glsl\", \"forward.frag\"]")]
    [InlineData("[{\"text\":\"\"}, \"forward.frag\"]")]
    [InlineData("[{\"text\":3}, \"forward.frag\"]")]
    [InlineData("[{\"text\":\"hello\", \"file\":\"camera.glsl\"}, \"forward.frag\"]")]
    [InlineData("[{\"file\":\"forward.frag\", \"fromLine\":0}]")]
    [InlineData("[{\"file\":\"forward.frag\", \"fromLine\":\"1\"}]")]
    [InlineData("[{\"file\":\"forward.frag\", \"fromLine\":2, \"toLine\":1}]")]
    [InlineData("[{\"file\":\"forward.frag\", \"fromLine\":1000000000000000000000000}]")]
    [InlineData("[\"camera.glsl\"]")]
    public void RejectsMalformedOrIncompleteRecipes(string json) =>
        Assert.Throws<ArgumentException>(() => ShaderProgramSources.Parse(JArray.Parse(json), Root, Entry));

    [Fact]
    public void RejectsOutOfRangeSlicesAndBoundsInputAndRepeatedOutput()
    {
        var slice = ShaderProgramSources.Parse(JArray.Parse("""[{"file":"forward.frag","toLine":2}]"""), Root, Entry);
        Assert.Throws<ArgumentException>(() => slice.Compose(_ => "one line"));
        Assert.Throws<ArgumentException>(() => ShaderProgramSources.Parse(new JArray(Enumerable.Repeat("forward.frag", 257)), Root, Entry));
        var oversized = new string('x', 4 * 1024 * 1024 + 1);
        Assert.Throws<ArgumentException>(() => ShaderProgramSources.Parse(new JArray("forward.frag", new JObject { ["text"] = oversized }), Root, Entry));

        var repeated = ShaderProgramSources.Parse(new JArray("forward.frag", "forward.frag"), Root, Entry);
        Assert.Throws<ArgumentException>(() => repeated.Compose(_ => oversized));
        string fitsOnce = new string('x', 2 * 1024 * 1024);
        Assert.Throws<ArgumentException>(() => repeated.Compose(_ => fitsOnce));
    }

    private static void AssertOrigin(ShaderProgramText result, int line, string file, int sourceLine)
    {
        Assert.True(result.TryMap(line, out string actualFile, out int actualLine));
        Assert.Equal(file, actualFile);
        Assert.Equal(sourceLine, actualLine);
    }
}
