using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderProgramLocationsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "program-locations");
    private static readonly string Entry = Path.Combine(Root, "stage.frag");
    private static readonly string Header = Path.Combine(Root, "header.glsl");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AGeneratedLineCannotBeMistakenForAnIncludedHeader(bool physical)
    {
        var program = ShaderProgramSources.Parse(new JArray(
            new JObject { ["text"] = "#version 460\n#include \"header.glsl\"\nfloat x = missing;" }, Entry),
            Root, Entry).Compose(_ => "void main() {}");
        var locations = new ShaderProgramLocations(program, physical,
            new Dictionary<string, string?> { [Header] = "#line 3 9\nfloat valid;" });

        Assert.Empty(locations.Resolve(2, 2));
    }

    [Fact]
    public void DuplicateLogicalLinesKeepBothFileLocations()
    {
        var program = ShaderProgramSources.Parse(new JArray(Header, Entry), Root, Entry)
            .Compose(file => file == Header ? "#version 460\n#line 80 1\nint x = __LINE__;" : "#line 80 2\nint y = missing;");
        var locations = new ShaderProgramLocations(program, false);

        Assert.Collection(locations.Resolve(79, 79),
            first => Assert.Equal((Header, 2), first),
            second => Assert.Equal((Entry, 1), second));
    }

    [Theory]
    [InlineData("#line 2", 1)]
    [InlineData("#line 2 9", 2)]
    public void AHeaderCanShareRootDiagnosticsOnlyAfterChangingTheSourceId(string directive, int count)
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry), Root, Entry)
            .Compose(_ => "#version 460\n#include \"header.glsl\"\nvoid main() {}");
        var locations = new ShaderProgramLocations(program, true,
            new Dictionary<string, string?> { [Header] = directive + "\nfloat value;" });

        var matches = locations.Resolve(1, 1);
        Assert.Equal(count, matches.Count);
        Assert.Equal((Entry, 1), matches[0]);
        Assert.Equal((Header, 1), Assert.Single(locations.Resolve(1, 1, Header)));
    }

    [Fact]
    public void AHeaderCanOwnALineBeyondTheEndOfTheStage()
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry), Root, Entry)
            .Compose(_ => "#version 460\n#include \"header.glsl\"\nvoid main() {}");
        var locations = new ShaderProgramLocations(program, true,
            new Dictionary<string, string?> { [Header] = "#line 444 9\nfloat value = missing;" });

        Assert.Equal((Header, 1), Assert.Single(locations.Resolve(443, 443)));
    }
}
