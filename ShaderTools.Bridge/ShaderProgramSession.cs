using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Preprocessing;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Bridge;

/// <summary>One isolated compiler and a virtual GLSL stage. The caller serializes snapshot updates.</summary>
internal sealed class ShaderProgramSession : IDisposable
{
    private const int MaximumCachedCharacters = 256 * 1024;
    private readonly string root;
    private readonly JObject settings;
    private readonly ShaderProgramSources parts;
    private readonly Dictionary<string, string> overlays = new(StringComparer.OrdinalIgnoreCase);
    private readonly string probeUri;
    private readonly SemaphoreSlim probeGate = new(1, 1);
    private int probeVersion;
    private static readonly HashSet<string> NoIncludes = new();
    private volatile HashSet<string>? dependencies;
    private int version;
    private ProjectServer? server;
    private string? lastStage;
    private volatile CleanReport? clean;
    private volatile bool probeOnNextEdit;

    private sealed class CleanReport(string text, JArray items)
    {
        public readonly string Text = text;
        public readonly JArray Items = (JArray)items.DeepClone();
    }

    // An included file can change without an edit to the assembled text. Never
    // retain compiler state across manual checks or reuse results in that case.
    private static bool MayHaveIncludes(string text) =>
        text.Contains("include") || text.Contains("\\\n") || text.Contains("\\\r");

    private static bool Cacheable(string text) => text.Length <= MaximumCachedCharacters && !MayHaveIncludes(text);

    internal static bool CanReuse(ShaderProgramText program, JObject report) =>
        Cacheable(program.Text) && report["relatedDocuments"] is not { HasValues: true };

    public ShaderProgramSession(string root, JObject settings, string entry, JObject variant, JArray sources, bool validate)
    {
        this.root = root;
        this.settings = (JObject)settings.DeepClone();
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
        if (validate) { this.settings["validate"] = true; }
        var recipe = (JArray)sources.DeepClone();
        if (this.settings["glsl"] is JObject glsl && (string?)glsl["preamble"] is string path && path.Length != 0)
        {
            recipe.AddFirst(path);
            glsl.Remove("preamble");
        }
        parts = ShaderProgramSources.Parse(recipe, root, entry);
        string prefix = Path.Combine(Path.GetDirectoryName(entry)!, ".shader-tools-" + Guid.NewGuid().ToString("N"));
        Uri = new Uri(prefix + extension).AbsoluteUri;
        probeUri = new Uri(prefix + "-lines" + extension).AbsoluteUri;
    }

    public string Uri { get; }
    public bool IsStopped => server?.IsStopped == true;
    public bool HasDefines => settings["defines"] is JObject { HasValues: true };
    public IReadOnlyList<string> Files => parts.Files;
    public bool MayInclude(string file, bool newFile)
    {
        var tree = dependencies;
        // Unresolved includes aren't listed in the server's dependency tree.
        return tree == null || (newFile && tree != NoIncludes) || tree.Contains(file);
    }

    public async Task StartAsync(JObject initialization, string executable, ProcessJob job, Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        server = new ProjectServer(root, settings, executable, null, job, (_, _) => Task.CompletedTask,
            (_, ex) => log("Shader program compiler stopped: " + ex.Message), log, glslOnly: true);
        RequireResult(await server.InitializeAsync(initialization, token).ConfigureAwait(false));
        await server.WriteAsync(Message("initialized", new JObject()), token).ConfigureAwait(false);
    }

    public Task<JObject> RequestAsync(JObject request, CancellationToken token) => server!.RequestAsync(request, token);

