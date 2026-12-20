using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Bridge;

/// <summary>The router allows one manual check at a time, isolated from editor sessions.</summary>
internal sealed class ShaderProgramChecker(string executable, ProcessJob job, Action<string> log) : IDisposable
{
    private readonly object gate = new();
    private (JObject Context, ShaderProgramSession Session, Timer Timer)? idle;
    private bool disposed;

    public async Task<JObject> CheckAsync(JObject initialization, string root, JObject settings, string entry, JObject variant, JArray sources,
        IReadOnlyList<ShaderDocumentSnapshot> snapshots, CancellationToken token)
    {
        var context = new JObject
        {
            ["root"] = root, ["entry"] = entry, ["settings"] = settings,
            ["variant"] = variant.DeepClone(), ["sources"] = sources.DeepClone()
        };
        var session = Take(context);
        try
        {
            if (session == null)
            {
                session = new ShaderProgramSession(root, settings, entry, variant, sources, validate: true);
                await session.StartAsync(initialization, executable, job, log, token).ConfigureAwait(false);
            }
            // Recompose even an identical recipe. Closed inputs may have changed on disk.
            var program = await session.UpdateAsync(snapshots, token).ConfigureAwait(false);
            var (report, locations) = await session.ReportAsync(program, snapshots, token).ConfigureAwait(false);
            var result = Format(report, locations);
            token.ThrowIfCancellationRequested();
            if (ShaderProgramSession.CanReuse(program, report) && Return(context, session)) { session = null; }
            return result;
        }
        finally { session?.Dispose(); }
    }

    private ShaderProgramSession? Take(JObject context)
    {
        lock (gate)
        {
            if (disposed) { throw new OperationCanceledException(); }
            if (idle is not { } previous) { return null; }
            idle = null;
            previous.Timer.Dispose();
            if (!previous.Session.IsStopped && JToken.DeepEquals(previous.Context, context)) { return previous.Session; }
            previous.Session.Dispose();
            return null;
        }
    }

    private bool Return(JObject context, ShaderProgramSession session)
    {
        lock (gate)
        {
            if (disposed) { return false; }
            idle = (context, session, new Timer(Expire, context, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan));
            return true;
        }
    }

    private void Expire(object? state)
    {
        lock (gate)
        {
            // A timer that was already queued must not close a compiler that was used again.
            if (idle is { } previous && ReferenceEquals(state, previous.Context)) { ClearIdle(); }
        }
    }

    private void ClearIdle()
    {
        if (idle is not { } previous) { return; }
        idle = null;
        previous.Timer.Dispose();
        previous.Session.Dispose();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            ClearIdle();
        }
    }

    private static JObject Format(JObject report, ShaderProgramLocations locations)
    {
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
