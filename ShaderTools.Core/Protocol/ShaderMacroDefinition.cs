using Newtonsoft.Json.Linq;
using ShaderTools.Core.Editor;
using ShaderTools.Core.Preprocessing;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Core.Protocol;

/// <summary>Recover GLSL calls in macro bodies from the compiler's active document symbols.</summary>
public static class ShaderMacroDefinition
{
    public static async Task<JObject> RequestAsync(JObject request, PositionEncodingConverter documents,
        Func<JObject, CancellationToken, Task<JObject>> send, CancellationToken token, string? program = null)
    {
        long generation = documents.DocumentGeneration;
        var primary = send(request, token);
        if (generation != documents.DocumentGeneration ||
            (string?)request.SelectToken("params.textDocument.uri") is not string uri ||
            (program ?? documents.GetOpenText(uri)) is not string source || source.Length > 256 * 1024 ||
            (int?)request.SelectToken("params.position.line") is not int line || line < 0 ||
            (int?)request.SelectToken("params.position.character") is not int column || column < 0 ||
            ReadCall(source, line, column) is not { } call) { return await primary.ConfigureAwait(false); }

        // Only macro calls need a second query. Send it in the same server batch as F12.
        var symbols = ReadSymbolsAsync(uri, send, token);
        var reply = await primary.ConfigureAwait(false);
        if (reply["error"] != null || reply["result"] is not (JArray { Count: 0 } or { Type: JTokenType.Null }) ||
            await symbols.ConfigureAwait(false) is not JArray list || generation != documents.DocumentGeneration) { return reply; }

        // shader-sense may list the same macro once per parameter. Require its exact
        // location and a unique function, since the argument types depend on expansion.
        bool active = false;
        JObject? target = null;
        foreach (var symbol in list.OfType<JObject>())
        {
            string? name = (string?)symbol["name"];
            if (name == call.Macro && (int?)symbol["kind"] == 14 &&
                (int?)symbol.SelectToken("selectionRange.start.line") == call.Line &&
                (int?)symbol.SelectToken("selectionRange.start.character") == call.Column) { active = true; }
            if (name != call.Function) { continue; }
            if (target != null || (int?)symbol["kind"] != 12 || symbol["selectionRange"] is not JObject range ||
                !Matches(source, range, call.Function, call.Line)) { return reply; }
            target = range;
        }
        if (active && target != null)
        {
            reply["result"] = new JArray(new JObject { ["uri"] = uri, ["range"] = target });
        }
        return reply;
    }

    private static async Task<JArray?> ReadSymbolsAsync(string uri, Func<JObject, CancellationToken, Task<JObject>> send,
        CancellationToken token)
    {
        var query = new JObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "textDocument/documentSymbol",
            ["params"] = new JObject { ["textDocument"] = new JObject { ["uri"] = uri } }
        };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var symbols = await send(query, timeout.Token).ConfigureAwait(false);
            return symbols["error"] == null ? symbols["result"] as JArray : null;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    private static (string Macro, int Line, int Column, string Function)? ReadCall(string source, int line, int column)
    {
        if (!PositionEncodingConverter.TryGetLine(source, line, out int start, out int length)) { return null; }
        int previous = start - 2;
        if (previous >= 0 && source[previous] == '\r') { previous--; }
        if (source.IndexOf('#', start, length) < 0 && (previous < 0 || source[previous] != '\\')) { return null; }
        if (!PositionEncodingConverter.TryUtf8LengthToUtf16(source, line, 0, column, out int character)) { return null; }

        var directive = ShaderDirectives.Read(source).FirstOrDefault(d => d.End.Line >= line);
        if (directive == null || directive.Name != "define" || directive.Line > line ||
            !PositionEncodingConverter.TryGetLine(source, directive.Line, out int first, out int count) ||
            !PositionEncodingConverter.TryGetLine(source, directive.End.Line, out int last, out int tail)) { return null; }

        // Use the physical text: ShaderDirective.Argument has lost comments and column offsets.
        int hash = source.IndexOf('#', first, count);
        if (hash < 0 || !string.IsNullOrWhiteSpace(source.Substring(first, hash - first))) { return null; }
        int body = hash + 1;
        string text = source.Substring(body, last + tail - body);
        int caret = start + character - body;
        if (caret < 0 || text.Contains("#")) { return null; }
        if (first != last)
        {
            // GLSL splices lines before tokenization, including in the middle of an identifier.
            static string Splice(string s) => s.Replace("\\\r\n", "").Replace("\\\n", "");
            caret = Splice(text.Substring(0, caret)).Length;
            text = Splice(text);
            if (text.Contains("\n")) { return null; }
        }
        var tokens = ShaderCallSyntax.Lex(text);
        int word = tokens.FindIndex(t => t.Identifier && t.Start <= caret && caret < t.End);
        if (word < 2 || word + 1 >= tokens.Count || tokens[0].Text != "define" || !tokens[1].Identifier ||
            tokens[word + 1].Text != "(" || tokens[word - 1].Text == ".") { return null; }
        string function = tokens[word].Text;
        var macro = tokens[1];
        if (macro.Text == function || body + macro.End > first + count) { return null; }
        if (tokens[2].Text == "(" && tokens[2].Start == macro.End)
        {
            int close = tokens.FindIndex(3, t => t.Text == ")");
            if (close < 0 || word <= close) { return null; }
            for (int i = 3; i < close; i++) { if (tokens[i].Text == function) { return null; } }
        }
        return (macro.Text, directive.Line, Encoding.UTF8.GetByteCount(source.Substring(first, body + macro.Start - first)), function);
    }

    private static bool Matches(string source, JObject range, string name, int before)
    {
        if ((int?)range.SelectToken("start.line") is not int line || line < 0 || line >= before ||
            (int?)range.SelectToken("start.character") is not int column || column < 0 ||
            (int?)range.SelectToken("end.line") != line ||
            (int?)range.SelectToken("end.character") != column + Encoding.UTF8.GetByteCount(name) ||
            !PositionEncodingConverter.TryGetLine(source, line, out int start, out int length) ||
            !PositionEncodingConverter.TryUtf8LengthToUtf16(source, line, 0, column, out int offset)) { return false; }
        return offset + name.Length <= length && string.CompareOrdinal(source, start + offset, name, 0, name.Length) == 0;
    }
}
