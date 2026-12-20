using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ShaderTools.Core.Protocol;

/// <summary>Translates physical lines between a shader source and the selected program. The relay owns column encoding.</summary>
public sealed class ShaderProgramProjection(ShaderProgramText program, string programUri)
{
    private readonly string programFile = new Uri(ClientFileUris.NormalizeDrive(programUri)).LocalPath;

    public static bool Handles(string method) => method is
        "textDocument/definition" or "textDocument/declaration" or "textDocument/typeDefinition" or
        "textDocument/implementation" or "textDocument/references" or "textDocument/documentHighlight" or
        "textDocument/hover" or "textDocument/signatureHelp" or "textDocument/completion" or "textDocument/inlayHint";

    public JObject? ProjectRequest(JObject original)
    {
        string method = (string?)original["method"] ?? "";
        if (!Handles(method) || FilePath(original.SelectToken("params.textDocument.uri")) is not string source) { return null; }

        var request = (JObject)original.DeepClone();
        request["params"]!["textDocument"]!["uri"] = programUri;
        if (method == "textDocument/inlayHint")
        {
            if (!HintRange(original, source, out _, out _)) { return null; }
            // A file can be split around other parts. Ask once, since shader-sense
            // only returns hints for calls wholly contained in the queried range.
            int tail = Math.Max(program.Text.LastIndexOf('\n'), program.Text.LastIndexOf('\r')) + 1;
            request["params"]!["range"] = new JObject
            {
                ["start"] = new JObject { ["line"] = 0, ["character"] = 0 },
                ["end"] = new JObject { ["line"] = program.LastLine, ["character"] = Encoding.UTF8.GetByteCount(program.Text.Substring(tail)) }
            };
        }
        else
        {
            if (Line(original.SelectToken("params.position")) is not int line ||
                !program.TryProjectForEditor(source, line, out int projected)) { return null; }
            request["params"]!["position"]!["line"] = projected;
        }
        return request;
    }

    public JObject RestoreReply(JObject original, JObject reply)
    {
        string method = (string?)original["method"] ?? "";
        if (!Handles(method) || reply["error"] != null || reply["result"] is not JToken result ||
            FilePath(original.SelectToken("params.textDocument.uri")) is not string source) { return reply; }

        switch (method)
        {
            case "textDocument/signatureHelp":
                break;
            case "textDocument/hover":
                if (result is JObject hover)
                {
                    if (!RestoreRange(hover["range"], source, out _)) { hover.Remove("range"); }
                    RestoreDocumentation(hover["contents"]);
                }
                break;
            case "textDocument/completion":
                if (Line(original.SelectToken("params.position")) is int line && program.TryProjectForEditor(source, line, out int anchor))
                {
                    RestoreCompletion(result, source, anchor);
                }
                else { reply["result"] = JValue.CreateNull(); }
                break;
            case "textDocument/documentHighlight":
                if (result is JArray highlights) { FilterLocations(highlights, h => RestoreRange(h["range"], source, out _)); }
                break;
            case "textDocument/inlayHint":
                if (result is JArray hints)
                {
                    if (HintRange(original, source, out var start, out var end))
                    {
                        Filter(hints, hint => RestoreHint(hint, source, start, end));
                    }
                    else { hints.Clear(); }
                }
                break;
            default:
                if (result is JArray locations) { FilterLocations(locations, item => RestoreLocation(item, source)); }
                else if (result is JObject target && !RestoreLocation(target, source)) { reply["result"] = JValue.CreateNull(); }
                break;
        }
        return reply;
    }

