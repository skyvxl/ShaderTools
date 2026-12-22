using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ShaderTools.Core.Preprocessing;

/// <summary>Lexes directive lines only; does not claim to evaluate compiler preprocessing.</summary>
public sealed class ShaderDirective
{
    internal ShaderDirective(string name, string argument, int line, int endLine, int endCharacter)
    {
        Name = name;
        Argument = argument;
        Line = line;
        End = (endLine, endCharacter);
    }
    public string Name { get; }
    public string Argument { get; }
    public int Line { get; }
    internal (int Line, int Character) End { get; }
    public string? IncludePath
    {
        get
        {
            if (Name != "include" || Argument.Length < 3)
            {
                return null;
            }

            char close = Argument[0] == '"' ? '"' : Argument[0] == '<' ? '>' : '\0';
            int end = close == '\0' ? -1 : Argument.IndexOf(close, 1);
            return end > 1 && string.IsNullOrWhiteSpace(Argument.Substring(end + 1)) ? Argument.Substring(1, end - 1) : null;
        }
    }
}

public static class ShaderDirectives
{
    public static (int Line, int Character) BranchPosition(string source, int line, int character)
    {
        foreach (var directive in Read(source))
        {
            if (directive.Line > line) { break; }
            if (line > directive.End.Line) { continue; }
            // shader-sense starts the branch at the end of the condition. The next line may open a nested branch.
            if (directive.Name is "if" or "ifdef" or "ifndef" or "elif" or "elifdef" or "elifndef" or "else")
            {
                return directive.End;
            }
            break;
        }
        return (line, character);
    }

    internal static bool MayHaveIncludes(string source)
    {
        // A splice can split the directive name or a comment delimiter. Check both
        // forms because older GLSL profiles may not splice lines.
        if (source.IndexOf('#') < 0) { return false; }
        if (HasInclude(source)) { return true; }
        if (!source.Contains("\\\n") && !source.Contains("\\\r")) { return false; }
        return HasInclude(Regex.Replace(source, @"\\(?:\r\n|[\r\n])", ""));
    }

    // Scan the assembled source once without allocating a line or directive per
    // match. Accept any #include, including macro arguments and inactive branches.
    private static bool HasInclude(string text)
    {
        if (!text.Contains("include")) { return false; }
        bool afterHash = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i + 1 < text.Length && text[i + 1] is not ('\n' or '\r')) { i++; }
                afterHash = false;
                continue;
            }
            if (c == '/' && next == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) { return true; } // Incomplete comment while typing.
                i = end + 1;
                continue;
            }
            if (c is '\r' or '\n') { afterHash = false; continue; }
            if (char.IsWhiteSpace(c)) { continue; }
            if (afterHash && string.CompareOrdinal(text, i, "include", 0, 7) == 0 &&
                (i + 7 == text.Length || !(char.IsLetterOrDigit(text[i + 7]) || text[i + 7] == '_'))) { return true; }
            afterHash = c == '#';
            if (c != '"') { continue; }
            while (++i < text.Length && text[i] is not ('"' or '\n' or '\r'))
            {
                if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\') { i++; }
            }
        }
        return false;
    }

    public static IEnumerable<ShaderDirective> Read(string source)
    {
        using StringReader reader = new StringReader(source);
        bool blockComment = false;
        string? line;
        StringBuilder logical = new StringBuilder();
        int lineNumber = -1, startLine = 0;
        while ((line = reader.ReadLine()) != null)
        {
            lineNumber++;
            if (logical.Length == 0)
            {
                startLine = lineNumber;
            }

            bool quoted = false;
            StringBuilder clean = new StringBuilder();
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                char next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (blockComment)
                {
                    if (c == '*' && next == '/') { blockComment = false; i++; _=clean.Append(' '); }
                    continue;
                }
                if (!quoted && c == '/' && next == '/')
                {
                    break;
                }

                if (!quoted && c == '/' && next == '*') { blockComment = true; i++; _=clean.Append(' '); continue; }
                _=clean.Append(c);
                if (quoted && c == '\\' && next != '\0') { _=clean.Append(next); i++; continue; }
                if (c == '"')
                {
                    quoted = !quoted;
                }
            }
            string part = clean.ToString().TrimEnd();
            bool continued = part.EndsWith("\\", StringComparison.Ordinal);
            _=logical.Append(continued ? part.Substring(0, part.Length - 1) : part);
            if (continued)
            {
                continue;
            }

            string text = logical.ToString().TrimStart(); _=logical.Clear();
            if (!text.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            text = text.Substring(1).TrimStart();
            int nameEnd = 0;
            while (nameEnd < text.Length && (char.IsLetter(text[nameEnd]) || text[nameEnd] == '_'))
            {
                nameEnd++;
            }

            if (nameEnd == 0)
            {
                continue;
            }

            yield return new ShaderDirective(text.Substring(0, nameEnd), text.Substring(nameEnd).Trim(), startLine, lineNumber, line.Length);
        }
    }
}
