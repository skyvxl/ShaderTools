using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderSourceLineMapTests
{
    private readonly PositionEncodingConverter documents = new();
    private const string Uri = "file:///C:/project/lighting.frag";
    private int version;

    [Fact]
    public void DeletingTheFinalSliceReturnsTheEndOfFileToThePreviousPart()
    {
        Open("ignored\nfloat tail;");
        Change(new JObject { ["text"] = "" });
        var path = new Uri(Uri).LocalPath;
        var root = Path.GetDirectoryName(path)!;
        var entry = Path.Combine(root, "main.frag");
        var sources = ShaderProgramSources.Parse(new JArray(entry,
            new JObject { ["file"] = path, ["fromLine"] = 2 }), root, entry);
        var program = sources.Compose(_ => "void main() {}\n",
            new Dictionary<string, ShaderDocumentSnapshot> { [path] = Snapshot() });

        Assert.True(program.TryProject(entry, 1, out int end));
        Assert.Equal(1, end);
    }

    [Fact]
    public void FullEditsAroundAnOmittedIncludeAlsoWorkAfterSaveAndUndo()
    {
        const string original = "#version 460\nfloat first;\n#include \"shade.glsl\"\nfloat last;\n";
        const string changed = "// 🌄\n#version 460\nfloat first;\nfloat more;\n#include \"shade.glsl\"\nfloat last;\nfloat tail;\n";
        Open(original);
        Change(new JObject { ["text"] = changed });
        Notify("textDocument/didSave");
        var saved = Snapshot();
        Assert.Equal((0, 4), saved.MapSlice(0, 2, 8));
        Assert.Equal((5, 8), saved.MapSlice(3, null, 8));
        Assert.Equal((0, 8), saved.MapSlice(0, null, 8));
        Assert.Throws<ArgumentException>(() => saved.MapSlice(0, 6, 8));

        Change(new JObject { ["text"] = original });
        var restored = Snapshot();
        Assert.Equal((0, 2), restored.MapSlice(0, 2, 5));
        Assert.Equal((3, 5), restored.MapSlice(3, null, 5));
        Assert.Equal((5, 8), saved.MapSlice(3, null, 8));
    }

    [Fact]
    public void AppliesSequentialUtf16EditsAndKeepsAdjacentSlicesDisjoint()
    {
        Open("🌄\r\nb\r\nc\r\nd");
        Change(Edit(0, 2, 0, 2, "\r\nline"), Edit(2, 0, 2, 0, "x\r\n"), Edit(3, 1, 3, 1, "\r\ny"));
        var current = Snapshot();
        Assert.Equal("🌄\r\nline\r\nx\r\nb\r\ny\r\nc\r\nd", current.Text);
        Assert.Equal((0, 2), current.MapSlice(0, 1, 7));
        Assert.Equal((2, 5), current.MapSlice(1, 2, 7));
        Assert.Equal((5, 7), current.MapSlice(2, null, 7));
        Change(Edit(5, 1, 5, 1, "\r\nz"));
        Assert.Equal((2, 5), Snapshot().MapSlice(1, 2, 8));
    }

    [Fact]
    public void RemovingOneOfTwoIdenticalLinesDoesNotStealItsNeighbour()
    {
        const string original = "a\nsame\nsame\nz";
        Open(original);
        Change(Edit(1, 0, 2, 0, ""));
        var deleted = Snapshot();
        Assert.Equal((1, 1), deleted.MapSlice(1, 2, 3));
        Assert.Equal((1, 2), deleted.MapSlice(2, 3, 3));
        Change(Edit(1, 0, 1, 0, "same\n"));
        Assert.Equal(original, Snapshot().Text);
        Assert.Equal((1, 2), Snapshot().MapSlice(1, 2, 4));
        Assert.Equal((1, 1), deleted.MapSlice(1, 2, 3));
    }

    [Fact]
    public void IncrementalInsertionBeforeAnOmittedIncludeBelongsToThePreviousPart()
    {
        Open("a\n  # include \"b\"\nc");
        Change(Edit(1, 0, 1, 0, "x\n"));
        Assert.Equal((0, 2), Snapshot().MapSlice(0, 1, 4));
        Assert.Equal((3, 4), Snapshot().MapSlice(2, null, 4));
    }

    [Fact]
    public void ClearingTheBufferCollapsesSlicesWithoutDroppingTheWholeDocument()
    {
        Open("a\nb\nc");
        Change(new JObject { ["text"] = "" });
        Assert.Equal((0, 0), Snapshot().MapSlice(0, 1, 1));
        Assert.Equal((0, 0), Snapshot().MapSlice(1, null, 1));
        Assert.Equal((0, 1), Snapshot().MapSlice(0, null, 1));
        Change(Edit(0, 0, 0, 0, "a\nb\nc"));
        Assert.Equal((1, 3), Snapshot().MapSlice(1, null, 3));
    }

    [Fact]
    public void AFullEditAndItsFollowUpDoNotDependOnWhenThePreviousRevisionWasRead()
    {
        foreach (bool queried in new[] { true, false })
        {
            Open("a\nb\nc");
            Change(new JObject { ["text"] = "// start\na\nb\nc" });
            if (queried) { Assert.Equal((2, 3), Snapshot().MapSlice(1, 2, 4)); }
            Change(Edit(2, 1, 2, 1, "\nmore"));
            Assert.Equal((2, 4), Snapshot().MapSlice(1, 2, 5));
        }
    }

    [Fact]
    public void FullSyncAndAnEditDoNotMixCarriageReturnAndLspLineCounts()
    {
        Open("a\rb\nc");
        Change(new JObject { ["text"] = "start\na\rb\nc" });
        Change(Edit(0, 5, 0, 5, "\nsecond"));
        Assert.Equal((4, 5), Snapshot().MapSlice(2, null, 5));
    }

    [Fact]
    public void FullReplacementRetainsAnEmptySliceAndCloseReleasesItsHistory()
    {
        Open("a\nb\nc\nd");
        Change(new JObject { ["text"] = "a\nd" });
        Assert.Equal((1, 1), Snapshot().MapSlice(1, 3, 2));
        Assert.Equal((1, 2), Snapshot().MapSlice(3, null, 2));
        Notify("textDocument/didClose");
        Open("a\nd");
        Assert.Equal((1, 2), Snapshot().MapSlice(1, 2, 2));
        Assert.Throws<ArgumentException>(() => Snapshot().MapSlice(1, 3, 2));
    }

    [Fact]
    public void DoesNotGuessInteriorBoundariesOfAnUnrelatedReplacement()
    {
        Open("a\nb\nc\nd");
        Change(new JObject { ["text"] = "a\nx\ny\nz\nd" });
        Assert.Equal((1, 4), Snapshot().MapSlice(1, 3, 5));
        Assert.Throws<ArgumentException>(() => Snapshot().MapSlice(1, 2, 5));
    }

    private ShaderDocumentSnapshot Snapshot() => Assert.Single(documents.CaptureOpenDocuments());
    private void Open(string text) => Notify("textDocument/didOpen", text);
    private void Change(params JObject[] changes) => Notify("textDocument/didChange", changes: new JArray(changes));

    private void Notify(string method, string? text = null, JArray? changes = null)
    {
        documents.ProcessClientMessage(new JObject
        {
            ["method"] = method,
            ["params"] = new JObject
            {
                ["textDocument"] = new JObject { ["uri"] = Uri, ["text"] = text, ["version"] = ++version },
                ["contentChanges"] = changes
            }
        });
    }

    private static JObject Edit(int line, int column, int last, int end, string text) => new()
    {
        ["text"] = text,
        ["range"] = new JObject
        {
            ["start"] = new JObject { ["line"] = line, ["character"] = column },
            ["end"] = new JObject { ["line"] = last, ["character"] = end }
        }
    };
}
