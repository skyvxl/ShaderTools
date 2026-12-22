using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Core.Protocol;

internal static class FormattingEdits
{
    // VS sends UTF-16 ranges. Capture the document before queuing work so a later
    // didChange cannot make us apply the range to a different snapshot.
    internal static async Task<LocalShaderResult> FormatAsync(JObject request, PositionEncodingConverter documents,
        string executable, Action<Process>? onStarted, CancellationToken token)
    {
        if (!Uri.TryCreate((string?)request.SelectToken("params.textDocument.uri"), UriKind.Absolute, out Uri file) ||
            !file.IsFile || documents.GetDocumentVersion(file.AbsoluteUri) is not int version ||
            documents.GetOpenText(file.AbsoluteUri) is not string text)
        {
            throw new InvalidOperationException("Open a shader before formatting it.");
        }

        if (file.LocalPath.EndsWith(".wgsl", StringComparison.OrdinalIgnoreCase))
        {
            return new LocalShaderResult(new JArray());
        }

        int? start = null, length = null;
        JToken? selection = null;
        if ((string?)request["method"] == "textDocument/rangeFormatting")
        {
            selection = request.SelectToken("params.range");
            if (!TryRange(text, selection, out int first, out int last))
            {
                throw new ArgumentException("Invalid shader formatting range.");
            }
            // VS includes the leading line break on paste. Including it in clang's
            // byte range can select the previous statement and the surrounding block.
            while (first < last && text[first] is '\r' or '\n') { first++; }
            while (last > first && text[last - 1] is '\r' or '\n') { last--; }
            if (first == last) { return new LocalShaderResult(new JArray()); }
            start = first;
            length = last - first;
        }
        string result = await Task.Run(() => ClangFormatter.FormatAsync(executable, file.LocalPath, text,
            token, start, length, onStarted), token).ConfigureAwait(false);
        if (documents.GetDocumentVersion(file.AbsoluteUri) != version || documents.GetOpenText(file.AbsoluteUri) != text)
        {
            throw new InvalidOperationException("The shader changed during formatting.");
        }

        JArray edits = new JArray();
        if (result != text)
        {
            edits.Add(CreateEdit(text, result));
            LimitToRange(edits, text, selection);
        }
        return new LocalShaderResult(edits);
    }

    // VS handles explicit Format Selection through ShaderFormatting. For LSP
    // range edits (including Paste), never rewrite code outside the request.
    // Reject the whole batch rather than applying a fragment of a replacement.
    internal static void LimitToRange(JArray edits, string text, JToken? selection)
    {
        if (selection == null || edits.Count == 0) { return; }
        if (!TryRange(text, selection, out int first, out int last) || first == last)
        {
            edits.Clear();
            return;
        }
        foreach (JToken edit in edits)
        {
            if (!TryRange(text, (edit as JObject)?["range"], out int start, out int end) || start < first || end > last)
            {
                edits.Clear();
                return;
            }
        }
    }

    private static bool TryRange(string text, JToken? range, out int start, out int end)
    {
        start = end = 0;
        return range is JObject obj && obj["start"] is JObject from && obj["end"] is JObject to &&
            PositionEncodingConverter.TryAbsoluteUtf16Offset(text, from, out start) &&
            PositionEncodingConverter.TryAbsoluteUtf16Offset(text, to, out end) && start <= end;
    }

    // The server can return all of clang-format's stdout even for a range request.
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
        if (original == formatted)
        {
            edits.Clear();
            return;
        }
        edits[0] = CreateEdit(original, formatted);
    }

    private static JObject CreateEdit(string original, string formatted)
    {
        int start = 0;
        int commonLength = Math.Min(original.Length, formatted.Length);
        while (start < commonLength && original[start] == formatted[start]) { start++; }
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
        return new JObject
        {
            ["range"] = new JObject
            {
                ["start"] = new JObject { ["line"] = first.Line, ["character"] = first.Column },
                ["end"] = new JObject { ["line"] = last.Line, ["character"] = last.Column },
            },
            ["newText"] = formatted.Substring(start, newEnd - start)
        };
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
