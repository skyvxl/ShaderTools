using ShaderTools.Core.Preprocessing;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ShaderTools.Core.Configuration;

/// <summary>GLSL compiler positions are logical. Editor snapshots and syntax-tree ranges are physical.</summary>
public static class ShaderLineDirectives
{
    private static string Splice(string text) => text.Replace("\\\r\n", "").Replace("\\\n", "").Replace("\\\r", "");

    public static bool ObservesLineNumbers(string text)
    {
        // Token pasting can construct either built-in without spelling its name in the file.
        string joined = Splice(text);
        if (!joined.Contains("__LINE__") && !joined.Contains("__FILE__") && !joined.Contains("##")) { return false; }
        string code = Regex.Replace(joined, @"//[^\r\n]*|/\*[\s\S]*?(?:\*/|\z)|""(?:[^""\\\r\n]|\\.)*""", " ");
        return Regex.IsMatch(code, @"\b__(?:LINE|FILE)__\b|##");
    }

    /// <summary>Blank complete directives for a separate compiler pass. Compare both reports before using its positions.</summary>
    public static string? PhysicalProbe(string text, bool allowIncludes = false)
    {
        if (ObservesLineNumbers(text)) { return null; }
        var numbers = new HashSet<string>(StringComparer.Ordinal);
        char[]? masked = null;
        int cursor = 0, line = 0;
        foreach (var directive in ShaderDirectives.Read(text))
        {
            if (directive.Name == "include" && !allowIncludes) { return null; }
            if (directive.Name is "define" or "undef")
            {
                var name = Regex.Match(directive.Argument, @"^\w+").Value;
                if (directive.Name == "define" && Regex.IsMatch(directive.Argument, @"^\w+\s+[0-9]+$")) { numbers.Add(name); }
                else { numbers.Remove(name); }
            }
            if (directive.Name != "line") { continue; }
            var args = Regex.Match(directive.Argument, @"^(\w+)(?:\s+(\w+|""[^""]+""))?$");
            bool Number(string value) => numbers.Contains(value) || Regex.IsMatch(value, @"^[0-9]+$");
            if (!args.Success || !Number(args.Groups[1].Value)) { return null; }
            string id = args.Groups[2].Value;
            if (id.Length > 0 && id[0] != '"' && !Number(id)) { return null; }

            if (!WholeDirective(text, directive, ref cursor, ref line, out int first, out int end)) { return null; }
            masked ??= text.ToCharArray();
            for (int i = first; i < end; i++)
            {
                if (masked[i] is not ('\r' or '\n')) { masked[i] = ' '; }
            }
        }
        return masked == null ? null : new string(masked);
    }

    // The directive reader strips comments. A spliced // or a block comment crossing
    // the boundary can change which line the compiler numbers next.
    private static bool WholeDirective(string text, ShaderDirective directive, ref int cursor, ref int line,
        out int first, out int end)
    {
        while (line < directive.Line) { Advance(text, ref cursor); line++; }
        first = cursor;
        while (line < directive.End.Line) { Advance(text, ref cursor); line++; }
        end = cursor + directive.End.Character;
        int previous = first - 2;
        if (previous >= 0 && text[previous] == '\r' && text[first - 1] == '\n') { previous--; }
        if (previous >= 0 && text[previous] == '\\') { return false; }

        string original = Splice(text.Substring(first, end - first));
        if (original.Contains("\n") || original.Contains("\r") || original.EndsWith("\\", StringComparison.Ordinal)) { return false; }
        string code = Regex.Replace(original, @"/\*.*?(?:\*/|(\z))|//.*", m => m.Groups[1].Success ? "/*" : " ");
        return code.TrimStart().StartsWith("#", StringComparison.Ordinal) && !code.Contains("/*");
    }

    private static void Advance(string text, ref int cursor)
    {
        while (cursor < text.Length)
        {
            char c = text[cursor++];
            if (c == '\n') { break; }
            if (c != '\r') { continue; }
            if (cursor < text.Length && text[cursor] == '\n') { cursor++; }
            break;
        }
    }

    public static int? Version(string text)
    {
        foreach (var directive in ShaderDirectives.Read(text))
        {
            if (directive.Name == "version") { return ReadVersion(directive.Argument); }
        }
        return null;
    }

    private static int? ReadVersion(string argument) =>
        int.TryParse(Regex.Match(argument, @"^[0-9]{3}\b").Value, NumberStyles.None, CultureInfo.InvariantCulture,
            out int version) ? version : null;

    /// <summary>Index zero-based compiler lines. Source IDs are lost, so a line may have multiple physical origins.</summary>
    public static Func<int, int[]>? LogicalLines(string text, int? version = null)
    {
        var segments = new List<(int Physical, int Logical, int Count)>();
        int depth = 0, first = 0, logical = 0, cursor = 0, sourceLine = 0;
        void AddSegment(int end)
        {
            if (first < end) { segments.Add((first, logical, end - first)); }
        }
        foreach (var directive in ShaderDirectives.Read(text))
        {
            switch (directive.Name)
            {
                case "version": version ??= ReadVersion(directive.Argument); break;
                case "if": case "ifdef": case "ifndef": depth++; break;
                case "endif": depth--; break;
                case "line":
                    if (depth != 0 || !WholeDirective(text, directive, ref cursor, ref sourceLine, out _, out _)) { return null; }
                    var match = Regex.Match(directive.Argument, @"^([1-9][0-9]*)(?:\s+[0-9]+)?$");
                    if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out int number)) { return null; }
                    AddSegment(directive.Line);
                    first = directive.End.Line + 1;
                    // Desktop GLSL before 3.30 numbers the directive itself instead of the next line.
                    logical = version is >= 110 and <= 150 ? number : number - 1;
                    break;
            }
        }
        int count = sourceLine + 1;
        for (int i = cursor; i < text.Length; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n'))) { count++; }
        }
        AddSegment(count);
        return line =>
        {
            if (line < 0) { return Array.Empty<int>(); }
            List<int>? matches = null;
            foreach (var segment in segments)
            {
                int delta = line - segment.Logical;
                if (delta >= 0 && delta < segment.Count) { (matches ??= []).Add(segment.Physical + delta); }
            }
            return matches?.ToArray() ?? Array.Empty<int>();
        };
    }

    public static bool TryMapLogicalLine(string text, int logicalLine, out int physicalLine)
    {
        var lines = LogicalLines(text)?.Invoke(logicalLine);
        physicalLine = lines is { Length: 1 } ? lines[0] : -1;
        return physicalLine >= 0;
    }
}
