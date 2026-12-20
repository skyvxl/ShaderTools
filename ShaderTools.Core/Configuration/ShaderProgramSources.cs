using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Preprocessing;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ShaderTools.Core.Configuration;

public sealed class ShaderProgramSources
{
    private const int MaximumParts = 256;
    private const int MaximumCharacters = 4 * 1024 * 1024;
    private readonly SourcePart[] parts;

    private ShaderProgramSources(SourcePart[] parts, string[] files)
    {
        this.parts = parts;
        Files = Array.AsReadOnly(files);
    }

    /// <summary>Distinct absolute paths in their first occurrence order.</summary>
    public IReadOnlyList<string> Files { get; }

    public int Count => parts.Length;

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
                slice.Properties().All(property => property.Name is "file" or "fromLine" or "toLine"))
            {
                int fromLine = ReadLineNumber(slice["fromLine"]) ?? 1;
                int? toLine = ReadLineNumber(slice["toLine"]);
                if (toLine < fromLine) { throw new ArgumentException("The end of a shader source slice precedes its start.", nameof(sources)); }
                part = new SourcePart(ResolvePath(slice.Value<string>("file"), directory), null, fromLine, toLine);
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
            else if (part.FromLine == 1 && part.ToLine == null)
            {
                result.Add(part.FilePath);
            }
            else
            {
                JObject slice = new JObject { ["file"] = part.FilePath, ["fromLine"] = part.FromLine };
                if (part.ToLine is int toLine) { slice["toLine"] = toLine; }
                result.Add(slice);
            }
        }
        return result;
    }

    /// <summary>Joins whole lines in recipe order using one captured snapshot per source file.</summary>
    public ShaderProgramText Compose(Func<string, string> readSource)
    {
        if (readSource == null) { throw new ArgumentNullException(nameof(readSource)); }

        var files = new Dictionary<string, (string Text, List<int> Lines)>(StringComparer.OrdinalIgnoreCase);
        List<(int Line, int Count, string FilePath, int SourceLine)> origins = [];
        StringBuilder assembled = new StringBuilder();
        int totalInput = 0, outputSize = 0, line = 0;
        bool previousEndsInLineBreak = false;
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
                text = readSource(part.FilePath) ?? throw new ArgumentException($"No text was supplied for '{part.FilePath}'.", nameof(readSource));
                AddCharacters(ref totalInput, text.Length);
                lines = GetLineStarts(text);
                files.Add(part.FilePath, (text, lines));
            }

            int lastLine = part.ToLine ?? lines.Count;
            if (lastLine > lines.Count || part.FromLine > lastLine)
            {
                throw new ArgumentException($"The source slice for '{part.FilePath}' is outside the file.");
            }
            int start = lines[part.FromLine - 1];
            int end = lastLine < lines.Count ? lines[lastLine] : text.Length;
            bool endsInLineBreak = end > start && IsLineBreak(text[end - 1]);

            if (index != 0)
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

            int selectedLines = lastLine - part.FromLine + 1;
            int newlines = lastLine < lines.Count ? selectedLines : selectedLines - 1;
            int mappedLines = selectedLines;
            // A trailing EOF line belongs to the next part when it starts at that position.
            if (index + 1 < parts.Length && endsInLineBreak && newlines < selectedLines) { mappedLines--; }
            if (part.FilePath != null) { origins.Add((line, mappedLines, part.FilePath, part.FromLine - 1)); }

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

    private sealed class SourcePart(string? filePath, string? text, int fromLine, int? toLine)
    {
        public string? FilePath { get; } = filePath;
        public string? Text { get; } = text;
        public int FromLine { get; } = fromLine;
        public int? ToLine { get; } = toLine;
    }
}

public sealed class ShaderProgramText
{
    private readonly (int Line, int Count, string FilePath, int SourceLine)[] origins;

    internal ShaderProgramText(string text, (int Line, int Count, string FilePath, int SourceLine)[] origins, int lastLine)
    {
        Text = text;
        LastLine = lastLine;
        this.origins = origins;
        HasLineDirectives = ShaderDirectives.Read(text).Any(directive => directive.Name == "line");
    }

    public string Text { get; }
    internal int LastLine { get; }

    /// <summary>Compiler diagnostics may use logical lines even though TryMap uses physical lines.</summary>
    public bool HasLineDirectives { get; }

    /// <summary>A second diagnostic pass can recover physical positions when the server omits #line source IDs.</summary>
    public string? PhysicalLineProbe()
    {
        if (!HasLineDirectives || Text.Contains("__LINE__") || Text.Contains("__FILE__") || Text.Contains("##")) { return null; }
        var masked = Text.ToCharArray();
        int cursor = 0, line = 0;
        foreach (var directive in ShaderDirectives.Read(Text))
        {
            if (directive.Name == "include") { return null; }
            if (directive.Name != "line") { continue; }
            if (directive.Line != directive.End.Line) { return null; }
            while (line < directive.Line)
            {
                char ch = Text[cursor++];
                if (ch != '\n' && ch != '\r') { continue; }
                if (ch == '\r' && cursor < Text.Length && Text[cursor] == '\n') { cursor++; }
                line++;
            }
            string original = Text.Substring(cursor, directive.End.Character);
            if (!Regex.IsMatch(original, @"^[ \t]*#[ \t]*line[ \t]+[0-9]+(?:[ \t]+[0-9]+)?[ \t]*(?://.*)?$")) { return null; }
            for (int i = 0; i < original.Length; i++) { masked[cursor + i] = ' '; }
        }
        return new string(masked);
    }

    public bool Contains(string absoluteFilePath) =>
        origins.Any(origin => string.Equals(origin.FilePath, absoluteFilePath, StringComparison.OrdinalIgnoreCase));

    // Subtract every other occurrence of the same source lines. One copy can be
    // inactive while another copy in the same program is still in use.
    internal IEnumerable<(int Line, int Count, string FilePath, int SourceLine)> UniqueSlices()
    {
        foreach (var part in origins)
        {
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

    internal bool HasUniqueLine(string filePath, int firstLine, int lastLine)
    {
        // A line's multiplicity changes only at the start or just after the end of a slice.
        if (TryProject(filePath, firstLine, out _)) { return true; }
        bool Unique(int line) => line > firstLine && line <= lastLine && TryProject(filePath, line, out _);
        foreach (var origin in origins)
        {
            if (string.Equals(origin.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                (Unique(origin.SourceLine) || Unique(origin.SourceLine + origin.Count))) { return true; }
        }
        return false;
    }

    /// <summary>Projects a zero-based file line only when it occurs exactly once in the program.</summary>
    public bool TryProject(string absoluteFilePath, int sourceLine, out int programLine)
    {
        programLine = -1;
        foreach (var origin in origins)
        {
            if (sourceLine < origin.SourceLine || sourceLine - origin.SourceLine >= origin.Count ||
                !string.Equals(origin.FilePath, absoluteFilePath, StringComparison.OrdinalIgnoreCase)) { continue; }
            if (programLine >= 0)
            {
                programLine = -1;
                return false;
            }
            programLine = origin.Line + (sourceLine - origin.SourceLine);
        }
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
