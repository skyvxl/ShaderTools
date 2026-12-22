using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Bridge;

/// <summary>One explicitly selected program. Its compiler reads immutable editor snapshots off the client pump.</summary>
internal sealed class LiveShaderProgram : IDisposable
{
    private readonly ShaderProgramSession session;
    private readonly JArray? sources;
    private readonly PositionEncodingConverter documents;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly Task started;
    private readonly Action<JObject, Func<bool>> publish;
    private readonly Action<string> log;
    private readonly Timer publishTimer;
    private volatile Revision? current;
    private Revision? scheduled;

    public LiveShaderProgram(ShaderProgramSession session, Uri entry, JObject variant, JArray? sources, PositionEncodingConverter documents,
        Func<CancellationToken, Task> start, Action<JObject, Func<bool>> publish, Action<string> log)
    {
        this.session = session;
        this.documents = documents;
        this.publish = publish;
        this.log = log;
        Entry = entry;
        Variant = (JObject)variant.DeepClone();
        this.sources = (JArray?)sources?.DeepClone();
        Files = session.Files;
        publishTimer = new Timer(PublishLatest, null, Timeout.Infinite, Timeout.Infinite);
        started = Task.Run(() => start(lifetime.Token));
    }

    public Uri Entry { get; }
    public JObject Variant { get; }
    public bool Ordered => sources != null;
    public bool Matches(JObject variant, JArray? recipe) =>
        !started.IsFaulted && !session.IsStopped && JToken.DeepEquals(Variant, variant) && JToken.DeepEquals(sources, recipe);
    public IReadOnlyList<string> Files { get; }
    public bool Contains(string file) => Files.Contains(file, StringComparer.OrdinalIgnoreCase);
    public bool MayInclude(string file, bool newFile = false)
    {
        // A pending edit can introduce a header that was absent from the previous tree.
        // Don't start a lazy compilation on the client pump to find out.
        var text = current?.Text;
        return text == null || !text.IsValueCreated || text.Value.Status != TaskStatus.RanToCompletion ||
            session.MayInclude(file, newFile);
    }

    // When a shared source changes owners, its new owner may already have a cached report.
    public void Republish()
    {
        // A pull can start the same analysis immediately. Typing resets one timer per program.
        Volatile.Write(ref scheduled, current);
        publishTimer.Change(120, Timeout.Infinite);
    }

    private void PublishLatest(object? state)
    {
        if (Interlocked.Exchange(ref scheduled, null) is { } revision) { _ = PublishAsync(revision); }
    }

    public void Refresh(IReadOnlyList<ShaderDocumentSnapshot>? snapshots = null)
    {
        current = new Revision(this, snapshots ?? documents.CaptureOpenDocuments());
        Republish();
    }

