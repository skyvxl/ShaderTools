using ShaderTools.Core.Configuration;
using ShaderTools.Core.Preprocessing;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ShaderTools.Core.Protocol;

/// <summary>Resolves compiler positions once for both the live editor and Check program.</summary>
public sealed class ShaderProgramLocations
{
    private readonly ShaderProgramText program;
    private readonly Func<int, int[]>? logical;
    private readonly bool physical;
    private readonly Dictionary<string, Func<int, int[]>?> headers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> aliases = new(StringComparer.OrdinalIgnoreCase);

    public ShaderProgramLocations(ShaderProgramText program, bool physical,
        IReadOnlyDictionary<string, string?>? includes = null)
    {
        this.program = program;
        this.physical = physical;
        if (!physical) { logical = ShaderLineDirectives.LogicalLines(program.Text); }
        if (includes == null || includes.Count == 0) { return; }
        var version = ShaderLineDirectives.Version(program.Text);
        foreach (var header in includes)
        {
            if (header.Value == null)
            {
                headers[header.Key] = null;
                aliases[header.Key] = 0;
                continue;
            }
            var directives = ShaderDirectives.Read(header.Value).Where(d => d.Name == "line").ToList();
            if (directives.Count == 0) { continue; }
            headers[header.Key] = ShaderLineDirectives.LogicalLines(header.Value, version);
            // A numeric source ID in a header makes glslang attribute subsequent
            // errors to the root URI. A plain line number keeps the header URI.
            var reset = directives.FirstOrDefault(d => !int.TryParse(d.Argument, out _));
            if (reset != null) { aliases[header.Key] = reset.End.Line + 1; }
        }
    }

    public IReadOnlyList<(string File, int Line)> Resolve(int first, int last, string? relatedFile = null)
    {
        var result = new List<(string File, int Line)>();
        if (first < 0 || last < first) { return result; }
        if (relatedFile != null)
        {
            if (!headers.TryGetValue(relatedFile, out var map)) { result.Add((relatedFile, first)); }
            else if (map != null && first == last)
            {
                foreach (int line in map(first)) { result.Add((relatedFile, line)); }
            }
            return result;
        }

        if (physical)
        {
            if (program.TryMapRange(first, last, out var path, out var source)) { result.Add((path, source)); }
            // Generated text can share a number with an included file. Neither origin is certain.
            else if (first <= program.LastLine) { return result; }
        }
        else
        {
            if (logical == null || first != last) { return result; }
            foreach (int line in logical(first))
            {
                // A generated alternative cannot be opened, but still makes the location ambiguous.
                if (!program.TryMap(line, out var path, out var source)) { result.Clear(); return result; }
                result.Add((path, source));
            }
        }
        foreach (var alias in aliases)
        {
            var map = headers[alias.Key];
            if (map == null || first != last) { result.Clear(); return result; }
            foreach (int line in map(first))
            {
                if (line >= alias.Value) { result.Add((alias.Key, line)); }
            }
        }
        return result.Count > 1 ? result.Distinct().ToArray() : result;
    }
}
