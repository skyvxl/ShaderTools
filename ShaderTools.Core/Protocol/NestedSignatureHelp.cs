using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Editor;

namespace ShaderTools.Core.Protocol;

public static class NestedSignatureHelp
{
    public const int MaxSourceLength = 256 * 1024;

    // Signature requests use Unicode scalar columns. The syntax tree used by hover uses UTF-8 bytes.
    public static async Task<JObject> RequestAsync(JObject request, PositionEncodingConverter documents,
        Func<JObject, Task<JObject>> send, string? program = null)
    {
        long generation = documents.DocumentGeneration;
        if (request.SelectToken("params.textDocument.uri")?.Value<string>() is not string uri ||
            (program ?? documents.GetOpenText(uri)) is not string text || text.Length > MaxSourceLength)
        {
            return await send(request).ConfigureAwait(false);
        }
        Task<JObject> primary = RequestSignatureAsync();
        async Task<JObject> RequestSignatureAsync()
        {
            var response = await send(request).ConfigureAwait(false);
            if (documents.DocumentGeneration == generation && response["error"] == null)
            {
                ShaderMacroParameters.RestoreSignature(text, response);
            }
            return response;
        }
        if ((int?)request.SelectToken("params.position.line") is not int line || line < 0 ||
            (int?)request.SelectToken("params.position.character") is not int column || column < 0 ||
            !PositionEncodingConverter.TryScalarToUtf16(text, line, column, out int utf16) ||
            !PositionEncodingConverter.TryGetLine(text, line, out int start, out _) ||
            ShaderCallSyntax.SignatureCall(text, start + utf16, line, start) is not { } call ||
            // A wrapped parameter can break signature help even on the first line of the call.
            (call.Simple && !ShaderMacroParameters.HasWrappedParameters(text, call.Name)))
        {
            return await primary.ConfigureAwait(false);
        }

        // The server can report the enclosing constructor or the unrelated length(vector) function.
        if (call.LengthMethod)
        {
            JObject reply = await primary.ConfigureAwait(false);
            if (reply["error"] != null || documents.DocumentGeneration != generation ||
                (reply.SelectToken("result.signatures") is JArray { Count: 1 } stock &&
                 Regex.IsMatch((string?)stock[0]?["label"] ?? "", @"^int\s+length\s*\(\s*\)$"))) { return reply; }
            reply["result"] = new JObject
            {
                ["signatures"] = new JArray(new JObject { ["label"] = "int length()", ["parameters"] = new JArray() }),
                ["activeSignature"] = 0
            };
            return reply;
        }

        int nameLine = line;
        for (int i = call.Offset; i < start; i++) { if (text[i] == '\n') { nameLine--; } }
        int nameStart = text.LastIndexOf('\n', call.Offset) + 1;
        var hover = new JObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "textDocument/hover",
            ["params"] = new JObject
            {
                ["textDocument"] = new JObject { ["uri"] = uri },
                ["position"] = new JObject
                {
                    ["line"] = nameLine,
                    ["character"] = Encoding.UTF8.GetByteCount(text.Substring(nameStart, call.Offset - nameStart))
                }
            }
        };

        // Queue both requests in the same server batch. A failed hover must not discard a valid reply.
        Task<JObject?> secondary = TryHoverAsync(send, hover);
        JObject original = await primary.ConfigureAwait(false);
        if (original["error"] != null) { return original; }
        string name = @"\b" + Regex.Escape(call.Name) + @"\s*\(";
        if (original.SelectToken("result.signatures") is JArray signatures &&
            signatures.Any(s => Regex.IsMatch((string?)s["label"] ?? "", name))) { return original; }

        JObject? help = await secondary.ConfigureAwait(false);
        if (documents.DocumentGeneration != generation ||
            help?.SelectToken("result.contents.value")?.Value<string>() is not string content ||
            !content.StartsWith("```glsl\n", StringComparison.Ordinal)) { return original; }
        int end = content.IndexOf("```", 8, StringComparison.Ordinal);
        if (end < 0 || end > 4096) { return original; }

        string label = content.Substring(8, end - 8).Trim().TrimEnd(';');
        var signature = ReadDeclaration(label, text, call.Name);
        if (signature?["parameters"] is not JArray args || call.Parameter >= args.Count) { return original; }
        original["result"] = new JObject
        {
            ["signatures"] = new JArray(signature), ["activeSignature"] = 0, ["activeParameter"] = call.Parameter
        };
        return original;
    }

    internal static string RestoreDocumentation(string source, string markdown)
    {
        if (source.Length > MaxSourceLength || !markdown.StartsWith("```glsl\n", StringComparison.Ordinal)) { return markdown; }
        int end = markdown.IndexOf("\n```", 8, StringComparison.Ordinal);
        if (end <= 8 || end > 4096) { return markdown; }
        string label = markdown.Substring(8, end - 8);
        if (label.IndexOf('(') == label.LastIndexOf('(') ||
            ReadDeclaration(label, source)?["label"]?.Value<string>() is not string corrected) { return markdown; }
        return markdown.Substring(0, 8) + corrected + markdown.Substring(end);
    }

    // Only a single declaration is unambiguous. Ignore prose and overload lists.
    private static JObject? ReadDeclaration(string label, string text, string? expectedName = null)
    {
        var declaration = Regex.Match(label, @"^(?:\w+[ \t]+)+(?<name>\w+)\s*\((?<args>[^\r\n]*)\)$");
        string function = declaration.Groups["name"].Value;
        if (!declaration.Success || (expectedName != null && function != expectedName)) { return null; }
        string args = declaration.Groups["args"].Value.Trim();
        string[] parameters = args is "" or "void" ? Array.Empty<string>() : args.Split(',');
        var parameterLabels = new JArray();
        bool changed = false;
        for (int i = 0; i < parameters.Length; i++)
        {
            string value = parameters[i].Trim();
            if (value.Contains("(") || value.Contains(")"))
            {
                if (!ShaderMacroParameters.TryRestoreField(text, function, i,
                    value, out parameters[i], out string parameterName)) { return null; }
                value = parameterName;
                changed = true;
            }
            parameterLabels.Add(new JObject { ["label"] = value });
        }
        if (changed)
        {
            label = label.Substring(0, declaration.Groups["args"].Index) + string.Join(", ", parameters.Select(p => p.Trim())) + ")";
        }
        return new JObject { ["label"] = label, ["parameters"] = parameterLabels };
    }

    private static async Task<JObject?> TryHoverAsync(Func<JObject, Task<JObject>> send, JObject hover)
    {
        try { return await send(hover).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }
}