    public async Task<JObject> RequestAsync(JObject request, string file, Func<JObject, Task<JObject>> fallback)
    {
        var revision = current!;
        JObject reply;
        if ((string?)request["method"] == "textDocument/diagnostic")
        {
            var report = await revision.Diagnostics.Value.ConfigureAwait(false);
            reply = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["result"] = new JObject { ["kind"] = "full", ["items"] = report.Mapped.ForFile(file) }
            };
        }
        else
        {
            var program = await revision.Text.Value.ConfigureAwait(false);
            var projection = new ShaderProgramProjection(program, session.Uri);
            async Task<JObject> SendProjectedAsync(JObject projected)
            {
                EnsureCurrent(revision);
                string? method = (string?)projected["method"];
                var pending = method == "textDocument/definition"
                    ? ShaderMacroDefinition.RequestAsync(projected, documents, session.RequestAsync, lifetime.Token, program.Text)
                    : session.RequestAsync(projected, lifetime.Token);
                // Queue symbols alongside the first query only when a prototype is possible.
                var index = method is "textDocument/definition" or "textDocument/hover" or "textDocument/completion"
                    ? revision.ForwardFunctions.Value : null;
                var response = await pending.ConfigureAwait(false);
                if (index != null && response["error"] == null &&
                    (method == "textDocument/completion" || response["result"] is JArray { Count: 0 } or { Type: JTokenType.Null }))
                {
                    (await index.ConfigureAwait(false))?.Supplement(projected, response);
                }
                if (method is "textDocument/definition" or "textDocument/hover" or "textDocument/completion")
                {
                    EnsureCurrent(revision);
                    ShaderFieldDefinition.TryResolve(projected, response, program.Text, session.Defines);
                }
                return response;
            }
            async Task<JObject> SendAsync(JObject query)
            {
                var projected = projection.ProjectRequest(query);
                if (projected == null) { return await fallback(query).ConfigureAwait(false); }
                return projection.RestoreReply(query, await SendProjectedAsync(projected).ConfigureAwait(false));
            }
            if ((string?)request["method"] == "textDocument/signatureHelp")
            {
                // A buffer declaration may live in a different source. For large programs
                // keep the existing per-file analysis and project each query separately.
                reply = program.Text.Length <= NestedSignatureHelp.MaxSourceLength && projection.ProjectRequest(request) is { } signature
                    ? await NestedSignatureHelp.RequestAsync(signature, documents, SendProjectedAsync, program.Text).ConfigureAwait(false)
                    : await NestedSignatureHelp.RequestAsync(request, documents, SendAsync).ConfigureAwait(false);
            }
            else { reply = await SendAsync(request).ConfigureAwait(false); }
        }
        EnsureCurrent(revision);
        return reply;
    }

    private async Task<ShaderProgramText> PrepareAsync(Revision revision, IReadOnlyList<ShaderDocumentSnapshot> snapshots)
    {
        await started.ConfigureAwait(false);
        await writer.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            EnsureCurrent(revision);
            return await session.UpdateAsync(snapshots, lifetime.Token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    private async Task<ForwardShaderFunctions?> IndexFunctionsAsync(Revision revision)
    {
        try
        {
            var program = await revision.Text.Value.ConfigureAwait(false);
            if (program.Text.Length > 256 * 1024 ||
                !Regex.IsMatch(program.Text, @"(?m)^[ \t]*(?!return\b)\w+[ \t]+\w+[ \t]*\([^(){};]*\)[ \t]*;"))
            {
                return null;
            }
            EnsureCurrent(revision);
            var request = new JObject
            {
                ["jsonrpc"] = "2.0", ["method"] = "textDocument/documentSymbol",
                ["params"] = new JObject { ["textDocument"] = new JObject { ["uri"] = session.Uri } }
            };
            var diagnostics = revision.Diagnostics.Value;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var symbols = await session.RequestAsync(request, timeout.Token).ConfigureAwait(false);
            var report = await diagnostics.ConfigureAwait(false);
            EnsureCurrent(revision);
            return symbols["result"] is JArray list && report.Items != null
                ? ForwardShaderFunctions.Create(program.Text, list, report.Items) : null;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            log("Forward declarations unavailable: " + ex.Message);
            return null;
        }
    }

    private async Task<(ShaderProgramDiagnostics Mapped, JArray? Items)> ReportAsync(Revision revision, IReadOnlyList<ShaderDocumentSnapshot> snapshots)
    {
        try
        {
            var text = await revision.Text.Value.ConfigureAwait(false);
            EnsureCurrent(revision);
            var (report, locations) = await session.ReportAsync(text, snapshots, lifetime.Token, () => EnsureCurrent(revision)).ConfigureAwait(false);
            EnsureCurrent(revision);
            return (new ShaderProgramDiagnostics(Entry.LocalPath, text, report, locations), report["items"] as JArray);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log("Program analysis failed: " + ex.Message);
            return (ShaderProgramDiagnostics.Failure(Entry.LocalPath, ex.Message), null);
        }
    }

    private async Task PublishAsync(Revision revision)
    {
        try
        {
            EnsureCurrent(revision);
            var report = await revision.Diagnostics.Value.ConfigureAwait(false);
            foreach (string file in Files)
            {
                EnsureCurrent(revision);
                string uri = new Uri(file).AbsoluteUri;
                var parameters = new JObject { ["uri"] = uri, ["diagnostics"] = report.Mapped.ForFile(file) };
                if (revision.Versions.Value.TryGetValue(uri, out int version)) { parameters["version"] = version; }
                publish(parameters, () => revision == current && !lifetime.IsCancellationRequested);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log("Cannot publish shader program diagnostics: " + ex.Message); }
    }

    private void EnsureCurrent(Revision revision)
    {
        lifetime.Token.ThrowIfCancellationRequested();
        if (revision != current) { throw new OperationCanceledException("A newer program snapshot is available."); }
    }

    public void Dispose()
    {
        publishTimer.Dispose();
        lifetime.Cancel();
        _ = started.ContinueWith(task =>
        {
            _ = task.Exception;
            session.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private sealed class Revision
    {
        public Revision(LiveShaderProgram owner, IReadOnlyList<ShaderDocumentSnapshot> snapshots)
        {
            Versions = new(() => snapshots.ToDictionary(snapshot => snapshot.Uri, snapshot => snapshot.Version, StringComparer.OrdinalIgnoreCase));
            Text = new Lazy<Task<ShaderProgramText>>(() => Task.Run(() => owner.PrepareAsync(this, snapshots)));
            Diagnostics = new(() => owner.ReportAsync(this, snapshots));
            ForwardFunctions = new(() => owner.IndexFunctionsAsync(this));
        }

        public Lazy<Task<ShaderProgramText>> Text { get; }
        public Lazy<Task<(ShaderProgramDiagnostics Mapped, JArray? Items)>> Diagnostics { get; }
        public Lazy<Task<ForwardShaderFunctions?>> ForwardFunctions { get; }
        public Lazy<IReadOnlyDictionary<string, int>> Versions { get; }
    }
}
