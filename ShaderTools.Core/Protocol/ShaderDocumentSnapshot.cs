using Newtonsoft.Json.Linq;
using System;

namespace ShaderTools.Core.Protocol;

public sealed class ShaderDocumentSnapshot
{
    private readonly ShaderSourceLineMap? lines;

    public ShaderDocumentSnapshot(string uri, string text, int version) { Uri = uri; Text = text; Version = version; }
    private ShaderDocumentSnapshot(string uri, string text, int version, ShaderSourceLineMap? lines)
        : this(uri, text, version) { this.lines = lines; }

    public string Uri { get; }
    public string Text { get; }
    public int Version { get; }

    internal ShaderDocumentSnapshot Change(string updated, int version, JObject? range = null, string replacement = "") =>
        new(Uri, updated, version, ShaderSourceLineMap.Change(lines, Text, updated, range, replacement));

    /// <summary>Maps a zero-based, half-open catalog slice to the current buffer, including unsaved edits.</summary>
    public (int First, int End) MapSlice(int first, int? end, int currentLineCount)
    {
        if (first == 0 && end == null) { return (0, currentLineCount); }
        int count = lines?.OriginalCount ?? currentLineCount;
        if (first < 0 || first >= count || end <= first || end > count)
        {
            throw new ArgumentException($"The source slice for '{Uri}' is outside the file.");
        }
        int start = lines?.Map(first) ?? first;
        int stop = lines?.Map(end ?? count) ?? (end ?? currentLineCount);
        if (start < 0 || stop < start || stop > currentLineCount)
        {
            throw new ArgumentException($"Cannot track the source slice for '{Uri}' across this edit. Check the source line numbers.");
        }
        return (start, stop);
    }
}
