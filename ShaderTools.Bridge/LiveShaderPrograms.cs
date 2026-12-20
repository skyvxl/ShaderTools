using System;
using System.Collections.Generic;
using ShaderTools.Core.Protocol;

namespace ShaderTools.Bridge;

// One immutable routing table per selection. The client pump replaces it while replies
// and compiler notifications may still be arriving on other threads.
internal sealed class LiveShaderPrograms
{
    public static readonly LiveShaderPrograms Empty = new(Array.Empty<LiveShaderProgram>());
    private readonly Dictionary<string, LiveShaderProgram> owners = new(StringComparer.OrdinalIgnoreCase);

    public LiveShaderPrograms(IReadOnlyList<LiveShaderProgram> programs)
    {
        All = programs;
        foreach (var program in programs)
        {
            foreach (string file in program.Files) { owners[file] = program; }
        }
        // A stage can also appear in another recipe. It always edits in its own context.
        foreach (var program in programs) { owners[program.Entry.LocalPath] = program; }
    }

    public IReadOnlyList<LiveShaderProgram> All { get; }
    public IEnumerable<string> Files => owners.Keys;
    public LiveShaderProgram? ForFile(string path) => owners.TryGetValue(path, out var owner) ? owner : null;

    public LiveShaderProgram? ForRequest(string path, string method)
    {
        var owner = ForFile(path);
        return method == "textDocument/diagnostic" || (owner?.Ordered == true && ShaderProgramProjection.Handles(method))
            ? owner : null;
    }
}
