using Microsoft.VisualStudio.Shell;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.VisualStudio.Commands;
using ShaderTools.VisualStudio.LanguageClient;
using ShaderTools.VisualStudio.Services;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ShaderTools.VisualStudio.ToolWindows
{
    internal sealed class ShaderBranchControl : UserControl
    {
        private readonly Func<string> catalog;
        private readonly TextBlock current = Label();
        private readonly TextBlock location = Label();
        private readonly TextBlock status = Label();
        private readonly StackPanel changes = new StackPanel();
        private readonly Button inspect = ActionButton("Inspect branch at caret");
        private readonly Button apply = ActionButton("Activate branch");
        private readonly Button restore = ActionButton("Restore previous");
        private readonly Button save = ActionButton("Save as…");
        private readonly Button cancel = ActionButton("Cancel");
        private BranchInspection preview;
        private CancellationTokenSource pending;

        internal ShaderBranchControl(Func<string> catalog)
        {
            SetResourceReference(ForegroundProperty, VsBrushes.ToolWindowTextKey);
            SetResourceReference(BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            this.catalog = catalog;
            var panel = new StackPanel { Margin = new Thickness(10) };
            var tools = new WrapPanel();
            tools.Children.Add(inspect);
            tools.Children.Add(cancel);
            panel.Children.Add(tools);
            panel.Children.Add(current);
            var actions = new WrapPanel();
            actions.Children.Add(restore);
            actions.Children.Add(save);
            panel.Children.Add(actions);
            panel.Children.Add(new Separator { Margin = new Thickness(2, 8, 2, 8) });
            location.FontWeight = FontWeights.SemiBold;
            panel.Children.Add(location);
            panel.Children.Add(changes);
            panel.Children.Add(status);
            panel.Children.Add(apply);
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            status.Text = "Right-click a conditional directive or a line inside its block and choose Inspect branch at caret.";
            inspect.Click += (_, __) => Inspect();
            apply.Click += (_, __) => Run(ActivateAsync);
            restore.Click += (_, __) => Run(RestoreAsync);
            save.Click += (_, __) => Run(SaveAsync, timed: false);
            ToolTipService.SetShowOnDisabled(save, true);
            cancel.Click += (_, __) => pending?.Cancel();
            Unloaded += (_, __) => pending?.Cancel();
            UpdateSelection();
        }

        private static TextBlock Label() => new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 5, 3, 5) };
        private static Button ActionButton(string text) => new Button
        {
            Content = text, Margin = new Thickness(2), Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Left
        };

        internal void UpdateSelection()
        {
            var selection = ShaderLanguageClient.Instance?.Selection;
            var variant = selection?.Active;
            current.Text = variant == null ? "Automatic shader context" :
                (selection.IsTemporary ? "Temporary · " : variant.Sources == null ? "Active · " : "Active program · ") + variant.Name + Environment.NewLine +
                (selection.IsTemporary ? "" : Path.GetFileName(variant.FilePath) + " · ") + variant.EntryPoint + " · " + (variant.Stage ?? "auto");
            current.ToolTip = variant?.FilePath;
            restore.Visibility = selection?.Previous == null ? Visibility.Collapsed : Visibility.Visible;
            restore.ToolTip = "Restore " + (selection?.Previous?.Active?.Name ?? "automatic shader context");
            save.Visibility = selection?.IsTemporary == true ? Visibility.Visible : Visibility.Collapsed;
            if (pending == null && preview != null && !preview.IsCurrent)
            {
                ClearPreview();
                status.Text = "The document or variant changed. Inspect the branch again.";
            }
            inspect.IsEnabled = restore.IsEnabled = pending == null;
            save.IsEnabled = pending == null && variant?.CanExport == true;
            save.ToolTip = variant?.Sources != null ? "Edit the program in its original catalog." : variant?.CanExport == false
                ? "Export would write resolved environment variables to disk."
                : "Save this variant in a new JSON catalog.";
            cancel.Visibility = pending == null ? Visibility.Collapsed : Visibility.Visible;
            apply.Visibility = preview?.Inactive == true && preview.Plan.Candidate != null ? Visibility.Visible : Visibility.Collapsed;
            apply.IsEnabled = pending == null;
        }

        private void ClearPreview()
        {
            preview = null;
            location.Text = "";
            location.ToolTip = null;
            location.Visibility = Visibility.Collapsed;
            changes.Children.Clear();
        }

        private void Run(Func<CancellationToken, Task> action, bool timed = true)
        {
            if (pending != null) { return; }
            pending = CancellationTokenSource.CreateLinkedTokenSource(BackgroundWork.Token);
            if (timed) { pending.CancelAfter(TimeSpan.FromSeconds(20)); }
            UpdateSelection();
            BackgroundWork.Run(async () =>
            {
                try { await action(pending.Token); }
                catch (OperationCanceledException) { status.Text = "Cancelled or timed out. Inspect the branch again."; }
                catch (Exception ex) { status.Text = ex.Message; ShaderOutput.Log(ex.Message); }
                finally
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    pending.Dispose();
                    pending = null;
                    UpdateSelection();
                }
            }, "ShaderTools/Branch");
        }

        internal void Inspect() => Run(async token =>
        {
            ClearPreview();
            status.Text = "Checking the branch at the caret…";
            preview = await BranchInspection.InspectAsync(ShaderCommands.Client(), catalog(), token);
            location.Visibility = Visibility.Visible;
            location.Text = preview.Location + " · " + preview.Stage;
            location.ToolTip = preview.Root;
            var project = Label();
            project.Text = "Root · " + preview.Root;
            project.ToolTip = preview.Project;
            project.Opacity = 0.8;
            changes.Children.Add(project);
            foreach (var change in preview.Plan.Changes)
            {
                var row = Label();
                row.Text = change.Name + "   " + (change.Current ?? "(undefined)") + "  →  " + change.Required +
                    (change.ConflictSource == null ? "" : "  ·  " + change.ConflictSource);
                changes.Children.Add(row);
            }
            if (!preview.Inactive)
            {
                status.Text = "The server did not mark this line inactive. No changes made.";
                return;
            }
            status.Text = preview.Plan.BlockReason ?? (preview.Plan.IsTemporary
                ? "Try these values in memory. Your shader and project files stay unchanged."
                : "Matching saved variant · " + preview.Plan.Candidate.Name);
            apply.Content = preview.Plan.IsTemporary ? "Try temporary variant" : "Activate saved variant";
        });

        private async Task ActivateAsync(CancellationToken token)
        {
            var request = preview;
            if (request == null) { return; }
            status.Text = "Checking the selected branch…";
            await request.ApplyAsync(token);
            ClearPreview();
            status.Text = "Branch activated. Restore previous returns to the original context.";
        }

        private async Task RestoreAsync(CancellationToken token)
        {
            var client = ShaderCommands.Client();
            var previous = client.Selection.Previous;
            if (previous == null) { return; }
            await client.SetVariantAsync(previous.Active, token);
            ClearPreview();
            status.Text = "Restored " + (previous.Active?.Name ?? "automatic shader context") + ".";
        }

        private async Task SaveAsync(CancellationToken token)
        {
            var client = ShaderCommands.Client();
            var selection = client.Selection;
            if (!selection.IsTemporary) { return; }
            var dialog = new SaveFileDialog
            {
                Title = "Save variant as a new catalog",
                Filter = "Shader variant catalog (*.json)|*.json",
                FileName = Path.GetFileName(selection.Active.FilePath) + ".variants.json",
                InitialDirectory = Path.GetDirectoryName(selection.Active.FilePath),
                OverwritePrompt = false
            };
            if (dialog.ShowDialog() != true) { return; }
            token.ThrowIfCancellationRequested();
            if (client.Selection != selection) { throw new InvalidOperationException("The active variant changed."); }
            string file = dialog.FileName;
            string directory = BranchInspection.CatalogDirectory(file, client.WorkspaceRoot);
            var entries = new JArray(selection.Active.ToCatalogEntry(selection.Active.Name, file, directory));
            if (File.Exists(file)) { throw new IOException("Choose a new filename. Existing catalogs are left unchanged."); }
            await Task.Run(() =>
            {
                using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                using var writer = new StreamWriter(stream);
                writer.WriteLine(entries.ToString());
            }, token);
            status.Text = "Saved " + file + ". Open it with Variants > Load.";
        }
    }
}
