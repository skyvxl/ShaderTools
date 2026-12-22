using Newtonsoft.Json.Linq;
using ShaderTools.Core.Editor;
using ShaderTools.Core.Preprocessing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ShaderTools.Core.Protocol;

// shader-sense may name TEX(color) "(color)" or take the following #if flag as its name.
// Keep only unambiguous replacements for the lifetime of the immutable source text.
public sealed class ShaderMacroParameters
{
    private static readonly ConditionalWeakTable<string, Lazy<ShaderMacroParameters>> Cache = new();
    private readonly Dictionary<(string Function, int Index), Parameter> parameters = [];
    private readonly Dictionary<(int Line, int Byte), Parameter> hints = [];

    private static ShaderMacroParameters ForText(string text) =>
        Cache.GetValue(text, source => new Lazy<ShaderMacroParameters>(() => new ShaderMacroParameters(source))).Value;

    internal static bool HasWrappedParameters(string text, string function) =>
        ForText(text).parameters.Keys.Any(p => p.Function == function);

    private sealed class Parameter(string macro, string name, string? flag)
    {
        internal string Name => name;
        internal string Display => macro + "(" + name + ")";
        internal bool Matches(string label) => label == "(" + name + ")" || label == flag;
        internal bool MatchesField(string field) =>
            field == Display || field == macro + " (" + name + ")" || (flag != null && field == Display + " " + flag);
    }

    private ShaderMacroParameters(string text)
    {
        if (!text.Contains("define")) { return; }
        // All definitions must pass the argument through as the parameter name.
        var wrappers = new HashSet<string>(ShaderDirectives.Read(text).Where(d => d.Name is "define" or "undef")
            .GroupBy(d => d.Argument.Split('(', ' ', '\t')[0], StringComparer.Ordinal)
            .Where(g => g.All(d => d.Name == "define" &&
                Regex.IsMatch(d.Argument, @"^\w+\(\s*(\w+)\s*\)\s+\w+\s+\1$")))
            .Select(g => g.Key), StringComparer.Ordinal);
        if (wrappers.Count == 0) { return; }

        var declarations = new List<ShaderCallSyntax.Call>();
        var syntax = new ShaderCallSyntax(text, declarations.Add);
        foreach (var declaration in declarations)
        {
            if (!syntax.Signatures.TryGetValue(declaration.Name, out var overloads) || overloads.Count != 1) { continue; }
            foreach (var argument in declaration.Arguments)
            {
                // Skip conditional parameters: their ordinal depends on the active branch.
                if (argument.Tokens.Count == 0 ||
                    text.IndexOf('#', declaration.NameStart, argument.End - declaration.NameStart) >= 0) { break; }
                var tokens = argument.Tokens;
                if (tokens.Count != 4 || !wrappers.Contains(tokens[0].Text) || tokens[1].Text != "(" ||
                    !tokens[2].Identifier || tokens[3].Text != ")") { continue; }
                var tail = text.Substring(argument.End, Math.Min(256, text.Length - argument.End));
                var flag = Regex.Match(tail, @"^\s*#\s*(?:if|ifdef|ifndef)\s+(\w+)\s*(?:\r?\n|$)");
                parameters[(declaration.Name, argument.Index)] = new Parameter(tokens[0].Text, tokens[2].Text,
                    flag.Success ? flag.Groups[1].Value : null);
            }
        }
        foreach (var call in syntax.Calls.Values)
        {
            foreach (var argument in call.Arguments)
            {
                if (argument.Tokens.Count == 0 || !parameters.TryGetValue((call.Name, argument.Index), out var param)) { continue; }
                int line = syntax.LineAtOffset(argument.Start);
                int start = syntax.Offset(line, 0);
                hints[(line, Encoding.UTF8.GetByteCount(text.Substring(start, argument.Start - start)))] = param;
            }
        }
    }

