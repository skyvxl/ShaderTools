using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ProgramCatalogTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("ShaderTools.ProgramCatalog.").FullName;

    [Fact]
    public void ResolvesOrderedSourcesFromTheCatalogAndKeepsStockProtocolCompatible()
    {
        var variant = Assert.Single(Load("""
            [{"name":"Engine","file":"shaders/main.FRAG","entryPoint":"main","includes":["include"],"defines":{"BAND_COUNT":"8u"},
              "sources":[{"text":"#version 460 core\n"},"shared.glsl",{"file":"../shaders/main.FRAG","fromLine":2},"tail.glsl"]}]
            """));

        string entryFile = Path.Combine(workspace, "shaders", "main.FRAG");
        string shared = Path.Combine(workspace, "engine", "shared.glsl");
        string tail = Path.Combine(workspace, "engine", "tail.glsl");
        Assert.Equal(entryFile, variant.FilePath);
        Assert.Equal(Path.Combine(workspace, "engine", VariantCatalog.FileName), variant.CatalogPath);
        Assert.Equal("fragment", variant.Stage);
        Assert.Equal(Path.Combine(workspace, "include"), Assert.Single(variant.Includes));
        Assert.Equal("8u", variant.Defines["BAND_COUNT"]);
        var sources = Assert.IsType<ShaderProgramSources>(variant.Sources);
        Assert.True(variant.CanCheckProgram);
        Assert.Equal(4, sources.Count);
        Assert.Equal(new[] { shared, entryFile, tail }, sources.Files);

        JObject stock = variant.ToProtocol();
        Assert.Null(stock["sources"]);
        JObject check = variant.ToProgramCheck();
        Assert.True(JToken.DeepEquals(stock, check["variant"]));
        var checkSources = Assert.IsType<JArray>(check["sources"]);
        Assert.Equal("#version 460 core\n", (string?)checkSources[0]["text"]);
        Assert.Equal(shared, (string?)checkSources[1]);
        Assert.Equal(entryFile, (string?)checkSources[2]["file"]);
        Assert.Equal(2, (int?)checkSources[2]["fromLine"]);
        Assert.Equal(tail, (string?)checkSources[3]);
    }

    [Fact]
    public void RecipesAreNotExportableAndPlainVariantsUseASingleFileForChecks()
    {
        var variants = Load("""
            [{"name":"Engine","file":"main.frag","entryPoint":"main","sources":["../main.frag"]},
             {"name":"Standalone","file":"main.frag","entryPoint":"custom"}]
            """);

        var recipe = variants[0];
        Assert.False(recipe.CanExport);
        var error = Assert.Throws<InvalidOperationException>(() => recipe.ToCatalogEntry("copy", Path.Combine(workspace, "export.json")));
        Assert.Contains("recipes cannot be exported", error.Message);

        var standalone = variants[1];
        Assert.True(standalone.CanExport);
        Assert.Null(standalone.Stage);
        Assert.Null(standalone.Sources);
        Assert.Equal("main.frag", (string?)standalone.ToCatalogEntry("Standalone", Path.Combine(workspace, VariantCatalog.FileName))["file"]);
        JObject check = standalone.ToProgramCheck();
        Assert.True(JToken.DeepEquals(standalone.ToProtocol(), check["variant"]));
        Assert.Equal(standalone.FilePath, Assert.Single(((JArray)check["sources"]!).Values<string>()));
    }

    [Theory]
    [InlineData("main.vert.glsl", "auto", "vertex")]
    [InlineData("main.tesc", "auto", "tesselationControl")]
    [InlineData("main.glsl", "tessellation_evaluation", "tesselationEvaluation")]
    [InlineData("main.mesh", "auto", "mesh")]
    public void RecipesInferAStandardStageOrUseTheExplicitStage(string file, string stage, string expected)
    {
        var variant = Assert.Single(Load($$"""
            [{"name":"Engine","file":"{{file}}","entryPoint":"main","stage":"{{stage}}","sources":["../{{file}}"]}]
            """));
        Assert.Equal(expected, variant.Stage);
    }

    [Theory]
    [InlineData("main.frag", "main", "null", ".sources", "array")]
    [InlineData("main.frag", "main", "[]", ".sources", "between")]
    [InlineData("main.frag", "main", "[\"shared.glsl\"]", ".sources", "include the entry file")]
    [InlineData("main.frag", "main", "[{\"file\":\"../main.frag\",\"fromLine\":0}]", ".sources", "positive integers")]
    [InlineData("main.frag", "Main", "[\"../main.frag\"]", ".sources", "entry point 'main'")]
    [InlineData("main.hlsl", "main", "[\"../main.hlsl\"]", ".sources", "GLSL")]
    [InlineData("main.wgsl", "main", "[\"../main.wgsl\"]", ".sources", "GLSL")]
    [InlineData("main.glsl", "main", "[\"../main.glsl\"]", ".stage", "explicit stage")]
    public void InvalidRecipesRejectTheWholeCatalogWithAnIndexedError(string file, string entryPoint, string sources,
        string property, string detail)
    {
        var error = Assert.Throws<InvalidDataException>(() => Load($$"""
            [{"name":"Standalone","file":"other.frag","entryPoint":"main"},
             {"name":"Engine","file":"{{file}}","entryPoint":"{{entryPoint}}","sources":{{sources}}}]
            """));

        Assert.Contains(VariantCatalog.FileName, error.Message);
        Assert.Contains("[1]" + property, error.Message);
        Assert.Contains(detail, error.Message);
    }

    [Fact]
    public void ValidatorDatabasesRejectRecipeSources()
    {
        var error = Assert.Throws<InvalidDataException>(() => Load("""
            [{"uri":"main.frag","variants":[{"name":"main","sources":["../main.frag"]}]}]
            """));

        Assert.Contains("[0].variants[0].sources", error.Message);
    }

    [Fact]
    public void RecipeAndStandaloneNamesCannotCollideOnTheSameFile()
    {
        var error = Assert.Throws<InvalidDataException>(() => Load("""
            [{"name":"Same","file":"main.frag","entryPoint":"main"},
             {"name":"Same","file":"main.frag","entryPoint":"main","sources":["../main.frag"]}]
            """));

        Assert.Contains("duplicate variant name 'Same'", error.Message);
    }

    [Fact]
    public void BranchPlansSkipRecipesAndCannotChangeAnExplicitRecipeContext()
    {
        var variants = Load("""
            [{"name":"Engine","file":"main.frag","entryPoint":"main","sources":["../main.frag"],"defines":{"FOG":"1"}},
             {"name":"Standalone","file":"main.frag","entryPoint":"main","defines":{"FOG":"1"}}]
            """);
        var requirements = JArray.Parse("""[{"name":"FOG","value":"1"}]""");
        var context = new JObject();
        string file = variants[0].FilePath;

        Assert.Same(variants[1], BranchPlan.Create(file, 0, requirements, context, null, variants).Candidate);
        BranchPlan temporary = BranchPlan.Create(file, 0, requirements, context, null, [variants[0]]);
        Assert.True(temporary.IsTemporary);
        Assert.Null(Assert.IsType<ShaderVariant>(temporary.Candidate).Sources);
        BranchPlan blocked = BranchPlan.Create(file, 0, requirements, context, variants[0], variants);
        Assert.Null(blocked.Candidate);
        Assert.Contains("Shader Explorer", blocked.BlockReason);
    }

    private IReadOnlyList<ShaderVariant> Load(string json)
    {
        string directory = Directory.CreateDirectory(Path.Combine(workspace, "engine")).FullName;
        string catalog = Path.Combine(directory, VariantCatalog.FileName);
        File.WriteAllText(catalog, json);
        return VariantCatalog.Load(catalog, workspace);
    }

    public void Dispose() => Directory.Delete(workspace, recursive: true);
}
