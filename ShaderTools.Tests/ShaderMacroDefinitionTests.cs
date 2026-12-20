using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderMacroDefinitionTests
{
    private const string Uri = "file:///C:/project/sample.frag";
    private const string Header = "/* 色 */ float encode(float x) { return x; }\r\n";
    private const string Sample = "#define SAMPLE(x) /* 🌍 */ encode(x)";

    [Theory]
    [InlineData(Sample)]
    [InlineData("#define SAMPLE(x, y) mix(encode(x), y, 0.5)")]
    [InlineData("#define SAMPLE(x) \\\r\n  encode (x)")]
    [InlineData("#define SAMPLE(x) encode\\\n(x)")]
    [InlineData("#define SAMPLE (encode(1.0))")]
    public async Task MapsTheIdentifierUsingByteColumns(string macro)
    {
        var reply = await Resolve(macro);
        var target = Assert.Single(DefinitionLocation.Read(reply["result"]));
        Assert.Equal(0, target.Line);
        Assert.Equal(Header.IndexOf("encode", StringComparison.Ordinal), target.Character);
    }

    [Theory]
    [InlineData("#define SAMPLE(encode) encode(x)")]
    [InlineData("#define SAMPLE(x) x.encode(x)")]
    [InlineData("#define SAMPLE(x) x.\\\r\n  encode(x)")]
    [InlineData("#define SAMPLE(x) // \\\n encode(x)")]
    [InlineData("#define SAMPLE(x) pre ## encode(x)")]
    [InlineData("#define SAMPLE(x) x // encode(x)")]
    [InlineData("#define SAMPLE(x) /* encode(x) */ x")]
    [InlineData("#define SAMPLE(x) \"encode(x)\"")]
    [InlineData("#define SAMPLE(x) encode")]
    [InlineData("#define encode(x) x")]
    [InlineData("void f() { encode(1.0); }")]
    public async Task DoesNotQuerySymbolsForOtherTokens(string macro)
    {
        var reply = await Resolve(macro, symbols: () => throw new Xunit.Sdk.XunitException("Unexpected symbol request"));
        Assert.Empty(reply["result"]!);
    }

    [Fact]
    public async Task RequiresAnActiveMacroAndOneMatchingFunction()
    {
        Assert.Empty((await Resolve("#define SAMPLE(x) pre\\\nencode(x)"))["result"]!);
        var function = Symbol("encode", 12, 0, 16);
        var macro = Symbol("SAMPLE", 14, 1, 8);
        foreach (var symbols in new[]
        {
            new JArray(function), new JArray(macro), new JArray(macro, function, function),
            new JArray(macro, function, Symbol("encode", 14, 2, 8)),
            new JArray(macro, Symbol("encode", 12, 0, 13)),
            new JArray(Symbol("SAMPLE", 14, 3, 8), function)
        })
        {
            Assert.Empty((await Resolve(Sample, () => symbols))["result"]!);
        }
    }

    [Fact]
    public async Task KeepsPrimaryAnswersAndIgnoresFailedOrStaleLookups()
    {
        var answer = new JObject { ["uri"] = "file:///C:/other.frag" };
        var reply = await Resolve(Sample, result: answer);
        Assert.True(JToken.DeepEquals(answer, reply["result"]));
        Assert.Empty((await Resolve(Sample, () => throw new OperationCanceledException()))["result"]!);
        Assert.Empty((await Resolve(Sample, stale: true))["result"]!);
    }

    private static JObject Symbol(string name, int kind, int line, int column) => new()
    {
        ["name"] = name, ["kind"] = kind,
        ["selectionRange"] = new JObject
        {
            ["start"] = new JObject { ["line"] = line, ["character"] = column },
            ["end"] = new JObject { ["line"] = line, ["character"] = column + name.Length }
        }
    };

    private static async Task<JObject> Resolve(string macro, Func<JArray>? symbols = null, JObject? result = null, bool stale = false)
    {
        var documents = new PositionEncodingConverter();
        string source = Header + macro;
        var doc = new JObject { ["uri"] = Uri, ["text"] = source, ["version"] = 1 };
        void Open() => documents.ProcessClientMessage(new JObject
        {
            ["method"] = "textDocument/didOpen", ["params"] = new JObject { ["textDocument"] = doc }
        });
        Open();
        int cursor = source.LastIndexOf("encode", StringComparison.Ordinal) + 2;
        var request = new JObject
        {
            ["method"] = "textDocument/definition", ["id"] = 1,
            ["params"] = new JObject
            {
                ["textDocument"] = new JObject { ["uri"] = Uri },
                ["position"] = new JObject
                {
                    ["line"] = source[..cursor].Count(c => c == '\n'),
                    ["character"] = cursor - source[..cursor].LastIndexOf('\n') - 1
                }
            }
        };
        documents.ProcessClientMessage(request);
        Task<JObject> Send(JObject query, CancellationToken token)
        {
            if (query == request) { return Task.FromResult(new JObject { ["id"] = 1, ["result"] = (JToken?)result ?? new JArray() }); }
            Assert.Equal("textDocument/documentSymbol", (string?)query["method"]);
            Assert.Equal(Uri, (string?)query.SelectToken("params.textDocument.uri"));
            if (stale) { doc["version"] = 2; doc["text"] = "\n" + source; Open(); }
            return Task.FromResult(new JObject { ["result"] = symbols?.Invoke() ??
                new JArray(Symbol("SAMPLE", 14, 1, 8), Symbol("encode", 12, 0, 16)) });
        }
        JObject reply = await ShaderMacroDefinition.RequestAsync(request, documents, Send, CancellationToken.None);
        documents.ProcessServerMessage(reply);
        return reply;
    }
}