    public static async Task<JObject> RequestAsync(JObject request, PositionEncodingConverter documents, Func<JObject, Task<JObject>> send)
    {
        long generation = documents.DocumentGeneration;
        var response = await send(request).ConfigureAwait(false);
        if (response["error"] != null || response["result"] is not (JObject or JArray { Count: > 0 }) ||
            request.SelectToken("params.textDocument.uri")?.Value<string>() is not string uri ||
            documents.GetOpenText(uri) is not string text || text.Length > NestedSignatureHelp.MaxSourceLength ||
            documents.DocumentGeneration != generation) { return response; }

        if (response["result"] is JObject hover)
        {
            if (hover["contents"] is JObject markup && markup["value"] is JValue { Value: string original })
            {
                string corrected = NestedSignatureHelp.RestoreDocumentation(text, original);
                if (corrected != original) { markup["value"] = corrected; }
            }
            return response;
        }

        var hints = (JArray)response["result"]!;
        foreach (var hint in hints.OfType<JObject>())
        {
            if (hint["position"] is JObject position && (int?)position["line"] is int line &&
                (int?)position["character"] is int column)
            {
                RestoreHint(text, hint, line, column);
            }
        }
        return response;
    }

    internal static void RestoreHint(string text, JObject hint, int line, int column)
    {
        if (text.Length > NestedSignatureHelp.MaxSourceLength ||
            hint["label"] is not JValue { Value: string label } || !label.EndsWith(":", StringComparison.Ordinal) ||
            hint["kind"] is not JValue { Value: 2 or 2L }) { return; }
        // Array dimensions belong in the signature, not before each argument.
        if (label.IndexOf('[') >= 0 && Regex.IsMatch(label, @"^[A-Za-z_]\w*(?:\[\w*\])+:$"))
        {
            hint["label"] = label.Substring(0, label.IndexOf('[')) + ":";
            return;
        }
        if (label[0] != '(' && !char.IsUpper(label[0]) && label[0] != '_') { return; }
        var index = ForText(text);
        if (index.hints.TryGetValue((line, column), out var parameter) && parameter.Matches(label.TrimEnd(':')))
        {
            hint["label"] = parameter.Name + ":";
        }
    }

    internal static bool TryRestoreField(string text, string function, int ordinal, string field, out string display, out string name)
    {
        display = name = "";
        var index = ForText(text);
        if (!index.parameters.TryGetValue((function, ordinal), out var param) || !param.MatchesField(field)) { return false; }
        display = param.Display;
        name = param.Name;
        return true;
    }

    internal static void RestoreSignature(string text, JObject response)
    {
        if (text.Length > NestedSignatureHelp.MaxSourceLength ||
            response.SelectToken("result.signatures") is not JArray { Count: 1 } signatures ||
            signatures[0] is not JObject signature || signature["parameters"] is not JArray args ||
            signature["label"] is not JValue { Value: string label } || label.Length > 4096 ||
            label.IndexOf('(') == label.LastIndexOf('(')) { return; }
        var match = Regex.Match(label, @"^\w+\s+(\w+)\((.*)\)$");
        if (!match.Success) { return; }
        string[] fields = match.Groups[2].Value.Split(',');
        if (fields.Length != args.Count || args.Any(a => a is not JObject || a["label"]?.Type != JTokenType.String)) { return; }
        var index = ForText(text);
        bool changed = false;
        for (int i = 0; i < fields.Length; i++)
        {
            if (!index.parameters.TryGetValue((match.Groups[1].Value, i), out var param) || !param.MatchesField(fields[i].Trim()) ||
                !param.Matches((string)args[i]["label"]!)) { continue; }
            fields[i] = param.Display;
            args[i]["label"] = param.Name;
            changed = true;
        }
        if (changed)
        {
            signature["label"] = label.Substring(0, match.Groups[2].Index) + string.Join(", ", fields.Select(f => f.Trim())) + ")";
        }
    }
}
