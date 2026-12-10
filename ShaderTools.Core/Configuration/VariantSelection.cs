using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace ShaderTools.Core.Configuration;

public sealed class VariantSelection
{
    public VariantSelection(ShaderVariant? active)
    {
        Active = active;
    }

    private VariantSelection(ShaderVariant active, VariantSelection previous, bool temporary) : this(active)
    {
        Previous = previous;
        IsTemporary = temporary;
    }

    public ShaderVariant? Active { get; }
    public VariantSelection? Previous { get; }
    public bool IsTemporary { get; }

    public static bool IsInactive(JToken? report, int line)
    {
        if (report is not JObject result || (string?)result["kind"] != "full" || result["items"] is not JArray items)
        {
            throw new InvalidOperationException("The server did not return a full diagnostic report.");
        }

        foreach (var item in items)
        {
            if (item["tags"] is not JArray tags || !tags.Values<int>().Contains(1)) { continue; }
            int? start = (int?)item.SelectToken("range.start.line");
            int? end = (int?)item.SelectToken("range.end.line");
            if (start == null || end == null || end < start)
            {
                throw new InvalidOperationException("Invalid inactive region in the shader diagnostic report.");
            }
            if (line >= start && (line < end || (line == end && (int?)item.SelectToken("range.end.character") > 0)))
            {
                return true;
            }
        }
        return false;
    }

    // The caller serializes changes. Publish the selection only after checking the same document again.
    public async Task<VariantSelection> TryBranchAsync(BranchPlan plan, Func<ShaderVariant?, Task> send,
        Func<CancellationToken, Task<bool>> isInactive, CancellationToken token)
    {
        var candidate = plan.Candidate ?? throw new InvalidOperationException(plan.BlockReason);
        token.ThrowIfCancellationRequested();
        if (!await isInactive(token))
        {
            throw new InvalidOperationException("This line is no longer marked inactive. Inspect the branch again.");
        }

        token.ThrowIfCancellationRequested();
        await send(candidate);
        try
        {
            if (await isInactive(token))
            {
                throw new InvalidOperationException("The line stayed inactive. Check source macros, includes and #else conditions.");
            }
            token.ThrowIfCancellationRequested();
            return new VariantSelection(candidate, Previous ?? this, plan.IsTemporary);
        }
        catch
        {
            // A cancelled inspection must still undo the already delivered variant change.
            await send(Active);
            throw;
        }
    }
}
