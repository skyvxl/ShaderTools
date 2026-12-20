using Newtonsoft.Json.Linq;
using ShaderTools.Core.Editor;
using ShaderTools.Core.Preprocessing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Token = ShaderTools.Core.Editor.ShaderCallSyntax.Token;

namespace ShaderTools.Core.Protocol;

/// <summary>Recovers simple GLSL field and parameter declarations when the server returns no location.</summary>
public static class ShaderFieldDefinition
{
    private static readonly HashSet<string> GlslExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".glsl", ".vert", ".frag", ".geom", ".tesc", ".tese", ".comp", ".mesh", ".task",
        ".rgen", ".rint", ".rahit", ".rchit", ".rmiss", ".rcall"
    };

    public static void TryResolve(JObject request, JObject reply, PositionEncodingConverter documents, long generation) =>
        Resolve(request, reply, null, documents, generation);

    public static void TryResolve(JObject request, JObject reply, string source) =>
        Resolve(request, reply, source, null, 0);

    private static void Resolve(JObject request, JObject reply, string? program, PositionEncodingConverter? documents, long generation)
    {
        if ((string?)request["method"] != "textDocument/definition" || reply["error"] != null ||
            reply["result"] is not (JArray { Count: 0 } or { Type: JTokenType.Null }) ||
            (documents != null && generation != documents.DocumentGeneration) ||
            !Uri.TryCreate((string?)request.SelectToken("params.textDocument.uri"), UriKind.Absolute, out Uri uri) ||
            !uri.IsFile || !GlslExtensions.Contains(Path.GetExtension(uri.LocalPath)) ||
            (program ?? documents?.GetOpenText(uri.AbsoluteUri)) is not string source || source.Length > 128 * 1024 ||
            request.SelectToken("params.position") is not JObject position ||
            (int?)position["line"] is not int line || line < 0 ||
            (int?)position["character"] is not int column || column < 0 ||
            !PositionEncodingConverter.TryGetLine(source, line, out int start, out _) ||
            !PositionEncodingConverter.TryUtf8LengthToUtf16(source, line, 0, column, out int character))
        {
            return;
        }

        // Without the compiler's active preprocessor state, even a plausible local
        // declaration could be inactive or replaced by an expansion.
        if (source.IndexOf('\\') >= 0 ||
            ShaderDirectives.Read(source).Any(d => d.Name is not ("version" or "extension" or "line")))
        {
            return;
        }

        var tokens = ShaderCallSyntax.Lex(source);
        int caret = start + character;
        int word = tokens.FindIndex(t => t.Identifier && t.Start <= caret && caret < t.End);
        if (word < 0 || tokens.Count > 16000) { return; }
        var index = new FieldIndex(tokens);
        Token? target = index.Resolve(word);
        if (target == null || (documents != null && generation != documents.DocumentGeneration)) { return; }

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
        reply["result"] = new JArray(new JObject
        {
            ["uri"] = uri.AbsoluteUri,
            ["range"] = new JObject { ["start"] = Point(target.Start), ["end"] = Point(target.End) }
        });
    }

    private sealed class FieldIndex
    {
        private readonly List<Token> tokens;
        private readonly int[] owner;
        private readonly List<int> blocks = [];
        private readonly Dictionary<int, int> end = [];
        private bool balanced = true;
        private string At(int i) => i >= 0 && i < tokens.Count ? tokens[i].Text : "";
        private bool Id(int i) => i >= 0 && i < tokens.Count && tokens[i].Identifier;

        internal FieldIndex(List<Token> tokens)
        {
            this.tokens = tokens;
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
        }

        internal Token? Resolve(int word)
        {
            if (!balanced || owner[word] < 0 || blocks.Contains(owner[word]) || At(word + 1) == "(") { return null; }
            bool member = At(word - 1) == ".";
            int receiver = member ? word - 2 : word, indices = 0;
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
            if (!member && Parameter(receiver) is Token parameter) { return parameter; }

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
                int field = FindMember(block, name);
                if (field < 0) { continue; }
                if (declaration >= 0) { return null; }
                declaration = field;
                if (member && DeclarationRank(field) == indices) { typeBlock = Struct(At(field - 1), receiver); }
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
                if (At(i - 1) == "," && (At(i + 1) == "." ||
                    (At(i + 1) == "[" && At(i + 3) == "]" && At(i + 4) == "."))) { continue; }
                if (At(i - 1) is "(" or "=" or "+" or "-" or ">" or "<" &&
                    At(i + 1) is "." or "[") { continue; }
                return null;
            }

            if (declaration < 0) { return null; }
            int target = member ? (typeBlock < 0 ? -1 : FindMember(typeBlock, At(word))) : declaration;
            return target < 0 ? null : tokens[target];
        }

        private Token? Parameter(int use)
        {
            // Only inspect the signature of the enclosing top-level function. The
            // same source can occur in several functions with identical parameters.
            int body = owner[use];
            while (owner[body] >= 0) { body = owner[body]; }
            if (At(body - 1) != ")" || At(body - 2) == ",") { return null; }
            int open = body - 2;
            while (Id(open) || At(open) == ",") { open--; }
            if (At(open) != "(" || !Id(open - 1) || !Id(open - 2) || At(open - 3) is not ("" or ";" or "}")) { return null; }

            Token? target = null;
            string name = At(use);
            for (int i = open + 1; i < body - 1; i += 3)
            {
                if (At(i) is "in" or "out" or "inout" or "const") { i++; }
                if (!Id(i) || !Id(i + 1) || At(i + 2) is not ("," or ")")) { return null; }
                if (At(i + 1) != name) { continue; }
                if (target != null) { return null; }
                target = tokens[i + 1];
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

        private int FindMember(int block, string name)
        {
            int match = -1;
            for (int i = block + 1; i < end[block];)
            {
                if (!Id(i++)) { return -1; } // Simple type followed by comma-separated declarators.
                do
                {
                    if (!Id(i) || DeclarationRank(i) < 0) { return -1; }
                    if (At(i) == name)
                    {
                        if (match >= 0) { return -1; }
                        match = i;
                    }
                    i++;
                    while (At(i) == "[")
                    {
                        while (At(i) != "]") { i++; } // DeclarationRank checked this suffix.
                        i++;
                    }
                    if (At(i) != ",") { break; }
                    i++;
                } while (true);
                if (At(i++) != ";") { return -1; }
            }
            return match;
        }
    }
}
