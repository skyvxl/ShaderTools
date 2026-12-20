using Newtonsoft.Json.Linq;
using ShaderTools.Core.Editor;
using ShaderTools.Core.Preprocessing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Token = ShaderTools.Core.Editor.ShaderCallSyntax.Token;

namespace ShaderTools.Core.Protocol;

/// <summary>shader-sense indexes a function body but omits it at calls following only its prototype.</summary>
public sealed class ForwardShaderFunctions
{
    private readonly string text;
    private readonly List<Token> tokens;
    private readonly bool[] inactive;
    private readonly Dictionary<string, (int From, int To, string Detail, JObject Range)> functions = new(StringComparer.Ordinal);

    private ForwardShaderFunctions(string text, List<Token> tokens, bool[] inactive)
    {
        this.text = text;
        this.tokens = tokens;
        this.inactive = inactive;
    }

    public static ForwardShaderFunctions? Create(string assembledText, JArray documentSymbols, JArray diagnostics)
    {
        if (assembledText.Length > 256 * 1024 || documentSymbols.Count > 1024 || diagnostics.Count > 512 ||
            assembledText.Contains("\\\n") || assembledText.Contains("\\\r")) { return null; }

        var candidates = documentSymbols.OfType<JObject>().Where(s => (int?)s["kind"] == 12 && s["name"]?.Type == JTokenType.String)
            .GroupBy(s => (string)s["name"]!, StringComparer.Ordinal).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        if (candidates.Count == 0) { return null; }
        foreach (var directive in ShaderDirectives.Read(assembledText))
        {
            if (directive.Name == "define") { candidates.Remove(directive.Argument.Split(' ', '\t', '(')[0]); }
        }

        bool[] inactive = new bool[assembledText.Count(c => c == '\n') + 1];
        foreach (var d in diagnostics.OfType<JObject>())
        {
            if (d["tags"] is not JArray tags || !tags.Values<int>().Contains(1)) { continue; }
            int start = (int?)d.SelectToken("range.start.line") ?? -1, end = (int?)d.SelectToken("range.end.line") ?? -1;
            if (start < 0 || end < start || end > inactive.Length) { return null; }
            if ((int?)d.SelectToken("range.end.character") == 0) { end--; }
            for (int i = start; i <= end && i < inactive.Length; i++) { inactive[i] = true; }
        }

        var index = new ForwardShaderFunctions(assembledText, ShaderCallSyntax.Lex(assembledText), inactive);
        index.IndexDeclarations(candidates);
        return index.functions.Count == 0 ? null : index;
    }

