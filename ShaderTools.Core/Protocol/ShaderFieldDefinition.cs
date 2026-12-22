using Newtonsoft.Json.Linq;
using ShaderTools.Core.Editor;
using ShaderTools.Core.Preprocessing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Token = ShaderTools.Core.Editor.ShaderCallSyntax.Token;

namespace ShaderTools.Core.Protocol;

/// <summary>Recovers missing GLSL fields and parameters for unambiguous declarations.</summary>
public static class ShaderFieldDefinition
{
    private static readonly HashSet<string> GlslExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".glsl", ".vert", ".frag", ".geom", ".tesc", ".tese", ".comp", ".mesh", ".task",
        ".rgen", ".rint", ".rahit", ".rchit", ".rmiss", ".rcall"
    };

    // Requests for the same immutable snapshot share the lexer and block index.
    // External defines vary by program and must be checked on every lookup.
    private static readonly ConditionalWeakTable<string, Lazy<FieldIndex?>> Indices = new();

    public static void TryResolve(JObject request, JObject reply, PositionEncodingConverter documents, long generation, JObject? defines = null) =>
        Resolve(request, reply, null, documents, generation, defines);

    public static void TryResolve(JObject request, JObject reply, string source, JObject? defines = null) =>
        Resolve(request, reply, source, null, 0, defines);

    private static void Resolve(JObject request, JObject reply, string? program, PositionEncodingConverter? documents, long generation, JObject? defines)
    {
        string? method = (string?)request["method"];
        bool completion = method == "textDocument/completion";
        if (method is not ("textDocument/definition" or "textDocument/hover" or "textDocument/completion") ||
            reply["error"] != null || (!completion && reply["result"] is not (JArray { Count: 0 } or { Type: JTokenType.Null })) ||
            (documents != null && generation != documents.DocumentGeneration) ||
            !Uri.TryCreate((string?)request.SelectToken("params.textDocument.uri"), UriKind.Absolute, out Uri uri) ||
            !uri.IsFile || !GlslExtensions.Contains(Path.GetExtension(uri.LocalPath)) ||
            (program ?? documents?.GetOpenText(uri.AbsoluteUri)) is not string source || source.Length > 128 * 1024 ||
            request.SelectToken("params.position") is not JObject position ||
            (int?)position["line"] is not int line || line < 0 ||
            (int?)position["character"] is not int column || column < 0 ||
            !PositionEncodingConverter.TryGetLine(source, line, out int start, out _) ||
            !(completion ? PositionEncodingConverter.TryScalarToUtf16(source, line, column, out int character)
                : PositionEncodingConverter.TryUtf8LengthToUtf16(source, line, 0, column, out character)))
        {
            return;
        }

        int caret = start + character;
        int dot = caret - 1;
        if (completion)
        {
            while (dot >= start && (char.IsLetterOrDigit(source[dot]) || source[dot] == '_')) { dot--; }
            if (dot < start || source[dot] != '.') { return; }
        }

        var index = Indices.GetValue(source, text => new Lazy<FieldIndex?>(() => FieldIndex.Create(text))).Value;
        if (index == null || defines?.Properties().Any(d => index.MayExpand(d.Name)) == true) { return; }
        JToken? result = index.Resolve(source, uri, method, completion ? dot : caret, reply["result"]);
        if (result == null || (documents != null && generation != documents.DocumentGeneration)) { return; }
        if (completion && reply["result"] is JObject list) { list["items"] = result; }
        else { reply["result"] = result; }
    }

    private static JObject TokenRange(string source, Token target)
    {
        int targetLine = 0, lineStart = 0;
        for (int i = 0; i < target.Start; i++)
        {
            if (source[i] is not ('\r' or '\n')) { continue; }
            if (source[i] == '\r' && i + 1 < source.Length && source[i + 1] == '\n') { i++; }
            targetLine++;
            lineStart = i + 1;
        }
        // ProjectRouter runs before the relay converts syntax-tree byte positions to UTF-16.
        JObject Point(int offset) => new()
        {
            ["line"] = targetLine,
            ["character"] = Encoding.UTF8.GetByteCount(source.Substring(lineStart, offset - lineStart))
        };
        return new JObject { ["start"] = Point(target.Start), ["end"] = Point(target.End) };
    }

    private sealed class FieldIndex
    {
        private readonly List<Token> tokens;
        private readonly int[] owner;
        private readonly List<int> blocks = [];
        private readonly Dictionary<int, int> end = [];
        private readonly Dictionary<int, Dictionary<string, Field>> fields = [];
        private sealed class Field(int name, string type, string suffix)
        {
            public int Name { get; } = name;
            public string Type { get; } = type;
            public string Detail(string block, string label) => $"{Type} {block}::{label}{suffix}";
        }
        private readonly HashSet<string> identifiers;
        private bool balanced = true;
        private string At(int i) => i >= 0 && i < tokens.Count ? tokens[i].Text : "";
        private bool Id(int i) => i >= 0 && i < tokens.Count && tokens[i].Identifier;

        internal static FieldIndex? Create(string source)
        {
            if (source.IndexOf('\\') >= 0) { return null; }
            var tokens = ShaderCallSyntax.Lex(source);
            if (tokens.Count > 16000) { return null; }
            var index = new FieldIndex(tokens);
            if (!index.balanced) { return null; }
            // No expansion or conditional may affect the lexical binding. A flag
            // unused by the source, e.g. a variant define, is harmless.
            foreach (var directive in ShaderDirectives.Read(source))
            {
                if (directive.Name is "version" or "extension" or "line") { continue; }
                if (directive.Name != "define" || index.MayExpand(directive.Argument)) { return null; }
            }
            return index;
        }

        internal bool MayExpand(string definition)
        {
            int length = 0;
            while (length < definition.Length && (char.IsLetterOrDigit(definition[length]) || definition[length] == '_')) { length++; }
            return length == 0 || identifiers.Contains(definition.Substring(0, length));
        }

        private FieldIndex(List<Token> tokens)
        {
            this.tokens = tokens;
            identifiers = new HashSet<string>(tokens.Where(t => t.Identifier).Select(t => t.Text), StringComparer.Ordinal);
            owner = new int[tokens.Count];
            int scope = -1;
            for (int i = 0; i < tokens.Count; i++)
            {
                owner[i] = scope;
                if (At(i) == "{")
                {
                    if (scope == -1 && Id(i - 1) && At(i - 2) is "buffer" or "struct" or "in" or "out" or "uniform") { blocks.Add(i); }
                    scope = i;
                }
                else if (At(i) == "}")
                {
                    if (scope < 0) { balanced = false; break; }
                    end[scope] = i;
                    scope = owner[scope];
                }
            }
            balanced &= scope == -1;
            if (!balanced) { return; }
            foreach (int block in blocks)
            {
                if (ReadMembers(block) is { } members) { fields.Add(block, members); }
            }
        }

        internal JToken? Resolve(string source, Uri uri, string method, int caret, JToken? original)
        {
            bool completion = method == "textDocument/completion";
            int word = tokens.FindIndex(t => t.Start <= caret && caret < t.End);
            if (word < 0 || owner[word] < 0 || blocks.Contains(owner[word])) { return null; }
            if (completion ? At(word) != "." : !Id(word) || At(word + 1) == "(") { return null; }
            bool member = completion || At(word - 1) == ".";
            int receiver = completion ? word - 1 : member ? word - 2 : word;
            if (Binding(receiver, member) is not int binding) { return null; }
            int target = binding;
            if (member)
            {
                if (!fields.TryGetValue(binding, out var members)) { return null; }
                string block = At(binding - 1);
                if (completion)
                {
                    return Complete(block, members, original);
                }
                if (!members.TryGetValue(At(word), out var field)) { return null; }
                target = field.Name;
                if (method == "textDocument/hover")
                {
                    string detail = field.Detail(block, At(word));
                    return new JObject
                    {
                        ["contents"] = new JObject { ["kind"] = "markdown",
                            ["value"] = "```glsl\n" + detail + "\n```" },
                        ["range"] = TokenRange(source, tokens[word])
                    };
                }
            }
            if (method != "textDocument/definition") { return null; }
            return new JArray(new JObject { ["uri"] = uri.AbsoluteUri, ["range"] = TokenRange(source, tokens[target]) });
        }

        private static JArray? Complete(string block, Dictionary<string, Field> members, JToken? original)
        {
            // Explicit completion can return the global list, including a local with
            // the field's name. Keep compiler entries qualified for this block only.
            if (members.Count == 0 || (original as JObject)?["itemDefaults"] != null) { return null; }
            JArray? items = original as JArray ?? (original as JObject)?["items"] as JArray;
            var known = new Dictionary<string, JObject>(StringComparer.Ordinal);
            if (items != null)
            {
                foreach (var item in items.OfType<JObject>())
                {
                    if ((string?)item["label"] is string name && members.TryGetValue(name, out var field) &&
                        (string?)item.SelectToken("labelDetails.description") == field.Detail(block, name))
                    {
                        known[name] = item;
                    }
                }
                if (known.Count == items.Count && known.Count == members.Count) { return null; }
            }
            return new JArray(members.Select(pair => known.TryGetValue(pair.Key, out var item) ? item : new JObject
            {
                ["label"] = pair.Key, ["kind"] = 5,
                ["labelDetails"] = new JObject { ["description"] = pair.Value.Detail(block, pair.Key) }
            }));
        }

        // A field access needs its type block. A bare name needs its declaration.
        private int? Binding(int receiver, bool member)
        {
            int indices = 0;
            while (member && At(receiver) == "]")
            {
                // Accept simple array subscripts. Calls, arithmetic and nested subscripts need the AST.
                if (At(receiver - 2) != "[" || !(Id(receiver - 1) || int.TryParse(At(receiver - 1), out _))) { return null; }
                receiver -= 3;
                indices++;
            }
            if (!Id(receiver) || At(receiver - 1) == ".") { return null; }
            // A bare block member must be in an expression, never a new declarator.
            if (!member && At(receiver - 1) is not ("{" or ";" or "}" or "=" or "(" or "return" or ">" or "<" or "+" or "-")) { return null; }
            if (!member && Parameter(receiver) is int parameter) { return parameter; }

            int declaration = -1, typeBlock = -1;
            string name = At(receiver);
            foreach (int block in blocks)
            {
                if (end[block] >= receiver || At(block - 2) == "struct") { continue; }
                int instance = end[block] + 1;
                if (At(instance) == name && member && DeclarationRank(instance) == indices)
                {
                    if (declaration >= 0) { return null; }
                    declaration = instance;
                    typeBlock = block;
                }
                if (At(instance) != ";") { continue; }
                if (!fields.TryGetValue(block, out var members) || !members.TryGetValue(name, out var field)) { continue; }
                if (declaration >= 0) { return null; }
                declaration = field.Name;
                if (member && DeclarationRank(declaration) == indices) { typeBlock = Struct(field.Type, receiver); }
            }

            // Accept one ordinary receiver declaration in this exact scope. A duplicate,
            // parameter, outer local or unsupported declarator makes the binding uncertain.
            for (int i = 0; i < receiver; i++)
            {
                if (At(i) != name || i == declaration || At(i - 1) == ".") { continue; }
                if (!member && owner[i] == -1 && At(i - 2) == "const" && Id(i - 1) &&
                    At(i - 3) is "" or ";" or "}" && At(receiver + 1) == "[" && DeclarationRank(i) > 0)
                {
                    if (declaration >= 0) { return null; }
                    declaration = i;
                    continue;
                }
                if (owner[i] == owner[receiver] && member && Id(i - 1) &&
                    At(i - 2) is "{" or ";" && DeclarationRank(i) == indices)
                {
                    if (declaration >= 0) { return null; }
                    declaration = i;
                    typeBlock = Struct(At(i - 1), receiver);
                    continue;
                }
                // Bare expression uses cannot introduce a declaration.
                if (At(i + 1) == ".") { continue; }
                if (At(i + 1) == "[" && (At(i - 1) is "(" or "[" or "=" or "+" or "-" or ">" or "<" or "?" or ":" ||
                    (At(i + 3) == "]" && At(i + 4) == "."))) { continue; }
                return null;
            }

            if (declaration < 0 || (member && typeBlock < 0)) { return null; }
            return member ? typeBlock : declaration;
        }

        private int? Parameter(int use)
        {
            // Only inspect the signature of the enclosing top-level function. The
            // same source can occur in several functions with identical parameters.
            int body = owner[use];
            while (owner[body] >= 0) { body = owner[body]; }
            if (At(body - 1) != ")" || At(body - 2) == ",") { return null; }
            int open = body - 2;
            while (Id(open) || At(open) == ",") { open--; }
            if (At(open) != "(" || !Id(open - 1) || !Id(open - 2) || At(open - 3) is not ("" or ";" or "}")) { return null; }

            int? target = null;
            string name = At(use);
            for (int i = open + 1; i < body - 1; i += 3)
            {
                if (At(i) is "in" or "out" or "inout" or "const") { i++; }
                if (!Id(i) || !Id(i + 1) || At(i + 2) is not ("," or ")")) { return null; }
                if (At(i + 1) != name) { continue; }
                if (target != null) { return null; }
                target = i + 1;
            }
            if (target == null) { return null; }
            for (int i = body + 1; i <= use; i++)
            {
                if (At(i) != name || end[owner[i]] < use) { continue; }
                // A local, including an array, inline struct or comma declarator, can shadow the parameter.
                if ((Id(i - 1) && At(i - 1) != "return") || At(i - 1) is "," or "]" or "}") { return null; }
            }
            return target;
        }

        private int Struct(string name, int before)
        {
            int match = -1;
            foreach (int block in blocks)
            {
                if (end[block] >= before || At(block - 1) != name || At(block - 2) != "struct") { continue; }
                if (match >= 0) { return -1; }
                match = block;
            }
            // A local struct may hide the top-level type.
            for (int i = 0; i < before; i++)
            {
                if (owner[i] >= 0 && At(i) == "struct" && At(i + 1) == name) { return -1; }
            }
            return match;
        }

        private int DeclarationRank(int i)
        {
            int rank = 0;
            i++;
            while (At(i) == "[")
            {
                i++;
                while (i < tokens.Count && (Id(i) || char.IsDigit(tokens[i].Text[0]))) { i++; }
                if (At(i++) != "]") { return -1; }
                rank++;
            }
            return At(i) is "," or ";" or "=" ? rank : -1;
        }

        private Dictionary<string, Field>? ReadMembers(int block)
        {
            var members = new Dictionary<string, Field>(StringComparer.Ordinal);
            for (int i = block + 1; i < end[block];)
            {
                if (!Id(i)) { return null; }
                string type = At(i++);
                do
                {
                    if (!Id(i) || DeclarationRank(i) < 0 || members.ContainsKey(At(i))) { return null; }
                    int name = i++;
                    while (At(i) == "[")
                    {
                        while (At(i) != "]") { i++; } // DeclarationRank checked this suffix.
                        i++;
                    }
                    string suffix = i == name + 1 ? "" :
                        string.Concat(tokens.GetRange(name + 1, i - name - 1).Select(token => token.Text));
                    members.Add(At(name), new Field(name, type, suffix));
                    if (At(i) != ",") { break; }
                    i++;
                } while (true);
                if (At(i++) != ";") { return null; }
            }
            return members;
        }
    }
}
