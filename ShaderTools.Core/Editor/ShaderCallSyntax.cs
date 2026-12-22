using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ShaderTools.Core.Preprocessing;

namespace ShaderTools.Core.Editor;

// A tolerant lexical view for presentation while the user is between valid ASTs.
// It deliberately does not attempt type-based overload resolution.
internal sealed class ShaderCallSyntax
{
    internal sealed class Argument
    {
        internal int Start, End, Index;
        internal List<Token> Tokens = [];
    }

    internal sealed class Call
    {
        internal string Name = "";
        internal int NameStart;
        internal bool Closed;
        internal List<Argument> Arguments = [];
    }

    internal sealed class Token
    {
        internal string Text = "";
        internal int Start, End;
        internal bool Identifier;
    }

    internal readonly Dictionary<int, Call> Calls = [];
    internal readonly Dictionary<int, (Call Call, Argument Argument)> ArgumentsByStart = [];
    internal readonly Dictionary<string, List<string[]>> Signatures = new Dictionary<string, List<string[]>>(StringComparer.Ordinal);
    private readonly List<int> lineStarts = [0];

    internal ShaderCallSyntax(string text, Action<Call>? onDeclaration = null)
    {
        for (int p = 0; p < text.Length; p++)
        {
            if (text[p] == '\r') { if (p + 1 < text.Length && text[p + 1] == '\n') { p++; } lineStarts.Add(p + 1); }
            else if (text[p] == '\n')
            {
                lineStarts.Add(p + 1);
            }
        }
        List<Token> tokens = Lex(text);
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Text != "(" || i == 0)
            {
                continue;
            }

            int nameIndex = i - 1;
            if (tokens[nameIndex].Text == ">")
            {
                int depth = 1;
                while (--nameIndex >= 0 && depth > 0)
                {
                    if (tokens[nameIndex].Text == ">")
                    {
                        depth++;
                    }

                    if (tokens[nameIndex].Text == "<")
                    {
                        depth--;
                    }
                }
            }
            if (nameIndex < 0 || !tokens[nameIndex].Identifier || IsControl(tokens[nameIndex].Text))
            {
                continue;
            }

