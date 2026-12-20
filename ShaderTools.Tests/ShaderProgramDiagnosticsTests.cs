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
}