    private bool HintRange(JObject original, string source, out (int Line, int Byte) start, out (int Line, int Byte) end)
    {
        start = end = default;
        if (original.SelectToken("params.range") is not JObject range ||
            !Boundary(range["start"], out start) || !Boundary(range["end"], out end) ||
            start.CompareTo(end) >= 0) { return false; }
        return program.HasEditorLine(source, start.Line, end.Byte == 0 ? end.Line - 1 : end.Line);

        // Request columns are scalars, returned hint columns are UTF-8 bytes.
        // Only the two boundary lines need column conversion for filtering.
        bool Boundary(JToken? point, out (int Line, int Byte) boundary)
        {
            boundary = default;
            if (Line(point) is not int line || Column(point) is not int column) { return false; }
            if (column > 0 && program.TryProjectForEditor(source, line, out int projected))
            {
                if (!PositionEncodingConverter.TryScalarToUtf16(program.Text, projected, column, out int length) ||
                    !PositionEncodingConverter.TryGetLine(program.Text, projected, out int offset, out _)) { return false; }
                column = Encoding.UTF8.GetByteCount(program.Text.Substring(offset, length));
            }
            boundary = (line, column);
            return true;
        }
    }

    private bool RestoreHint(JObject hint, string source, (int Line, int Byte) start, (int Line, int Byte) end)
    {
        if (Line(hint["position"]) is not int anchor || Column(hint["position"]) is not int column ||
            !program.TryMap(anchor, out var file, out int line) || !SameFile(file, source) ||
            (line, column).CompareTo(start) < 0 || (line, column).CompareTo(end) >= 0 ||
            !program.TryProjectForEditor(file, line, out int selected) || selected != anchor) { return false; }
        hint["position"]!["line"] = line;
        ShaderMacroParameters.RestoreHint(program.Text, hint, anchor, column);
        if (hint["textEdits"] is JArray edits)
        {
            foreach (var edit in edits)
            {
                if (!RestoreEdit(edit, source, anchor)) { hint.Remove("textEdits"); break; }
            }
        }
        hint.Remove("data");
        if (hint["label"] is JArray labels)
        {
            foreach (var item in labels)
            {
                if (item is not JObject part) { continue; }
                part.Remove("command");
                if (part["location"] is JObject target && !RestoreLocation(target, source)) { part.Remove("location"); }
            }
        }
        return true;
    }

    private bool RestoreLocation(JObject location, string source)
    {
        bool link = location["targetUri"] != null;
        if (link && !RestoreRange(location["originSelectionRange"], source, out _)) { location.Remove("originSelectionRange"); }
        string uriField = link ? "targetUri" : "uri";
        if (!SameFile(FilePath(location[uriField]), programFile)) { return true; }
        if (!RestoreRange(location[link ? "targetRange" : "range"], null, out var file)) { return false; }
        if (link && location["targetSelectionRange"] != null &&
            !RestoreRange(location["targetSelectionRange"], file, out _)) { return false; }

        location[uriField] = new Uri(file).AbsoluteUri;
        return true;
    }

    private void RestoreCompletion(JToken result, string source, int anchor)
    {
        var list = result as JObject;
        var items = result as JArray ?? list?["items"] as JArray;
        if (items == null) { return; }
        var defaults = list?["itemDefaults"] as JObject;
        string filename = Path.GetFileName(programFile);
        bool validDefault = defaults?["editRange"] == null || RestoreEdit(defaults["editRange"], source, anchor);
        if (!validDefault) { defaults!.Remove("editRange"); }
        // Resolve data and command arguments are opaque. Do not send references to a virtual document to VS.
        bool ReferencesProgram(JToken? value) => value != null && value.ToString().IndexOf(filename, StringComparison.OrdinalIgnoreCase) >= 0;
        if (ReferencesProgram(defaults?["data"])) { defaults!.Remove("data"); }
        Filter(items, item =>
        {
            if (item["textEdit"] == null ? !validDefault : !RestoreEdit(item["textEdit"], source, anchor)) { return false; }
            if (ReferencesProgram(item["command"]) || ReferencesProgram(item["data"])) { return false; }
            if (item["additionalTextEdits"] is JArray edits)
            {
                foreach (var edit in edits)
                {
                    if (!RestoreEdit(edit, source, anchor)) { return false; }
                }
            }
            RestoreDocumentation(item["documentation"], filename);
            return true;
        });
    }

    private bool RestoreEdit(JToken? value, string source, int anchor)
    {
        if (value is not JObject edit) { return false; }
        if (edit["insert"] != null || edit["replace"] != null)
        {
            return RestoreRange(edit["insert"], source, out _, anchor) && RestoreRange(edit["replace"], source, out _, anchor);
        }
        return RestoreRange(edit["range"] ?? edit, source, out _, anchor);
    }

