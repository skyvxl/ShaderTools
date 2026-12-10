using Microsoft.VisualStudio.Shell;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.VisualStudio.Commands;
using ShaderTools.VisualStudio.LanguageClient;
using ShaderTools.VisualStudio.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ShaderTools.VisualStudio.ToolWindows
{
    internal sealed class ShaderToolsControl : UserControl, IDisposable
    {
        private readonly TextBlock status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 6, 12, 12) };
        private readonly TextBlock active = new TextBlock { Text = "Automatic shader context", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 8, 12, 8) };
        private readonly TreeView variants = new TreeView { Margin = new Thickness(8) };
        private readonly TreeView symbols = new TreeView { Margin = new Thickness(8) };
        private readonly TextBlock detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12), Opacity = 0.85 };
        private readonly TextBlock notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12) };
        private readonly TextBox search = new TextBox { MinWidth = 120, Margin = new Thickness(4), ToolTip = "Workspace symbol name; press Enter to search" };
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly ShaderBranchControl branch;
        private readonly TabItem branchTab;
        private ShaderVariant selected;
        private ShaderVariant activated => ShaderLanguageClient.Instance?.ActiveVariant;
        private string catalogPath;
        private string catalogRoot;
        private bool disposed;
        private bool attached;
        private long refreshVersion;

        public ShaderToolsControl()
        {
            SetResourceReference(BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            SetResourceReference(ForegroundProperty, VsBrushes.ToolWindowTextKey);
            UseShellStyle(typeof(Button), VsResourceKeys.ThemedDialogButtonStyleKey);
            UseShellStyle(typeof(TreeView), VsResourceKeys.ThemedDialogTreeViewStyleKey);
            UseShellStyle(typeof(TreeViewItem), VsResourceKeys.ThemedDialogTreeViewItemStyleKey);
            UseShellStyle(typeof(TextBox), VsResourceKeys.ThemedDialogTextBoxStyleKey);
            DockPanel root = new DockPanel();
            StackPanel heading = new StackPanel();
            _=heading.Children.Add(new TextBlock { Text = "SHADER TOOLS", FontSize = 11, FontWeight = FontWeights.Bold, Margin = new Thickness(12, 12, 12, 0), Opacity = 0.7 });
            _=heading.Children.Add(status);
            DockPanel.SetDock(heading, Dock.Top);
            _=root.Children.Add(heading);
            DockPanel.SetDock(notice, Dock.Bottom);
            _=root.Children.Add(notice);
            TabControl tabs = new TabControl();
            tabs.SetResourceReference(BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            tabs.SetResourceReference(ForegroundProperty, VsBrushes.ToolWindowTextKey);
            active.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            detail.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            UseShellStyle(typeof(TabItem), VsResourceKeys.ThemedDialogTabItemNavigationStyleKey);
            _=tabs.Items.Add(new TabItem { Header = "Variants", Content = BuildVariantPage() });
            branch = new ShaderBranchControl(() => catalogPath);
            branchTab = new TabItem { Header = "Branch", Content = branch };
            _=tabs.Items.Add(branchTab);
            _=tabs.Items.Add(new TabItem { Header = "Symbols", Content = BuildSymbolPage() });
            _=tabs.Items.Add(new TabItem { Header = "Includes", Content = new ShaderPreprocessorControl(InspectBranch) });
            foreach (TabItem tab in tabs.Items)
            {
                string title = (string)tab.Header;
                var label = new TextBlock { Text = title };
                label.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.ToolWindowTextKey);
                tab.Header = label;
                System.Windows.Automation.AutomationProperties.SetName(tab, title);
                tab.Width = 92;
                tab.MinWidth = 0;
            }
            _=root.Children.Add(tabs);
            Content = root;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            variants.SelectedItemChanged += (_, __) =>
            {
                selected = (variants.SelectedItem as TreeViewItem)?.Tag as ShaderVariant;
                detail.Text = selected == null ? "" : selected.EntryPoint + " · " + (selected.Stage ?? "auto stage") + Environment.NewLine + selected.FilePath +
                    (selected.Defines.Count == 0 ? "" : Environment.NewLine + string.Join(", ", selected.Defines.Select(pair => pair.Key + "=" + pair.Value))) +
                    (selected.Includes.Count == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, selected.Includes));
            };
            variants.MouseDoubleClick += (_, __) => Run(ActivateSelectedAsync);
            variants.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Run(ActivateSelectedAsync); e.Handled = true; } };
            symbols.MouseDoubleClick += (_, __) => Run(NavigateSymbolAsync);
            symbols.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Run(NavigateSymbolAsync); e.Handled = true; } };
        }

        internal void InspectBranch()
        {
            branchTab.IsSelected = true;
            branch.Inspect();
        }

        private void UseShellStyle(Type control, object resource)
        {
            if (TryFindResource(resource) is Style style && style.TargetType.IsAssignableFrom(control))
            {
                Resources[control] = style;
            }
        }

        private UIElement BuildVariantPage()
        {
            DockPanel panel = new DockPanel();
            WrapPanel tools = new WrapPanel { Margin = new Thickness(8, 8, 8, 0) };
            _=tools.Children.Add(Button("Activate", "Use the selected entry point, stage and macros", ActivateSelectedAsync));
            _=tools.Children.Add(Button("Automatic", "Clear the pinned variant context", ClearVariantAsync));
            _=tools.Children.Add(Button("Refresh", "Reload the variant database", () => ReloadVariantsAsync(true)));
            _=tools.Children.Add(Button("Edit…", "Create or edit project variants", () => ShaderCommands.EditProjectFileAsync(true)));
            _=tools.Children.Add(Button("Load…", "Load a Shader Tools or shader-validator variant database", LoadCatalogAsync));
            DockPanel.SetDock(tools, Dock.Top); _=panel.Children.Add(tools);
            DockPanel.SetDock(active, Dock.Top); _=panel.Children.Add(active);
            DockPanel.SetDock(detail, Dock.Bottom); _=panel.Children.Add(detail);
            _=panel.Children.Add(variants);
            return panel;
        }

        private UIElement BuildSymbolPage()
        {
            DockPanel panel = new DockPanel();
            WrapPanel tools = new WrapPanel { Margin = new Thickness(8) };
            _=tools.Children.Add(Button("Current file", "List symbols in the active shader", LoadDocumentSymbolsAsync));
            _=tools.Children.Add(search);
            _=tools.Children.Add(Button("Search", "Search symbols in the shader workspace", LoadWorkspaceSymbolsAsync));
            search.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Run(LoadWorkspaceSymbolsAsync); e.Handled = true; } };
            DockPanel.SetDock(tools, Dock.Top); _=panel.Children.Add(tools); _=panel.Children.Add(symbols);
            return panel;
        }

        private Button Button(string text, string tooltip, Func<Task> action)
        {
            Button button = new Button { Content = text, ToolTip = tooltip, Margin = new Thickness(2), Padding = new Thickness(8, 4, 8, 4), MinHeight = 26 };
            button.Click += (_, __) => Run(action);
            return button;
        }

        private void Run(Func<Task> action)
        {
            BackgroundWork.Run(async () =>
        {
            try { notice.Text = ""; await action(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(); notice.Text = ex.Message; ShaderOutput.Log(ex.Message); }
        }, "ShaderTools/Explorer");
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!attached) { ShaderLanguageClient.ReadyChanged += OnStateChanged; attached = true; }
            UpdateStatus();
            Run(() => ReloadVariantsAsync(false));
        }
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ShaderLanguageClient.ReadyChanged -= OnStateChanged;
            attached = false;
        }
        private void OnStateChanged(object sender, EventArgs e)
        {
            UpdateStatus();
            if (ShaderLanguageClient.Instance?.IsReady == true &&
                !string.Equals(catalogRoot, ShaderLanguageClient.Instance.WorkspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                catalogPath = null;
                Run(() => ReloadVariantsAsync(false));
            }
        }
        private void UpdateStatus()
        {
            status.Text = ShaderLanguageClient.Instance?.Status ?? "Open a GLSL or HLSL shader to start. F12 jumps to definitions; Ctrl+Space opens completions.";
            ShaderVariant variant = activated;
            branch.UpdateSelection();
            active.Text = variant == null ? "Automatic shader context" :
                (ShaderLanguageClient.Instance.Selection.IsTemporary ? "Temporary: " : "Active: ") +
                variant.Name + " · " + variant.EntryPoint + " · " + (variant.Stage ?? "auto");
        }

        private async Task ReloadVariantsAsync(bool updateActive)
        {
            var selection = ShaderLanguageClient.Instance?.Selection;
            long version = Interlocked.Increment(ref refreshVersion);
            string root = await WorkspaceContext.GetRootAsync();
            if (string.IsNullOrEmpty(root)) { notice.Text = "Open a solution, folder or shader to load its variants."; return; }
            string activeFile = await WorkspaceContext.GetActiveFileAsync();
            string path = catalogPath ?? VariantCatalog.FindProjectCatalog(root, ShaderContentTypes.ForPath(activeFile ?? "") == null ? null : activeFile);
            string project = BranchInspection.CatalogDirectory(path, root);
            System.Collections.Generic.IReadOnlyList<ShaderVariant> entries = await Task.Run(() => VariantCatalog.Load(path, project), lifetime.Token);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(lifetime.Token);
            if (version != refreshVersion)
            {
                return;
            }

            catalogRoot = root;
            variants.Items.Clear();
            foreach (IGrouping<string, ShaderVariant> group in entries.GroupBy(v => v.FilePath))
            {
                TreeViewItem file = new TreeViewItem { Header = Path.GetFileName(group.Key), ToolTip = group.Key, IsExpanded = true };
                foreach (ShaderVariant entry in group)
                {
                    _=file.Items.Add(new TreeViewItem { Header = entry.Name + "  ·  " + (entry.Stage ?? "auto"), Tag = entry, ToolTip = entry.EntryPoint });
                }

                _=variants.Items.Add(file);
            }
            if (entries.Count == 0)
            {
                notice.Text = "No variants yet. Use Edit… to define an entry point, stage, includes and macros. Ordinary shaders work with automatic context.";
            }

            if (updateActive && selection?.Active != null && selection.Previous == null &&
                selection == ShaderLanguageClient.Instance?.Selection)
            {
                ShaderVariant updated = entries.FirstOrDefault(v => v.FilePath.Equals(activated.FilePath, StringComparison.OrdinalIgnoreCase) && v.Name == activated.Name);
                if (updated != null)
                {
                    await ActivateAsync(updated);
                }
                else
                {
                    await ClearVariantAsync();
                }
            }
        }

        private async Task LoadCatalogAsync()
        {
            OpenFileDialog dialog = new OpenFileDialog { Title = "Load shader variants", Filter = "Shader variants (*.json)|*.json", CheckFileExists = true };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            catalogPath = dialog.FileName;
            await ReloadVariantsAsync(true);
        }

        private Task ActivateSelectedAsync()
        {
            return selected == null ? Task.CompletedTask : ActivateAsync(selected);
        }

        private async Task ActivateAsync(ShaderVariant variant)
        {
            ShaderLanguageClient client = ShaderCommands.Client();
            await client.SetVariantAsync(variant, lifetime.Token);
            UpdateStatus();
        }
        private async Task ClearVariantAsync()
        {
            if (ShaderLanguageClient.Instance != null)
            {
                await ShaderLanguageClient.Instance.SetVariantAsync(null, lifetime.Token);
            }

            UpdateStatus();
        }

        private async Task LoadDocumentSymbolsAsync()
        {
            string file = await WorkspaceContext.GetActiveFileAsync();
            if (ShaderContentTypes.ForPath(file) == null)
            {
                throw new InvalidOperationException("Select a shader editor first.");
            }

            ShaderLanguageClient client = ShaderCommands.Client();
            await client.EnsureDocumentAsync(file, lifetime.Token);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            JToken result = await client.RequestAsync("textDocument/documentSymbol", new JObject { ["textDocument"] = new JObject { ["uri"] = new Uri(file).AbsoluteUri } }, deadline.Token);
            symbols.Items.Clear();
            foreach (JToken item in result as JArray ?? [])
            {
                _=symbols.Items.Add(SymbolItem(item, new Uri(file).AbsoluteUri));
            }
        }
        private async Task LoadWorkspaceSymbolsAsync()
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            JToken result = await ShaderCommands.Client().RequestAsync("workspace/symbol", new JObject { ["query"] = search.Text }, deadline.Token);
            symbols.Items.Clear();
            foreach (JToken item in result as JArray ?? [])
            {
                _=symbols.Items.Add(SymbolItem(item, (string)item.SelectToken("location.uri")));
            }

            if (symbols.Items.Count == 0)
            {
                notice.Text = "No matching symbols. The server searches files it has indexed; open shader entry points to include their dependencies.";
            }
        }
        private TreeViewItem SymbolItem(JToken symbol, string fallbackUri)
        {
            JObject location = symbol["location"] as JObject ?? new JObject { ["uri"] = fallbackUri, ["range"] = symbol["selectionRange"] ?? symbol["range"] };
            TreeViewItem item = new TreeViewItem { Header = (string)symbol["name"], ToolTip = (string)symbol["detail"] ?? (string)symbol["containerName"], Tag = location, IsExpanded = true };
            foreach (JToken child in symbol["children"] as JArray ?? [])
            {
                _=item.Items.Add(SymbolItem(child, fallbackUri));
            }

            return item;
        }
        private Task NavigateSymbolAsync()
        {
            if ((symbols.SelectedItem as TreeViewItem)?.Tag is not JObject location || !Uri.TryCreate((string)location["uri"], UriKind.Absolute, out Uri uri) || !uri.IsFile)
            {
                return Task.CompletedTask;
            }

            return WorkspaceContext.OpenFileAsync(uri.LocalPath, (int?)location.SelectToken("range.start.line") ?? 0, (int?)location.SelectToken("range.start.character") ?? 0);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            lifetime.Cancel();
            ShaderLanguageClient.ReadyChanged -= OnStateChanged;
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
        }
    }
}
