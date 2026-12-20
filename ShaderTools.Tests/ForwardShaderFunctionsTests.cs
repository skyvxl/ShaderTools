using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using System.Text;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ForwardShaderFunctionsTests
{
    private const string Declaration = "vec3 clustered(vec3 normal, float rough);";
    private const string Detail = "vec3 clustered(vec3 n, float r)";
    private const string Body = "/* 🌊 */ " + Detail + " { return n * r; }";
    private const string Call = "void main() { /* 🧭 */ vec3 local = clustered(vec3(1), 0.5); }";
    private const string Source = "#version 460 core\n#ifdef OUTDOOR\n" + Declaration + "\n#endif\n" + Call + "\n" + Body;
    private const string Uri = "file:///C:/project/assembled.frag";

    [Fact]
    public void DefinitionAndHoverUseTheActiveBodyAndUtf8Columns()
    {
        var symbols = Symbols();
        var index = Assert.IsType<ForwardShaderFunctions>(ForwardShaderFunctions.Create(Source.ReplaceLineEndings("\r\n"), symbols, []));
        var definition = Query(index, "definition", new JArray(), Call, 3);
        Assert.Equal(Uri, (string?)definition.SelectToken("result[0].uri"));
        Assert.True(JToken.DeepEquals(symbols[0]["selectionRange"], definition.SelectToken("result[0].range")));
        definition["result"]![0]!["range"]!["start"]!["line"] = 100;
        Assert.Equal(5, (int?)Query(index, "definition", JValue.CreateNull(), Call).SelectToken("result[0].range.start.line"));

        var hover = Query(index, "hover", JValue.CreateNull(), Call, 3);
        Assert.Contains(Detail, (string?)hover.SelectToken("result.contents.value"));
        int first = Encoding.UTF8.GetByteCount(Call[..Call.IndexOf("clustered", StringComparison.Ordinal)]);
        Assert.Equal(first, (int?)hover.SelectToken("result.range.start.character"));
        Assert.Equal(first + "clustered".Length, (int?)hover.SelectToken("result.range.end.character"));
    }

    [Fact]
    public void CompletionUsesScalarColumnsAndPreservesExistingItems()
    {
        var index = Assert.IsType<ForwardShaderFunctions>(ForwardShaderFunctions.Create(Source, Symbols(), []));
        var menu = JObject.Parse("{isIncomplete:false,items:[{label:'local'}]}");
        var result = Query(index, "completion", menu, Call, 2);
        Assert.Equal("clustered", (string?)result.SelectToken("result.items[1].label"));
        Assert.Equal(Detail, (string?)result.SelectToken("result.items[1].labelDetails.description"));
        Assert.Equal(2, Query(index, "completion", menu, Call)["result"]!["items"]!.Count());
        Assert.Empty(Query(index, "completion", new JArray(), Declaration, 2, 2)["result"]!);
        Assert.Empty(Query(index, "completion", new JArray(), Body, 2, 5)["result"]!);
    }

    [Theory]
    [InlineData("definition", "[{uri:'file:///original.frag'}]")]
    [InlineData("hover", "{contents:'original'}")]
    [InlineData("completion", "[{label:'clustered',kind:3}]")]
    public void KeepsStockResponses(string method, string json)
    {
        var index = Assert.IsType<ForwardShaderFunctions>(ForwardShaderFunctions.Create(Source, Symbols(), []));
        var expected = JToken.Parse(json);
        Assert.True(JToken.DeepEquals(expected, Query(index, method, expected.DeepClone(), Call)["result"]));
    }

    [Theory]
    [InlineData("void main() { a.clustered(x,y); }")]
    [InlineData("void main() { } // clustered(x,y);")]
    [InlineData("#include \"clustered.glsl\"")]
    public void IgnoresMembersCommentsAndDirectives(string line)
    {
        var index = Assert.IsType<ForwardShaderFunctions>(ForwardShaderFunctions.Create(Source.Replace(Call, line), Symbols(), []));
        Assert.Empty(Query(index, "completion", new JArray(), line, 2)["result"]!);
        Assert.Empty(Query(index, "definition", new JArray(), line, 2)["result"]!);
    }

    [Fact]
    public void RejectsStaleSelectionAndMalformedDeclarations()
    {
        var stale = Symbols();
        stale[0]["selectionRange"]!["end"]!["character"] = 65;
        Assert.Null(ForwardShaderFunctions.Create(Source, stale, []));
        foreach (string declaration in new[] { "vec3 clustered(", "vec3 clustered(vec3 n, float r,);", "vec3 clustered(vec3 n float r);" })
        {
            Assert.Null(ForwardShaderFunctions.Create(Source.Replace(Declaration, declaration), Symbols(), []));
        }
    }

    [Fact]
    public void RejectsShadowingOverloadsAndInactiveOrMissingDeclarations()
    {
        var duplicate = Symbols();
        duplicate.Add(duplicate.First!.DeepClone());
        Assert.Null(ForwardShaderFunctions.Create(Source, duplicate, []));
        var inactive = JArray.Parse("[{tags:[1],range:{start:{line:1,character:15},end:{line:2,character:40}}}]");
        Assert.Null(ForwardShaderFunctions.Create(Source, Symbols(), inactive));
        foreach (string declaration in new[] { "", "// " + Declaration, "float clustered(float x);", Declaration + " float clustered(float x);" })
        {
            Assert.Null(ForwardShaderFunctions.Create(Source.Replace(Declaration, declaration), Symbols(), []));
        }
        Assert.Null(ForwardShaderFunctions.Create(Source.Replace("/* 🧭 */", "vec3 clustered;"), Symbols(), []));
        Assert.Null(ForwardShaderFunctions.Create(Source.Replace("#ifdef OUTDOOR", "#define clustered(x,y) x"), Symbols(), []));
    }

    private static JArray Symbols()
    {
        int first = Encoding.UTF8.GetByteCount(Body[..Body.IndexOf("clustered", StringComparison.Ordinal)]);
        JObject Point(int column) => new() { ["line"] = 5, ["character"] = column };
        return new JArray(new JObject
        {
            ["name"] = "clustered", ["detail"] = Detail, ["kind"] = 12,
            ["selectionRange"] = new JObject { ["start"] = Point(first), ["end"] = Point(first + 9) }
        });
    }

    private static JObject Query(ForwardShaderFunctions index, string method, JToken result, string source, int offset = 0, int line = 4)
    {
        string prefix = source[..(source.IndexOf("clustered", StringComparison.Ordinal) + offset)];
        int column = method == "completion" ? prefix.EnumerateRunes().Count() : Encoding.UTF8.GetByteCount(prefix);
        var query = new JObject
        {
            ["method"] = "textDocument/" + method,
            ["params"] = new JObject
            {
                ["textDocument"] = new JObject { ["uri"] = Uri },
                ["position"] = new JObject { ["line"] = line, ["character"] = column }
            }
        };
        var response = new JObject { ["result"] = result };
        index.Supplement(query, response);
        return response;
    }
}