            Call call = ReadCall(tokens, i);
            call.Name = tokens[nameIndex].Text;
            call.NameStart = tokens[nameIndex].Start;
            bool declaration = nameIndex > 0 && tokens[nameIndex - 1].Identifier && !IsControl(tokens[nameIndex - 1].Text);
            if (declaration)
            {
                if (!Signatures.ContainsKey(call.Name))
                {
                    Signatures.Add(call.Name, []);
                }

                if (call.Closed)
                {
                    Signatures[call.Name].Add(ParameterNames(call, tokens[nameIndex - 1].Text == "fn"));
                    onDeclaration?.Invoke(call);
                }
            }
            else
            {
                Calls[call.NameStart] = call;
            }
        }
        foreach (Call call in Calls.Values)
        {
            foreach (Argument? argument in call.Arguments.Where(a => a.Tokens.Count > 0))
            {
                ArgumentsByStart[argument.Start] = (call, argument);
            }
        }

        // GLSL struct constructors use field names as parameter names.
        for (int i = 0; i + 2 < tokens.Count; i++)
        {
            if (tokens[i].Text != "struct" || !tokens[i + 1].Identifier || tokens[i + 2].Text != "{")
            {
                continue;
            }

            List<string> fields = [];
            List<Token> field = [];
            int end = i + 3;
            for (; end < tokens.Count && tokens[end].Text != "}"; end++)
            {
                if (tokens[end].Text == ";")
                {
                    if (!field.Any(t => t.Text == "("))
                    {
                        Token[] identifiers = field.TakeWhile(t => t.Text is not "[" and not ":").Where(t => t.Identifier).ToArray();
                        if (identifiers.Length >= 2)
                        {
                            fields.Add(identifiers.Last().Text);
                        }
                    }
                    field.Clear();
                }
                else
                {
                    field.Add(tokens[end]);
                }
            }
            if (end < tokens.Count)
            {
                Signatures[tokens[i + 1].Text] = [fields.ToArray()];
            }
        }
    }

    internal static string[] ParameterNames(Call declaration, bool wgsl = false)
    {
        if (declaration.Arguments.Count == 1 && declaration.Arguments[0].Tokens.Count == 1 && declaration.Arguments[0].Tokens[0].Text == "void")
        {
            return Array.Empty<string>();
        }

        return declaration.Arguments.Select(argument =>
        {
            Token[] identifiers = argument.Tokens.TakeWhile(t => t.Text is not "[" and not ":" and not "=").Where(t => t.Identifier).ToArray();
            return wgsl ? identifiers.FirstOrDefault()?.Text ?? "" : identifiers.Length >= 2 ? identifiers.Last().Text : "";
        }).ToArray();
    }

    internal int Offset(int line, int character)
    {
        return line >= 0 && line < lineStarts.Count ? lineStarts[line] + character : -1;
    }

    internal int LineAtOffset(int offset)
    {
        int index = lineStarts.BinarySearch(offset);
        return index >= 0 ? index : ~index - 1;
    }
    internal ParameterHint Hint(Argument argument, string label, object? identity = null, bool paddingLeft = false, bool paddingRight = true)
    {
        int line = LineAtOffset(argument.Start);
        return new ParameterHint(line, argument.Start - lineStarts[line], label, paddingLeft, paddingRight, identity ?? new object());
    }

    internal static (string Name, int Offset, int Parameter, bool LengthMethod, bool Simple)? SignatureCall(string text, int caret, int line, int lineStart)
    {
        string prefix = text.Substring(0, caret);
        List<Token> tokens = Lex(prefix, out bool inTrivia);
        if (inTrivia) { return null; }
        int n = tokens.Count;
        if (n >= 4 && tokens[n - 3].Text == "." && tokens[n - 2].Text == "length" && tokens[n - 1].Text == "(" &&
            Lex(text, out _, caret, 1).FirstOrDefault()?.Text is null or ")" &&
            HasLengthMethod(tokens, n - 4, prefix, line))
        {
            return ("length", tokens[n - 2].Start, 0, true, false);
        }

        var stack = new Stack<(string Delimiter, Token? Name, int Commas)>();
        for (int i = 0; i < tokens.Count; i++)
        {
            Token t = tokens[i];
            if (t.Text == "(" || t.Text == "[" || t.Text == "{")
            {
                Token? name = null;
                if (t.Text == "(" && i > 0 && tokens[i - 1].Identifier && !IsControl(tokens[i - 1].Text) &&
                    (i < 2 || (tokens[i - 2].Text != "." && (!tokens[i - 2].Identifier || tokens[i - 2].Text == "return")))) { name = tokens[i - 1]; }
                stack.Push((t.Text, name, 0));
            }
            else if (t.Text == ")" || t.Text == "]" || t.Text == "}")
            {
                if (stack.Count == 0) { continue; }
                string expected = t.Text == ")" ? "(" : t.Text == "]" ? "[" : "{";
                if (stack.Peek().Delimiter != expected) { return null; }
                stack.Pop();
            }
            else if (t.Text == "," && stack.Count > 0 && stack.Peek().Delimiter == "(")
            {
                var f = stack.Pop(); stack.Push((f.Delimiter, f.Name, f.Commas + 1));
            }
        }
        if (stack.Count == 0 || stack.Peek().Name == null) { return null; }
        var current = stack.Peek();
        // The server can lose the call on a continuation line or after a multibyte comment.
        bool simple = current.Name!.Start >= lineStart && stack.Count(f => f.Name != null) == 1;
        if (simple)
        {
            int p = current.Name.Start - 1;
            while (p >= lineStart && text[p] <= 127) { p--; }
            simple = p < lineStart;
        }
        return (current.Name.Text, current.Name.Start, current.Commas, false, simple);
    }

    // Only infer the GLSL method for a directly declared array, vector or matrix.
    private static bool HasLengthMethod(List<Token> tokens, int receiver, string prefix, int line)
    {
        if (!tokens[receiver].Identifier || (receiver > 0 && tokens[receiver - 1].Text == ".")) { return false; }
        string name = tokens[receiver].Text;
        foreach (var directive in ShaderDirectives.Read(prefix))
        {
            if (directive.End.Line == line) { return false; }
            if (directive.Name != "define") { continue; }
            string macro = Regex.Match(directive.Argument, @"^\w+").Value;
            if (macro == "length" || macro == name) { return false; }
        }

        const string vector = @"(?:[bdiu]|[iu]8|[iuf](?:16|32|64))?vec[234]";
        const string matrix = @"(?:d|f(?:16|32|64))?mat[234](?:x[234])?";
        bool found = false;
        for (int i = receiver - 1; i > 0; i--)
        {
            if (tokens[i].Text != name || !tokens[i - 1].Identifier || IsControl(tokens[i - 1].Text)) { continue; }
            // Don't guess which declaration is visible when the same name has conflicting types.
            if (tokens[i + 1].Text == "(") { return false; }
            if (tokens[i + 1].Text != "[" && !Regex.IsMatch(tokens[i - 1].Text, $"^({vector}|{matrix})$")) { return false; }
            found = true;
        }
        return found;
    }

    private static Call ReadCall(List<Token> tokens, int open)
    {
        Call call = new Call();
        Argument current = new Argument();
        int parens = 0;
        int brackets = 0;
        int braces = 0;
        int angles = 0;
        for (int i = open + 1; i < tokens.Count; i++)
        {
            Token token = tokens[i];
            bool top = parens == 0 && brackets == 0 && braces == 0 && angles == 0;
            if (top && (token.Text == ")" || token.Text == ";" || token.Text == "}"))
            {
                call.Closed = token.Text == ")";
                break;
            }
            if (top && token.Text == ",")
            {
                current.Index = call.Arguments.Count;
                call.Arguments.Add(current);
                current = new Argument();
                continue;
            }
            if (token.Text == "(")
            {
                parens++;
            }
            else if (token.Text == ")" && parens > 0)
            {
                parens--;
            }
            else if (token.Text == "[")
            {
                brackets++;
            }
            else if (token.Text == "]" && brackets > 0)
            {
                brackets--;
            }
            else if (token.Text == "{")
            {
                braces++;
            }
            else if (token.Text == "}" && braces > 0)
            {
                braces--;
            }
            else if (token.Text == "<" && i > 0 && (angles > 0 || IsGeneric(tokens[i - 1].Text)))
            {
                angles++;
            }
            else if (token.Text == ">" && angles > 0)
            {
                angles--;
            }

            if (current.Tokens.Count == 0)
            {
                current.Start = token.Start;
            }

            current.End = token.End;
            current.Tokens.Add(token);
        }
        if (current.Tokens.Count > 0 || call.Arguments.Count > 0)
        {
            current.Index = call.Arguments.Count;
            call.Arguments.Add(current);
        }
        return call;
    }

    private static bool IsControl(string name)
    {
        return name is "if" or "for" or "while" or "switch" or
        "return" or "else" or "case" or "sizeof" or "discard";
    }

    private static bool IsGeneric(string name)
    {
        return name == "array" || name == "vector" || name == "matrix" || name == "bitcast" ||
            name.StartsWith("vec", StringComparison.Ordinal) || name.StartsWith("mat", StringComparison.Ordinal);
    }

    internal static List<Token> Lex(string text) => Lex(text, out _);

    private static List<Token> Lex(string text, out bool inTrivia, int offset = 0, int limit = int.MaxValue)
    {
        inTrivia = false;
        List<Token> result = [];
        for (int i = offset; i < text.Length && result.Count < limit;)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (text[i] == '#' || (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/'))
            {
                while (i < text.Length && text[i] != '\n' && text[i] != '\r')
                {
                    i++;
                }

                inTrivia = i == text.Length;
                continue;
            }
            if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                {
                    i++;
                }

                inTrivia = i + 1 >= text.Length;
                i = Math.Min(text.Length, i + 2);
                continue;
            }
            int start = i++;
            bool identifier = char.IsLetter(text[start]) || text[start] == '_';
            if (identifier)
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
                {
                    i++;
                }
            }
            else if (text[start] is '"' or '\'')
            {
                inTrivia = true;
                while (i < text.Length)
                {
                    if (text[i] == '\\') { i = Math.Min(text.Length, i + 2); continue; }
                    if (text[i++] == text[start])
                    {
                        inTrivia = false;
                        break;
                    }
                }
            }
            result.Add(new Token { Text = text.Substring(start, i - start), Start = start, End = i, Identifier = identifier });
        }
        return result;
    }
}
