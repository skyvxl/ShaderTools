using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ProgramSelectionTests : IDisposable
{
    private readonly string workspace = Directory.CreateTempSubdirectory("ShaderTools.ProgramSelection.").FullName;

    [Fact]
    public void EntriesOwnTheirDocumentsAndTheMostRecentProgramOwnsSharedParts()
    {
        var catalog = Load("""
            [{"name":"A","file":"a.frag","entryPoint":"main","sources":["shared.glsl","a.frag"]},
             {"name":"B","file":"b.frag","entryPoint":"main","sources":["shared.glsl","a.frag","b.frag"]}]
            """);
        var first = new VariantSelection(catalog[0]);
        var both = first.Activate(catalog[1]);
        string shared = Path.Combine(workspace, "SHARED.glsl");
        Assert.Same(catalog[0], both.ForSource(catalog[0].FilePath));
        Assert.Same(catalog[1], both.ForSource(shared));
        Assert.Null(both.ForSource(Path.Combine(workspace, "other.glsl")));

        var promoted = both.Activate(catalog[0]);
        Assert.Equal([catalog[1], catalog[0]], promoted.Programs);
        Assert.Same(catalog[0], promoted.ForSource(shared));
        Assert.Same(catalog[0], promoted.Active);
        Assert.Same(catalog[1], promoted.Deactivate(catalog[0]).ForSource(shared));
        Assert.Same(catalog[1], both.ForSource(shared));
        Assert.Same(catalog[0], Assert.Single(first.Programs));
    }

    [Fact]
    public void ChangingOneEntryReplacesItsVariantWithoutRemovingOtherPrograms()
    {
        var catalog = Load("""
            [{"name":"A","file":"a.frag","entryPoint":"main","sources":["a.frag"]},
             {"name":"B","file":"b.frag","entryPoint":"main","sources":["b.frag"]},
             {"name":"A2","file":"A.FRAG","entryPoint":"main","sources":["a.frag"]}]
            """);
        var selection = new VariantSelection(catalog[0]).Activate(catalog[1]).Activate(catalog[2]);
        Assert.Equal([catalog[1], catalog[2]], selection.Programs);
        Assert.False(selection.IsProgramActive(catalog[0]));
        Assert.Same(selection, selection.Deactivate(catalog[0]));
        Assert.Same(catalog[2], selection.Deactivate(catalog[1]).Active);
        Assert.Null(selection.Deactivate(catalog[1]).Deactivate(catalog[2]).Active);
    }

    [Fact]
    public void RefreshOnlyUpdatesMatchingProgramsInTheReloadedCatalog()
    {
        var original = Load("""
            [{"name":"A","file":"a.frag","entryPoint":"main","sources":["a.frag"]},
             {"name":"B","file":"b.frag","entryPoint":"main","sources":["b.frag"]},
             {"name":"C","file":"c.frag","entryPoint":"main","sources":["c.frag"]}]
            """);
        var other = Assert.Single(Load("""
            [{"name":"D","file":"d.frag","entryPoint":"main","sources":["d.frag","shared.glsl"]}]
            """, "other.json"));
        var selection = new VariantSelection(original[0]).Activate(original[1]).Activate(other).Activate(original[2]);
        var updated = Load("""
            [{"name":"A","file":"a.frag","entryPoint":"main","sources":["shared.glsl","a.frag"]},
             {"name":"C","file":"c.frag","entryPoint":"main"},
             {"name":"D","file":"d.frag","entryPoint":"main","sources":["d.frag"]}]
            """);
        Assert.True(selection.IsProgramActive(updated[0]));
        Assert.False(selection.IsProgramActive(updated[2]));
        var refreshed = selection.RefreshPrograms(updated[0].CatalogPath!, updated);
        Assert.Equal([updated[0], other], refreshed.Programs);
        Assert.Same(other, refreshed.Active);
        Assert.Same(other, refreshed.ForSource(Path.Combine(workspace, "shared.glsl")));
        var message = refreshed.ToProtocol(updated[0].CatalogPath);
        Assert.True((bool)message.SelectToken("otherPrograms[0].refresh")!);
        Assert.Null(message["refresh"]);
        Assert.Same(updated[0], refreshed.RefreshPrograms(other.CatalogPath!, []).Active);
    }

    [Fact]
    public void SelectionKeepsTheSingleVariantProtocolAndSerializesOtherProgramsInOrder()
    {
        var catalog = Load("""
            [{"name":"A","file":"a.frag","entryPoint":"main","sources":["a.frag"],"defines":{"A":"1"}},
             {"name":"B","file":"b.frag","entryPoint":"main","sources":["b.frag"]},
             {"name":"C","file":"c.frag","entryPoint":"main","sources":["c.frag"]},
             {"name":"D","file":"d.frag","entryPoint":"main"}]
            """);
        var first = new VariantSelection(catalog[0]);
        Assert.Null(first.ToProtocol()["otherPrograms"]);
        var selection = first.Activate(catalog[1]).Activate(catalog[2]);
        var message = selection.ToProtocol();
        Assert.True(JToken.DeepEquals(catalog[2].ToProtocol(), message["shaderVariant"]));
        Assert.True(JToken.DeepEquals(catalog[2].Sources!.ToJson(), message["sources"]));
        var others = Assert.IsType<JArray>(message["otherPrograms"]);
        Assert.Equal(2, others.Count);
        Assert.True(JToken.DeepEquals(first.ToProtocol(), others[0]));
        Assert.True(JToken.DeepEquals(new VariantSelection(catalog[1]).ToProtocol(), others[1]));

        var standalone = selection.Activate(catalog[3]);
        Assert.Empty(standalone.Programs);
        Assert.Null(standalone.ForSource(catalog[3].FilePath));
        Assert.True(JToken.DeepEquals(new JObject { ["shaderVariant"] = catalog[3].ToProtocol() }, standalone.ToProtocol()));
        var automatic = selection.Activate(null);
        Assert.Empty(automatic.Programs);
        Assert.True(JToken.DeepEquals(new JObject { ["shaderVariant"] = null }, automatic.ToProtocol()));
    }

    [Fact]
    public void HittingTheLimitKeepsAllProgramsAndStillAllowsReselection()
    {
        var entries = new JArray(Enumerable.Range(0, VariantSelection.MaxPrograms + 1).Select(i => new JObject
        {
            ["name"] = "Default", ["file"] = i + ".frag", ["entryPoint"] = "main", ["sources"] = new JArray(i + ".frag")
        }));
        var catalog = Load(entries.ToString());
        var selection = new VariantSelection(null);
        foreach (var program in catalog.Take(VariantSelection.MaxPrograms)) { selection = selection.Activate(program); }
        Assert.Throws<InvalidOperationException>(() => selection.Activate(catalog[^1]));
        Assert.Equal(VariantSelection.MaxPrograms, selection.Programs.Count);
        Assert.Same(catalog[0], selection.Activate(catalog[0]).Active);
        Assert.Same(catalog[^1], selection.Deactivate(catalog[0]).Activate(catalog[^1]).Active);
    }

    private IReadOnlyList<ShaderVariant> Load(string json, string file = VariantCatalog.FileName)
    {
        string catalog = Path.Combine(workspace, file);
        File.WriteAllText(catalog, json);
        return VariantCatalog.Load(catalog, workspace);
    }

    public void Dispose() => Directory.Delete(workspace, recursive: true);
}
