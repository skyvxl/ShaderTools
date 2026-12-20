using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Generic;
using System.IO;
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
        if ((string?)variant["shadingLanguage"] != "Glsl" || (string?)variant["entryPoint"] != "main")
        {
            throw new ArgumentException("Only GLSL programs with a main entry point are supported.");
        }
        string? stage = (string?)variant["stage"] ?? VariantCatalog.InferProgramStage(entry);
        if (stage == null || VariantCatalog.StageExtension(stage) is not string extension)
        {
            throw new ArgumentException("Specify a shader stage in the variant catalog.");
        }
        Configure(variant, stage);
        var parts = (JArray)sources.DeepClone();
        if (settings["glsl"] is JObject glsl && (string?)glsl["preamble"] is string path && path.Length != 0)
        {
            // Map the preamble like any other part. Subtracting its length from
            // diagnostics in included files would shift those locations as well.
            parts.AddFirst(path);
            glsl.Remove("preamble");
        }
        var buffers = new Dictionary<string, ShaderDocumentSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in snapshots)
        {
            if (Uri.TryCreate(snapshot.Uri, UriKind.Absolute, out var file) && file.IsFile) { buffers[file.LocalPath] = snapshot; }
        }
        var program = ShaderProgramSources.Parse(parts, root, entry).Compose(file =>
        {
            token.ThrowIfCancellationRequested();
            return buffers.TryGetValue(file, out var buffer) ? buffer.Text : ReadSource(file);
        });
        string uri = new Uri(Path.Combine(Path.GetDirectoryName(entry)!, ".shader-tools-" + Guid.NewGuid().ToString("N") + extension)).AbsoluteUri;
        token.ThrowIfCancellationRequested();
        using var server = new ProjectServer(root, settings, executable, null, job, (_, _) => Task.CompletedTask,
            (_, ex) => log("Shader program check failed: " + ex.Message), log);
        RequireResult(await server.InitializeAsync(initialization, token).ConfigureAwait(false));
        await server.WriteAsync(Message("initialized", new JObject()), token).ConfigureAwait(false);
        var document = new ShaderDocumentSnapshot(uri, program.Text, 1);
        await ProjectRouter.OpenAsync(server, document, "glsl", token, false).ConfigureAwait(false);
        if (buffers.Count != 0 && program.Text.IndexOf("include", StringComparison.Ordinal) >= 0)
        {
            await OpenIncludesAsync(server, uri, buffers, token).ConfigureAwait(false);
        }
        var report = await DiagnoseAsync(server, uri, token).ConfigureAwait(false);
        bool physical = !program.HasLineDirectives;
        if (!physical && report["items"]!.Any(d => (int?)d["severity"] is 1 or 2) &&
            program.PhysicalLineProbe() is string probe)
        {
            // The first pass is authoritative. Only use positions from a matching
            // report, never a new error, a reordered list or a different warning.
            await server.WriteAsync(Message("textDocument/didChange", new JObject
            {
                ["textDocument"] = new JObject { ["uri"] = uri, ["version"] = 2 },
                ["contentChanges"] = new JArray(new JObject { ["text"] = probe }),
            }), token).ConfigureAwait(false);
            var second = await DiagnoseAsync(server, uri, token).ConfigureAwait(false);
            if (Identities(report).SequenceEqual(Identities(second)))
            {
                physical = true;
                report["items"] = second["items"];
            }
        }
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
        await server.ShutdownAsync(token).ConfigureAwait(false);
        return new JObject { ["diagnostics"] = diagnostics };
    }

    private void Configure(JObject variant, string stage)
    {
        // With entryPoint set, the native variant API also emits SPIR-V, even on desktop GL.
        // Apply the same macro precedence to a normal document and keep the original compiler target.
        var defines = (JObject?)variant["defines"]?.DeepClone() ?? new JObject();
        defines.Merge(settings["defines"]);
        defines.Merge(settings["stageDefine"]?[stage]);
        settings["defines"] = defines;
        var includes = (JArray?)variant["includes"]?.DeepClone() ?? new JArray();
        if (settings["includes"] is JArray paths) { includes.Merge(paths, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Union }); }
        settings["includes"] = includes;
        settings["automaticVariantDiscovery"] = false;
        settings["validate"] = true;
    }

    private static string ReadSource(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > 16 * 1024 * 1024) { throw new IOException("Shader source is too large: " + file); }
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task OpenIncludesAsync(ProjectServer server, string uri,
        Dictionary<string, ShaderDocumentSnapshot> buffers, CancellationToken token)
    {
        // Editing one header may introduce another include. Only replay reachable buffers.
        while (true)
        {
            var tree = await ProjectRouter.DependenciesAsync(server, uri, token).ConfigureAwait(false);
            bool added = false;
            foreach (string file in tree)
            {
                if (server.OpenDocuments.Contains(file) || !buffers.TryGetValue(file, out var buffer)) { continue; }
                await ProjectRouter.OpenAsync(server, buffer, "glsl", token, true).ConfigureAwait(false);
                added = true;
            }
            if (!added) { break; }
        }
    }

    private static async Task<JObject> DiagnoseAsync(ProjectServer server, string uri, CancellationToken token)
    {
        var request = Message("textDocument/diagnostic", new JObject { ["textDocument"] = new JObject { ["uri"] = uri } });
        var result = RequireResult(await server.RequestAsync(request, token).ConfigureAwait(false));
        if (result["items"] is not JArray) { throw new IOException("The compiler did not return a diagnostic report."); }
        return result;
    }

    private static JObject Message(string method, JObject parameters) =>
        new JObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };

    private static JObject RequireResult(JObject reply) =>
        reply["result"] as JObject ?? throw new IOException((string?)reply.SelectToken("error.message") ?? "Missing compiler response.");

    private static IEnumerable<(int?, string?)> Identities(JObject report) =>
        report["items"]!.Select(d => ((int?)d["severity"], (string?)d["message"]));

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
