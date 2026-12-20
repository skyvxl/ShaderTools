using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ShaderTools.Core.Protocol;

// Keep one baseline and the current line boundaries. A snapshot never links to older revisions.
internal sealed class ShaderSourceLineMap
{
    private readonly string original;
    // original -> last full sync -> current. Each incremental edit replaces the
    // second table without forcing the first table to be built on the editor thread.
    private readonly int[]? tracked;
    private readonly Lazy<int[]>? inferred;

    private ShaderSourceLineMap(string original, Lazy<int[]>? inferred, int[] tracked)
    {
        this.original = original;
        this.inferred = inferred;
        this.tracked = tracked;
    }

    private ShaderSourceLineMap(string original, string current)
    {
        this.original = original;
        // Full sync is common. Only compare lines when a program actually uses a slice,
        // outside the synchronization lock and at most once per snapshot.
        inferred = new Lazy<int[]>(() => Compare(original, current));
    }

    internal int OriginalCount => (inferred?.Value ?? tracked!).Length - 1;

    internal int Map(int boundary)
    {
        int line = inferred?.Value[boundary] ?? boundary;
        return line < 0 || tracked == null ? line : tracked[line];
    }

    internal static ShaderSourceLineMap? Change(ShaderSourceLineMap? previous, string before, string after,
        JObject? range, string replacement)
    {
        if (before == after) { return previous; }
        string original = previous?.original ?? before;
        if (original == after) { return null; }
        if (range == null || after.Length == 0 || before.Length == 0) { return new ShaderSourceLineMap(original, after); }
        int first = (int)range["start"]!["line"]!;
        int last = (int)range["end"]!["line"]!;
        int column = (int)range["start"]!["character"]!;
        int added = replacement.Count(c => c == '\n');
        if (first == last && added == 0 && !replacement.Contains('\r')) { return previous; }

        // Exact insertion/deletion positions disambiguate identical adjacent lines.
        // Compare complex replacements and large buffers off the editor's message pump.
        // The relay's LSP line index counts LF, but shader slices also count bare CR.
        if ((first != last && replacement.Length != 0) || before.Length > 256 * 1024 ||
            Regex.IsMatch(before, @"\r(?!\n)") || Regex.IsMatch(replacement, @"\r(?!\n)"))
        {
            return new ShaderSourceLineMap(original, after);
        }
        int[] lines = previous?.tracked is { } tracked ? (int[])tracked.Clone()
            : Enumerable.Range(0, before.Count(c => c == '\n') + 2).ToArray();
        int delta = added - (last - first);
        int minimum = first + (column > 0 ? 1 : 0);
        bool beforeInclude = column == 0 && delta > 0 && PositionEncodingConverter.TryGetLine(before, first, out int start, out int length) &&
            IsInclude(before.Substring(start, length));
        for (int i = lines.Length - 1; i > 0; i--)
        {
            // Inserting into a previously deleted region (e.g. Undo) may recover its original lines.
            if (delta > 0 && lines[i] == first && lines[i - 1] == first)
            {
                return new ShaderSourceLineMap(original, after);
            }
            if (lines[i] > first || (beforeInclude && lines[i] == first))
            {
                lines[i] = Math.Max(minimum, lines[i] + delta);
            }
        }
        return new ShaderSourceLineMap(original, previous?.inferred, lines);
    }

    private static bool IsInclude(string line) => Regex.IsMatch(line, @"^[ \t]*#[ \t]*include\b");

    private static int[] Compare(string original, string current)
    {
        static string[] Lines(string s) => s.Replace("\r\n", "\n").Split('\r', '\n');
        string[] old = Lines(original);
        int[] boundaries = new int[old.Length + 1];
        if (current.Length == 0) { return boundaries; }
        string[] next = Lines(current);
        int a = 0, b = 0;
        var anchors = Anchors(old, next);
        anchors.Add((old.Length, next.Length));
        foreach (var anchor in anchors)
        {
            int x = anchor.Old, y = anchor.Next;
            while (a < x && b < y && old[a] == next[b]) { boundaries[a++] = b++; }
            while (a < x && b < y && old[x - 1] == next[y - 1]) { boundaries[x--] = y--; }
            if (a == x)
            {
                // New lines normally belong to the following slice. Keep an omitted
                // #include after any lines inserted immediately before it.
                boundaries[a] = a != 0 && (a == old.Length || IsInclude(old[a])) ? y : b;
            }
            else
            {
                boundaries[a] = b;
                boundaries[x] = y;
                for (int i = a + 1; i < x; i++)
                {
                    // A deleted block collapses. Unequal replacements cannot establish
                    // the location of a boundary strictly inside the replaced block.
                    boundaries[i] = b == y ? b : x - a == y - b ? b + i - a : -1;
                }
            }
            a = anchor.Old + 1;
            b = anchor.Next + 1;
        }
        return boundaries;
    }

    // Unchanged, unique lines (often #includes) separate independent edits in a full update.
    // If they move out of order, retain only the matching prefix and suffix.
    private static List<(int Old, int Next)> Anchors(string[] old, string[] next)
    {
        int start = 0, x = old.Length, y = next.Length;
        while (start < x && start < y && old[start] == next[start]) { start++; }
        while (start < x && start < y && old[x - 1] == next[y - 1]) { x--; y--; }
        if (x - start < 2 || y <= start || Math.Max(x, y) - start > 65536) { return []; }

        Dictionary<string, int> Unique(string[] lines, int end)
        {
            Dictionary<string, int> index = new(StringComparer.Ordinal);
            for (int i = start; i < end; i++) { index[lines[i]] = index.ContainsKey(lines[i]) ? -1 : i; }
            return index;
        }
        var oldIndex = Unique(old, x);
        var newIndex = Unique(next, y);
        List<(int Old, int Next)> result = [];
        for (int i = start; i < x; i++)
        {
            if (oldIndex[old[i]] != i || !newIndex.TryGetValue(old[i], out int j) || j < 0) { continue; }
            if (result.Count > 0 && result[result.Count - 1].Next >= j) { return []; }
            result.Add((i, j));
        }
        return result;
    }
}
