using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ShaderTools.Core.Protocol;

/// <summary>Partitions a compiler report without changing the column encoding used by the relay.</summary>
public sealed class ShaderProgramDiagnostics
{
    private readonly Dictionary<string, JArray> files = new(StringComparer.OrdinalIgnoreCase);

    public ShaderProgramDiagnostics(string entry, ShaderProgramText program, JObject report, bool physical)
    {
        (int Line, int Count, string FilePath, int SourceLine)[]? slices = null;
        foreach (var original in report["items"]!.OfType<JObject>())
        {
            var item = (JObject)original.DeepClone();
            // Related locations may contain the private compiler URI.
            item.Remove("relatedInformation");
            var range = item["range"] as JObject;
            int first = (int?)range?["start"]?["line"] ?? -1;
            int last = (int?)range?["end"]?["line"] ?? first;
            bool inactive = item["tags"] is JArray tags && tags.Values<int>().Contains(1);
            if (inactive)
            {
                // Syntax-tree regions use physical positions even in the presence of #line.
                if (range == null || first < 0 || last < first || last > program.LastLine) { continue; }
                int startByte = (int?)range["start"]?["character"] ?? 0;
                int endByte = (int?)range["end"]?["character"] ?? 0;
                foreach (var part in slices ??= program.EditorSlices().ToArray())
                {
                    if (part.Line > last || (part.Line == last && endByte == 0)) { break; }
                    int from = Math.Max(first, part.Line);
                    int to = Math.Min(last, part.Line + part.Count - 1);
                    if (to < from) { continue; }
                    int start = from == first ? startByte : 0;
                    int end = endByte;
                    if (to < last)
                    {
                        // The last physical line may have no trailing newline in its source.
                        if (!PositionEncodingConverter.TryGetLine(program.Text, to, out int offset, out int length)) { continue; }
                        end = Encoding.UTF8.GetByteCount(program.Text.Substring(offset, length));
                    }
                    if (from == to && start >= end) { continue; }
                    var fragment = (JObject)item.DeepClone();
                    fragment["range"] = new JObject
                    {
                        ["start"] = new JObject { ["line"] = part.SourceLine + from - part.Line, ["character"] = start },
                        ["end"] = new JObject { ["line"] = part.SourceLine + to - part.Line, ["character"] = end }
                    };
                    Items(part.FilePath).Add(fragment);
                }
            }
            else if (physical && range != null &&
                program.TryMapRange(first, last, out var path, out int source))
            {
                range["start"]!["line"] = source;
                range["end"]!["line"] = source + last - first;
                Items(path).Add(item);
            }
            else if ((int?)item["severity"] is 1 or 2)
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
