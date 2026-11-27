using Newtonsoft.Json.Linq;
using System;

namespace ShaderTools.Core.Protocol;

internal static class FormattingEdits
{
    // shader-sense 1.6.2 returns all of clang-format's stdout even for a range request.
    // Replacing the entire buffer on paste can move the viewport and invalidate tracking points.
    internal static void TrimWholeDocumentEdit(JArray edits, string original)
    {
        if (edits.Count != 1 || edits[0] is not JObject edit || edit["newText"]?.Type != JTokenType.String ||
            edit["range"] is not JObject range || (int?)range.SelectToken("start.line") != 0 ||
            (int?)range.SelectToken("start.character") != 0 || range["end"] is not JObject end)
        {
            return;
        }

        var eof = PositionAt(original, original.Length);
        // The bundled server can report EOF one line or column beyond the last character.
        if ((int?)end["line"] is not int line || (int?)end["character"] is not int column ||
            line < eof.Line || (line == eof.Line && column < eof.Column))
        {
            return;
        }

        string formatted = edit.Value<string>("newText")!;
        int start = 0;
        int commonLength = Math.Min(original.Length, formatted.Length);
        while (start < commonLength && original[start] == formatted[start]) { start++; }
        if (start == original.Length && start == formatted.Length)
        {
            edits.Clear();
            return;
        }
        if (SplitsPair(original, start) || SplitsPair(formatted, start)) { start--; }

        int oldEnd = original.Length, newEnd = formatted.Length;
        while (oldEnd > start && newEnd > start && original[oldEnd - 1] == formatted[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        if (SplitsPair(original, oldEnd) || SplitsPair(formatted, newEnd)) { oldEnd++; newEnd++; }

        var first = PositionAt(original, start);
        var last = PositionAt(original, oldEnd);
        range["start"] = new JObject { ["line"] = first.Line, ["character"] = first.Column };
        range["end"] = new JObject { ["line"] = last.Line, ["character"] = last.Column };
        edit["newText"] = formatted.Substring(start, newEnd - start);
    }

    private static bool SplitsPair(string text, int offset) =>
        offset > 0 && offset < text.Length &&
        ((text[offset - 1] == '\r' && text[offset] == '\n') || char.IsSurrogatePair(text, offset - 1));

    private static (int Line, int Column) PositionAt(string text, int offset)
    {
        int line = 0, start = 0;
        for (int index = 0; index < offset; index++)
        {
            if (text[index] == '\r' || text[index] == '\n')
            {
                if (text[index] == '\r' && index + 1 < offset && text[index + 1] == '\n') { index++; }
                line++;
                start = index + 1;
            }
        }
        return (line, offset - start);
    }
}
