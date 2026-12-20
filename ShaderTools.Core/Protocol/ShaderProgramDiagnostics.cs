using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ShaderTools.Core.Protocol;

/// <summary>Partitions a compiler report without changing the column encoding used by the relay.</summary>
public sealed class ShaderProgramDiagnostics
{
    private readonly Dictionary<string, JArray> files = new(StringComparer.OrdinalIgnoreCase);

    public ShaderProgramDiagnostics(string entry, ShaderProgramText program, JObject report, bool physical)
    {
        foreach (var original in report["items"]!.OfType<JObject>())
        {
            var item = (JObject)original.DeepClone();
            // Related locations may contain the private compiler URI.
            item.Remove("relatedInformation");
            var range = item["range"] as JObject;
            int first = (int?)range?["start"]?["line"] ?? -1;
            int last = (int?)range?["end"]?["line"] ?? first;
            bool inactive = item["tags"] is JArray tags && tags.Values<int>().Contains(1);
            if ((physical || inactive) && range != null &&
                program.TryMapRange(first, last, out var path, out int source))
            {
                range["start"]!["line"] = source;
                range["end"]!["line"] = source + last - first;
                Items(path).Add(item);
            }
            else if (!inactive && (int?)item["severity"] is 1 or 2)
            {
                // Report generated code and ambiguous logical lines once at the program entry.
                item["message"] = $"Program line {first + 1}: " + (string?)item["message"];
                item["range"] = StartRange();
                Items(entry).Add(item);
            }
        }
    }

    private ShaderProgramDiagnostics() { }

    public static ShaderProgramDiagnostics Failure(string entry, string reason)
    {
        var result = new ShaderProgramDiagnostics();
        result.Items(entry).Add(new JObject
        {
            ["source"] = "Shader Tools", ["severity"] = 1, ["message"] = reason, ["range"] = StartRange()
        });
        return result;
    }

    private static JObject StartRange()
    {
        var point = new JObject { ["line"] = 0, ["character"] = 0 };
        return new JObject { ["start"] = point, ["end"] = point.DeepClone() };
    }

    private JArray Items(string path)
    {
        if (!files.TryGetValue(path, out var items)) { files.Add(path, items = new JArray()); }
        return items;
    }

    public JArray ForFile(string path) => files.TryGetValue(path, out var items) ? (JArray)items.DeepClone() : new JArray();
}
