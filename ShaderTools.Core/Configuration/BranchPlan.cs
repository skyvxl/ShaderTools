using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ShaderTools.Core.Configuration;

public sealed class BranchDefine
{
    internal BranchDefine(string name, string required, string? current, string? conflictSource)
    {
        Name = name;
        Required = required;
        Current = current;
        ConflictSource = conflictSource;
    }

    public string Name { get; }
    public string Required { get; }
    public string? Current { get; }
    public string? ConflictSource { get; }
}

public sealed class BranchPlan
{
    private BranchPlan(string? reason, IReadOnlyList<BranchDefine>? changes = null, ShaderVariant? candidate = null, bool temporary = false)
    {
        BlockReason = reason;
        Changes = changes ?? Array.Empty<BranchDefine>();
        Candidate = candidate;
        IsTemporary = temporary;
    }

    public ShaderVariant? Candidate { get; }
    public bool IsTemporary { get; }
    public string? BlockReason { get; }
    public IReadOnlyList<BranchDefine> Changes { get; }

    public static BranchPlan Create(string filePath, int line, JToken requirements, JObject context,
        ShaderVariant? active, IReadOnlyList<ShaderVariant> catalog)
    {
        if (requirements is not JArray entries || entries.Count == 0)
        {
            return new BranchPlan("No defines suggested. The server can miss #else branches, includes and complex conditions.");
        }

        string root = filePath;
        if (context["rootUri"] != null)
        {
            if (context["rootUri"] is not JValue { Value: string url } ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile)
            {
                return new BranchPlan("Cannot identify the root shader. Inspect the branch again.");
            }
            root = uri.LocalPath;
        }
        string? language = VariantCatalog.LanguageForPath(root);
        if (language is not ("Glsl" or "Hlsl")) { return new BranchPlan("Select a GLSL or HLSL shader."); }
        if (Path.GetExtension(root).Equals(".hlsli", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(root).Equals(".fxh", StringComparison.OrdinalIgnoreCase))
        {
            return new BranchPlan("Select a variant for the shader that includes this header, then inspect the branch again.");
        }
        if (!string.Equals(active?.FilePath, root, StringComparison.OrdinalIgnoreCase)) { active = null; }

        var defines = active?.Defines.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var changes = new List<BranchDefine>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is not JObject item ||
                item["name"] is not JValue { Value: string name } || !Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]*\z") || !names.Add(name) ||
                item["value"] is not JValue { Value: string value } || string.IsNullOrWhiteSpace(value) ||
                value.IndexOfAny(['\r', '\n', '\0']) >= 0 || value.Contains("${"))
            {
                return new BranchPlan("The language server returned invalid or duplicate defines.");
            }

            defines.TryGetValue(name, out var previous);
            string? stage = (string?)context["stageDefines"]?[name];
            string? project = (string?)context["projectDefines"]?[name];
            string? current = stage ?? project ?? (string?)context["defines"]?[name] ?? previous;
            string? conflict = null;
            if (current != value)
            {
                if (stage != null) { conflict = "Stage settings"; }
                else if (project != null) { conflict = "Project settings"; }
                else { defines[name] = value; }
            }
            changes.Add(new BranchDefine(name, value, current, conflict));
        }

        var preview = changes.AsReadOnly();
        if (changes.Any(change => change.ConflictSource != null))
        {
            return new BranchPlan("Project or stage settings override these variant defines.", preview);
        }
        if (changes.All(change => change.Current == change.Required))
        {
            return new BranchPlan("All suggested values are already set. Check source macros, includes and #else conditions.", preview);
        }

        string entryPoint = active?.EntryPoint ?? "main";
        var saved = catalog.FirstOrDefault(candidate =>
            string.Equals(candidate.FilePath, root, StringComparison.OrdinalIgnoreCase) && candidate.EntryPoint == entryPoint &&
            candidate.Defines.Count == defines.Count && candidate.Defines.All(p => defines.TryGetValue(p.Key, out var v) && v == p.Value) &&
            SameContext(candidate, active, context));
        if (saved != null) { return new BranchPlan(null, preview, saved); }

        var temporary = new ShaderVariant($"{Path.GetFileName(filePath)} · line {line + 1}", root, entryPoint,
            active?.Stage, new ReadOnlyDictionary<string, string>(defines), active?.Includes ?? Array.Empty<string>(),
            language, active?.CanExport ?? true);
        return new BranchPlan(null, preview, temporary, temporary: true);
    }

    private static bool SameContext(ShaderVariant candidate, ShaderVariant? active, JObject context)
    {
        if (active != null)
        {
            return candidate.Stage == active.Stage && candidate.Includes.SequenceEqual(active.Includes, StringComparer.OrdinalIgnoreCase);
        }

        // In automatic mode, a saved stage must agree with the file and introduce no new stage macros.
        if (candidate.Stage != null)
        {
            string? inferred = Path.GetExtension(candidate.FilePath).ToLowerInvariant() switch
            {
                ".frag" => "fragment", ".vert" => "vertex", ".comp" => "compute", ".geom" => "geometry",
                ".tesc" => "tesselationControl", ".tese" => "tesselationEvaluation", ".task" => "task", ".mesh" => "mesh",
                ".rgen" => "rayGeneration", ".rchit" => "closestHit", ".rahit" => "anyHit", ".rcall" => "callable",
                ".rmiss" => "miss", ".rint" => "intersect", _ => null
            };
            if (candidate.Stage != inferred || context["stageDefine"]?[candidate.Stage]?.HasValues == true) { return false; }
        }
        if (candidate.Includes.Count == 0) { return true; }
        // Variant directories precede project includes, after the workspace root. Preserve search order.
        return context["includes"] is JArray paths && candidate.Includes.SequenceEqual(
            paths.Skip(1).Take(candidate.Includes.Count).Values<string>(), StringComparer.OrdinalIgnoreCase);
    }
}
