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
        var (report, physical) = await session.ReportAsync(program, token).ConfigureAwait(false);
        var diagnostics = new JArray();
        AddDiagnostics(diagnostics, (JArray)report["items"]!, physical ? program : null, null);
        if (report["relatedDocuments"] is JObject related)
        {
            foreach (var item in related.Properties())
            {
                if (item.Value["items"] is JArray items && Uri.TryCreate(item.Name, UriKind.Absolute, out var file) && file.IsFile)
                {
                    AddDiagnostics(diagnostics, items, null, file.LocalPath);
                }
            }
        }
        await session.ShutdownAsync(token).ConfigureAwait(false);
        return new JObject { ["diagnostics"] = diagnostics };
    }

    private static void AddDiagnostics(JArray output, JArray items, ShaderProgramText? program, string? relatedFile)
    {
        foreach (var item in items.OfType<JObject>())
        {
            if ((int?)item["severity"] is not (1 or 2)) { continue; }
            int? line = (int?)item.SelectToken("range.start.line");
            var issue = new JObject { ["severity"] = item["severity"], ["message"] = item["message"] };
            if (relatedFile != null)
            {
                issue["file"] = relatedFile;
                issue["line"] = line;
            }
            else if (line is int number)
            {
                issue["programLine"] = number;
                if (program != null && program.TryMap(number, out var file, out var original))
                {
                    issue["file"] = file;
                    issue["line"] = original;
                }
            }
            output.Add(issue);
        }
    }
}
