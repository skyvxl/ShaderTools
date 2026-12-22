using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Bridge;

/// <summary>Multiplexes one editor connection over project-scoped shader-sense processes.</summary>
internal sealed class ProjectRouter : ILspTransport, IDisposable
{
    private readonly string executable;
    private readonly string? formatDirectory;
    private readonly ShaderConfigurationStore configurations;
    private readonly PositionEncodingConverter documents;
    private readonly ProcessJob job;
    private readonly Action<string> log;
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private readonly SemaphoreSlim writeGate;
    private readonly BlockingCollection<(ProjectServer? source, JObject message, bool retiring, Func<bool>? accept)> incoming = new(256);
    private readonly Dictionary<string, ProjectServer> preambleDiagnostics = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProjectServer> servers = new ConcurrentDictionary<string, ProjectServer>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProjectServer> owners = new ConcurrentDictionary<string, ProjectServer>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> languages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (ProjectServer server, JToken id)> callbacks = new ConcurrentDictionary<string, (ProjectServer, JToken)>();
    private readonly object checkGate = new object();
    private readonly ShaderProgramChecker checker;
    private (JToken Id, CancellationTokenSource Cancellation)? programCheck;
    private long callbackId;
    private string workspace;
    private JObject? initialization;
    private bool overlaysDirty;
    private volatile bool shuttingDown;
    private JObject? selection;
    private volatile LiveShaderPrograms live = LiveShaderPrograms.Empty;
    private JObject? variant;
    private ProjectServer? variantServer;
    // Immutable after publication. Local inspection and the server reader run concurrently with routing.
    private volatile Dictionary<string, string> compilationRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public ProjectRouter(string server, string workspace, string? formatDirectory, ShaderConfigurationStore configurations,
        PositionEncodingConverter documents, ProcessJob job, Action<string> log, SemaphoreSlim writeGate)
    {
        this.writeGate = writeGate;
        executable = Path.GetFullPath(server);
        this.workspace = workspace;
        this.formatDirectory = formatDirectory;
        this.configurations = configurations;
        this.documents = documents;
        this.job = job;
        this.log = log;
        checker = new ShaderProgramChecker(executable, job, log);
    }

    public string? CompilationRoot(string uri) =>
        live.ForFile(Key(uri)) is { Ordered: true } selected ? selected.Entry.AbsoluteUri : NativeRoot(uri);

    public JObject? ProgramVariant(string uri) => live.ForFile(Key(uri))?.Variant;

    private string? NativeRoot(string uri) =>
        compilationRoots.TryGetValue(Key(uri), out string root) ? root : null;

    public async Task<JObject?> ReadAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        try
        {
            while (true)
            {
                var item = await Task.Run(() => incoming.Take(linked.Token), linked.Token).ConfigureAwait(false);
                if (item.accept != null && !item.accept()) { continue; }
                if (item.source == null || AcceptNotification(item.source, item.message, item.retiring)) { return item.message; }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return null; }
    }

