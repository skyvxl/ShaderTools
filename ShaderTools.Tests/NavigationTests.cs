using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public sealed class NavigationTests
{
    [Theory]
    [InlineData(true, "[]")]
    [InlineData(false, "null")]
    public void InactiveIncludeOpensSiblingFromCurrentBuffer(bool onDisk, string emptyResult)
    {
        string name = $"Цвет 🌊 {Guid.NewGuid():N}.glsl";
        string target = Path.Combine(Path.GetTempPath(), name);
        var documents = new PositionEncodingConverter();
        string line = $"/* 💡 */ #include \"{name}\" // comment";
        string source = Path.Combine(Path.GetTempPath(), "rover.frag");
        string uri = Open(documents, source, "#ifdef NORMAL_MAP\r\n" + line + "\r\n#endif");
        var request = DefinitionRequest(uri, 1, line.IndexOf("glsl", StringComparison.Ordinal));
        documents.ProcessClientMessage(request);
        JObject reply = new() { ["result"] = JToken.Parse(emptyResult) };

        if (onDisk) { File.WriteAllText(target, ""); }
        else { Open(documents, target, "// unsaved"); }
        try { LocalShaderFeatures.TryIncludeDefinition(request, reply, documents, documents.DocumentGeneration); }
        finally { if (onDisk) { File.Delete(target); } }
        var link = Assert.Single(DefinitionLocation.Read(reply["result"]));
        Assert.Equal(target, link.FilePath);
        Assert.Equal((0, 0), (link.Line, link.Character));
    }

    [Theory]
    [InlineData("/*\n#include \"normal.glsl\"\n*/", 1, 13)]
    [InlineData("// #include \"normal.glsl\"", 0, 14)]
    [InlineData("#include \"normal.glsl\" // normal.glsl", 0, 26)]
    [InlineData("#include \"normal.glsl\"", 0, 5)]
    [InlineData("#include <normal.glsl>", 0, 12)]
    [InlineData("#include \"..\\normal.glsl\"", 0, 15)]
    [InlineData("#include \"sub/../normal.glsl\"", 0, 19)]
    [InlineData("#include \"C:normal.glsl\"", 0, 14)]
    [InlineData("#include \"missing.glsl\"", 0, 14)]
    public void UnrelatedTextAndNonSiblingIncludesHaveNoFallback(string text, int line, int column)
    {
        var documents = new PositionEncodingConverter();
        Open(documents, @"C:\shaders\normal.glsl", "");
        Open(documents, @"C:\normal.glsl", "");
        string uri = Open(documents, @"C:\shaders\rover.frag", text);
        var request = DefinitionRequest(uri, line, column);
        documents.ProcessClientMessage(request);
        JObject reply = new() { ["result"] = new JArray() };
        LocalShaderFeatures.TryIncludeDefinition(request, reply, documents, documents.DocumentGeneration);
        Assert.Empty(reply["result"]!);
    }

    [Fact]
    public void DefinitionFallbackPreservesCompilerTargetsErrorsAndStaleResults()
    {
        var documents = new PositionEncodingConverter();
        Open(documents, @"C:\shaders\normal.glsl", "");
        string uri = Open(documents, @"C:\shaders\rover.frag", "#include \"normal.glsl\"");
        var request = DefinitionRequest(uri, 0, 12);
        documents.ProcessClientMessage(request);
        long generation = documents.DocumentGeneration;
        var active = JObject.Parse("""{"result":[{"uri":"file:///D:/variant/normal.glsl","range":{"start":{"line":2,"character":0}}}]}""");
        var error = JObject.Parse("""{"result":null,"error":{"code":-32800}}""");
        foreach (var reply in new[] { active, error })
        {
            var original = reply.DeepClone();
            LocalShaderFeatures.TryIncludeDefinition(request, reply, documents, generation);
            Assert.True(JToken.DeepEquals(original, reply));
        }

        documents.ProcessClientMessage(new JObject { ["method"] = "workspace/didChangeConfiguration" });
        JObject stale = new() { ["result"] = new JArray() };
        LocalShaderFeatures.TryIncludeDefinition(request, stale, documents, generation);
        Assert.Empty(stale["result"]!);
    }

    private static string Open(PositionEncodingConverter documents, string file, string text)
    {
        string uri = new Uri(file).AbsoluteUri;
        documents.ProcessClientMessage(new JObject
        {
            ["method"] = "textDocument/didOpen",
            ["params"] = new JObject { ["textDocument"] = new JObject { ["uri"] = uri, ["version"] = 1, ["text"] = text } }
        });
        return uri;
    }

    private static JObject DefinitionRequest(string uri, int line, int character) => new()
    {
        ["method"] = "textDocument/definition",
        ["params"] = new JObject
        {
            ["textDocument"] = new JObject { ["uri"] = uri },
            ["position"] = new JObject { ["line"] = line, ["character"] = character }
        }
    };

    [Fact]
    public void VisualStudioEncodedDriveOpensTheNativeWindowsPath()
    {
        var link = JObject.Parse("""{"targetUri":"file:///H%3A/Shader%20Tools/%D0%AE.glsl","targetSelectionRange":{"start":{"line":3,"character":9}}}""");
        Assert.Equal(@"H:\Shader Tools\Ю.glsl", DefinitionLocation.Read(link).Single().FilePath);
    }

    [Fact]
    public void IncludeLinkAllowsZeroLengthTargetAndDecodesUnicodePath()
    {
        var link = JObject.Parse("""{"targetUri":"file:///C:/shaders%20%C3%BC/colors.glsl","targetRange":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}},"targetSelectionRange":{"start":{"line":0,"character":0},"end":{"line":0,"character":0}}}""");
        var target = DefinitionLocation.Read(new JArray(link)).Single();
        Assert.Equal(@"C:\shaders ü\colors.glsl", target.FilePath);
        Assert.Equal(0, target.Line);
        Assert.Equal(0, target.Character);
    }

    [Fact]
    public void LocationAndLocationArrayUseTheRangeStart()
    {
        var location = JObject.Parse("""{"uri":"file:///C:/shader.frag","range":{"start":{"line":3,"character":9},"end":{"line":3,"character":12}}}""");
        Assert.Equal(3, DefinitionLocation.Read(location).Single().Line);
        Assert.Equal(9, DefinitionLocation.Read(new JArray(location)).Single().Character);
    }

    [Fact]
    public void LocationLinkUsesSelectionInsteadOfTheDeclarationRange()
    {
        var link = JObject.Parse("""{"targetUri":"file:///C:/shader.frag","targetRange":{"start":{"line":1,"character":0},"end":{"line":10,"character":0}},"targetSelectionRange":{"start":{"line":2,"character":5},"end":{"line":2,"character":8}}}""");
        var target = DefinitionLocation.Read(new JArray(link)).Single();
        Assert.Equal(2, target.Line);
        Assert.Equal(5, target.Character);
    }

    [Fact]
    public void DefinitionTargetsAreUniqueByDecodedPathLineAndColumnInServerOrder()
    {
        var result = JArray.Parse("""
            [
              {"targetUri":"file:///H%3A/Shader%20Tools/shared.glsl","targetSelectionRange":{"start":{"line":8,"character":3}},"originSelectionRange":{"start":{"line":2,"character":1},"end":{"line":2,"character":6}}},
              {"uri":"file:///h:/shader%20tools/SHARED.glsl","range":{"start":{"line":8,"character":3}}},
              {"uri":"file:///H:/Shader%20Tools/shared.glsl","range":{"start":{"line":8,"character":5}}},
              {"uri":"file:///H:/Shader%20Tools/shared.glsl","range":{"start":{"line":1,"character":3}}},
              {"uri":"file:///H:/Other/shared.glsl","range":{"start":{"line":8,"character":3}}}
            ]
            """);

        DefinitionLocation[] targets = DefinitionLocation.Read(result).ToArray();

        Assert.Equal(new[]
        {
            (@"H:\Shader Tools\shared.glsl", 8, 3),
            (@"H:\Shader Tools\shared.glsl", 8, 5),
            (@"H:\Shader Tools\shared.glsl", 1, 3),
            (@"H:\Other\shared.glsl", 8, 3)
        }, targets.Select(target => (target.FilePath, target.Line, target.Character)));
        Assert.True(JToken.DeepEquals(result[0]["originSelectionRange"], targets[0].OriginRange));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("[null,42,{}]")]
    [InlineData("""{"uri":"https://example.com/shader","range":{"start":{"line":0,"character":0}}}""")]
    [InlineData("""{"uri":"shader.frag","range":{"start":{"line":0,"character":0}}}""")]
    [InlineData("""{"uri":"file:///C:/shader.frag","range":{"start":{"line":-1,"character":0}}}""")]
    [InlineData("""{"uri":"file:///C:/shader.frag","range":{"start":{"line":0,"character":2147483648}}}""")]
    [InlineData("""{"uri":"file:///C:/shader.frag","range":{"start":{"line":"0","character":0}}}""")]
    public void IgnoresMissingMalformedAndNonFileTargets(string json)
        => Assert.Empty(DefinitionLocation.Read(JToken.Parse(json)));
}