    private void IndexDeclarations(Dictionary<string, JObject> candidates)
    {
        var prototypes = new Dictionary<string, (int Start, int End)>(StringComparer.Ordinal);
        int line = 0, start = 0, next = text.IndexOf('\n'), depth = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            while (next >= 0 && next < token.Start) { line++; start = next + 1; next = text.IndexOf('\n', start); }
            if (inactive[line]) { continue; }
            if (token.Text == "{") { depth++; continue; }
            if (token.Text == "}") { depth--; continue; }
            if (!token.Identifier || !candidates.TryGetValue(token.Text, out var symbol)) { continue; }
            string name = token.Text;
            bool call = i + 1 < tokens.Count && tokens[i + 1].Text == "(";
            if (call && (i == 0 || !tokens[i - 1].Identifier || tokens[i - 1].Text == "return")) { continue; }
            // A local declaration or another use we cannot bind safely rules out this name.
            if (call && depth == 0 && i >= 1 && (i == 1 || tokens[i - 2].Text is ";" or "}"))
            {
                int close = i + 2;
                while (close < tokens.Count && close - i < 96 && (tokens[close].Identifier || tokens[close].Text == ",")) { close++; }
                if (close + 1 < tokens.Count && tokens[close].Text == ")" && tokens[close - 1].Text != ",")
                {
                    if (tokens[close + 1].Text == ";" && !prototypes.ContainsKey(name))
                    {
                        prototypes[name] = (i, close);
                        continue;
                    }
                    if (tokens[close + 1].Text == "{" && prototypes.TryGetValue(name, out var prototype) &&
                        Matches(prototype.Start, prototype.End, i, close) &&
                        symbol["detail"]?.Value<string>() is string detail && detail.Length is > 0 and <= 2048 &&
                        symbol["selectionRange"] is JObject range && (int?)range.SelectToken("start.line") == line &&
                        (int?)range.SelectToken("start.character") is int column &&
                        Encoding.UTF8.GetByteCount(text.Substring(start, token.Start - start)) == column &&
                        (int?)range.SelectToken("end.line") == line && (int?)range.SelectToken("end.character") == column + Encoding.UTF8.GetByteCount(name))
                    {
                        functions[name] = (tokens[prototype.End + 1].End, tokens[i - 1].Start, detail, (JObject)range.DeepClone());
                        continue;
                    }
                }
            }
            candidates.Remove(name);
            functions.Remove(name);
        }
    }

    // Only simple parameters. The name of a parameter may differ between prototype and body.
    private bool Matches(int a, int aEnd, int b, int bEnd)
    {
        if (tokens[a - 1].Text != tokens[b - 1].Text) { return false; }
        a += 2;
        b += 2;
        while (a < aEnd && b < bEnd)
        {
            if (!tokens[a].Identifier || tokens[a].Text is "in" or "out" or "inout" or "const" or "highp" or "mediump" or "lowp" ||
                tokens[a].Text != tokens[b].Text) { return false; }
            a++;
            b++;
            if (tokens[a].Identifier) { a++; }
            if (tokens[b].Identifier) { b++; }
            if (a == aEnd || b == bEnd) { break; }
            if (tokens[a++].Text != "," || tokens[b++].Text != ",") { return false; }
        }
        return a == aEnd && b == bEnd;
    }

    public void Supplement(JObject projectedRequest, JObject response)
    {
        string? method = (string?)projectedRequest["method"];
        bool completion = method == "textDocument/completion";
        if (response["error"] != null || method is not ("textDocument/definition" or "textDocument/hover" or "textDocument/completion") ||
            (!completion && response["result"] is not (JArray { Count: 0 } or { Type: JTokenType.Null })) ||
            (int?)projectedRequest.SelectToken("params.position.line") is not int line || line < 0 || line >= inactive.Length || inactive[line] ||
            (int?)projectedRequest.SelectToken("params.position.character") is not int column || column < 0 ||
            !PositionEncodingConverter.TryGetLine(text, line, out var start, out _) ||
            !(completion ? PositionEncodingConverter.TryScalarToUtf16(text, line, column, out int offset)
                : PositionEncodingConverter.TryUtf8LengthToUtf16(text, line, 0, column, out offset))) { return; }

        int cursor = start + offset;
        int i = tokens.FindLastIndex(t => t.Start <= cursor);
        if (i < 0) { return; }
        var token = tokens[i];
        if (completion)
        {
            int before = token.Identifier && cursor <= token.End ? i - 1 : i;
            if (before < 0 || tokens[before].Text == "." ||
                (cursor > token.End && !string.IsNullOrWhiteSpace(text.Substring(token.End, cursor - token.End))) ||
                (cursor < token.End && !token.Identifier)) { return; }
            var items = response["result"] as JArray ?? response.SelectToken("result.items") as JArray;
            if (items == null) { return; }
            var known = new HashSet<string>(items.OfType<JObject>().Select(x => (string?)x["label"] ?? ""), StringComparer.Ordinal);
            foreach (var pair in functions)
            {
                var f = pair.Value;
                if (cursor < f.From || cursor >= f.To || known.Contains(pair.Key)) { continue; }
                items.Add(new JObject
                {
                    ["label"] = pair.Key, ["kind"] = 3, ["labelDetails"] = new JObject { ["description"] = f.Detail },
                    ["documentation"] = Markdown(f.Detail)
                });
            }
            return;
        }

        if (cursor >= token.End || !functions.TryGetValue(token.Text, out var function) || cursor < function.From || cursor >= function.To ||
            i == 0 || tokens[i - 1].Text == "." || i + 1 >= tokens.Count || tokens[i + 1].Text != "(") { return; }
        if (method == "textDocument/definition")
        {
            response["result"] = new JArray(new JObject
            {
                ["uri"] = projectedRequest.SelectToken("params.textDocument.uri"), ["range"] = function.Range.DeepClone()
            });
        }
        else
        {
            int first = Encoding.UTF8.GetByteCount(text.Substring(start, token.Start - start));
            JObject Point(int c) => new() { ["line"] = line, ["character"] = c };
            response["result"] = new JObject
            {
                ["contents"] = Markdown(function.Detail),
                ["range"] = new JObject { ["start"] = Point(first), ["end"] = Point(first + Encoding.UTF8.GetByteCount(token.Text)) }
            };
        }
    }

    private static JObject Markdown(string detail) => new() { ["kind"] = "markdown", ["value"] = "```glsl\n" + detail + "\n```" };
}