    public async Task<ShaderProgramText> UpdateAsync(IReadOnlyList<ShaderDocumentSnapshot> snapshots, CancellationToken token)
    {
        var buffers = new Dictionary<string, ShaderDocumentSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in snapshots)
        {
            if (System.Uri.TryCreate(snapshot.Uri, UriKind.Absolute, out var file) && file.IsFile) { buffers[file.LocalPath] = snapshot; }
        }
        var program = parts.Compose(file =>
        {
            token.ThrowIfCancellationRequested();
            return ReadSource(file);
        }, buffers);
        if (lastStage != null && lastStage == program.Text) { return program; }
        lastStage = null;
        await SetTextAsync(Uri, program.Text, token).ConfigureAwait(false);
        bool hasIncludes = MayHaveIncludes(program.Text);
        dependencies = hasIncludes ? null : NoIncludes;
        if (overlays.Count != 0 || (hasIncludes && buffers.Count != 0))
        {
            await UpdateIncludesAsync(buffers, hasIncludes, token).ConfigureAwait(false);
        }
        if (!hasIncludes && program.Text.Length <= MaximumCachedCharacters) { lastStage = program.Text; }
        return program;
    }

    private async Task SetTextAsync(string uri, string text, CancellationToken token)
    {
        var document = new ShaderDocumentSnapshot(uri, text, ++version);
        if (!server!.OpenDocuments.Contains(new Uri(uri).LocalPath))
        {
            await ProjectRouter.OpenAsync(server, document, "glsl", token, false).ConfigureAwait(false);
            return;
        }
        server.Dependencies.Clear();
        await server.WriteAsync(Message("textDocument/didChange", new JObject
        {
            ["textDocument"] = new JObject { ["uri"] = uri, ["version"] = version },
            ["contentChanges"] = new JArray(new JObject { ["text"] = text }),
        }), token).ConfigureAwait(false);
    }

    private async Task UpdateIncludesAsync(Dictionary<string, ShaderDocumentSnapshot> buffers, bool hasIncludes, CancellationToken token)
    {
        foreach (var file in overlays.Keys.ToArray())
        {
            if (!hasIncludes || !buffers.TryGetValue(file, out var buffer))
            {
                await CloseIncludeAsync(file, token).ConfigureAwait(false);
            }
            else if (overlays[file] != buffer.Text)
            {
                await SetTextAsync(buffer.Uri, buffer.Text, token).ConfigureAwait(false);
                overlays[file] = buffer.Text;
            }
        }
        if (!hasIncludes || buffers.Count == 0) { return; }
        // One unsaved header can introduce another. Replay only reachable snapshots.
        while (true)
        {
            var tree = await ProjectRouter.DependenciesAsync(server!, Uri, token).ConfigureAwait(false);
            bool added = false;
            foreach (var file in tree)
            {
                if (server!.OpenDocuments.Contains(file) || !buffers.TryGetValue(file, out var buffer)) { continue; }
                var header = new ShaderDocumentSnapshot(buffer.Uri, buffer.Text, ++version);
                await ProjectRouter.OpenAsync(server, header, "glsl", token, true).ConfigureAwait(false);
                overlays[file] = buffer.Text;
                added = true;
            }
            if (added) { continue; }
            dependencies = tree;
            foreach (var file in overlays.Keys.Where(file => !tree.Contains(file)).ToArray())
            {
                await CloseIncludeAsync(file, token).ConfigureAwait(false);
            }
            return;
        }
    }

    private async Task CloseIncludeAsync(string file, CancellationToken token)
    {
        // shader-sense retains the last overlay for includers after didClose.
        // Restore the saved text before releasing an edited header.
        if (File.Exists(file))
        {
            string saved = ReadSource(file);
            if (saved != overlays[file]) { await SetTextAsync(new Uri(file).AbsoluteUri, saved, token).ConfigureAwait(false); }
        }
        await server!.WriteAsync(Message("textDocument/didClose", new JObject
        {
            ["textDocument"] = new JObject { ["uri"] = new Uri(file).AbsoluteUri }
        }), token).ConfigureAwait(false);
        server.OpenDocuments.Remove(file);
        server.Dependencies.Clear();
        overlays.Remove(file);
    }

    public async Task<(JObject Report, ShaderProgramLocations Locations)> ReportAsync(ShaderProgramText program,
        IReadOnlyList<ShaderDocumentSnapshot> snapshots, CancellationToken token, Action? ensureCurrent = null)
    {
        // Undo commonly restores the previous valid program. Always use the current
        // source map: identical assembled text can come from different slices.
        if (clean is { } cached && cached.Text == program.Text)
        {
            return (new JObject { ["items"] = cached.Items.DeepClone() }, new ShaderProgramLocations(program, true));
        }
        JObject report;
        JObject? second = null;
        // The server waits for a quiet interval before handling a batch. When the
        // previous compile needed a second pass, submit both queries in one batch.
        if (probeOnNextEdit && Cacheable(program.Text) && program.PhysicalLineProbe() is string earlyProbe)
        {
            (report, second) = await ProbeAsync(earlyProbe, null, token, ensureCurrent).ConfigureAwait(false);
        }
        else { report = await DiagnoseAsync(server!, Uri, token).ConfigureAwait(false); }
        ensureCurrent?.Invoke();
        probeOnNextEdit = false;
        static bool HasIssues(JToken? items) => items is JArray list && list.Any(d => (int?)d["severity"] is 1 or 2);
        bool rootIssues = HasIssues(report["items"]);
        if (!rootIssues && (report["relatedDocuments"] is not JObject related ||
            !related.Properties().Any(p => HasIssues(p.Value["items"]))))
        {
            if (report["items"] is JArray { Count: <= 256 } items && CanReuse(program, report))
            {
                clean = new CleanReport(program.Text, items);
            }
            return (report, new ShaderProgramLocations(program, true));
        }

        var includes = ReadIncludes(report, snapshots, token);
        bool physical = !program.HasLineDirectives;
        if (!physical && rootIssues && includes.Values.All(text => text != null &&
            !ShaderLineDirectives.ObservesLineNumbers(text) && !ShaderDirectives.Read(text).Any(d => d.Name == "line")))
        {
            if (second == null && program.PhysicalLineProbe(allowIncludes: includes.Count != 0) is string probe)
            {
                (_, second) = await ProbeAsync(probe, report, token, ensureCurrent).ConfigureAwait(false);
                ensureCurrent?.Invoke();
            }
            if (second != null && Identities(report).SequenceEqual(Identities(second)))
            {
                physical = true;
                report["items"] = second["items"];
                probeOnNextEdit = true;
            }
        }
        return (report, new ShaderProgramLocations(program, physical, includes));
    }

    private async Task<(JObject Original, JObject Probe)> ProbeAsync(string probe, JObject? original,
        CancellationToken token, Action? ensureCurrent)
    {
        await probeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ensureCurrent?.Invoke();
            var document = new JObject { ["uri"] = probeUri, ["version"] = ++probeVersion };
            var payload = new JObject { ["textDocument"] = document };
            if (probeVersion == 1)
            {
                document["languageId"] = "glsl";
                document["text"] = probe;
                await server!.WriteAsync(Message("textDocument/didOpen", payload), token).ConfigureAwait(false);
            }
            else
            {
                payload["contentChanges"] = new JArray(new JObject { ["text"] = probe });
                await server!.WriteAsync(Message("textDocument/didChange", payload), token).ConfigureAwait(false);
            }
            if (original != null) { return (original, await DiagnoseAsync(server, probeUri, token).ConfigureAwait(false)); }
            var pair = await Task.WhenAll(DiagnoseAsync(server, Uri, token), DiagnoseAsync(server, probeUri, token)).ConfigureAwait(false);
            return (pair[0], pair[1]);
        }
        finally { probeGate.Release(); }
    }

    // Include snapshots can carry their own #line source IDs. glslang can then report
    // a header error on the stage URI, even when the stage has no directives of its own.
    private static Dictionary<string, string?> ReadIncludes(JObject report,
        IReadOnlyList<ShaderDocumentSnapshot> snapshots, CancellationToken token)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (report["relatedDocuments"] is not JObject related || !related.HasValues) { return result; }
        var buffers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in snapshots)
        {
            if (System.Uri.TryCreate(snapshot.Uri, UriKind.Absolute, out var file) && file.IsFile) { buffers[file.LocalPath] = snapshot.Text; }
        }
        int remaining = 4 * 1024 * 1024;
        foreach (var item in related.Properties())
        {
            token.ThrowIfCancellationRequested();
            if (!System.Uri.TryCreate(item.Name, UriKind.Absolute, out var file) || !file.IsFile) { continue; }
            string path = file.LocalPath;
            result[path] = null;
            if (remaining <= 0 || result.Count > 256) { continue; }
            try
            {
                string text = buffers.TryGetValue(path, out var buffer) ? buffer : ReadSource(path);
                remaining -= text.Length;
                if (remaining >= 0) { result[path] = text; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    public void Dispose() => server?.Dispose();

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
    }

    private static string ReadSource(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > 16 * 1024 * 1024) { throw new IOException("Shader source is too large: " + file); }
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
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
}
