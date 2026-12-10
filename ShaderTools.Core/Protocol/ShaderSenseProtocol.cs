using System;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ShaderTools.Core.Protocol;

public sealed class ShaderSenseProtocol
{
    private static readonly Regex VersionPattern = new Regex(
        @"^v?((\d+\.\d+\.\d+)(?:-[\w.-]+)?(?:\+[\w.-]+)?)$",
        RegexOptions.CultureInvariant);
    private readonly bool usesUri;

    private ShaderSenseProtocol(string? version, Version? parsed)
    {
        Version = version;
        usesUri = parsed?.Major == 2;
        SupportsRequiredDefines = parsed is { Major: 2, Minor: >= 1 };
    }

    public string? Version { get; }
    public bool SupportsRequiredDefines { get; }

    public static ShaderSenseProtocol Legacy { get; } = new ShaderSenseProtocol(null, null);

    public static ShaderSenseProtocol FromInitializeReply(JObject reply)
    {
        var reportedVersion = reply.SelectToken("result.serverInfo.version");
        if (reportedVersion?.Type != JTokenType.String) { return Legacy; }
        var match = VersionPattern.Match(((string)reportedVersion!).Trim());
        return match.Success && System.Version.TryParse(match.Groups[2].Value, out var version)
            ? new ShaderSenseProtocol(match.Groups[1].Value, version)
            : Legacy;
    }

    public JObject ToServer(JObject message, string? responseTo = null)
    {
        if (!usesUri) { return message; }
        string? path = (string?)message["method"] switch
        {
            "textDocument/didChangeShaderVariant" => "params.shaderVariant",
            null when responseTo == "textDocument/shaderVariant" => "result.shaderVariant",
            _ => null
        };
        if (path == null || message.SelectToken(path) is not JObject variant || variant.Property("url") == null)
        {
            return message;
        }

        var wire = (JObject)message.DeepClone();
        Rename((JObject)wire.SelectToken(path)!, "url", "uri");
        return wire;
    }

    public JObject FromServer(string? method, JObject message)
    {
        if (usesUri && method == "textDocument/dependencyTree" && message["result"] is JObject)
        {
            var reply = (JObject)message.DeepClone();
            ReadTree((JObject)reply["result"]!);
            return reply;
        }
        return message;
    }

    private static void ReadTree(JObject node)
    {
        Rename(node, "uri", "url");
        if (node["includes"] is JArray children)
        {
            foreach (var child in children)
            {
                if (child is JObject include) { ReadTree(include); }
            }
        }
    }

    private static void Rename(JObject target, string from, string to)
    {
        if (target.Property(from) is JProperty source)
        {
            target[to] = source.Value;
            source.Remove();
        }
    }
}