    public async Task WriteAsync(JObject message, CancellationToken token)
    {
        string? method = (string?)message["method"];
        string? uri = (string?)message.SelectToken("params.textDocument.uri") ?? (string?)message.SelectToken("params.uri");
        if (initialization == null && method != "initialize")
        {
            if (message["id"] != null) { Publish(RequestLifetime.Error(message["id"]!, -32002, "Initialize the shader server first.")); }
            return;
        }
        if (method == "shaderTools/checkProgram")
        {
            if (message["id"] != null) { _ = ForwardAsync(message, CheckProgramAsync(message)); }
            return;
        }
        if (overlaysDirty && message["id"] != null && method != null && method != "shutdown")
        {
            await SyncOverlaysAsync(token).ConfigureAwait(false);
        }
        switch (method)
        {
            case null:
                if (callbacks.TryRemove((string?)message["id"] ?? "", out var target))
                {
                    message["id"] = target.id;
                    if (IsCurrent(target.server)) { await target.server.WriteAsync(message, token).ConfigureAwait(false); }
                }
                return;
            case "initialize":
                if (initialization != null)
                {
                    Publish(RequestLifetime.Error(message["id"]!, -32600, "Shader server is already initialized."));
                    return;
                }
                initialization = (JObject)message.DeepClone();
                if (Uri.TryCreate((string?)message.SelectToken("params.rootUri"), UriKind.Absolute, out Uri root) && root.IsFile)
                {
                    workspace = root.LocalPath;
                }
                var initial = Start(workspace);
                JObject response = await initial.InitializeAsync(message, token).ConfigureAwait(false);
                response["id"] = message["id"]!.DeepClone();
                Publish(response);
                return;
            case "initialized":
                var initialServer = servers[workspace];
                await initialServer.WriteAsync(message, token).ConfigureAwait(false);
                WatchPreambles(initialServer);
                return;
            case "exit":
                return;
            case "shutdown":
                shuttingDown = true;
                StopPrograms();
                lock (checkGate) { programCheck?.Cancellation.Cancel(); }
                checker.Dispose();
                using (var grace = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    grace.CancelAfter(TimeSpan.FromSeconds(1));
                    await Task.WhenAll(servers.Values.Select(server => server.ShutdownAsync(grace.Token))).ConfigureAwait(false);
                }
                Publish(Result(message, JValue.CreateNull()));
                return;
            case "$/cancelRequest":
                lock (checkGate)
                {
                    if (programCheck is { } check && JToken.DeepEquals(check.Id, message.SelectToken("params.id")))
                    {
                        check.Cancellation.Cancel();
                    }
                }
                // The relay has already replied to VS. The stock server's cancel handler can remove
                // unrelated queued requests. Let the original result drain under its unique wire ID.
                return;
            case "workspace/didChangeConfiguration":
            case "workspace/didChangeWatchedFiles":
                await ReloadAsync(method == "workspace/didChangeWatchedFiles" ? message : null, token).ConfigureAwait(false);
                return;
            case "textDocument/didChangeShaderVariant":
                await SelectVariantAsync(message, token).ConfigureAwait(false);
                return;
            case "workspace/symbol":
                _ = ForwardAsync(message, WorkspaceSymbolsAsync(message));
                return;
            case "textDocument/didOpen" when uri != null:
                languages[Key(uri)] = (string?)message.SelectToken("params.textDocument.languageId") ?? "glsl";
                break;
        }

        if (uri == null)
        {
            if (message["id"] != null)
            {
                var fallback = await GetServerAsync(workspace, token).ConfigureAwait(false);
                _ = ForwardAsync(message, fallback.RequestAsync(message, lifetime.Token));
            }
            else
            {
                foreach (var server in servers.Values) { await server.WriteAsync(message, token).ConfigureAwait(false); }
            }
            return;
        }

        string key = Key(uri);
        if (message["id"] != null && !owners.ContainsKey(key) && CompilationRoot(uri) == null)
        {
            Publish(RequestLifetime.Error(message["id"]!, -32602, "Open this shader before requesting analysis."));
            return;
        }
        ProjectServer owner = owners.TryGetValue(key, out ProjectServer current) ? current :
            await GetServerAsync(ProjectRoot(NativeRoot(uri) ?? uri), token).ConfigureAwait(false);
        if (method == "textDocument/didOpen")
        {
            owners[key] = owner;
            RetireUnused();
        }
        if (message["id"] != null)
        {
            if (live.ForRequest(key, method!) is { } program)
            {
                _ = ForwardAsync(message, program.RequestAsync(message, key, query => owner.RequestAsync(query, lifetime.Token)),
                    document: key, program: program);
                return;
            }
            bool glsl = languages.TryGetValue(key, out string language) && language == "glsl";
            var responseTask = method switch
            {
                "textDocument/signatureHelp" when glsl =>
                    NestedSignatureHelp.RequestAsync(message, documents, query => owner.RequestAsync(query, lifetime.Token)),
                "textDocument/inlayHint" or "textDocument/hover" when glsl =>
                    ShaderMacroParameters.RequestAsync(message, documents, query => owner.RequestAsync(query, lifetime.Token)),
                "textDocument/definition" when glsl =>
                    ShaderMacroDefinition.RequestAsync(message, documents, owner.RequestAsync, lifetime.Token),
                _ => owner.RequestAsync(message, lifetime.Token)
            };
            bool localFields = glsl && method is "textDocument/definition" or "textDocument/hover" or "textDocument/completion" &&
                owner != variantServer &&
                string.IsNullOrEmpty((string?)owner.Settings.SelectToken("glsl.preamble"));
            _ = ForwardAsync(message, responseTask, owner, key, localFields);
        }
        else
        {
            if (method == "textDocument/didOpen")
            {
                JObject item = (JObject)message.SelectToken("params.textDocument")!;
                var snapshot = new ShaderDocumentSnapshot(uri, (string?)item["text"] ?? "", (int?)item["version"] ?? 0);
                await OpenAsync(owner, snapshot, languages[key], token, owner.OpenDocuments.Count != 0 || owner == variantServer).ConfigureAwait(false);
            }
            else if (method is "textDocument/didChange" or "textDocument/didSave" or "textDocument/didClose")
            {
                foreach (var server in servers.Values.Where(server => server.OpenDocuments.Contains(key)))
                {
                    await server.WriteAsync(message, token).ConfigureAwait(false);
                    if (method == "textDocument/didClose") { server.OpenDocuments.Remove(key); }
                    foreach (var root in server.Dependencies.Where(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase) || pair.Value.Contains(key)).Select(pair => pair.Key).ToArray())
                    {
                        server.Dependencies.Remove(root);
                    }
                }
            }
            else { await owner.WriteAsync(message, token).ConfigureAwait(false); }
            if (method == "textDocument/didClose")
            {
                owners.TryRemove(key, out _);
                languages.Remove(key);
                Publish(Notification("textDocument/publishDiagnostics", new JObject { ["uri"] = uri, ["diagnostics"] = new JArray() }));
                RetireUnused();
            }
            if (method is "textDocument/didOpen" or "textDocument/didChange" or "textDocument/didClose" or "textDocument/didSave")
            {
                IReadOnlyList<ShaderDocumentSnapshot>? snapshots = null;
                foreach (var program in live.All)
                {
                    if (program.Contains(key) || program.MayInclude(key, method == "textDocument/didOpen"))
                    {
                        program.Refresh(snapshots ??= documents.CaptureOpenDocuments());
                    }
                }
            }
            overlaysDirty = true;
        }
    }

    private static string Key(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out Uri file) && file.IsFile
        ? Path.GetFullPath(file.LocalPath) : uri;

    private string ProjectRoot(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri file) || !file.IsFile) { return workspace; }
        return Path.GetDirectoryName(ShaderConfiguration.FindConfigurationPath(workspace, file.LocalPath))!;
    }

    private JObject Settings(string root) =>
        configurations.LoadDocument(workspace, Path.Combine(root, ShaderConfiguration.FileName)).Settings;

    private ProjectServer Start(string root)
    {
        var server = new ProjectServer(root, Settings(root), executable, formatDirectory, job, FromServerAsync, ServerFailed, log);
        servers[root] = server;
        return server;
    }

    private async Task<ProjectServer> GetServerAsync(string root, CancellationToken token)
    {
        if (servers.TryGetValue(root, out var existing)) { return existing; }
        var server = Start(root);
        JObject reply = await server.InitializeAsync(initialization!, token).ConfigureAwait(false);
        if (reply["error"] != null) { throw new IOException("Project compiler initialization failed: " + reply["error"]); }
        await server.WriteAsync(Notification("initialized", new JObject()), token).ConfigureAwait(false);
        WatchPreambles(server);
        return server;
    }

    private void WatchPreambles(ProjectServer server) => server.WatchPreambles(() => _ = ReloadPreambleAsync(server));

    private async Task SelectVariantAsync(JObject message, CancellationToken token)
    {
        if (variantServer != null)
        {
            await variantServer.SetVariantAsync(Notification("textDocument/didChangeShaderVariant", new JObject { ["shaderVariant"] = null }), token).ConfigureAwait(false);
        }
        selection = message["params"] as JObject;
        variant = selection?["sources"] == null ? selection?["shaderVariant"] as JObject : null;
        variantServer = null;
        if ((string?)variant?["url"] is string root)
        {
            variantServer = await GetServerAsync(ProjectRoot(root), token).ConfigureAwait(false);
            await variantServer.SetVariantAsync(message, token).ConfigureAwait(false);
        }
        await RefreshVariantAsync(token).ConfigureAwait(false);
        await MoveDocumentsAsync(token).ConfigureAwait(false);
        // Restore standalone reports only after the new native variant and its owners are ready.
        SwitchPrograms();
        overlaysDirty = true;
        RetireUnused();
    }

    private void StopPrograms()
    {
        var previous = live;
        live = LiveShaderPrograms.Empty;
        foreach (var program in previous.All) { program.Dispose(); }
    }

    private IEnumerable<JObject> SelectedPrograms()
    {
        if (selection?["shaderVariant"] is not JObject) { yield break; }
        if (selection["sources"] is JArray && selection["otherPrograms"] is JArray others)
        {
            foreach (var item in others.OfType<JObject>().Where(item => item["sources"] is JArray)
                .Take(VariantSelection.MaxPrograms - 1))
            {
                yield return item;
            }
        }
        yield return selection;
    }

    private void SwitchPrograms(Func<LiveShaderProgram, bool>? restart = null)
    {
        var previous = live;
        var programs = new List<LiveShaderProgram>();
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recipes = SelectedPrograms().Reverse().ToArray();
        if (recipes.Length > 1)
        {
            // On .NET Framework each compiler's redirected pipes can occupy worker threads
            // while idle. Leave room for the relay and compiler startup during a batch restore.
            ThreadPool.GetMinThreads(out int workers, out int io);
            int minimum = 3 * recipes.Length + 8;
            if (workers < minimum) { ThreadPool.SetMinThreads(minimum, io); }
        }
        // The last entry takes priority if a client repeats a stage.
        foreach (var recipe in recipes)
        {
            if (recipe["shaderVariant"] is not JObject selected ||
                (string?)selected["shadingLanguage"] != "Glsl" || (string?)selected["entryPoint"] != "main" ||
                !Uri.TryCreate((string?)selected["url"], UriKind.Absolute, out var entry) || !entry.IsFile ||
                !entries.Add(entry.LocalPath)) { continue; }
            var sources = recipe["sources"] as JArray;
            var existing = previous.ForFile(entry.LocalPath);
            bool reload = restart == null && recipe["refresh"] is JValue { Value: true };
            if (!reload && existing != null && existing.Matches(selected, sources) && restart?.Invoke(existing) != true)
            {
                programs.Add(existing);
                continue;
            }
            try
            {
                var program = StartProgram(entry, selected, sources);
                if (program != null) { programs.Add(program); }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                log("Cannot activate GLSL program: " + ex.Message);
                Publish(Notification("window/showMessage", new JObject { ["type"] = 1, ["message"] = ex.Message }));
            }
        }

        programs.Reverse();
        var next = new LiveShaderPrograms(programs);
        live = next;
        foreach (var program in previous.All)
        {
            if (!programs.Contains(program)) { program.Dispose(); }
        }
        bool reselected = restart == null && programs.Count == previous.All.Count;
        foreach (var program in programs)
        {
            // Reactivating the same entry also picks up externally edited, unwatched source files.
            if (!previous.All.Contains(program) || (reselected && programs.Last() == program)) { program.Refresh(); }
            else if (program.Files.Any(file => next.ForFile(file) == program && previous.ForFile(file) != program))
            {
                program.Republish();
            }
        }
        foreach (string path in previous.Files)
        {
            if (next.ForFile(path) != null) { continue; }
            string uri = new Uri(path).AbsoluteUri;
            Publish(Notification("textDocument/publishDiagnostics", new JObject { ["uri"] = uri, ["diagnostics"] = new JArray() }),
                accept: () => live.ForFile(path) == null);
            if (owners.TryGetValue(path, out var owner)) { _ = RestoreDiagnosticsAsync(owner, uri); }
        }
    }

    private LiveShaderProgram? StartProgram(Uri entry, JObject selected, JArray? sources)
    {
        string root = ProjectRoot(entry.AbsoluteUri);
        var settings = Settings(root);
        // Keep the stock variant for native header ownership. On desktop GL, obtain
        // the stage diagnostics via validation instead of the SPIR-V emission path.
        if (sources == null && ((string?)settings.SelectToken("glsl.targetClient") != "None" ||
            (string?)settings.SelectToken("glsl.spirvVersion") != "None" ||
            ((string?)selected["stage"] ?? VariantCatalog.InferProgramStage(entry.LocalPath)) == null)) { return null; }
        var session = new ShaderProgramSession(root, settings, entry.LocalPath, selected,
            sources ?? new JArray(entry.LocalPath), validate: false);
        LiveShaderProgram? program = null;
        program = new LiveShaderProgram(session, entry, selected, sources, documents,
            ct => session.StartAsync(initialization!, executable, job, log, ct),
            (parameters, accept) =>
            {
                string file = Key((string)parameters["uri"]!);
                // Recheck after queueing: a newer activation can take over a shared file.
                if (live.ForFile(file) != program) { return; }
                Publish(Notification("textDocument/publishDiagnostics", parameters),
                    accept: () => accept() && live.ForFile(file) == program);
            }, log);
        return program;
    }

    private async Task RestoreDiagnosticsAsync(ProjectServer owner, string uri)
    {
        int? version = documents.GetDocumentVersion(uri);
        var nativeVariant = variant;
        try
        {
            var reply = await owner.RequestAsync(Notification("textDocument/diagnostic",
                new JObject { ["textDocument"] = new JObject { ["uri"] = uri } }), lifetime.Token).ConfigureAwait(false);
            if (reply.SelectToken("result.items") is JArray items)
            {
                Publish(Notification("textDocument/publishDiagnostics", new JObject { ["uri"] = uri, ["diagnostics"] = items }),
                    owner, accept: () => variant == nativeVariant && live.ForFile(Key(uri)) == null &&
                        documents.GetDocumentVersion(uri) == version);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            log("Standalone diagnostics unavailable: " + ex.Message);
        }
    }

    private async Task RefreshVariantAsync(CancellationToken token)
    {
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (variantServer != null && (string?)variant?["url"] is string uri)
        {
            roots[Key(uri)] = uri;
            foreach (string key in await DependenciesAsync(variantServer, uri, token).ConfigureAwait(false)) { roots[key] = uri; }
        }
        compilationRoots = roots;
    }

    private async Task MoveDocumentsAsync(CancellationToken token)
    {
        foreach (var document in documents.CaptureOpenDocuments())
        {
            string key = Key(document.Uri);
            if (!languages.TryGetValue(key, out string language)) { continue; }
            string destination = ProjectRoot(NativeRoot(document.Uri) ?? document.Uri);
            var server = await GetServerAsync(destination, token).ConfigureAwait(false);
            owners[key] = server;
            await OpenAsync(server, document, language, token, server.OpenDocuments.Count != 0 || server == variantServer).ConfigureAwait(false);
        }
    }

    internal static async Task OpenAsync(ProjectServer server, ShaderDocumentSnapshot document, string language, CancellationToken token, bool invalidateIncluders)
    {
        if (!server.OpenDocuments.Add(Key(document.Uri))) { return; }
        server.Dependencies.Clear();
        int initialVersion = invalidateIncluders && document.Version > int.MinValue ? document.Version - 1 : document.Version;
        await server.WriteAsync(Notification("textDocument/didOpen", new JObject { ["textDocument"] = new JObject {
            ["uri"] = document.Uri, ["languageId"] = language, ["version"] = initialVersion, ["text"] = document.Text
        } }), token).ConfigureAwait(false);
        if (invalidateIncluders)
        {
            await server.WriteAsync(Notification("textDocument/didChange", new JObject {
                ["textDocument"] = new JObject { ["uri"] = document.Uri, ["version"] = document.Version },
                ["contentChanges"] = new JArray(new JObject { ["text"] = document.Text })
            }), token).ConfigureAwait(false);
        }
    }

    private async Task SyncOverlaysAsync(CancellationToken token)
    {
        if (variantServer != null)
        {
            await RefreshVariantAsync(token).ConfigureAwait(false);
            await MoveDocumentsAsync(token).ConfigureAwait(false);
        }
        var snapshots = documents.CaptureOpenDocuments().ToDictionary(d => Key(d.Uri), StringComparer.OrdinalIgnoreCase);
        await Task.WhenAll(servers.Values.Select(server => SyncServerOverlaysAsync(server, snapshots, token))).ConfigureAwait(false);
        if (variantServer != null)
        {
            // Promoting the unsaved dependencies can change the active variant's include tree.
            // Route the very first subsequent editor query using the converged tree.
            var previous = compilationRoots;
            await RefreshVariantAsync(token).ConfigureAwait(false);
            if (previous.Count != compilationRoots.Count || previous.Keys.Any(key => !compilationRoots.ContainsKey(key)))
            {
                await MoveDocumentsAsync(token).ConfigureAwait(false);
                await Task.WhenAll(servers.Values.Select(server => SyncServerOverlaysAsync(server, snapshots, token))).ConfigureAwait(false);
                RetireUnused();
            }
        }
        overlaysDirty = false;
    }

    private async Task SyncServerOverlaysAsync(ProjectServer server, IReadOnlyDictionary<string, ShaderDocumentSnapshot> snapshots, CancellationToken token)
    {
        var primary = new HashSet<string>(owners.Where(pair => pair.Value == server).Select(pair => pair.Key), StringComparer.OrdinalIgnoreCase);
        var roots = primary.Where(key => snapshots.TryGetValue(key, out var source) && source.Text.IndexOf("include", StringComparison.Ordinal) >= 0)
            .Select(key => snapshots[key].Uri).ToList();
        if (server == variantServer && (string?)variant?["url"] is string selected && !roots.Contains(selected, StringComparer.OrdinalIgnoreCase))
        {
            roots.Add(selected);
        }
        HashSet<string> desired = primary;
        if (snapshots.Keys.Any(key => !primary.Contains(key)))
        {
            // An unsaved header can introduce another include which does not exist in its on-disk
            // text. Each iteration opens at least one previously unseen snapshot or finishes.
            while (true)
            {
                desired = new HashSet<string>(primary, StringComparer.OrdinalIgnoreCase);
                foreach (string uri in roots)
                {
                    var tree = await DependenciesAsync(server, uri, token).ConfigureAwait(false);
                    desired.UnionWith(tree.Where(snapshots.ContainsKey));
                }
                bool added = false;
                foreach (string key in desired.Where(key => !server.OpenDocuments.Contains(key)))
                {
                    if (!snapshots.TryGetValue(key, out var snapshot) || !languages.TryGetValue(key, out string language)) { continue; }
                    // Stock promotes its cached dependency to an open document on didOpen. A
                    // subsequent didChange invalidates the cached analysis of its includers.
                    await OpenAsync(server, snapshot, language, token, invalidateIncluders: true).ConfigureAwait(false);
                    added = true;
                }
                if (!added) { break; }
            }
        }
        foreach (string key in server.OpenDocuments.Where(key => !desired.Contains(key)).ToArray())
        {
            await server.WriteAsync(Notification("textDocument/didClose", new JObject { ["textDocument"] = new JObject { ["uri"] = new Uri(key).AbsoluteUri } }), token).ConfigureAwait(false);
            server.OpenDocuments.Remove(key);
            server.Dependencies.Clear();
        }
    }

    internal static async Task<HashSet<string>> DependenciesAsync(ProjectServer server, string uri, CancellationToken token)
    {
        // Refreshing variant ownership and synchronizing overlays often ask for the
        // same tree. Only reuse successful replies until the next dependency change.
        string root = Key(uri);
        if (server.Dependencies.TryGetValue(root, out var cached)) { return cached; }
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reply = await server.RequestAsync(Notification("textDocument/dependencyTree", new JObject { ["uri"] = uri }), token).ConfigureAwait(false);
        if (reply["error"] == null && reply["result"] is JObject node)
        {
            foreach (var url in node.Descendants().OfType<JProperty>().Where(p => p.Name == "url" && p.Value.Type == JTokenType.String))
            {
                result.Add(Key((string)url.Value!));
            }
            server.Dependencies[root] = result;
        }
        return result;
    }

    private async Task ReloadPreambleAsync(ProjectServer server)
    {
        try
        {
            await writeGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                if (!shuttingDown && IsCurrent(server))
                {
                    documents.ProcessClientMessage(Notification("workspace/didChangeWatchedFiles", new JObject()));
                    await ReloadAsync(null, lifetime.Token, server).ConfigureAwait(false);
                }
            }
            finally { writeGate.Release(); }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            log("Shader preamble reload failed for " + server.Root + ": " + ex.Message);
            lifetime.Cancel();
        }
    }

    private async Task ReloadAsync(JObject? watchedFiles, CancellationToken token, ProjectServer? changedPreamble = null)
    {
        // shader-sense requests its config asynchronously. Restart only changed projects so the
        // following request always sees the replacement config (including deleted JSON layers).
        foreach (var server in servers.Values)
        {
            if (changedPreamble != null && server != changedPreamble) { continue; }
            if (server == changedPreamble || !JToken.DeepEquals(server.Settings, Settings(server.Root))) { Remove(server); }
            else if (watchedFiles != null)
            {
                server.Dependencies.Clear();
                await server.WriteAsync(watchedFiles, token).ConfigureAwait(false);
            }
        }
        if ((string?)variant?["url"] is string uri)
        {
            string root = ProjectRoot(uri);
            var destination = await GetServerAsync(root, token).ConfigureAwait(false);
            if (destination != variantServer)
            {
                if (variantServer != null && IsCurrent(variantServer))
                {
                    await variantServer.SetVariantAsync(Notification("textDocument/didChangeShaderVariant", new JObject { ["shaderVariant"] = null }), token).ConfigureAwait(false);
                }
                variantServer = destination;
                await variantServer.SetVariantAsync(Notification("textDocument/didChangeShaderVariant", new JObject { ["shaderVariant"] = variant.DeepClone() }), token).ConfigureAwait(false);
            }
            // Replay the root's current buffer before asking the compiler which headers are active.
            await MoveDocumentsAsync(token).ConfigureAwait(false);
            await RefreshVariantAsync(token).ConfigureAwait(false);
        }
        await MoveDocumentsAsync(token).ConfigureAwait(false);
        overlaysDirty = true;
        if (!owners.IsEmpty || variantServer != null) { RetireUnused(); }
        if (selection?["shaderVariant"] is JObject)
        {
            if (watchedFiles == null)
            {
                SwitchPrograms(program => changedPreamble == null ||
                    string.Equals(ProjectRoot(program.Entry.AbsoluteUri), changedPreamble.Root, StringComparison.OrdinalIgnoreCase));
            }
            else if (watchedFiles.SelectToken("params.changes") is JArray changes)
            {
                var changed = changes.OfType<JObject>()
                    .Where(change => (string?)change["uri"] is string path && documents.GetDocumentVersion(path) == null)
                    .Select(change => (File: Key((string)change["uri"]!), Created: (int?)change["type"] == 1)).ToArray();
                if (changed.Any(c => string.Equals(Path.GetFileName(c.File), ShaderConfiguration.FileName, StringComparison.OrdinalIgnoreCase)))
                {
                    SwitchPrograms(_ => true);
                    return;
                }
                var restart = new HashSet<LiveShaderProgram>();
                foreach (var program in live.All)
                {
                    if (changed.Any(c => !program.Contains(c.File) && program.MayInclude(c.File, c.Created))) { restart.Add(program); }
                    else if (changed.Any(c => program.Contains(c.File))) { program.Refresh(); }
                }
                if (restart.Count > 0) { SwitchPrograms(restart.Contains); }
            }
        }
        if (changedPreamble != null) { await SyncOverlaysAsync(token).ConfigureAwait(false); }
    }

    private async Task<JObject> CheckProgramAsync(JObject request)
    {
        var id = request["id"]!;
        if (request["params"] is not JObject parameters || parameters["variant"] is not JObject selected ||
            !Uri.TryCreate((string?)selected["url"], UriKind.Absolute, out var entry) || !entry.IsFile ||
            parameters["sources"] is not JArray sources)
        {
            return RequestLifetime.Error(id, -32602, "Choose a GLSL variant with a source file.");
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        lock (checkGate)
        {
            if (programCheck != null) { return RequestLifetime.Error(id, -32001, "Another program check is running."); }
            programCheck = (id, cancellation);
        }
        try
        {
            cancellation.CancelAfter(TimeSpan.FromSeconds(12));
            string root = ProjectRoot(entry.AbsoluteUri);
            var settings = (JObject)Settings(root).DeepClone();
            var snapshots = documents.CaptureOpenDocuments();
            var token = cancellation.Token;
            var result = await Task.Run(() => checker.CheckAsync(initialization!, root, settings, entry.LocalPath, selected,
                sources, snapshots, token), token).ConfigureAwait(false);
            return Result(request, result);
        }
        catch (OperationCanceledException) { return RequestLifetime.Error(id, -32800, "Program check cancelled or timed out."); }
        catch (Exception ex) { return RequestLifetime.Error(id, -32603, "Cannot check the shader program. " + ex.Message); }
        finally { lock (checkGate) { programCheck = null; } }
    }

    private async Task<JObject> WorkspaceSymbolsAsync(JObject message)
    {
        string query = (string?)message.SelectToken("params.query") ?? "";
        var replies = await Task.WhenAll(servers.Values.Select(server => server.RequestAsync(message, lifetime.Token))).ConfigureAwait(false);
        var symbols = new SortedDictionary<string, JToken>(StringComparer.Ordinal);
        foreach (var reply in replies)
        {
            if (reply["error"] != null) { return reply; }
            foreach (var symbol in reply["result"] as JArray ?? new JArray())
            {
                if (((string?)symbol["name"] ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) { continue; }
                string key = symbol["name"] + "\n" + symbol["kind"] + "\n" + symbol["location"]?.ToString(Formatting.None);
                symbols[key] = symbol;
            }
        }
        return Result(message, new JArray(symbols.Values));
    }

    private async Task ForwardAsync(JObject request, Task<JObject> operation, ProjectServer? owner = null,
        string? document = null, bool localFields = false, LiveShaderProgram? program = null)
    {
        try
        {
            bool definition = (string?)request["method"] == "textDocument/definition";
            long generation = definition || localFields ? documents.DocumentGeneration : -1;
            JObject reply = await operation.ConfigureAwait(false);
            reply["id"] = request["id"]!.DeepClone();
            if ((document != null && live.ForRequest(document, (string)request["method"]!) != program) ||
                (owner != null && (!IsCurrent(owner) || (document != null && owners.TryGetValue(document, out var current) && current != owner))))
            {
                reply = RequestLifetime.Error(request["id"]!, -32801, "Shader project changed during analysis.");
            }
            else if (generation >= 0)
            {
                if (definition) { LocalShaderFeatures.TryIncludeDefinition(request, reply, documents, generation); }
                if (localFields) { ShaderFieldDefinition.TryResolve(request, reply, documents, generation, owner!.Settings["defines"] as JObject); }
            }
            Publish(reply);
        }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested)
            {
                Publish(RequestLifetime.Error(request["id"]!, -32801, "Project analysis changed: " + ex.Message));
            }
        }
    }

    private bool IsCurrent(ProjectServer server) => servers.TryGetValue(server.Root, out var current) && current == server;

    private Task FromServerAsync(ProjectServer server, JObject message)
    {
        if (!IsCurrent(server)) { return Task.CompletedTask; }
        if (message["id"] is JToken id)
        {
            if (callbacks.Count >= 128) { return server.WriteAsync(RequestLifetime.Error(id, -32001, "Too many compiler callbacks."), lifetime.Token); }
            string proxyId = "project-callback/" + Interlocked.Increment(ref callbackId);
            callbacks[proxyId] = (server, id.DeepClone());
            message["id"] = proxyId;
        }
        Publish(message, server);
        return Task.CompletedTask;
    }

    private bool AcceptNotification(ProjectServer server, JObject message, bool retiring)
    {
        if (!retiring && !IsCurrent(server)) { return false; }
        if ((string?)message["method"] == "textDocument/publishDiagnostics" && (string?)message.SelectToken("params.uri") is string uri)
        {
            string path = Key(uri);
            if (live.ForFile(path) != null) { return false; }
            if (retiring)
            {
                if (!preambleDiagnostics.TryGetValue(path, out var previous) || previous != server) { return false; }
                return preambleDiagnostics.Remove(path);
            }
            if (owners.TryGetValue(path, out var owner) && owner != server) { return false; }
            if (server.PreamblePaths.Contains(path) && message.SelectToken("params.diagnostics") is JArray { Count: > 0 })
            {
                preambleDiagnostics[path] = server;
            }
            else { preambleDiagnostics.Remove(path); }
        }
        return true;
    }

    private void ServerFailed(ProjectServer server, Exception ex)
    {
        if (!shuttingDown && IsCurrent(server))
        {
            log("Project compiler stopped: " + ex.Message);
            lifetime.Cancel();
        }
    }

    private void Publish(JObject message, ProjectServer? source = null, bool retiring = false, Func<bool>? accept = null)
    {
        try { incoming.Add((source, message, retiring, accept), lifetime.Token); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private void RetireUnused()
    {
        foreach (var server in servers.Values)
        {
            if (server != variantServer && !owners.Values.Contains(server)) { Remove(server); }
        }
    }

    private void Remove(ProjectServer server)
    {
        servers.TryRemove(server.Root, out _);
        // A preamble is outside the include tree. Its replacement worker won't clear previous errors.
        foreach (string path in server.PreamblePaths)
        {
            Publish(Notification("textDocument/publishDiagnostics", new JObject {
                ["uri"] = new Uri(path).AbsoluteUri, ["diagnostics"] = new JArray()
            }), server, retiring: true);
        }
        foreach (var pair in callbacks.Where(pair => pair.Value.server == server)) { callbacks.TryRemove(pair.Key, out _); }
        server.Dispose();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        checker.Dispose();
        StopPrograms();
        foreach (var server in servers.Values) { Remove(server); }
    }

    private static JObject Notification(string method, JObject parameters) =>
        new JObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };

    private static JObject Result(JObject request, JToken result) =>
        new JObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = result };
}
