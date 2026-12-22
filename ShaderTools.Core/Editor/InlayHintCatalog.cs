using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.Core.Editor;

// Parsed completion data belongs to one editor context and is immutable once published.
public sealed class InlayHintCatalog
{
    internal static readonly InlayHintCatalog Empty = new([]);
    private readonly string[] declarations;
    private readonly Dictionary<string, List<string[]>> signatures = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, List<string[]>> Signatures => signatures;

    internal InlayHintCatalog(string[] declarations)
    {
        this.declarations = declarations;
        foreach (string declaration in declarations)
        {
            ShaderCallSyntax parsed = new ShaderCallSyntax(declaration);
            foreach (KeyValuePair<string, List<string[]>> entry in parsed.Signatures)
            {
                if (!Signatures.TryGetValue(entry.Key, out List<string[]>? overloads))
                {
                    signatures.Add(entry.Key, overloads = []);
                }

                overloads.AddRange(entry.Value);
            }
            // Constructor signatures in completion documentation have no return type.
            foreach (ShaderCallSyntax.Call? call in parsed.Calls.Values.Where(call => call.Closed))
            {
                string[] names = ShaderCallSyntax.ParameterNames(call);
                if (names.Length == 0 || names.Any(string.IsNullOrEmpty))
                {
                    continue;
                }

                if (!Signatures.TryGetValue(call.Name, out List<string[]>? overloads))
                {
                    signatures.Add(call.Name, overloads = []);
                }

                overloads.Add(names);
            }
        }
    }

    internal bool ParametersChanged(string name, InlayHintCatalog previous)
    {
        if (previous == this) { return false; }
        previous.Signatures.TryGetValue(name, out var before);
        Signatures.TryGetValue(name, out var after);
        if (before == null || after == null) { return before != after; }
        if (before.Count != after.Count) { return true; }
        for (int i = 0; i < before.Count; i++)
        {
            if (!before[i].SequenceEqual(after[i])) { return true; }
        }
        return false;
    }

    // Issue both queries before awaiting either one. An optional completion request
    // must not delay the first paint or discard usable server labels on failure.
    public async Task RefreshAsync(
        Func<Task<IReadOnlyList<ParameterHint>>> requestHints,
        Func<Task<JToken>>? requestCompletion,
        Action<IReadOnlyList<ParameterHint>, InlayHintCatalog?> publish,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var hintsTask = requestHints();
        var catalogTask = requestCompletion == null ? null : ReadAsync(requestCompletion, token);

        var hints = await hintsTask.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        bool published = catalogTask == null || !catalogTask.IsCompleted;
        if (published) { publish(hints, null); }
        if (catalogTask == null) { return; }

        var catalog = await catalogTask.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (catalog != null || !published) { publish(hints, catalog); }
    }

    private async Task<InlayHintCatalog?> ReadAsync(Func<Task<JToken>> request, CancellationToken token)
    {
        try
        {
            JToken response = await request().ConfigureAwait(false);
            if (token.IsCancellationRequested || (response is not JArray && (response as JObject)?["items"] is not JArray))
            {
                return null;
            }

            var next = InlayHintCache.ReadCompletionSignatures(response);
            return declarations.SequenceEqual(next) ? this : new InlayHintCatalog(next.ToArray());
        }
        catch (Exception)
        {
            // Keep the previous catalog. A failed completion can be retried on the next refresh.
            return null;
        }
    }
}
