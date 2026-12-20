using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderProgramProjectionTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "Shader projections");
    private static readonly string Entry = Path.Combine(Root, "stage.frag");
    private static readonly string Header = Path.Combine(Root, "共同.glsl");
    private static readonly string ProgramUri = new Uri(Path.Combine(Root, ".virtual.frag")).AbsoluteUri;
    private static readonly string SourceUri = new Uri(Entry).AbsoluteUri;
    private static readonly string HeaderUri = new Uri(Header).AbsoluteUri;

    // Program 0 is generated, 1..2 come from the header and 3..4 come from stage lines 1..2.
    private static readonly ShaderProgramProjection Projection = new(ShaderProgramSources.Parse(
        new JArray(new JObject { ["text"] = "#version 460" }, Header, new JObject { ["file"] = Entry, ["fromLine"] = 2 }),
        Root, Entry).Compose(p => p == Header ? "float value;\nfloat helper();\n" : "// omitted\nvoid main(){\n/*🌊*/ helper(); }"), ProgramUri);

    private static JObject Point(int line) => new() { ["line"] = line, ["character"] = 11 };
    private static JObject Range(int start, int? end = null) => new() { ["start"] = Point(start), ["end"] = Point(end ?? start) };
    private static JObject Request(string method, int line = 2) => new()
    {
        ["id"] = 7, ["method"] = "textDocument/" + method,
        ["params"] = new JObject { ["textDocument"] = new JObject { ["uri"] = SourceUri }, ["position"] = Point(line) }
    };

    private static JToken Restore(string method, JToken result) =>
        Projection.RestoreReply(Request(method), new JObject { ["id"] = 7, ["result"] = result })["result"]!;

    private static JObject HintRequest(int first, int last, int start = 0, int end = 0) => new()
    {
        ["method"] = "textDocument/inlayHint",
        ["params"] = new JObject
        {
            ["textDocument"] = new JObject { ["uri"] = SourceUri },
            ["range"] = new JObject
            {
                ["start"] = new JObject { ["line"] = first, ["character"] = start },
                ["end"] = new JObject { ["line"] = last, ["character"] = end }
            }
        }
    };

    private static JObject Hint(int line, int column) => new()
    {
        ["position"] = new JObject { ["line"] = line, ["character"] = column }, ["label"] = "angle:"
    };

    [Fact]
    public void HintRequestSpansDisjointSlicesButResultsStayInTheRequestedFile()
    {
        var program = ShaderProgramSources.Parse(new JArray(
            new JObject { ["text"] = "#version 460" }, new JObject { ["file"] = Entry, ["toLine"] = 1 },
            Header, new JObject { ["file"] = Entry, ["fromLine"] = 3 }), Root, Entry)
            .Compose(p => p == Header ? "float h;\r\n" : "f(1);\r\n// omitted\r\ng(2);\r\n");
        var projection = new ShaderProgramProjection(program, ProgramUri);
        var request = HintRequest(0, 3);
        var projected = Assert.IsType<JObject>(projection.ProjectRequest(request));
        Assert.Equal(ProgramUri, (string?)projected.SelectToken("params.textDocument.uri"));
        Assert.Equal(4, (int?)projected.SelectToken("params.range.end.line"));
        Assert.Equal(0, (int?)projected.SelectToken("params.range.end.character"));
        Assert.True(JToken.DeepEquals(HintRequest(0, 3), request));
        var reply = new JObject { ["result"] = new JArray(Hint(0, 2), Hint(1, 2), Hint(2, 2), Hint(3, 2)) };
        var result = projection.RestoreReply(request, reply);
        Assert.True(JToken.DeepEquals(new JArray(Hint(0, 2), Hint(2, 2)), result["result"]));
        Assert.Null(projection.ProjectRequest(HintRequest(1, 2)));
        Assert.Null(projection.ProjectRequest(HintRequest(2, 1)));
    }

    [Fact]
    public void HintRangeComparesScalarBoundariesToByteColumnsAndKeepsReplyBytes()
    {
        // The source begins /*🌊*/. Its fifth scalar ends at UTF-8 byte 8.
        var request = HintRequest(2, 2, 5, 8);
        Assert.NotNull(Projection.ProjectRequest(request));
        var reply = new JObject { ["result"] = new JArray(Hint(4, 7), Hint(4, 8), Hint(4, 10), Hint(4, 11)) };
        var restored = Projection.RestoreReply(request, reply);
        Assert.True(JToken.DeepEquals(new JArray(Hint(2, 8), Hint(2, 10)), restored["result"]));
    }

    [Fact]
    public void RecoversWrappedNamesBeforeOptionalParametersAtUtf8Offsets()
    {
        const string header = "#define TEX(x) sampler2D x\n" +
            "vec4 blend(vec2 uv, TEX(color), TEX(weight)\n#if REPROJECT\n, TEX(velocity)\n#endif\n){}\n";
        const string call = "/*🌊*/ blend(p, a, b, c);";
        var program = ShaderProgramSources.Parse(new JArray(Header, Entry), Root, Entry)
            .Compose(path => path == Header ? header : call);
        var projection = new ShaderProgramProjection(program, ProgramUri);
        JObject At(string expression, string label)
        {
            int offset = call.IndexOf(expression, StringComparison.Ordinal);
            var hint = Hint(6, System.Text.Encoding.UTF8.GetByteCount(call[..offset]));
            hint["kind"] = 2;
            hint["label"] = label;
            return hint;
        }
        var reply = new JObject { ["result"] = new JArray(
            At("p,", "uv:"), At("a,", "(color):"), At("b,", "REPROJECT:"), At("c)", "(velocity):")) };
        var hints = projection.RestoreReply(HintRequest(0, 1), reply)["result"]!;
        Assert.Equal(new[] { "uv:", "color:", "weight:", "(velocity):" }, hints.Select(h => (string?)h["label"]));
        Assert.All(hints, h => Assert.Equal(0, (int?)h.SelectToken("position.line")));
    }

    [Theory]
    [InlineData("#define TEX(x) sampler2D other", "(color):")]
    [InlineData("#define TEX(x) sampler2D x\nvoid f(float v) {}", "(color):")]
    [InlineData("#define TEX(x) sampler2D x\n#undef TEX", "(color):")]
    [InlineData("#define TEX(x) sampler2D x", "(other):")]
    [InlineData("#define TEX(x) sampler2D x", "Authoritative:")]
    public void LeavesAmbiguousOrUnrelatedParameterNamesAlone(string prefix, string label)
    {
        string header = prefix + "\nvoid f(TEX(color)) {}\nvoid incomplete(float x, ) {}\n";
        var program = ShaderProgramSources.Parse(new JArray(Header, Entry), Root, Entry)
            .Compose(path => path == Header ? header : "f(x, );");
        var projection = new ShaderProgramProjection(program, ProgramUri);
        var hint = Hint(header.Count(c => c == '\n'), 2);
        hint["kind"] = 2;
        hint["label"] = label;
        var reply = new JObject { ["result"] = new JArray(hint) };
        var hints = projection.RestoreReply(HintRequest(0, 1), reply)["result"]!;
        Assert.Equal(label, (string?)Assert.Single(hints)["label"]);
    }

    [Fact]
    public void PreferenceOnlyResolvesOverlapsCoveredByThatPart()
    {
        // The three copies of source line 2 are at program lines 2, 4 and 6.
        var recipe = ShaderProgramSources.Parse(new JArray(
            new JObject { ["file"] = Entry, ["toLine"] = 3 },
            new JObject { ["file"] = Entry, ["fromLine"] = 2, ["toLine"] = 4 },
            new JObject { ["file"] = Entry, ["fromLine"] = 3, ["preferred"] = true }), Root, Entry);
        ShaderProgramProjection For(ShaderProgramSources parts) => new(parts.Compose(_ => "0\n1\n2\n3\n4"), ProgramUri);
        var projection = For(recipe);
        var request = Request("definition", 2);
        Assert.True(JToken.DeepEquals(Point(6), projection.ProjectRequest(request)?.SelectToken("params.position")));
        Assert.True(JToken.DeepEquals(Point(4), For(recipe.WithPreferredPart(Entry, 1)).ProjectRequest(request)?.SelectToken("params.position")));
        Assert.Null(For(recipe.WithPreferredPart(Entry, null)).ProjectRequest(request));
        Assert.Null(projection.ProjectRequest(Request("hover", 1)));
        Assert.True(JToken.DeepEquals(Point(0), projection.ProjectRequest(Request("hover", 0))?.SelectToken("params.position")));
        Assert.True(JToken.DeepEquals(Point(8), projection.ProjectRequest(Request("hover", 4))?.SelectToken("params.position")));
    }

    [Fact]
    public void HintsFollowTheSelectedCopyButEditsStillRequireUniqueLines()
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry, Entry, Entry), Root, Entry)
            .WithPreferredPart(Entry, 1).Compose(_ => "compute(1.0);");
        var projection = new ShaderProgramProjection(program, ProgramUri);
        var request = HintRequest(0, 1);
        Assert.NotNull(projection.ProjectRequest(request));
        var edit = new JObject { ["range"] = Range(1), ["newText"] = "value" };
        var chosen = Hint(1, 8);
        chosen["label"] = "selected:";
        chosen["textEdits"] = new JArray(edit);
        var reply = new JObject { ["result"] = new JArray(Hint(0, 8), chosen, Hint(2, 8)) };
        var hint = Assert.Single(Assert.IsType<JArray>(projection.RestoreReply(request, reply)["result"]));
        Assert.Equal("selected:", (string?)hint["label"]);
        Assert.Equal(0, (int?)hint.SelectToken("position.line"));
        Assert.Null(hint["textEdits"]);

        var completion = Request("completion", 0);
        Assert.True(JToken.DeepEquals(Point(1), projection.ProjectRequest(completion)?.SelectToken("params.position")));
        var items = new JArray(
            new JObject { ["label"] = "ordinary" },
            new JObject { ["label"] = "replace", ["textEdit"] = edit },
            new JObject { ["label"] = "insert", ["additionalTextEdits"] = new JArray(edit) });
        var result = projection.RestoreReply(completion, new JObject { ["result"] = items });
        Assert.Equal("ordinary", (string?)Assert.Single(Assert.IsType<JArray>(result["result"]))["label"]);
    }

    [Theory]
    [InlineData("references")]
    [InlineData("documentHighlight")]
    public void MergesRepeatedLocationsAfterMappingToTheSourceFile(string method)
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry, Entry), Root, Entry)
            .WithPreferredPart(Entry, 0).Compose(_ => "float value = value;");
        var projection = new ShaderProgramProjection(program, ProgramUri);
        JObject Location(int line, int column)
        {
            var range = Range(line);
            range["start"]!["character"] = column;
            range["end"]!["character"] = column + 5;
            var item = new JObject { ["range"] = range };
            if (method == "references") { item["uri"] = ProgramUri; }
            return item;
        }
        var reply = new JObject { ["result"] = new JArray(Location(0, 6), Location(1, 6), Location(1, 14)) };
        var items = Assert.IsType<JArray>(projection.RestoreReply(Request(method, 0), reply)["result"]);
        Assert.Equal(new[] { 6, 14 }, items.Select(item => (int)item.SelectToken("range.start.character")!).Order());
        Assert.All(items, item => Assert.Equal(0, (int?)item.SelectToken("range.start.line")));
        if (method == "references") { Assert.All(items, item => Assert.Equal(SourceUri, (string?)item["uri"])); }
    }

    [Fact]
    public void ExcludesRepeatedHintsAndDropsUnsafeEditsAndCommands()
    {
        var program = ShaderProgramSources.Parse(new JArray(Entry, new JObject { ["file"] = Entry, ["toLine"] = 1 }),
            Root, Entry).Compose(_ => "x(0);\ny(1);\n");
        var projection = new ShaderProgramProjection(program, ProgramUri);
        Assert.Null(projection.ProjectRequest(HintRequest(0, 1)));
        var request = HintRequest(0, 2);
        Assert.NotNull(projection.ProjectRequest(request));
        var hint = Hint(1, 2);
        hint["textEdits"] = new JArray(new JObject { ["range"] = Range(0), ["newText"] = "" });
        hint["data"] = ProgramUri;
        hint["label"] = new JArray(new JObject
        {
            ["value"] = "angle:", ["command"] = new JObject { ["arguments"] = new JArray(ProgramUri) },
            ["location"] = new JObject { ["uri"] = ProgramUri, ["range"] = Range(1) }
        });
        var reply = new JObject { ["result"] = new JArray(Hint(0, 2), hint, Hint(3, 2)) };
        var mapped = Assert.Single((JArray)projection.RestoreReply(request, reply)["result"]!);
        Assert.Null(mapped["textEdits"]);
        Assert.Null(mapped["data"]);
        Assert.Null(mapped.SelectToken("label[0].command"));
        Assert.Equal(SourceUri, (string?)mapped.SelectToken("label[0].location.uri"));
    }

    [Theory]
    [InlineData("hover")]
    [InlineData("signatureHelp")]
    [InlineData("completion")]
    [InlineData("definition")]
    [InlineData("declaration")]
    [InlineData("typeDefinition")]
    [InlineData("implementation")]
    [InlineData("references")]
    [InlineData("documentHighlight")]
    public void ClonesRequestsAndPreservesWireColumns(string method)
    {
        var request = Request(method);
        var projected = Assert.IsType<JObject>(Projection.ProjectRequest(request));
        Assert.Equal(ProgramUri, (string?)projected.SelectToken("params.textDocument.uri"));
        Assert.True(JToken.DeepEquals(Point(4), projected.SelectToken("params.position")));
        Assert.True(JToken.DeepEquals(Request(method), request));
        Assert.Null(Projection.ProjectRequest(Request(method, 0)));
    }

    [Fact]
    public void RejectsUnsupportedMethodsAndAmbiguousLines()
    {
        Assert.Null(Projection.ProjectRequest(Request("rename")));
        Assert.Null(Projection.ProjectRequest(Request("formatting")));
        Assert.Null(Projection.ProjectRequest(Request("diagnostic")));
        var repeated = ShaderProgramSources.Parse(new JArray(Entry, Entry), Root, Entry).Compose(_ => "0\n1\n2");
        var projection = new ShaderProgramProjection(repeated, ProgramUri);
        Assert.Null(projection.ProjectRequest(Request("hover")));
    }

    [Fact]
    public void RestoresLinkOriginAndTargetAndLeavesExternalLocationsIntact()
    {
        var external = new JObject { ["uri"] = HeaderUri, ["range"] = Range(21) };
        var targets = new JArray(
            new JObject { ["uri"] = ProgramUri, ["range"] = Range(0) },
            new JObject { ["uri"] = ProgramUri, ["range"] = Range(2, 3) },
            new JObject
            {
                ["targetUri"] = ProgramUri.Replace(":", "%3A", StringComparison.Ordinal).Replace("file%3A", "file:", StringComparison.Ordinal),
                ["targetRange"] = Range(1, 2), ["targetSelectionRange"] = Range(2), ["originSelectionRange"] = Range(4)
            },
            external.DeepClone());
        var result = Assert.IsType<JArray>(Restore("definition", targets));
        Assert.Equal(2, result.Count);
        Assert.Equal(HeaderUri, (string?)result[0]["targetUri"]);
        Assert.True(JToken.DeepEquals(Range(0, 1), result[0]["targetRange"]));
        Assert.True(JToken.DeepEquals(Range(1), result[0]["targetSelectionRange"]));
        Assert.True(JToken.DeepEquals(Range(2), result[0]["originSelectionRange"]));
        Assert.True(JToken.DeepEquals(external, result[1]));
        Assert.Equal(JTokenType.Null, Restore("definition", new JObject { ["uri"] = ProgramUri, ["range"] = Range(0) }).Type);
    }

    [Fact]
    public void ReferencesCrossFilesWhileHighlightsStayLocal()
    {
        JArray Locations() => new(Enumerable.Range(0, 5).Select(i => new JObject { ["uri"] = ProgramUri, ["range"] = Range(i) }));
        var references = Assert.IsType<JArray>(Restore("references", Locations()));
        Assert.Equal(new[] { HeaderUri, HeaderUri, SourceUri, SourceUri }, references.Select(x => (string?)x["uri"]));
        var highlights = Assert.IsType<JArray>(Restore("documentHighlight",
            new JArray(Enumerable.Range(0, 5).Select(i => new JObject { ["range"] = Range(i) }))));
        Assert.Equal(2, highlights.Count);
        Assert.True(JToken.DeepEquals(Range(1), highlights[0]["range"]));
        Assert.True(JToken.DeepEquals(Range(2), highlights[1]["range"]));
    }

    [Fact]
    public void RestoresHoverAndPreservesSignatureParameterOffsetsAndErrors()
    {
        var hover = Restore("hover", new JObject { ["contents"] = new JObject { ["value"] = "helper\n\nDefined in this file, line 3\n" }, ["range"] = Range(4) });
        Assert.True(JToken.DeepEquals(Range(2), hover["range"]));
        Assert.Equal("helper\n\nDefined in 共同.glsl, line 2\n", (string?)hover.SelectToken("contents.value"));
        var signature = JObject.Parse("""{"signatures":[{"parameters":[{"label":[3,9]}]}]}""");
        Assert.True(JToken.DeepEquals(signature, Restore("signatureHelp", signature.DeepClone())));
        var error = JObject.Parse("""{"id":7,"error":{"code":-32800,"message":"Cancelled"}}""");
        Assert.True(JToken.DeepEquals(error, Projection.RestoreReply(Request("completion"), (JObject)error.DeepClone())));
    }

    [Fact]
    public void DropsCompletionsThatEditAnotherPartOfTheSameFileOrReferToTheVirtualDocument()
    {
        var program = ShaderProgramSources.Parse(new JArray(
            new JObject { ["file"] = Entry, ["toLine"] = 1 },
            new JObject { ["file"] = Entry, ["fromLine"] = 2 }), Root, Entry).Compose(_ => "x\ny\nz");
        var projection = new ShaderProgramProjection(program, ProgramUri);
        var items = new JArray(
            new JObject { ["label"] = "visible" },
            new JObject { ["label"] = "opaque", ["data"] = new JObject { ["uri"] = ProgramUri } },
            new JObject { ["label"] = "other", ["additionalTextEdits"] = new JArray(new JObject { ["range"] = Range(0) }) });
        var result = projection.RestoreReply(Request("completion"), new JObject { ["result"] = items });
        Assert.Equal("visible", (string?)Assert.Single((JArray)result["result"]!)["label"]);
    }

    [Fact]
    public void MapsCompletionDefaultsAndRejectsCrossFileOrGeneratedEdits()
    {
        JObject Edit(int line) => new() { ["range"] = Range(line), ["newText"] = "helper" };
        var completion = new JObject
        {
            ["itemDefaults"] = new JObject { ["editRange"] = Range(4) },
            ["items"] = new JArray(
                new JObject { ["label"] = "default" },
                new JObject { ["label"] = "generated", ["textEdit"] = Edit(0) },
                new JObject { ["label"] = "cross", ["textEdit"] = Edit(4), ["additionalTextEdits"] = new JArray(Edit(1)) },
                new JObject
                {
                    ["label"] = "helper", ["textEdit"] = new JObject { ["insert"] = Range(4), ["replace"] = Range(4), ["newText"] = "helper" },
                    ["additionalTextEdits"] = new JArray(Edit(3)), ["documentation"] = "helper\n.virtual.frag:2:8\n"
                })
        };
        var result = Restore("completion", completion);
        Assert.True(JToken.DeepEquals(Range(2), result.SelectToken("itemDefaults.editRange")));
        var items = Assert.IsType<JArray>(result["items"]);
        Assert.Equal(2, items.Count);
        Assert.True(JToken.DeepEquals(Range(2), items[1].SelectToken("textEdit.insert")));
        Assert.True(JToken.DeepEquals(Range(2), items[1].SelectToken("textEdit.replace")));
        Assert.True(JToken.DeepEquals(Range(1), items[1].SelectToken("additionalTextEdits[0].range")));
        Assert.Equal("helper\n共同.glsl:1:8\n", (string?)items[1]["documentation"]);
    }
}
