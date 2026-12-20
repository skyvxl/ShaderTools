using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderFieldDefinitionTests
{
    private const string Entities = """
        #version 460 core
        layout(local_size_x = 8) in;
        struct Instance { vec4 rows[3], previous[3], sphere; };
        layout(std430, binding = 0) readonly buffer InputData { Instance entities[]; };
        layout(std430, binding = 1) writeonly buffer OutputData { vec4 found[]; };
        void main() {
            uint n = gl_GlobalInvocationID.x;
            Instance item = entities[n];
            vec4 value = vec4(item.rows[0].xy, item.rows[1].zw);
            found[n] = value + item.sphere;
        }
        """;

    [Theory]
    [InlineData("item.rows", "rows", "rows[3]")]
    [InlineData("item.sphere", "sphere", "sphere;")]
    [InlineData("entities[n]", "entities", "entities[]")]
    [InlineData("found[n]", "found", "found[]")]
    public void ResolvesArrayFieldsAndStorageBufferMembers(string use, string word, string declaration)
    {
        AssertTarget(Entities, use, word, declaration);
    }

    [Fact]
    public void IndexesNamedBlockInstancesAndStructArrayReceivers()
    {
        const string src = """
            struct Particle { vec4 pos[3]; };
            layout(std430) buffer Particles { vec4 /* 🔵 */ center; } data[2];
            buffer Anon { Particle particles[]; };
            void main(){ vec4 a = /* 🔵 */ data[1].center; vec4 b = particles[0].pos[2]; }
            """;
        AssertTarget(src.ReplaceLineEndings("\r\n"), "data[1].center", "center", "center;");
        AssertTarget(src, "particles[0].pos", "pos", "pos[3]");
    }

    [Theory]
    [InlineData("in")]
    [InlineData("out")]
    [InlineData("uniform")]
    [InlineData("buffer")]
    public void ResolvesRepeatedIndexedInterfaceAccess(string storage)
    {
        string source = storage + " Vertex { vec3 normal; vec2 uv; } v[3]; void main(){ vec4 a=vec4(0,v[i].normal); vec2 b=v[i].uv; }";
        AssertTarget(source, "v[i].uv", "uv", "uv;");
    }

    [Fact]
    public void ResolvesGlobalConstantArrayButDeclinesShadowedUses()
    {
        const string global = "const vec2 corners[2] = vec2[](vec2(0),vec2(1)); ";
        AssertTarget(global + "void main(){ vec2 p=corners[gl_VertexID]; }", "corners[gl_VertexID]", "corners", "corners[2]");
        string shadow = global + "void main(){ vec2 a, corners[4]; vec2 p=corners[1]; }";
        Assert.Empty(Resolve(shadow, shadow.LastIndexOf("corners", StringComparison.Ordinal))["result"]!);
    }

    [Theory]
    [InlineData("struct Item{vec4 pos;}; void f(){ Item item; { vec4 item; item.pos; } }")]
    [InlineData("struct Item{vec4 pos;}; void f(){ Item item; } void g(){item.pos;}")]
    [InlineData("struct Item{vec4 pos;}; void f(){ Item item[2]; item.pos; }")]
    [InlineData("struct Item{vec4 pos;}; void f(){ Item item; // item.pos\n }")]
    [InlineData("struct Item{vec4 pos;}; void f(){ Item item; /* item.pos */ }")]
    [InlineData("#ifdef FEATURE\nstruct Item{vec4 pos;};\n#endif\nvoid f(){ Item item; item.pos; }")]
    [InlineData("struct Item{vec4 pos;}; void f(){ Item item; other.item.pos; }")]
    public void DeclinesUnprovenTargets(string src) =>
        Assert.Empty(Resolve(src, src.LastIndexOf("pos", StringComparison.Ordinal))["result"]!);

    private static void AssertTarget(string source, string use, string word, string declaration)
    {
        int useOffset = source.IndexOf(use, StringComparison.Ordinal) + use.IndexOf(word, StringComparison.Ordinal);
        var reply = Resolve(source, useOffset);
        var result = Assert.Single(DefinitionLocation.Read(reply["result"]));
        int expected = source.IndexOf(declaration, StringComparison.Ordinal);
        string prefix = source[..expected];
        Assert.Equal(prefix.Count(c => c == '\n'), result.Line);
        Assert.Equal(expected - prefix.LastIndexOf('\n') - 1, result.Character);
    }

    private static JObject Resolve(string source, int offset)
    {
        const string uri = "file:///C:/project/entities.comp";
        var converter = new PositionEncodingConverter();
        converter.ProcessClientMessage(new JObject
        {
            ["method"] = "textDocument/didOpen",
            ["params"] = new JObject { ["textDocument"] = new JObject { ["uri"] = uri, ["text"] = source, ["version"] = 1 } }
        });
        var request = new JObject
        {
            ["id"] = 1, ["method"] = "textDocument/definition",
            ["params"] = new JObject
            {
                ["textDocument"] = new JObject { ["uri"] = uri },
                ["position"] = new JObject
                {
                    ["line"] = source[..offset].Count(c => c == '\n'),
                    ["character"] = offset - source[..offset].LastIndexOf('\n') - 1
                }
            }
        };
        converter.ProcessClientMessage(request);
        var reply = new JObject { ["id"] = 1, ["result"] = new JArray() };
        ShaderFieldDefinition.TryResolve(request, reply, converter, converter.DocumentGeneration);
        converter.ProcessServerMessage(reply);
        return reply;
    }
}