    private bool RestoreRange(JToken? value, string? expectedFile, out string file, int? editAnchor = null)
    {
        file = string.Empty;
        if (value is not JObject range || Line(range["start"]) is not int first || Line(range["end"]) is not int last ||
            !program.TryMapRange(first, last, out file, out int original) ||
            (expectedFile != null && !SameFile(expectedFile, file))) { return false; }

        if (editAnchor is int anchor)
        {
            if (!program.TryMapRange(Math.Min(first, anchor), Math.Max(last, anchor), out _, out _)) { return false; }
            // A physical edit to a repeated slice would affect more than one place in the program.
            for (int line = first; line <= last; line++)
            {
                if (!program.TryProject(file, original + (line - first), out int projected) || projected != line) { return false; }
            }
        }
        range["start"]!["line"] = original;
        range["end"]!["line"] = original + (last - first);
        return true;
    }

    // shader-sense also prints a one-based hover line and a zero-based completion location in Markdown.
    private void RestoreDocumentation(JToken? contents, string? filename = null)
    {
        var token = contents is JObject markup ? markup["value"] : contents;
        if (token?.Type != JTokenType.String) { return; }
        string original = (string)token!;
        string text = original;
        if (program.Text.Length <= NestedSignatureHelp.MaxSourceLength && text.StartsWith("```glsl\n", StringComparison.Ordinal))
        {
            int end = text.IndexOf("\n```", 8, StringComparison.Ordinal);
            if (end > 8 && end <= 4096)
            {
                string label = text.Substring(8, end - 8);
                if (label.IndexOf('(') != label.LastIndexOf('(') &&
                    NestedSignatureHelp.ReadDeclaration(label, program.Text)?["label"]?.Value<string>() is string corrected)
                {
                    text = text.Substring(0, 8) + corrected + text.Substring(end);
                }
            }
        }
        const string prefix = "Defined in this file, line ";
        if (text.IndexOf(prefix, StringComparison.Ordinal) >= 0)
        {
            text = Regex.Replace(text, @"(?m)^Defined in this file, line (\d+)(?=\r?$)", m =>
                int.TryParse(m.Groups[1].Value, out int line) && program.TryMap(line - 1, out string path, out int mapped)
                    ? $"Defined in {Path.GetFileName(path)}, line {mapped + 1}" : "");
        }
        if (filename != null && text.IndexOf(filename, StringComparison.Ordinal) >= 0)
        {
            text = Regex.Replace(text, "(?m)^" + Regex.Escape(filename) + @":(\d+):(\d+)(?=\r?$)", m =>
                int.TryParse(m.Groups[1].Value, out int line) && program.TryMap(line, out string path, out int mapped)
                    ? $"{Path.GetFileName(path)}:{mapped}:{m.Groups[2].Value}" : "");
        }
        if (text != original) { token.Replace(new JValue(text)); }
    }

    private static void FilterLocations(JArray items, Func<JObject, bool> restore)
    {
        var seen = new HashSet<JToken>(JToken.EqualityComparer);
        Filter(items, item => restore(item) && seen.Add(item));
    }

    private static void Filter(JArray items, Func<JObject, bool> keep)
    {
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is not JObject item || !keep(item)) { items.RemoveAt(i); }
        }
    }

    private static string? FilePath(JToken? token) =>
        token?.Type == JTokenType.String && Uri.TryCreate(ClientFileUris.NormalizeDrive((string)token!), UriKind.Absolute, out var file)
            && file.IsFile ? file.LocalPath : null;

    private static bool SameFile(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static int? Line(JToken? point) => Coordinate(point, "line");
    private static int? Column(JToken? point) => Coordinate(point, "character");
    private static int? Coordinate(JToken? point, string property) =>
        point is JObject obj && obj[property] is JValue { Type: JTokenType.Integer } value &&
        int.TryParse(value.ToString(), out int n) && n >= 0 ? n : null;
}
