using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ShaderTools.Core.Configuration;

public sealed class ShaderVariant
{
    private readonly string _shadingLanguage;

    internal ShaderVariant(
        string name,
        string filePath,
        string entryPoint,
        string? stage,
        IReadOnlyDictionary<string, string> defines,
        IReadOnlyList<string> includes,
        string shadingLanguage,
        bool canExport,
        ShaderProgramSources? sources = null,
        string? catalogPath = null)
    {
        Name = name;
        FilePath = filePath;
        EntryPoint = entryPoint;
        Stage = stage;
        Defines = defines;
        Includes = includes;
        _shadingLanguage = shadingLanguage;
        Sources = sources;
        CatalogPath = catalogPath;
        CanExport = canExport && sources == null;
    }

    public string Name { get; }

    public string FilePath { get; }

    public string? CatalogPath { get; }

    public string EntryPoint { get; }

    public string? Stage { get; }

    public IReadOnlyDictionary<string, string> Defines { get; }

    public IReadOnlyList<string> Includes { get; }

    public ShaderProgramSources? Sources { get; }

    public ShaderVariant WithPreferredPart(string filePath, int? index)
    {
        if (Sources == null) { throw new InvalidOperationException("Only a program with ordered sources can select a source part."); }
        var sources = Sources.WithPreferredPart(filePath, index);
        return sources == Sources ? this : new ShaderVariant(Name, FilePath, EntryPoint, Stage, Defines, Includes,
            _shadingLanguage, CanExport, sources, CatalogPath);
    }

    public bool IsSameProgram(ShaderVariant? other) =>
        Sources != null && other?.Sources != null &&
        string.Equals(CatalogPath, other.CatalogPath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(FilePath, other.FilePath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public bool CanCheckProgram => _shadingLanguage == "Glsl" && EntryPoint == "main" &&
        (Stage ?? VariantCatalog.InferProgramStage(FilePath)) != null;

    public bool CanExport { get; }

    public JObject ToCatalogEntry(string name, string catalogPath, string? baseDirectory = null)
    {
        if (Sources != null)
        {
            throw new InvalidOperationException("Shader program recipes cannot be exported. Edit their source catalog directly.");
        }
        if (!CanExport)
        {
            throw new InvalidOperationException("This variant uses environment variables. Export would write their resolved values to disk.");
        }
        if (string.IsNullOrWhiteSpace(name)) { throw new ArgumentException("Enter a variant name.", nameof(name)); }
        string directory = baseDirectory ?? Path.GetDirectoryName(Path.GetFullPath(catalogPath))!;
        var root = new Uri(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar);
        string Relative(string path)
        {
            if (path.Length == 0) { return path; }
            var relative = root.MakeRelativeUri(new Uri(path));
            if (relative.IsAbsoluteUri) { return path; }
            var text = Uri.UnescapeDataString(relative.OriginalString);
            return text.Length == 0 ? "." : text;
        }

        return new JObject
        {
            ["name"] = name,
            ["file"] = Relative(FilePath),
            ["entryPoint"] = EntryPoint,
            ["stage"] = Stage ?? "auto",
            ["defines"] = SerializeDefines(),
            ["includes"] = new JArray(Includes.Select(Relative)),
        };
    }

    public JObject ToProtocol()
    {
        return new JObject
        {
            ["url"] = new Uri(FilePath).AbsoluteUri,
            ["shadingLanguage"] = _shadingLanguage,
            ["entryPoint"] = EntryPoint,
            ["stage"] = Stage == null ? JValue.CreateNull() : new JValue(Stage),
            ["defines"] = SerializeDefines(),
            ["includes"] = new JArray(Includes),
        };
    }

    public JObject ToProgramCheck() => new JObject
    {
        ["variant"] = ToProtocol(),
        ["sources"] = Sources?.ToJson() ?? new JArray(FilePath),
    };

    private JObject SerializeDefines()
    {
        JObject defines = [];
        foreach (var pair in Defines) { defines[pair.Key] = pair.Value; }
        return defines;
    }
}
