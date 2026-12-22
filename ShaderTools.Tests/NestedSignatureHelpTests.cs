using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public class NestedSignatureHelpTests
{
    [Theory]
    [InlineData("buffer Swarm { vec4 points[]; }; void main(){ if (i >= uint(points.length(|)))", "uint(uint value)")]
    [InlineData("buffer Chains { uint head[]; }; void main(){ if(i<head.length(|))", null)]
    [InlineData("readonly buffer Snapshot { Instance entities[]; }; void main(){ if(n>=entities.length(|))", null)]
    [InlineData("vec3 v; int n = v.length(|", "float length(vec3 v)")]
    [InlineData("mat2 m; int n = /* 🎨 */ m . length( /*ok*/ |);", null)]
    [InlineData("#version 460 core\nfloat values[4]; int n = values.length(| /*ok*/ );", null)]
    public async Task EmptyLengthMethodHasNoActiveParameter(string source, string? serverLabel)
    {
        var request = AtCaret(source, out var docs);
        var result = await NestedSignatureHelp.RequestAsync(request, docs, query =>
        {
            Assert.Equal("textDocument/signatureHelp", (string?)query["method"]);
            return Task.FromResult(new JObject
            {
                ["id"] = 1, ["result"] = serverLabel == null ? null :
                    new JObject { ["signatures"] = new JArray(new JObject { ["label"] = serverLabel }) }
            });
        });
        Assert.Equal("int length()", (string?)result.SelectToken("result.signatures[0].label"));
        Assert.Empty(Assert.IsType<JArray>(result.SelectToken("result.signatures[0].parameters")));
        Assert.Null(result.SelectToken("result.activeParameter"));
    }

    [Theory]
    [InlineData("vec3 v; float n = length(|v);")]
    [InlineData("vec3 v; int n = v.length(1|);")]
    [InlineData("vec3 v; int n = v.length(|1);")]
    [InlineData("vec3 v; int n = v.length()|;")]
    [InlineData("float v; int n = v.length(|);")]
    [InlineData("vec3 v; void main(){ float v; int n = v.length(|); }")]
    [InlineData("float v; void main(){ { vec3 v; } int n = v.length(|); }")]
    [InlineData("vec3 v(); int n = v.length(|);")]
    [InlineData("vec3 v; int n = object.v.length(|);")]
    [InlineData("vec3 v; int n = v.size(|);")]
    [InlineData("vec3 v; int n = unknown.length(|);")]
    [InlineData("int n = .length(|);")]
    [InlineData("vec3 v; // v.length(|")]
    [InlineData("vec3 v; /* v.length(| */")]
    [InlineData("#define COUNT(v) v.length(|)")]
    [InlineData("vec3 v;\r\n#define COUNT(v) \\\r\n v.length(|)")]
    [InlineData("#define length(x) foo(x)\nvec3 v; v.length(|);")]
    [InlineData("vec3 v;\n#define v scalar\nv.length(|);")]
    public async Task DoesNotInferLengthForOtherCallsOrTrivia(string source)
    {
        var request = AtCaret(source, out var docs);
        var result = await NestedSignatureHelp.RequestAsync(request, docs,
            _ => Task.FromResult(JObject.Parse("{id:1,result:null}")));
        Assert.Equal(JTokenType.Null, result["result"]!.Type);
    }

    [Theory]
    [InlineData("{id:1,result:{signatures:[{label:'int length()',documentation:'stock'}]}}", false)]
    [InlineData("{id:1,error:{code:-32800}}", false)]
    [InlineData("{id:1,result:null}", true)]
    public async Task PreservesCorrectStaleAndFailedLengthResponses(string response, bool changed)
    {
        var request = AtCaret("vec3 v; v.length(|);", out var docs);
        var result = await NestedSignatureHelp.RequestAsync(request, docs, _ =>
        {
            if (changed) { docs.ProcessClientMessage(new JObject { ["method"] = "workspace/didChangeConfiguration" }); }
            return Task.FromResult(JObject.Parse(response));
        });
        Assert.True(JToken.DeepEquals(JObject.Parse(response), result));
    }

    private static JObject AtCaret(string source, out PositionEncodingConverter docs)
    {
        int caret = source.IndexOf('|');
        docs = Open(source.Remove(caret, 1));
        string[] lines = source[..caret].Split('\n');
        var request = Request(lines[^1].EnumerateRunes().Count());
        request["params"]!["position"]!["line"] = lines.Length - 1;
        return request;
    }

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

    [Theory]
    [InlineData("/* цвет */ ")]
    [InlineData("/* 🎨 */ ")]
    public async Task MissingTopLevelSignatureAfterUnicodeUsesHover(string prefix)
    {
        string source = prefix + "paint(1, ";
        var request = AtCaret(source + "|", out var docs);
        var result = await NestedSignatureHelp.RequestAsync(request, docs, query =>
        {
            if ((string?)query["method"] != "textDocument/hover") { return Task.FromResult(JObject.Parse("{id:1,result:null}")); }
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(prefix), (int?)query.SelectToken("params.position.character"));
            return Task.FromResult(JObject.Parse("{result:{contents:{value:'```glsl\\nvec4 paint(int id, vec3 color)\\n```'}}}"));
        });
        Assert.Equal("vec4 paint(int id, vec3 color)", (string?)result.SelectToken("result.signatures[0].label"));
        Assert.Equal(1, (int?)result.SelectToken("result.activeParameter"));
    }

    [Fact]
    public async Task SignatureAcrossLineCommentUsesOriginalCallAndSkipsCommentCommas()
    {
        var request = AtCaret("float x = paint(a, // цвет, 🎨\r\n    |b);", out var docs);
        var result = await NestedSignatureHelp.RequestAsync(request, docs, query =>
        {
            if ((string?)query["method"] != "textDocument/hover") { return Task.FromResult(JObject.Parse("{id:1,result:null}")); }
            Assert.Equal(0, (int?)query.SelectToken("params.position.line"));
            Assert.Equal(10, (int?)query.SelectToken("params.position.character"));
            return Task.FromResult(JObject.Parse("{result:{contents:{value:'```glsl\\nfloat paint(float a, float b)\\n```'}}}"));
        });
        Assert.Equal(1, (int?)result.SelectToken("result.activeParameter"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignatureUsesTheSameWrappedNamesAsInlayHints(bool assembled)
    {
        const string source = "#define TEX(x) sampler2D x\n" +
            "vec4 blend(TEX(color), TEX(weight)\n#if REPROJECT\n, TEX(velocity)\n#endif\n) {}\nblend(a, b);";
        var request = Request(9);
        request["params"]!["position"]!["line"] = 6;
        const string stock = "{result:{activeParameter:1, signatures:[{" +
            "label:'vec4 blend(TEX (color), TEX(weight) REPROJECT)'," +
            "parameters:[{label:'(color)'},{label:'REPROJECT'}]}]}}";
        var result = await NestedSignatureHelp.RequestAsync(request, Open(source),
            _ => Task.FromResult(JObject.Parse(stock)), assembled ? source : null);
        Assert.Equal("vec4 blend(TEX(color), TEX(weight))", (string?)result.SelectToken("result.signatures[0].label"));
        Assert.Equal("color", (string?)result.SelectToken("result.signatures[0].parameters[0].label"));
        Assert.Equal("weight", (string?)result.SelectToken("result.signatures[0].parameters[1].label"));
        Assert.Equal(1, (int?)result.SelectToken("result.activeParameter"));
        var unrelated = source.Replace("sampler2D x", "sampler2D other");
        var unchanged = await NestedSignatureHelp.RequestAsync(request, Open(unrelated),
            _ => Task.FromResult(JObject.Parse(stock)), assembled ? unrelated : null);
        Assert.True(JToken.DeepEquals(JObject.Parse(stock), unchanged));
    }

    [Theory]
    [InlineData("blend(|uv, offsets, a, b)", 0)]
    [InlineData("blend(uv, |offsets, a, b)", 1)]
    [InlineData("blend(uv, offsets, |", 2)]
    [InlineData("blend(uv, offsets, a,\r\n     |b)", 3)]
    public async Task WrappedParameterHelpWorksOnBothCallLinesAndWhileTyping(string call, int expected)
    {
        const string header = "#define TEX(x) sampler2D x\n" +
            "vec4 blend(vec2 uv, vec4 offset[3], TEX(edges), TEX(area)) {}\n";
        const string hover = "vec4 blend(vec2 uv, vec4 offset[3], TEX (edges), TEX (area))";
        string source = header + "vec4 v = " + call;
        foreach (bool assembled in new[] { false, true })
        {
            var request = AtCaret(source, out var docs);
            var result = await NestedSignatureHelp.RequestAsync(request, docs, query =>
            {
                if ((string?)query["method"] != "textDocument/hover") { return Task.FromResult(JObject.Parse("{id:1,result:null}")); }
                Assert.Equal(2, (int?)query.SelectToken("params.position.line"));
                Assert.Equal(9, (int?)query.SelectToken("params.position.character"));
                return Task.FromResult(JObject.Parse("{result:{contents:{value:'```glsl\\n" + hover + "\\n```'}}}"));
            }, assembled ? source.Replace("|", "") : null);
            Assert.Equal(expected, (int?)result.SelectToken("result.activeParameter"));
            Assert.Equal("vec4 blend(vec2 uv, vec4 offset[3], TEX(edges), TEX(area))", (string?)result.SelectToken("result.signatures[0].label"));
            Assert.Equal("edges", (string?)result.SelectToken("result.signatures[0].parameters[2].label"));
            Assert.Equal("area", (string?)result.SelectToken("result.signatures[0].parameters[3].label"));
        }
    }

    [Theory]
    [InlineData("void blend(TEX(color)) {}\nvoid blend(float x) {}", "blend")]
    [InlineData("void blend(TEX(color)) {}", "other")]
    [InlineData("#undef TEX\nvoid blend(TEX(color)) {}", "blend")]
    public async Task OrdinaryAndAmbiguousCallsDoNotRequestExtraHover(string declarations, string function)
    {
        var request = AtCaret("#define TEX(x) sampler2D x\n" + declarations + "\n" + function + "(|", out var docs);
        await NestedSignatureHelp.RequestAsync(request, docs, query =>
        {
            Assert.Equal("textDocument/signatureHelp", (string?)query["method"]);
            return Task.FromResult(JObject.Parse("{id:1,result:null}"));
        });
    }

    [Fact]
    public async Task StandaloneHoverCorrectsTheSignatureAndPreservesTheLocation()
    {
        var docs = Open("#define TEX(x) sampler2D x\nvec4 blend(TEX(weight)\n#if EXTRA\n, float x\n#endif\n) {}\nblend(a);");
        var request = Request(0);
        request["method"] = "textDocument/hover";
        const string markdown = "```glsl\nvec4 blend(TEX(weight) EXTRA)\n```\nDefined in this file, line 2";
        var result = await ShaderMacroParameters.RequestAsync(request, docs, _ => Task.FromResult(new JObject
        {
            ["result"] = new JObject { ["contents"] = new JObject { ["kind"] = "markdown", ["value"] = markdown } }
        }));
        Assert.Equal(markdown.Replace(" EXTRA", ""), (string?)result.SelectToken("result.contents.value"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneHintsUseUtf8PositionsAndLeaveStaleResultsAlone(bool stale)
    {
        const string call = "/*🎨*/ blend(a, b);";
        var docs = Open("#define TEX(x) sampler2D x\nvoid blend(TEX(color), vec4 offset[3]) {}\n" + call);
        var request = Request(0);
        request["method"] = "textDocument/inlayHint";
        JObject Hint(string label, string argument, int kind = 2) => new()
        {
            ["label"] = label, ["kind"] = kind,
            ["position"] = new JObject
            {
                ["line"] = 2,
                ["character"] = System.Text.Encoding.UTF8.GetByteCount(call[..call.IndexOf(argument, StringComparison.Ordinal)])
            }
        };
        var result = await ShaderMacroParameters.RequestAsync(request, docs, _ =>
        {
            if (stale) { docs.ProcessClientMessage(new JObject { ["method"] = "workspace/didChangeConfiguration" }); }
            return Task.FromResult(new JObject { ["result"] = new JArray(
                Hint("(color):", "a,"), Hint("offset[3]:", "b)"), Hint("offset[3]:", "b)", 1),
                Hint("offset[3x:", "b)"), Hint("(other):", "a,")) });
        });
        Assert.Equal(new[] { stale ? "(color):" : "color:", stale ? "offset[3]:" : "offset:", "offset[3]:", "offset[3x:", "(other):" },
            result["result"]!.Select(h => (string?)h["label"]));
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
