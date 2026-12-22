using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Preprocessing;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ShaderTools.Core.Configuration;

/// <summary>One catalog part whose source lines also occur elsewhere in the program.</summary>
public sealed class ShaderSourceOccurrence
{
    internal ShaderSourceOccurrence(string path, int index, int from, int? to, bool preferred)
    {
        FilePath = path;
        Index = index;
        FromLine = from;
        ToLine = to;
        Preferred = preferred;
    }

    public string FilePath { get; }
    public int Index { get; }
    public int FromLine { get; }
    public int? ToLine { get; }
    public bool Preferred { get; }
}

public sealed class ShaderProgramSources
{
    private const int MaximumParts = 256;
    private const int MaximumCharacters = 4 * 1024 * 1024;
    private readonly SourcePart[] parts;

    private ShaderProgramSources(SourcePart[] parts, string[] files)
    {
        this.parts = parts;
        Files = Array.AsReadOnly(files);
        var repeated = new List<ShaderSourceOccurrence>();
        var preferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.FilePath == null) { continue; }
            if (part.Preferred && !preferences.Add(part.FilePath))
            {
                throw new ArgumentException($"Only one occurrence of '{part.FilePath}' can be preferred.");
            }
            if (parts.Any(other => other != part &&
                string.Equals(other.FilePath, part.FilePath, StringComparison.OrdinalIgnoreCase) &&
                part.FromLine <= (other.ToLine ?? int.MaxValue) && other.FromLine <= (part.ToLine ?? int.MaxValue)))
            {
                repeated.Add(new ShaderSourceOccurrence(part.FilePath, i, part.FromLine, part.ToLine, part.Preferred));
            }
            else if (part.Preferred)
            {
                throw new ArgumentException($"Only overlapping slices of '{part.FilePath}' can be preferred.");
            }
        }
        RepeatedParts = repeated.AsReadOnly();
    }

    /// <summary>Distinct absolute paths in their first occurrence order.</summary>
    public IReadOnlyList<string> Files { get; }

    public int Count => parts.Length;

    public IReadOnlyList<ShaderSourceOccurrence> RepeatedParts { get; }

    public ShaderProgramSources WithPreferredPart(string filePath, int? index)
    {
        var copies = RepeatedParts.Where(p => string.Equals(p.FilePath, filePath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (copies.Length == 0 || (index.HasValue && !copies.Any(p => p.Index == index)))
        {
            throw new ArgumentException("Choose a repeated source part of the selected file.", nameof(index));
        }
        if (copies.FirstOrDefault(p => p.Preferred)?.Index == index) { return this; }
        var updated = (SourcePart[])parts.Clone();
        foreach (var copy in copies)
        {
            updated[copy.Index] = new SourcePart(copy.FilePath, null, copy.FromLine, copy.ToLine, copy.Index == index);
        }
        return new ShaderProgramSources(updated, Files.ToArray());
    }

    public static ShaderProgramSources Parse(JArray sources, string baseDirectory, string entryFile)
    {
        if (sources == null || sources.Count == 0 || sources.Count > MaximumParts)
        {
            throw new ArgumentException($"Specify between 1 and {MaximumParts} shader sources.", nameof(sources));
        }

        string directory = ResolvePath(baseDirectory, Directory.GetCurrentDirectory());
        string entryPath = ResolvePath(entryFile, null);
        List<SourcePart> parts = [];
        List<string> files = [];
        HashSet<string> uniqueFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int characters = 0;
        foreach (JToken item in sources)
        {
            SourcePart part;
            if (item.Type == JTokenType.String)
            {
                part = new SourcePart(ResolvePath(item.Value<string>(), directory), null, 1, null);
            }
            else if (item is JObject obj && obj.Count == 1 && obj["text"]?.Type == JTokenType.String)
            {
                string text = obj.Value<string>("text")!;
                if (text.Length == 0) { throw new ArgumentException("Generated shader source is empty.", nameof(sources)); }
                part = new SourcePart(null, text, 1, null);
            }
            else if (item is JObject slice && slice["file"]?.Type == JTokenType.String &&
                slice.Properties().All(property => property.Name is "file" or "fromLine" or "toLine" or "preferred"))
            {
                if (slice["preferred"] is { Type: not JTokenType.Boolean })
                {
                    throw new ArgumentException("The preferred flag must be a boolean.", nameof(sources));
                }
                int fromLine = ReadLineNumber(slice["fromLine"]) ?? 1;
                int? toLine = ReadLineNumber(slice["toLine"]);
                if (toLine < fromLine) { throw new ArgumentException("The end of a shader source slice precedes its start.", nameof(sources)); }
                part = new SourcePart(ResolvePath(slice.Value<string>("file"), directory), null, fromLine, toLine, (bool?)slice["preferred"] == true);
            }
            else
            {
                throw new ArgumentException($"Shader source {parts.Count + 1} must be a file path, file slice or generated text.", nameof(sources));
            }

            AddCharacters(ref characters, (part.FilePath ?? part.Text!).Length);
            if (part.FilePath != null && uniqueFiles.Add(part.FilePath)) { files.Add(part.FilePath); }
            parts.Add(part);
        }

        if (!uniqueFiles.Contains(entryPath)) { throw new ArgumentException("Shader sources must include the entry file.", nameof(sources)); }
        return new ShaderProgramSources(parts.ToArray(), files.ToArray());
    }

    public JArray ToJson()
    {
        JArray result = [];
        foreach (SourcePart part in parts)
        {
            if (part.FilePath == null)
            {
                result.Add(new JObject { ["text"] = part.Text });
            }
            else if (part.FromLine == 1 && part.ToLine == null && !part.Preferred)
            {
                result.Add(part.FilePath);
            }
            else
            {
                JObject slice = new JObject { ["file"] = part.FilePath, ["fromLine"] = part.FromLine };
                if (part.ToLine is int toLine) { slice["toLine"] = toLine; }
                if (part.Preferred) { slice["preferred"] = true; }
                result.Add(slice);
            }
        }
        return result;
    }

    /// <summary>Joins whole lines in recipe order using one captured snapshot per source file.</summary>
    public ShaderProgramText Compose(Func<string, string> readSource, IReadOnlyDictionary<string, ShaderDocumentSnapshot>? buffers = null)
    {
        if (readSource == null) { throw new ArgumentNullException(nameof(readSource)); }

        var files = new Dictionary<string, (string Text, List<int> Lines)>(StringComparer.OrdinalIgnoreCase);
        List<(int Line, int Count, string FilePath, int SourceLine, bool Preferred)> origins = [];
        StringBuilder assembled = new StringBuilder();
        int totalInput = 0, outputSize = 0, line = 0;
        bool previousEndsInLineBreak = false, hasPart = false;
        for (int index = 0; index < parts.Length; index++)
        {
            SourcePart part = parts[index];
            string text;
            List<int> lines;
            if (part.FilePath == null)
            {
                text = part.Text!;
                lines = GetLineStarts(text);
            }
            else if (files.TryGetValue(part.FilePath, out var cached))
            {
                (text, lines) = cached;
            }
            else
            {
                text = buffers != null && buffers.TryGetValue(part.FilePath, out var buffer)
                    ? buffer.Text
                    : readSource(part.FilePath) ?? throw new ArgumentException($"No text was supplied for '{part.FilePath}'.", nameof(readSource));
                AddCharacters(ref totalInput, text.Length);
                lines = GetLineStarts(text);
                files.Add(part.FilePath, (text, lines));
            }

            int firstLine = part.FromLine - 1, lastLine = part.ToLine ?? lines.Count;
            if ((firstLine != 0 || part.ToLine != null) && part.FilePath != null &&
                buffers != null && buffers.TryGetValue(part.FilePath, out var snapshot))
            {
                (firstLine, lastLine) = snapshot.MapSlice(firstLine, part.ToLine, lines.Count);
                if (firstLine == lastLine) { continue; }
            }
            if (lastLine > lines.Count || firstLine >= lastLine)
            {
                throw new ArgumentException($"The source slice for '{part.FilePath}' is outside the file.");
            }
            int start = lines[firstLine];
            int end = lastLine < lines.Count ? lines[lastLine] : text.Length;
            bool endsInLineBreak = end > start && IsLineBreak(text[end - 1]);

            if (hasPart)
            {
                bool endsInCr = assembled.Length != 0 && assembled[assembled.Length - 1] == '\r';
                // Prevent a CR at the old part boundary from consuming the next part's leading LF.
                if (endsInCr && (!previousEndsInLineBreak || (end > start && text[start] == '\n')))
                {
                    AddCharacters(ref outputSize, 1);
                    assembled.Append('\n');
                }
                if (!previousEndsInLineBreak)
                {
                    AddCharacters(ref outputSize, 1);
                    assembled.Append('\n');
                    line++;
                }
            }

            hasPart = true;
            int selectedLines = lastLine - firstLine;
            int newlines = lastLine < lines.Count ? selectedLines : selectedLines - 1;
            // Transfer a shared EOF only once the next part survives edits to its slice.
            if (origins.Count > 0)
            {
                var previous = origins[origins.Count - 1];
                if (previous.Line + previous.Count > line)
                {
                    previous.Count--;
                    origins[origins.Count - 1] = previous;
                }
            }
            if (part.FilePath != null) { origins.Add((line, selectedLines, part.FilePath, firstLine, part.Preferred)); }

            AddCharacters(ref outputSize, end - start);
            assembled.Append(text, start, end - start);
            line += newlines;
            previousEndsInLineBreak = endsInLineBreak;
        }

        return new ShaderProgramText(assembled.ToString(), origins.ToArray(), line);
    }

    private static int? ReadLineNumber(JToken? value)
    {
        if (value == null) { return null; }
        if (value.Type == JTokenType.Integer && int.TryParse(value.ToString(Formatting.None),
            NumberStyles.None, CultureInfo.InvariantCulture, out int line) && line > 0) { return line; }
        throw new ArgumentException("Shader source slice lines must be positive integers.");
    }

    private static string ResolvePath(string? path, string? directory)
    {
        if (string.IsNullOrWhiteSpace(path) || path!.Length > MaximumCharacters || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new ArgumentException("Shader source paths must be valid, nonempty file paths.");
        }

        try
        {
            string root = Path.GetPathRoot(path) ?? string.Empty;
            if (Path.DirectorySeparatorChar == '\\' && root.Length is 1 or 2)
            {
                throw new ArgumentException("Expected a fully qualified shader source path.");
            }
            string[] segments = path.Substring(root.Length).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            char[] invalidNameCharacters = Path.GetInvalidFileNameChars();
            if (segments.Any(segment => segment.IndexOfAny(invalidNameCharacters) >= 0))
            {
                throw new ArgumentException("Shader source paths must contain valid file names.");
            }
            if (root.Length != 0) { return Path.GetFullPath(path); }
            if (directory == null) { throw new ArgumentException("Expected an absolute shader source path."); }
            return Path.GetFullPath(Path.Combine(directory, path));
        }
        catch (Exception exception) when (exception is NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("Shader source paths must be valid file paths.", exception);
        }
    }

    private static void AddCharacters(ref int total, int count)
    {
        if (count > MaximumCharacters - total) { throw new ArgumentException("Shader program source exceeds the size limit."); }
        total += count;
    }

    private static List<int> GetLineStarts(string text)
    {
        List<int> starts = [0];
        for (int index = 0; index < text.Length; index++)
        {
            if (!IsLineBreak(text[index])) { continue; }
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n') { index++; }
            starts.Add(index + 1);
        }
        return starts;
    }

    private static bool IsLineBreak(char character) => character is '\r' or '\n';

    private sealed class SourcePart(string? filePath, string? text, int fromLine, int? toLine, bool preferred = false)
    {
        public string? FilePath { get; } = filePath;
        public string? Text { get; } = text;
        public int FromLine { get; } = fromLine;
        public int? ToLine { get; } = toLine;
        public bool Preferred { get; } = preferred;
    }
}

public sealed class ShaderProgramText
{
    private readonly (int Line, int Count, string FilePath, int SourceLine, bool Preferred)[] origins;

    internal ShaderProgramText(string text, (int Line, int Count, string FilePath, int SourceLine, bool Preferred)[] origins, int lastLine)
    {
        Text = text;
        LastLine = lastLine;
        this.origins = origins;
        HasLineDirectives = ShaderDirectives.Read(text).Any(directive => directive.Name == "line");
        MayHaveIncludes = ShaderDirectives.MayHaveIncludes(text);
    }

    public string Text { get; }
    internal int LastLine { get; }

    /// <summary>Compiler diagnostics may use logical lines even though TryMap uses physical lines.</summary>
    public bool HasLineDirectives { get; }

    /// <summary>Even an unresolved or conditional include can change outside the assembled text.</summary>
    public bool MayHaveIncludes { get; }

    /// <summary>A second diagnostic pass can recover physical positions when the server omits #line source IDs.</summary>
    public string? PhysicalLineProbe(bool allowIncludes = false) =>
        HasLineDirectives ? ShaderLineDirectives.PhysicalProbe(Text, allowIncludes) : null;

    public bool Contains(string absoluteFilePath) =>
        origins.Any(origin => string.Equals(origin.FilePath, absoluteFilePath, StringComparison.OrdinalIgnoreCase));

    // Subtract every other occurrence of the same source lines. One copy can be
    // inactive while another copy in the same program is still in use.
    internal IEnumerable<(int Line, int Count, string FilePath, int SourceLine)> EditorSlices()
    {
        foreach (var part in origins)
        {
            if (part.Preferred)
            {
                yield return (part.Line, part.Count, part.FilePath, part.SourceLine);
                continue;
            }
            int first = part.SourceLine;
            int end = first + part.Count;
            var overlaps = origins.Where(other => other.Line != part.Line &&
                other.SourceLine < end && other.SourceLine + other.Count > part.SourceLine &&
                string.Equals(other.FilePath, part.FilePath, StringComparison.OrdinalIgnoreCase));
            foreach (var other in overlaps.OrderBy(other => other.SourceLine))
            {
                if (first < other.SourceLine)
                {
                    yield return (part.Line + first - part.SourceLine, other.SourceLine - first, part.FilePath, first);
                }
                first = Math.Max(first, other.SourceLine + other.Count);
                if (first >= end) { break; }
            }
            if (first < end) { yield return (part.Line + first - part.SourceLine, end - first, part.FilePath, first); }
        }
    }

    internal bool HasEditorLine(string filePath, int firstLine, int lastLine)
    {
        // A line's multiplicity changes only at the start or just after the end of a slice.
        if (firstLine > lastLine) { return false; }
        if (TryProjectForEditor(filePath, firstLine, out _)) { return true; }
        bool Visible(int line) => line > firstLine && line <= lastLine && TryProjectForEditor(filePath, line, out _);
        foreach (var origin in origins)
        {
            if (string.Equals(origin.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                (Visible(origin.SourceLine) || Visible(origin.SourceLine + origin.Count))) { return true; }
        }
        return false;
    }

    /// <summary>Projects a zero-based file line only when it occurs exactly once in the program.</summary>
    public bool TryProject(string absoluteFilePath, int sourceLine, out int programLine) =>
        Project(absoluteFilePath, sourceLine, false, out programLine);

    // Choosing an occurrence disambiguates a read. A text edit would still affect all copies.
    internal bool TryProjectForEditor(string path, int line, out int projected) =>
        Project(path, line, true, out projected);

    private bool Project(string absoluteFilePath, int sourceLine, bool allowPreference, out int programLine)
    {
        programLine = -1;
        bool ambiguous = false;
        foreach (var origin in origins)
        {
            if (sourceLine < origin.SourceLine || sourceLine - origin.SourceLine >= origin.Count ||
                !string.Equals(origin.FilePath, absoluteFilePath, StringComparison.OrdinalIgnoreCase)) { continue; }
            ambiguous |= programLine >= 0;
            programLine = origin.Line + (sourceLine - origin.SourceLine);
            if (allowPreference && origin.Preferred) { return true; }
        }
        if (ambiguous) { programLine = -1; }
        return programLine >= 0;
    }

    /// <summary>Maps a physical line. UTF-16 columns are unchanged for the mapped source line.</summary>
    public bool TryMap(int zeroBasedLine, out string filePath, out int sourceLine) =>
        TryMapRange(zeroBasedLine, zeroBasedLine, out filePath, out sourceLine);

    /// <summary>Maps an inclusive, zero-based range contained entirely within one source part.</summary>
    public bool TryMapRange(int firstLine, int lastLine, out string filePath, out int firstSourceLine)
    {
        filePath = string.Empty;
        firstSourceLine = -1;
        if (lastLine < firstLine) { return false; }
        foreach (var origin in origins)
        {
            if (firstLine < origin.Line) { break; }
            if (lastLine - origin.Line >= origin.Count) { continue; }
            filePath = origin.FilePath;
            firstSourceLine = origin.SourceLine + (firstLine - origin.Line);
            return true;
        }
        return false;
    }
}
