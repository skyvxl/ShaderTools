using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Bridge;

/// <summary>A one-shot GLSL analysis. Its settings and diagnostics must never leak into the editor session.</summary>
internal sealed class ShaderProgramChecker(string root, JObject settings, string executable, ProcessJob job, Action<string> log)
{
    public async Task<JObject> CheckAsync(JObject initialization, string entry, JObject variant, JArray sources,
        IReadOnlyList<ShaderDocumentSnapshot> snapshots, CancellationToken token)
    {
        using var session = new ShaderProgramSession(root, settings, entry, variant, sources, validate: true);
        await session.StartAsync(initialization, executable, job, log, token).ConfigureAwait(false);
        var program = await session.UpdateAsync(snapshots, token).ConfigureAwait(false);
        var (report, locations) = await session.ReportAsync(program, snapshots, token).ConfigureAwait(false);
        var diagnostics = new JArray();
        AddDiagnostics(diagnostics, (JArray)report["items"]!, locations, null);
        if (report["relatedDocuments"] is JObject related)
        {
            foreach (var item in related.Properties())
            {
                if (item.Value["items"] is JArray items && Uri.TryCreate(item.Name, UriKind.Absolute, out var file) && file.IsFile)
                {
                    AddDiagnostics(diagnostics, items, locations, file.LocalPath);
                }
            }
        }
        await session.ShutdownAsync(token).ConfigureAwait(false);
        return new JObject { ["diagnostics"] = diagnostics };
    }

    private static void AddDiagnostics(JArray output, JArray items, ShaderProgramLocations locations, string? relatedFile)
    {
        foreach (var item in items.OfType<JObject>())
        {
            if ((int?)item["severity"] is not (1 or 2)) { continue; }
            int? line = (int?)item.SelectToken("range.start.line");
            var issue = new JObject { ["severity"] = item["severity"], ["message"] = item["message"] };
            if (line is int number)
            {
                if (relatedFile == null) { issue["programLine"] = number; }
                var targets = locations.Resolve(number, (int?)item.SelectToken("range.end.line") ?? number, relatedFile);
                if (targets.Count == 1)
                {
                    issue["file"] = targets[0].File;
                    issue["line"] = targets[0].Line;
                }
                else if (targets.Count > 1)
                {
                    issue["candidates"] = new JArray(targets.Take(32).Select(t => new JObject { ["file"] = t.File, ["line"] = t.Line }));
                }
            }
            output.Add(issue);
        }
    }
}
