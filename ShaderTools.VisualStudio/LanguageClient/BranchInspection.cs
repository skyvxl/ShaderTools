using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.Core.Preprocessing;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShaderTools.VisualStudio.LanguageClient
{
    internal sealed class BranchInspection
    {
        private readonly WeakReference<ITextSnapshot> snapshot;
        private readonly ShaderLanguageClient client;
        private readonly string file;
        private readonly int line;
        private (int Line, int Character) probe;
        private readonly VariantSelection selection;
        private JObject context;

        private BranchInspection(ShaderLanguageClient client, string file, SnapshotPoint caret)
        {
            this.client = client;
            this.file = file;
            snapshot = new WeakReference<ITextSnapshot>(caret.Snapshot);
            var row = caret.GetContainingLine();
            line = row.LineNumber;
            probe = (line, caret.Position - row.Start.Position);
            selection = client.Selection;
        }

        internal BranchPlan Plan { get; private set; }
        internal bool Inactive { get; private set; }
        internal string Location => Path.GetFileName(file) + " · line " + (line + 1);
        internal string Root => new Uri((string)context["rootUri"]).LocalPath;
        internal string Project => Path.GetDirectoryName((string)context["configurationPath"]) ?? client.WorkspaceRoot;
        internal string Stage => (string)context["stage"] ?? "auto";
        internal bool IsCurrent => client == ShaderLanguageClient.Instance && client.IsReady &&
            client.Selection == selection && snapshot.TryGetTarget(out var value) && value == value.TextBuffer.CurrentSnapshot;

        private JObject Document() => new JObject { ["uri"] = new Uri(file).AbsoluteUri };

        private static async Task<BranchInspection> CaptureAsync(ShaderLanguageClient client, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var services = AsyncServiceProvider.GlobalProvider;
            if (await services.GetServiceAsync(typeof(SComponentModel)) is IComponentModel components &&
                await services.GetServiceAsync(typeof(SVsTextManager)) is IVsTextManager manager &&
                ErrorHandler.Succeeded(manager.GetActiveView(0, null, out var adapter)) && adapter != null)
            {
                var view = components.GetService<IVsEditorAdaptersFactoryService>().GetWpfTextView(adapter);
                if (view != null && !view.IsClosed &&
                    components.GetService<ITextDocumentFactoryService>().TryGetTextDocument(view.TextBuffer, out var document) &&
                    ShaderContentTypes.ForPath(document.FilePath) is ShaderContentTypes.Glsl or ShaderContentTypes.Hlsl)
                {
                    return new BranchInspection(client, document.FilePath, view.Caret.Position.BufferPosition);
                }
            }
            throw new InvalidOperationException("Place the caret on a conditional directive or inside its block in a GLSL or HLSL file.");
        }

        internal static async Task<BranchInspection> InspectAsync(ShaderLanguageClient client, string catalog, CancellationToken token)
        {
            var inspection = await CaptureAsync(client, token);
            if (inspection.selection.Active?.Sources?.Files.Contains(inspection.file, StringComparer.OrdinalIgnoreCase) == true)
            {
                throw new InvalidOperationException("Choose Automatic under Variants before changing a branch in a program source.");
            }
            if (!inspection.snapshot.TryGetTarget(out var snapshot))
            {
                throw new InvalidOperationException("The document changed. Inspect the branch again.");
            }
            inspection.probe = await Task.Run(() =>
                ShaderDirectives.BranchPosition(snapshot.GetText(), inspection.line, inspection.probe.Character), token);
            await client.EnsureDocumentAsync(inspection.file, token);
            inspection.context = await inspection.GetContextAsync(token);
            var parameters = new JObject
            {
                ["textDocument"] = inspection.Document(),
                ["position"] = new JObject { ["line"] = inspection.probe.Line, ["character"] = inspection.probe.Character }
            };
            JToken required = await client.RequestAsync("textDocument/requiredDefines", parameters, token);
            inspection.Inactive = await inspection.ReadInactiveAsync(token);
            string root = client.WorkspaceRoot;
            inspection.Plan = await Task.Run(() =>
            {
                string path = catalog ?? VariantCatalog.FindProjectCatalog(root, inspection.Root);
                string directory = CatalogDirectory(path, root);
                return BranchPlan.Create(inspection.file, inspection.line, required, inspection.context,
                    inspection.selection.Active, VariantCatalog.Load(path, directory));
            }, token);
            inspection.CheckCurrent(token);
            return inspection;
        }

        internal static string CatalogDirectory(string path, string workspace) =>
            string.Equals(Path.GetFileName(path), VariantCatalog.FileName, StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(path) : workspace;

        private async Task<JObject> GetContextAsync(CancellationToken token)
        {
            var response = await client.RequestAsync("shaderTools/compilationContext",
                new JObject { ["textDocument"] = Document() }, token);
            if (response is not JObject result || !Uri.TryCreate((string)result["rootUri"], UriKind.Absolute, out var root) || !root.IsFile)
            {
                throw new InvalidOperationException("Unable to identify the shader entry file.");
            }
            return result;
        }

        private async Task<bool> ReadInactiveAsync(CancellationToken token)
        {
            JToken report = await client.RequestAsync("textDocument/diagnostic",
                new JObject { ["textDocument"] = Document() }, token);
            return VariantSelection.IsInactive(report, probe.Line);
        }

        private void CheckCurrent(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent) { throw new InvalidOperationException("The document or variant changed. Inspect the branch again."); }
        }

        internal async Task ApplyAsync(CancellationToken token)
        {
            CheckCurrent(token);
            var target = await CaptureAsync(client, token);
            if (!string.Equals(file, target.file, StringComparison.OrdinalIgnoreCase) || line != target.line)
            {
                throw new InvalidOperationException("The caret moved to another line. Inspect that branch first.");
            }

            bool verifying = false;
            await client.ApplyBranchAsync(selection, Plan, async ct =>
            {
                CheckCurrent(ct);
                var current = await GetContextAsync(ct);
                if (new Uri((string)current["rootUri"]) != new Uri((string)context["rootUri"]) ||
                    !JToken.DeepEquals(current["documentVersion"], context["documentVersion"]) ||
                    (!verifying && !JToken.DeepEquals(current["snapshotGeneration"], context["snapshotGeneration"])))
                {
                    throw new InvalidOperationException("The shader context changed. Inspect the branch again.");
                }
                bool inactive = await ReadInactiveAsync(ct);
                CheckCurrent(ct);
                verifying = true;
                return inactive;
            }, token);
        }
    }
}
