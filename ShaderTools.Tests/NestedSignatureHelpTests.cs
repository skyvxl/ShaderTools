using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public class NestedSignatureHelpTests
{
    [Fact]
    public async Task DoesNotRequestHoverAfterClosingTheNestedCall()
    {
        string source = "void main(){ vec4(max(cos(1.0), 2.0),";
        var docs = Open(source);
        var req = Request(source.Length);
        int count = 0;
        var result = await NestedSignatureHelp.RequestAsync(req, docs, r => {
            count++;
            return Task.FromResult((string?)r["method"] == "textDocument/hover"
                ? JObject.Parse("{result:{contents:{value:'```glsl\\ngenType vec4(float x, float y)\\n```'}}}")
                : JObject.Parse("{id:1,result:null}"));
        });
        // Only one call remains open at the cursor, so stock is preserved.
        Assert.Equal(1, count);
        Assert.Equal(JTokenType.Null, result["result"]!.Type);
    }

    [Fact]
    public async Task NestedCallUsesHoverAndCountsCommas()
    {
        string source = "void main(){ vec4(max(cos(1.0), ";
        var result = await NestedSignatureHelp.RequestAsync(Request(source.Length), Open(source), r => Task.FromResult(
            (string?)r["method"] == "textDocument/hover"
                ? JObject.Parse("{result:{contents:{value:'```glsl\\ngenType max(genType x, genType y)\\n```'}}}")
                : JObject.Parse("{id:1,result:{signatures:[{label:'vec4(float x)'}]}}")));
        Assert.Equal(1, (int?)result.SelectToken("result.activeParameter"));
        Assert.Contains("max(", (string?)result.SelectToken("result.signatures[0].label"));
    }

    [Fact]
    public async Task IncompleteCallAfterUnicodeUsesUtf8ForHover()
    {
        const string prefix = "return vec4(/* 🎨 */ ";
        string source = prefix + "cos(";
        var result = await NestedSignatureHelp.RequestAsync(Request(source.Length - 1), Open(source), query =>
        {
            if ((string?)query["method"] != "textDocument/hover") { return Task.FromResult(JObject.Parse("{id:1,result:null}")); }
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(prefix), (int?)query.SelectToken("params.position.character"));
            return Task.FromResult(JObject.Parse("{result:{contents:{value:'```glsl\\ngenType cos(genType angle)\\n```'}}}"));
        });
        Assert.Equal("genType cos(genType angle)", (string?)result.SelectToken("result.signatures[0].label"));
    }

    [Fact]
    public async Task KeepsCorrectOverloadsEvenWhenHoverFails()
    {
        const string text = "vec4(max(";
        var result = await NestedSignatureHelp.RequestAsync(Request(text.Length), Open(text), query =>
            (string?)query["method"] == "textDocument/hover"
                ? Task.FromException<JObject>(new IOException("unavailable"))
                : Task.FromResult(JObject.Parse("{result:{signatures:[{label:'max(float,float)'},{label:'max(int,int)'}]}}")));
        Assert.Equal(2, result["result"]!["signatures"]!.Count());
    }

    [Fact]
    public async Task CommentAndMethodCallsDoNotTriggerHover()
    {
        foreach (string source in new[] { "void main(){ vec4(foo( /*", "void main(){ vec4(obj.foo(" })
        {
            int count = 0;
            await NestedSignatureHelp.RequestAsync(Request(source.Length), Open(source), r => { count++; return Task.FromResult(JObject.Parse("{id:1,result:null}")); });
            Assert.Equal(1, count);
        }
    }

    private static JObject Request(int column) => new JObject { ["id"] = 1, ["method"] = "textDocument/signatureHelp", ["params"] = new JObject { ["textDocument"] = new JObject { ["uri"] = "file:///test.frag" }, ["position"] = new JObject { ["line"] = 0, ["character"] = column } } };
    private static PositionEncodingConverter Open(string text)
    {
        var docs = new PositionEncodingConverter();
        docs.ProcessClientMessage(new JObject { ["method"] = "textDocument/didOpen", ["params"] = new JObject { ["textDocument"] = new JObject { ["uri"] = "file:///test.frag", ["version"] = 1, ["text"] = text } } });
        return docs;
    }
}
