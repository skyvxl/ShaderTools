using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderProgramDiagnosticsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "program-tests");
    private static readonly string Entry = Path.Combine(Root, "stage.frag");
    private static readonly string Shared = Path.Combine(Root, "common.glsl");

    private static ShaderProgramText Compose() =>
        ShaderProgramSources.Parse(new JArray(new JObject { ["text"] = "#version 460" },
            new JObject { ["file"] = Shared, ["fromLine"] = 2 }, Entry), Root, Entry)
            .Compose(file => file == Shared ? "// skipped\r\nvec4 color;\r\n" : "void main() {}");

    private static JObject Issue(int line) => new()
    {
        ["message"] = "Compiler message",
        ["severity"] = 1,
        ["range"] = new JObject
        {
            ["start"] = new JObject { ["line"] = line, ["character"] = 4 },
            ["end"] = new JObject { ["line"] = line, ["character"] = 7 }
        }
    };

    [Fact]
    public void RoutesIssuesAndReturnsIndependentReportsForRepeatedPulls()
    {
        var report = new JObject { ["items"] = new JArray(Issue(1), Issue(2)) };
        var diagnostics = new ShaderProgramDiagnostics(Entry, Compose(), report, true);
        diagnostics.ForFile(Shared).Clear();
        var header = Assert.Single(diagnostics.ForFile(Shared));
        Assert.Equal(1, (int)header.SelectToken("range.start.line")!);
        Assert.Equal(7, (int)header.SelectToken("range.end.character")!);
        Assert.Equal(0, (int)Assert.Single(diagnostics.ForFile(Entry)).SelectToken("range.start.line")!);
        Assert.Equal(2, (int)report.SelectToken("items[1].range.start.line")!);
        Assert.Empty(diagnostics.ForFile("other.frag"));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(79, false)]
    public void GeneratedOrLogicalLinesAreIdentifiedAtTheProgramEntry(int line, bool physical)
    {
        var report = new JObject { ["items"] = new JArray(Issue(line)) };
        var diagnostics = new ShaderProgramDiagnostics(Entry, Compose(), report, physical);
        Assert.Empty(diagnostics.ForFile(Shared));
        Assert.Contains($"Program line {line + 1}", (string)Assert.Single(diagnostics.ForFile(Entry))["message"]!);
    }

    [Fact]
    public void InactiveRegionsUsePhysicalLinesEvenWithLogicalCompilerLocations()
    {
        var region = Issue(1);
        region["severity"] = 4;
        region["tags"] = new JArray(1);
        var diagnostics = new ShaderProgramDiagnostics(Entry, Compose(),
            new JObject { ["items"] = new JArray(region) }, false);
        Assert.Single(diagnostics.ForFile(Shared));
        Assert.Empty(diagnostics.ForFile(Entry));
    }

    private static ShaderProgramDiagnostics Inactive(ShaderProgramText program, int first, int start, int last, int end)
    {
        var region = Issue(first);
        region["severity"] = 4;
        region["tags"] = new JArray(1);
        region["range"]!["start"]!["character"] = start;
        region["range"]!["end"]!["line"] = last;
        region["range"]!["end"]!["character"] = end;
        return new ShaderProgramDiagnostics(Entry, program, new JObject { ["items"] = new JArray(region) }, false);
    }

    private static (int, int, int, int) Range(JToken item) =>
        ((int)item.SelectToken("range.start.line")!, (int)item.SelectToken("range.start.character")!,
         (int)item.SelectToken("range.end.line")!, (int)item.SelectToken("range.end.character")!);

    [Fact]
    public void InactiveBranchCrossingAnExpandedIncludeFadesEachPhysicalPart()
    {
        var program = ShaderProgramSources.Parse(new JArray(
            new JObject { ["file"] = Entry, ["toLine"] = 2 }, new JObject { ["text"] = "#line 1 5\n" },
            Shared, new JObject { ["text"] = "#line 4 1\n" }, new JObject { ["file"] = Entry, ["fromLine"] = 4 }),
            Root, Entry).Compose(file => file == Entry
                ? "#ifdef NORMAL_MAP\r\nuniform sampler2D normalMap;\r\n#include \"normal.glsl\"\r\nuse();\r\n#endif"
                : "// normal\nvec3 mappedNormal(); // 🌊");

        var diagnostics = Inactive(program, 0, 17, 6, 6);

        Assert.Collection(diagnostics.ForFile(Entry),
            item => Assert.Equal((0, 17, 1, 28), Range(item)),
            item => Assert.Equal((3, 0, 3, 6), Range(item)));
        var header = Assert.Single(diagnostics.ForFile(Shared));
        Assert.Equal((0, 0, 1, 28), Range(header));
        Assert.Equal(1, (int)header["tags"]![0]!);
    }

    [Fact]
    public void EndAtNextPartColumnZeroExcludesThatPart()
    {
        var diagnostics = Inactive(Compose(), 1, 2, 2, 0);
        Assert.Equal((1, 2, 1, 11), Range(Assert.Single(diagnostics.ForFile(Shared))));
        Assert.Empty(diagnostics.ForFile(Entry));
    }

    [Fact]
    public void OnlyThePreferredCopyControlsFadingButBothCopiesReportCompilerErrors()
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry, Shared,
            new JObject { ["file"] = Shared, ["fromLine"] = 2, ["toLine"] = 2, ["preferred"] = true }), Root, Entry)
            .Compose(file => file == Entry ? "void main() {}" : "first\nrepeated\nlast");

        // Physical lines 2 and 4 refer to the same line in common.glsl.
        Assert.Empty(Inactive(program, 2, 0, 2, 8).ForFile(Shared));
        Assert.Equal((1, 0, 1, 8), Range(Assert.Single(Inactive(program, 4, 0, 4, 8).ForFile(Shared))));
        Assert.Equal((0, 0, 0, 5), Range(Assert.Single(Inactive(program, 1, 0, 2, 8).ForFile(Shared))));

        var first = Issue(2);
        first["message"] = "Missing first binding";
        var second = Issue(4);
        second["message"] = "Missing second binding";
        var diagnostics = new ShaderProgramDiagnostics(Entry, program, new JObject { ["items"] = new JArray(first, second) }, true);
        var errors = diagnostics.ForFile(Shared);
        Assert.Equal(new[] { "Missing first binding", "Missing second binding" }, errors.Select(item => (string)item["message"]!));
        Assert.All(errors, item => Assert.Equal((1, 4, 1, 7), Range(item)));
        Assert.Empty(diagnostics.ForFile(Entry));
    }

    [Fact]
    public void RepeatedLinesAreExcludedEvenWhenOnlyOneCopyIsInactive()
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry,
            new JObject { ["file"] = Entry.ToUpperInvariant(), ["fromLine"] = 2, ["toLine"] = 2 }), Root, Entry)
            .Compose(_ => "first\nshared\nlast");

        var diagnostics = Inactive(program, 0, 1, 2, 2);
        Assert.Collection(diagnostics.ForFile(Entry),
            item => Assert.Equal((0, 1, 0, 5), Range(item)),
            item => Assert.Equal((2, 0, 2, 2), Range(item)));
        Assert.Empty(Inactive(program, 3, 0, 3, 5).ForFile(Entry));
    }
}
