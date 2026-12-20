using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using Xunit;

namespace ShaderTools.Tests;

public sealed class PreferredPartSelectionTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ShaderTools.Parts.");

    public void Dispose() => directory.Delete(recursive: true);

    [Fact]
    public void ChoosingPartsPreservesTheCatalogAndOtherFileChoices()
    {
        string root = directory.FullName;
        string catalog = Path.Combine(root, VariantCatalog.FileName);
        File.WriteAllText(catalog, """
            [{"name":"Lighting","file":"stage.frag","entryPoint":"main","defines":{"MODE":"2"},"includes":["lib"],
              "sources":[{"text":"#version 460"},"common.glsl","sample.glsl","COMMON.glsl","sample.glsl","stage.frag"]}]
            """);
        var variant = Assert.Single(VariantCatalog.Load(catalog, root));
        string common = Path.Combine(root, "common.glsl");
        string sample = Path.Combine(root, "sample.glsl");
        var chosen = variant.WithPreferredPart(common, 3).WithPreferredPart(sample, 2);
        var active = new VariantSelection(variant).Activate(chosen);
        Assert.Same(chosen, Assert.Single(active.Programs));
        Assert.Same(chosen, active.ForSource(common));
        Assert.True(variant.IsSameProgram(chosen));
        Assert.True(JToken.DeepEquals(variant.ToProtocol(), chosen.ToProtocol()));
        Assert.DoesNotContain(variant.Sources!.RepeatedParts, p => p.Preferred);
        Assert.Equal(new[] { 2, 3 }, chosen.Sources!.RepeatedParts.Where(p => p.Preferred).Select(p => p.Index).Order());

        var reset = chosen.WithPreferredPart(common, null);
        Assert.Equal(2, Assert.Single(reset.Sources!.RepeatedParts, p => p.Preferred).Index);
        Assert.True(JToken.DeepEquals(variant.ToProgramCheck(), reset.WithPreferredPart(sample, null).ToProgramCheck()));
    }
}
