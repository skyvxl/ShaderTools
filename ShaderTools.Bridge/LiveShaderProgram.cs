using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Bridge;

/// <summary>One explicitly selected program. Its compiler reads immutable editor snapshots off the client pump.</summary>
internal sealed class LiveShaderProgram : IDisposable
{
    private readonly ShaderProgramSession session;
    private readonly PositionEncodingConverter documents;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly Task started;
    private readonly Action<JObject, Func<bool>> publish;
    private readonly Action<string> log;
    private volatile Revision? current;

    public LiveShaderProgram(ShaderProgramSession session, Uri entry, bool ordered, PositionEncodingConverter documents,
        Func<CancellationToken, Task> start, Action<JObject, Func<bool>> publish, Action<string> log)
    {
        this.session = session;
        this.documents = documents;
        this.publish = publish;
        this.log = log;
        Entry = entry;
        Ordered = ordered;
        Files = ordered ? session.Files : new[] { entry.LocalPath };
        started = Task.Run(() => start(lifetime.Token));
    }

    public Uri Entry { get; }
    public bool Ordered { get; }
    public IReadOnlyList<string> Files { get; }
    public bool Contains(string file) => Files.Contains(file, StringComparer.OrdinalIgnoreCase);
    public bool MayInclude(string file) => session.MayInclude(file);

    public void Refresh(string? changed = null)
    {
        if (changed != null && !session.Files.Contains(changed, StringComparer.OrdinalIgnoreCase) && !session.MayInclude(changed)) { return; }
        var revision = new Revision(this, documents.CaptureOpenDocuments());
        current = revision;
        _ = PublishAsync(revision);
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
                ["result"] = new JObject { ["kind"] = "full", ["items"] = report.ForFile(file) }
            };
        }
        else
        {
            var program = await revision.Text.Value.ConfigureAwait(false);
            var projection = new ShaderProgramProjection(program, session.Uri);
            async Task<JObject> SendAsync(JObject query)
            {
                EnsureCurrent(revision);
                var projected = projection.ProjectRequest(query);
                if (projected == null) { return await fallback(query).ConfigureAwait(false); }
                var response = await session.RequestAsync(projected, lifetime.Token).ConfigureAwait(false);
                return projection.RestoreReply(query, response);
            }
            reply = (string?)request["method"] == "textDocument/signatureHelp"
                ? await NestedSignatureHelp.RequestAsync(request, documents, SendAsync).ConfigureAwait(false)
                : await SendAsync(request).ConfigureAwait(false);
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

    private async Task<ShaderProgramDiagnostics> ReportAsync(Revision revision)
    {
        try
        {
            var text = await revision.Text.Value.ConfigureAwait(false);
            EnsureCurrent(revision);
            var (report, physical) = await session.ReportAsync(text, lifetime.Token).ConfigureAwait(false);
            return new ShaderProgramDiagnostics(Entry.LocalPath, text, report, physical);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log("Program analysis failed: " + ex.Message);
            return ShaderProgramDiagnostics.Failure(Entry.LocalPath, ex.Message);
        }
    }

    private async Task PublishAsync(Revision revision)
    {
        try
        {
            // Pull requests start the same task immediately. Typing alone coalesces into one update.
            await Task.Delay(120, lifetime.Token).ConfigureAwait(false);
            EnsureCurrent(revision);
            var report = await revision.Diagnostics.Value.ConfigureAwait(false);
            foreach (string file in Files)
            {
                EnsureCurrent(revision);
                string uri = new Uri(file).AbsoluteUri;
                var parameters = new JObject { ["uri"] = uri, ["diagnostics"] = report.ForFile(file) };
                if (revision.Versions.TryGetValue(uri, out int version)) { parameters["version"] = version; }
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
            Versions = snapshots.ToDictionary(snapshot => snapshot.Uri, snapshot => snapshot.Version, StringComparer.OrdinalIgnoreCase);
            Text = new Lazy<Task<ShaderProgramText>>(() => Task.Run(() => owner.PrepareAsync(this, snapshots)));
            Diagnostics = new Lazy<Task<ShaderProgramDiagnostics>>(() => owner.ReportAsync(this));
        }

        public Lazy<Task<ShaderProgramText>> Text { get; }
        public Lazy<Task<ShaderProgramDiagnostics>> Diagnostics { get; }
        public IReadOnlyDictionary<string, int> Versions { get; }
    }
}
