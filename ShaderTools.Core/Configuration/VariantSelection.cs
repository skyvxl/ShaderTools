using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace ShaderTools.Core.Configuration;

public sealed class VariantSelection
{
    public const int MaxPrograms = 8;

    public VariantSelection(ShaderVariant? active)
    {
        Active = active;
        Programs = active?.Sources == null ? Array.Empty<ShaderVariant>() : Array.AsReadOnly(new[] { active });
    }

    private VariantSelection(List<ShaderVariant> programs)
    {
        Programs = programs.AsReadOnly();
        Active = programs.LastOrDefault();
    }

    private VariantSelection(ShaderVariant active, VariantSelection previous, bool temporary) : this(active)
    {
        Previous = previous;
        IsTemporary = temporary;
    }

    public ShaderVariant? Active { get; }
    public IReadOnlyList<ShaderVariant> Programs { get; }
    public VariantSelection? Previous { get; }
    public bool IsTemporary { get; }

    public bool IsProgramActive(ShaderVariant entry) => Programs.Any(entry.IsSameProgram);

    // An entry owns its own document. The last explicit activation decides shared sources.
    public ShaderVariant? ForSource(string filePath) =>
        Programs.FirstOrDefault(program => string.Equals(program.FilePath, filePath, StringComparison.OrdinalIgnoreCase)) ??
        Programs.LastOrDefault(program => program.Sources!.Files.Contains(filePath, StringComparer.OrdinalIgnoreCase));

    public VariantSelection Activate(ShaderVariant? variant)
    {
        if (variant?.Sources == null) { return new VariantSelection(variant); }
        var programs = Programs.Where(program =>
            !string.Equals(program.FilePath, variant.FilePath, StringComparison.OrdinalIgnoreCase)).ToList();
        if (programs.Count >= MaxPrograms)
        {
            throw new InvalidOperationException($"Up to {MaxPrograms} shader programs can run at once. Deactivate a program before activating another.");
        }
        programs.Add(variant);
        return new VariantSelection(programs);
    }

    public VariantSelection Deactivate(ShaderVariant variant)
    {
        var remaining = Programs.Where(program => !program.IsSameProgram(variant)).ToList();
        return remaining.Count == Programs.Count ? this : new VariantSelection(remaining);
    }

    public VariantSelection RefreshPrograms(string catalogPath, IReadOnlyList<ShaderVariant> catalog)
    {
        var programs = new List<ShaderVariant>();
        foreach (var program in Programs)
        {
            var updated = string.Equals(program.CatalogPath, catalogPath, StringComparison.OrdinalIgnoreCase)
                ? catalog.FirstOrDefault(program.IsSameProgram)
                : program;
            if (updated != null) { programs.Add(updated); }
        }
        return Programs.SequenceEqual(programs) ? this : new VariantSelection(programs);
    }

    public JObject ToProtocol(string? refreshCatalog = null)
    {
        JObject Encode(ShaderVariant? variant)
        {
            var parameters = new JObject { ["shaderVariant"] = variant == null ? JValue.CreateNull() : variant.ToProtocol() };
            if (variant?.Sources != null)
            {
                parameters["sources"] = variant.Sources.ToJson();
                if (refreshCatalog != null && string.Equals(variant.CatalogPath, refreshCatalog, StringComparison.OrdinalIgnoreCase))
                {
                    parameters["refresh"] = true;
                }
            }
            return parameters;
        }

        var result = Encode(Active);
        if (Programs.Count > 1)
        {
            result["otherPrograms"] = new JArray(Programs.Take(Programs.Count - 1).Select(Encode));
        }
        return result;
    }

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
