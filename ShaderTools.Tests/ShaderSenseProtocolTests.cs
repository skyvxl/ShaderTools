using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public class ShaderSenseProtocolTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("dev", false)]
    [InlineData("1.6.2", false)]
    [InlineData("2.0.9", false)]
    [InlineData("2.1.0", true)]
    [InlineData("v2.10.0+custom", true)]
    [InlineData("3.0.0", false)]
    public void BranchInspectionRequiresAKnownServerProtocol(string? version, bool supported)
    {
        Assert.Equal(supported, Protocol(version).SupportsRequiredDefines);
    }

    [Theory]
    [InlineData("1.6.2", false)]
    [InlineData("2.0.0", true)]
    [InlineData("2.1.0", true)]
    [InlineData("2.1.0+custom", true)]
    [InlineData(null, false)]
    [InlineData("custom", false)]
    public void SelectedProtocolWritesVariantWithoutChangingTheEditorPayload(string? version, bool usesUri)
    {
        ShaderSenseProtocol protocol = Protocol(version);
        var message = JObject.Parse("""
            {
              "method": "textDocument/didChangeShaderVariant",
              "params": {
                "shaderVariant": { "url": "file:///root.glsl", "defines": { "url": "literal" } },
                "textDocument": { "uri": "file:///header.glsl" }
              }
            }
            """);

        JObject outgoing = protocol.ToServer(message);
        string field = usesUri ? "uri" : "url";
        Assert.Equal("file:///root.glsl", (string?)outgoing.SelectToken("params.shaderVariant." + field));
        Assert.Null(outgoing.SelectToken("params.shaderVariant." + (usesUri ? "url" : "uri")));
        Assert.Equal("literal", (string?)outgoing.SelectToken("params.shaderVariant.defines.url"));
        Assert.Equal("file:///header.glsl", (string?)outgoing.SelectToken("params.textDocument.uri"));
        Assert.Equal("file:///root.glsl", (string?)message.SelectToken("params.shaderVariant.url"));
    }

    [Fact]
    public void TranslatesOnlyTheVariantCallbackResponse()
    {
        ShaderSenseProtocol protocol = Protocol("2.1.0");
        var response = JObject.Parse("""{"id":1,"result":{"shaderVariant":{"url":"file:///root.glsl"}}}""");

        var outgoing = protocol.ToServer(response, "textDocument/shaderVariant");
        Assert.Equal("file:///root.glsl", (string?)outgoing.SelectToken("result.shaderVariant.uri"));
        Assert.Null(outgoing.SelectToken("result.shaderVariant.url"));
        Assert.Equal("file:///root.glsl", (string?)response.SelectToken("result.shaderVariant.url"));
        Assert.Same(response, protocol.ToServer(response, "workspace/configuration"));

        var cleared = JObject.Parse("""{"method":"textDocument/didChangeShaderVariant","params":{"shaderVariant":null}}""");
        Assert.Same(cleared, protocol.ToServer(cleared));
    }

    [Fact]
    public void NormalizesOnlyDependencyNodesAndLeavesTheServerReplyIntact()
    {
        ShaderSenseProtocol protocol = Protocol("2.1.0");
        var response = JObject.Parse("""
            {
              "id": 1,
              "result": {
                "uri": "file:///root.glsl",
                "includes": [{
                  "uri": "file:///header.glsl",
                  "includes": [{"uri": "file:///leaf.glsl", "includes": []}],
                  "extension": {"uri": "keep", "path": "include/header.glsl"}
                }]
              }
            }
            """);

        JObject normalized = protocol.FromServer("textDocument/dependencyTree", response);
        Assert.Equal("file:///root.glsl", (string?)normalized.SelectToken("result.url"));
        Assert.Equal("file:///header.glsl", (string?)normalized.SelectToken("result.includes[0].url"));
        Assert.Equal("file:///leaf.glsl", (string?)normalized.SelectToken("result.includes[0].includes[0].url"));
        Assert.Equal("keep", (string?)normalized.SelectToken("result.includes[0].extension.uri"));
        Assert.Equal("include/header.glsl", (string?)normalized.SelectToken("result.includes[0].extension.path"));
        Assert.Null(normalized.SelectToken("result.includes[0].uri"));
        Assert.Equal("file:///header.glsl", (string?)response.SelectToken("result.includes[0].uri"));
        Assert.Same(response, protocol.FromServer("textDocument/hover", response));
        Assert.Same(response, Protocol("1.6.2").FromServer("textDocument/dependencyTree", response));
    }

    private static ShaderSenseProtocol Protocol(string? version)
    {
        var response = new JObject { ["result"] = new JObject() };
        if (version != null)
        {
            response["result"]!["serverInfo"] = new JObject { ["version"] = version };
        }
        return ShaderSenseProtocol.FromInitializeReply(response);
    }
}
