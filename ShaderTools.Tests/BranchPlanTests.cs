using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using Xunit;

namespace ShaderTools.Tests;

public sealed class BranchPlanTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ShaderTools.Branch.").FullName;
    private string FilePath => Path.Combine(root, "туман #1.frag");
    private static JArray Requirements => JArray.Parse("""[{"name":"FOG","value":"1"},{"name":"QUALITY","value":"2"}]""");

    private IReadOnlyList<ShaderVariant> Load(string entries)
    {
        string catalog = Path.Combine(root, VariantCatalog.FileName);
        File.WriteAllText(catalog, entries);
        return VariantCatalog.Load(catalog, root);
    }

    [Fact]
    public void StandaloneHlslHeaderRequiresAPinnedShader()
    {
        var plan = BranchPlan.Create(Path.Combine(root, "shared.hlsli"), 2, Requirements, new JObject(), null, []);
        Assert.Null(plan.Candidate);
        Assert.Contains("includes this header", plan.BlockReason);
    }

    [Fact]
    public void HeaderInAPinnedShaderUsesTheRootWithoutMutatingItsVariant()
    {
        var active = Assert.Single(Load("""
            [{"name":"Low","file":"туман #1.frag","entryPoint":"lit","stage":"fragment",
              "includes":["shared"],"defines":{"QUALITY":"0","MATERIAL":"metal"}}]
            """));
        var context = new JObject
        {
            ["rootUri"] = new Uri(FilePath).AbsoluteUri,
            ["defines"] = new JObject { ["QUALITY"] = "0", ["MATERIAL"] = "metal", ["PROJECT"] = "true" },
            ["projectDefines"] = new JObject { ["PROJECT"] = "true" }
        };
        var plan = BranchPlan.Create(Path.Combine(root, "shared", "fog.glsl"), 3, Requirements, context, active, [active]);
        var candidate = Assert.IsType<ShaderVariant>(plan.Candidate);
        Assert.True(plan.IsTemporary);
        Assert.Null(plan.BlockReason);
        Assert.Equal(FilePath, candidate.FilePath);
        Assert.Equal(active.EntryPoint, candidate.EntryPoint);
        Assert.Equal(active.Stage, candidate.Stage);
        Assert.Equal(active.Includes, candidate.Includes);
        Assert.Equal("metal", candidate.Defines["MATERIAL"]);
        Assert.Equal("2", candidate.Defines["QUALITY"]);
        Assert.Equal("1", candidate.Defines["FOG"]);
        Assert.False(candidate.Defines.ContainsKey("PROJECT"));
        Assert.Equal("0", active.Defines["QUALITY"]);
        Assert.False(active.Defines.ContainsKey("FOG"));
        Assert.Null(plan.Changes[0].Current);
        Assert.Equal("0", plan.Changes[1].Current);
        Assert.Equal("2", plan.Changes[1].Required);
    }

    [Fact]
    public void SavedVariantMustKeepTheEntryPointStageIncludesAndOtherMacros()
    {
        var entries = Load("""
            [
              {"name":"Start","file":"a.frag","entryPoint":"lit","stage":"fragment","defines":{"BASE":"1"}},
              {"name":"Other entry","file":"a.frag","entryPoint":"other","stage":"fragment","defines":{"BASE":"1","FOG":"1","QUALITY":"2"}},
              {"name":"Other stage","file":"a.frag","entryPoint":"lit","stage":"vertex","defines":{"BASE":"1","FOG":"1","QUALITY":"2"}},
              {"name":"Other paths","file":"a.frag","entryPoint":"lit","stage":"fragment","includes":["shared"],"defines":{"BASE":"1","FOG":"1","QUALITY":"2"}},
              {"name":"Missing base","file":"a.frag","entryPoint":"lit","stage":"fragment","defines":{"FOG":"1","QUALITY":"2"}},
              {"name":"Match","file":"a.frag","entryPoint":"lit","stage":"fragment","defines":{"QUALITY":"2","BASE":"1","FOG":"1"}}
            ]
            """);
        var plan = BranchPlan.Create(entries[0].FilePath, 4, Requirements, new JObject(), entries[0], entries);
        Assert.Same(entries[5], plan.Candidate);
        Assert.False(plan.IsTemporary);
    }

    [Fact]
    public void AutomaticContextCanReuseTheProjectsMatchingFragmentVariant()
    {
        var entries = Load("""
            [{"name":"Fog","file":"туман #1.frag","entryPoint":"main","stage":"fragment","includes":["shared"],"defines":{"FOG":"1","QUALITY":"2"}}]
            """);
        var context = new JObject { ["includes"] = new JArray(root, Path.Combine(root, "shared")) };
        Assert.Same(entries[0], BranchPlan.Create(FilePath, 1, Requirements, context, null, entries).Candidate);
        context["stageDefine"] = JObject.Parse("""{"fragment":{"QUALITY":"0"}}""");
        Assert.True(BranchPlan.Create(FilePath, 1, Requirements, context, null, entries).IsTemporary);
    }

    [Fact]
    public void VariantFromAnotherRootCannotLeakIntoTheAutomaticContext()
    {
        var other = Assert.Single(Load("""
            [{"name":"Other","file":"other.hlsl","entryPoint":"entry","defines":{"PRIVATE":"1"}}]
            """));
        var plan = BranchPlan.Create(FilePath, 0, Requirements, new JObject(), other, [other]);
        var candidate = Assert.IsType<ShaderVariant>(plan.Candidate);
        Assert.Equal(FilePath, candidate.FilePath);
        Assert.Equal("main", candidate.EntryPoint);
        Assert.Null(candidate.Stage);
        Assert.False(candidate.Defines.ContainsKey("PRIVATE"));
        Assert.Equal("Glsl", (string?)candidate.ToProtocol()["shadingLanguage"]);
    }

    [Fact]
    public void StageAndProjectOverridesPreventEvenASeeminglyMatchingVariant()
    {
        var context = JObject.Parse("""
            {"stage":"fragment","defines":{"FOG":"0","QUALITY":"3"},"projectDefines":{"FOG":"0","QUALITY":"2"},"stageDefines":{"QUALITY":"3"}}
            """);
        var plan = BranchPlan.Create(FilePath, 1, Requirements, context, null, []);
        Assert.Null(plan.Candidate);
        Assert.False(plan.IsTemporary);
        Assert.NotNull(plan.BlockReason);
        Assert.Contains("project", plan.Changes[0].ConflictSource!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stage", plan.Changes[1].ConflictSource!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("3", plan.Changes[1].Current);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""[{"name":"FOG","value":"1"},null]""")]
    [InlineData("""[{"name":"FOG","value":"1"},{"name":"FOG","value":"0"}]""")]
    [InlineData("""[{"name":"-DNAME","value":"1"}]""")]
    [InlineData("""[{"name":"EXPR","value":"1\n#undef FOG"}]""")]
    [InlineData("""[{"name":"EXPR","value":"${env:SECRET}"}]""")]
    [InlineData("""[{"name":"FOG","value":1}]""")]
    [InlineData("""[{"name":"FOG"}]""")]
    public void UnsolvedOrInvalidRequirementsCannotChangeTheVariant(string response)
    {
        var plan = BranchPlan.Create(FilePath, 1, JToken.Parse(response), new JObject(), null, []);
        Assert.Null(plan.Candidate);
        Assert.NotNull(plan.BlockReason);
        Assert.Empty(plan.Changes);
    }

    [Fact]
    public void AlreadyConfiguredValuesDoNotCreateOrPinAVariant()
    {
        var context = JObject.Parse("""{"defines":{"QUALITY":"2","FOG":"1"}}""");
        var plan = BranchPlan.Create(FilePath, 1, Requirements, context, null, []);
        Assert.Null(plan.Candidate);
        Assert.NotNull(plan.BlockReason);
        Assert.All(plan.Changes, item => Assert.Null(item.ConflictSource));
    }

    [Fact]
    public void MatchingProjectDefinesRemainOutsideTheTemporaryVariant()
    {
        var context = JObject.Parse("""{"projectDefines":{"FOG":"1"}}""");
        var plan = BranchPlan.Create(Path.Combine(root, "main.ps.hlsl"), 1, Requirements, context, null, []);
        var candidate = Assert.IsType<ShaderVariant>(plan.Candidate);
        Assert.Equal("Hlsl", candidate.ToProtocol()["shadingLanguage"]?.Value<string>());
        Assert.Equal(new KeyValuePair<string, string>("QUALITY", "2"), Assert.Single(candidate.Defines));
        Assert.Equal("1", plan.Changes[0].Current);
        Assert.Null(plan.Changes[0].ConflictSource);
    }

    [Theory]
    [InlineData("""[{"name":"Fog","file":"a.frag","entryPoint":"main","defines":{"TOKEN":"prefix-${env:KEY}"}}]""")]
    [InlineData("""[{"name":"Fog","file":"a.frag","entryPoint":"main","includes":["shared/${env:KEY}"]}]""")]
    [InlineData("""[{"name":"Fog","file":"${env:KEY}/a.frag","entryPoint":"main"}]""")]
    [InlineData("""[{"uri":"${env:KEY}/a.frag","variants":[{"name":"main"}]}]""")]
    public void ExpandedEnvironmentValuesStayOutOfExportsAcrossBranchChanges(string json)
    {
        string key = "SHADER_TOOLS_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(key, "private-value");
        try
        {
            var active = Assert.Single(Load(json.Replace("env:KEY", "env:" + key)));
            Assert.Contains("private-value", active.ToProtocol().ToString(), StringComparison.Ordinal);
            Assert.False(active.CanExport);
            var first = BranchPlan.Create(active.FilePath, 1, Requirements, new JObject(), active, []);
            var second = BranchPlan.Create(active.FilePath, 2, JArray.Parse("""[{"name":"NIGHT","value":"1"}]"""), new JObject(), first.Candidate, []);
            foreach (var plan in new[] { first, second })
            {
                var candidate = Assert.IsType<ShaderVariant>(plan.Candidate);
                Assert.False(candidate.CanExport);
                var error = Assert.Throws<InvalidOperationException>(() => candidate.ToCatalogEntry("Saved", Path.Combine(root, "test.json")));
                Assert.DoesNotContain("private-value", error.Message, StringComparison.Ordinal);
            }
        }
        finally { Environment.SetEnvironmentVariable(key, null); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingForAStandaloneCatalogOrProjectRoundTripsRelativePaths(bool customCatalog)
    {
        var active = Assert.Single(Load("""
            [{"name":"Low","file":"туман #1.frag","entryPoint":"lit","stage":"fragment",
              "includes":["shared 25%","туман #1"],"defines":{"QUALITY":"0","MATERIAL":"metal"}}]
            """));
        var plan = BranchPlan.Create(FilePath, 0, Requirements, new JObject(), active, []);
        var temporary = Assert.IsType<ShaderVariant>(plan.Candidate);
        Assert.True(temporary.CanExport);
        var directory = Directory.CreateDirectory(Path.Combine(root, "exports")).FullName;
        var catalog = Path.Combine(directory, customCatalog ? "custom.json" : VariantCatalog.FileName);
        var entry = temporary.ToCatalogEntry("Saved fog", catalog, customCatalog ? root : null);
        Assert.False(Path.IsPathRooted((string?)entry["file"]));
        Assert.All(entry["includes"]!.Values<string>(), path => Assert.False(Path.IsPathRooted(path)));
        Assert.False(File.Exists(catalog));
        File.WriteAllText(catalog, new JArray(entry).ToString());
        var loaded = Assert.Single(VariantCatalog.Load(catalog, customCatalog ? root : directory));
        Assert.Equal("Saved fog", loaded.Name);
        Assert.True(JToken.DeepEquals(temporary.ToProtocol(), loaded.ToProtocol()));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
