using Microsoft.VisualStudio.Shell;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using ShaderTools.VisualStudio.Commands;
using ShaderTools.VisualStudio.Editor;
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
        private readonly TreeViewItem otherPrograms = new TreeViewItem { Header = "Other active programs", IsExpanded = true };
        private readonly StackPanel partChoices = new StackPanel { Margin = new Thickness(12, 0, 12, 4), Visibility = Visibility.Collapsed };
        private readonly TreeView symbols = new TreeView { Margin = new Thickness(8) };
        private readonly TextBlock detail = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 52, Margin = new Thickness(12, 4, 12, 8), Opacity = 0.85 };
        private readonly TextBlock notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12) };
        private readonly TextBlock programSummary = new TextBlock { Margin = new Thickness(12, 4, 12, 4), TextWrapping = TextWrapping.Wrap };
        private readonly TreeView programDiagnostics = new TreeView { Margin = new Thickness(8, 0, 8, 8), MaxHeight = 160 };
        private readonly TextBox search = new TextBox { MinWidth = 120, Margin = new Thickness(4), ToolTip = "Workspace symbol name; press Enter to search" };
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly ShaderBranchControl branch;
        private readonly TabItem branchTab;
        private Button activateButton;
        private Button checkProgramButton;
        private Button deactivateButton;
        private CancellationTokenSource programCheck;
        private Action sourceChanged;
        private ShaderVariant selected;
        private ShaderVariant displayedProgram;
        private ShaderVariant pendingProgram;
        private string catalogPath;
        private string catalogRoot;
        private WorkspaceMonitor workspaceMonitor;
        private bool disposed;
        private bool attached;
        private long refreshVersion;
        private long activationVersion;
        private readonly SemaphoreSlim activationGate = new SemaphoreSlim(1, 1);

        public ShaderToolsControl()
        {
            SetResourceReference(BackgroundProperty, VsBrushes.ToolWindowBackgroundKey);
            SetResourceReference(ForegroundProperty, VsBrushes.ToolWindowTextKey);
            UseShellStyle(typeof(Button), VsResourceKeys.ThemedDialogButtonStyleKey);
            UseShellStyle(typeof(TreeView), VsResourceKeys.ThemedDialogTreeViewStyleKey);
            UseShellStyle(typeof(TreeViewItem), VsResourceKeys.ThemedDialogTreeViewItemStyleKey);
            UseShellStyle(typeof(TextBox), VsResourceKeys.ThemedDialogTextBoxStyleKey);
            UseShellStyle(typeof(ComboBox), VsResourceKeys.ThemedDialogComboBoxStyleKey);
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
            programSummary.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            System.Windows.Automation.AutomationProperties.SetName(programDiagnostics, "Program diagnostics");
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
                string info = selected == null ? "" : selected.EntryPoint + " · " + (selected.Stage ?? "auto stage") +
                    (selected.Defines.Count == 0 ? "" : Environment.NewLine + string.Join(", ", selected.Defines.Select(pair => pair.Key + "=" + pair.Value))) +
                    (selected.Includes.Count == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, selected.Includes));
                detail.Text = selected == null ? "" : Path.GetFileName(selected.FilePath) + " · " + info;
                detail.ToolTip = selected == null ? null : selected.FilePath + Environment.NewLine + info;
                InvalidateProgramCheck();
            };
            variants.MouseDoubleClick += (_, __) => Run(ActivateSelectedAsync);
            variants.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Run(ActivateSelectedAsync); e.Handled = true; } };
            programDiagnostics.MouseDoubleClick += (_, __) => Run(NavigateProgramDiagnosticAsync);
            programDiagnostics.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Run(NavigateProgramDiagnosticAsync); e.Handled = true; } };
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
            activateButton = Button("Activate", "Use the selected variant for editing", ActivateSelectedAsync);
            checkProgramButton = Button("Check program", "Check GLSL with the selected sources and defines without changing the active variant", CheckSelectedProgramAsync);
            checkProgramButton.IsEnabled = false;
            deactivateButton = Button("Deactivate", "Stop only the selected program", DeactivateSelectedAsync);
            _=tools.Children.Add(activateButton);
            _=tools.Children.Add(checkProgramButton);
            _=tools.Children.Add(deactivateButton);
            _=tools.Children.Add(Button("Automatic", "Clear all active programs and variants and analyze files individually", ClearVariantAsync));
            _=tools.Children.Add(Button("Refresh", "Reload the variant database", () => ReloadVariantsAsync(true)));
            _=tools.Children.Add(Button("Edit…", "Create or edit project variants", () => ShaderCommands.EditProjectFileAsync(true)));
            _=tools.Children.Add(Button("Load…", "Load a Shader Tools or shader-validator variant database", LoadCatalogAsync));
            DockPanel.SetDock(tools, Dock.Top); _=panel.Children.Add(tools);
            DockPanel.SetDock(active, Dock.Top); _=panel.Children.Add(active);
            DockPanel.SetDock(detail, Dock.Bottom); _=panel.Children.Add(detail);
            programSummary.Visibility = programDiagnostics.Visibility = Visibility.Collapsed;
            ScrollViewer.SetHorizontalScrollBarVisibility(programDiagnostics, ScrollBarVisibility.Disabled);
            // Keep the variant selector usable even in a short, floating tool window.
            ScrollViewer.SetHorizontalScrollBarVisibility(variants, ScrollBarVisibility.Disabled);
            variants.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Height < e.PreviousSize.Height && variants.SelectedItem is TreeViewItem item && item.Tag is ShaderVariant)
                {
                    item.BringIntoView();
                }
            };
            Grid results = new Grid();
            results.RowDefinitions.Add(new RowDefinition());
            results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            results.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _=results.Children.Add(variants);
            var choices = new ScrollViewer
            {
                Content = partChoices, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
            };
            Grid.SetRow(choices, 1);
            _=results.Children.Add(choices);
            Grid.SetRow(programSummary, 2);
            _=results.Children.Add(programSummary);
            Grid.SetRow(programDiagnostics, 3);
            _=results.Children.Add(programDiagnostics);
            results.SizeChanged += (_, e) =>
            {
                choices.MaxHeight = Math.Min(120, e.NewSize.Height * 0.4);
                programDiagnostics.MaxHeight = Math.Min(160, e.NewSize.Height * 0.45);
            };
            _=panel.Children.Add(results);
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
                try
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(lifetime.Token);
                    if (!attached || disposed) { return; }
                    notice.Text = "";
                    await action();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (attached && !disposed) { notice.Text = ex.Message; }
                    ShaderOutput.Log(ex.Message);
                }
            }, "ShaderTools/Explorer");
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (attached || disposed) { return; }
            attached = true;
            ShaderLanguageClient.ReadyChanged += OnStateChanged;
            UpdateStatus();
            Run(async () =>
            {
                // VS can restore the tool window before opening the folder or starting a language client.
                var monitor = new WorkspaceMonitor(OnWorkspaceChanged);
                workspaceMonitor = monitor;
                await monitor.InitializeAsync(watchDocuments: false);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (monitor != workspaceMonitor) { monitor.Dispose(); return; }
                await ReloadVariantsAsync(false);
            });
        }
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Detach();
        }
        private void Detach()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!attached) { return; }
            ShaderLanguageClient.ReadyChanged -= OnStateChanged;
            attached = false;
            workspaceMonitor?.Dispose();
            workspaceMonitor = null;
            Interlocked.Increment(ref refreshVersion);
            activationVersion++;
            InvalidateProgramCheck();
        }
        private void OnWorkspaceChanged()
        {
            Run(async () =>
            {
                // Read the new root after VS has finished dispatching solution and folder events.
                long version = Interlocked.Increment(ref refreshVersion);
                await Task.Yield();
                if (version != refreshVersion) { return; }
                activationVersion++;
                catalogPath = null;
                await ReloadVariantsAsync(false);
            });
        }
        private void OnStateChanged(object sender, EventArgs e)
        {
            InvalidateProgramCheck();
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
            var selection = ShaderLanguageClient.Instance?.Selection;
            ShaderVariant variant = selection?.Active;
            branch.UpdateSelection();
            active.Text = variant == null ? "Automatic shader context" :
                selection.Programs.Count > 1 ? selection.Programs.Count + " active · Shared files prefer " + variant.Name :
                variant.Sources != null ? "Active program · " + variant.Name + " · " + variant.Stage + " · " +
                    variant.Sources.Files.Count + (variant.Sources.Files.Count == 1 ? " file" : " files") :
                (selection.IsTemporary ? "Temporary: " : "Active: ") +
                    variant.Name + " · " + variant.EntryPoint + " · " + (variant.Stage ?? "auto");
            active.ToolTip = variant?.Sources == null ? variant?.FilePath :
                selection.Programs.Count == 1 ? string.Join(Environment.NewLine, variant.Sources.Files) :
                "Each entry uses its own program. For other files, the first matching program wins." +
                Environment.NewLine + "Activate a program again to give it priority." +
                Environment.NewLine + string.Join(Environment.NewLine, selection.Programs.Reverse().Select((v, i) => $"{i + 1}. {v.Name} · {v.FilePath}"));
            UpdateProgramRows(selection);
            UpdateProgramButtons();
        }

        private static string VariantCaption(ShaderVariant entry)
        {
            string parts = entry.Sources == null ? "" : "  ·  " + entry.Sources.Count + (entry.Sources.Count == 1 ? " part" : " parts");
            return entry.Name + "  ·  " + (entry.Stage ?? "auto") + parts;
        }

        private static TreeViewItem VariantItem(ShaderVariant entry)
        {
            string caption = VariantCaption(entry);
            return new TreeViewItem
            {
                Header = new TextBlock { Text = caption, TextTrimming = TextTrimming.CharacterEllipsis },
                Tag = entry, ToolTip = caption + Environment.NewLine + entry.FilePath + Environment.NewLine + entry.EntryPoint
            };
        }

        private void UpdateProgramRows(VariantSelection selection)
        {
            var programs = selection?.Programs.Reverse().ToArray() ?? Array.Empty<ShaderVariant>();
            var missing = programs.ToList();
            void Mark(TreeViewItem row)
            {
                if (row.Tag is not ShaderVariant entry || entry.Sources == null) { return; }
                int index = Array.FindIndex(programs, entry.IsSameProgram);
                var label = (TextBlock)row.Header;
                if (index >= 0)
                {
                    missing.Remove(programs[index]);
                    label.FontWeight = FontWeights.SemiBold;
                    label.Text = (programs.Length == 1 ? "Active · " : $"Active {index + 1} · ") + VariantCaption(entry);
                }
                else if (label.FontWeight == FontWeights.SemiBold)
                {
                    label.ClearValue(TextBlock.FontWeightProperty);
                    label.Text = VariantCaption(entry);
                }
            }

            foreach (TreeViewItem group in variants.Items)
            {
                if (group == otherPrograms) { continue; }
                foreach (TreeViewItem row in group.Items) { Mark(row); }
            }
            // Keep programs from other catalogs accessible when switching nested projects.
            foreach (TreeViewItem item in otherPrograms.Items.Cast<TreeViewItem>().ToArray())
            {
                var previous = (ShaderVariant)item.Tag;
                var current = missing.FirstOrDefault(previous.IsSameProgram);
                if (current == null) { otherPrograms.Items.Remove(item); }
                else
                {
                    item.Tag = current;
                    if (item.IsSelected) { selected = current; }
                    Mark(item);
                }
            }
            foreach (var program in missing.ToArray())
            {
                var item = VariantItem(program);
                Mark(item);
                _=otherPrograms.Items.Add(item);
            }
            if (otherPrograms.Items.Count == 0) { variants.Items.Remove(otherPrograms); }
            else if (!variants.Items.Contains(otherPrograms)) { variants.Items.Insert(0, otherPrograms); }
        }

        private async Task ReloadVariantsAsync(bool updateActive)
        {
            var selection = ShaderLanguageClient.Instance?.Selection;
            long version = Interlocked.Increment(ref refreshVersion);
            InvalidateProgramCheck();
            string root = await WorkspaceContext.GetRootAsync();
            if (version != refreshVersion) { return; }
            if (string.IsNullOrEmpty(root) && catalogPath != null) { root = Path.GetDirectoryName(catalogPath); }
            if (catalogRoot != null && !string.Equals(root, catalogRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (!updateActive) { catalogPath = null; }
                catalogRoot = null;
                variants.Items.Clear();
            }
            if (string.IsNullOrEmpty(root)) { notice.Text = "Open a solution, folder or shader to load its variants."; return; }
            string activeFile = await WorkspaceContext.GetActiveFileAsync();
            // A shared part may sit outside the entry shader's nested project.
            string path = catalogPath;
            if (path == null && selection?.Active?.Sources != null &&
                string.Equals(root, ShaderLanguageClient.Instance?.WorkspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                var owner = selection.ForSource(activeFile) ?? (ShaderContentTypes.ForPath(activeFile) == null ? selection.Active : null);
                path = owner?.CatalogPath;
            }
            path ??= VariantCatalog.FindProjectCatalog(root, ShaderContentTypes.ForPath(activeFile) == null ? null : activeFile);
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
                foreach (ShaderVariant entry in group) { _=file.Items.Add(VariantItem(entry)); }

                _=variants.Items.Add(file);
            }
            UpdateStatus();
            if (entries.Count == 0)
            {
                notice.Text = "No variants in this catalog. Use Edit… to add one.";
            }

            if (updateActive && selection?.Active != null && selection.Previous == null &&
                selection == ShaderLanguageClient.Instance?.Selection)
            {
                if (selection.Programs.Count > 0)
                {
                    await ShaderLanguageClient.Instance.RefreshProgramsAsync(selection, path, entries, lifetime.Token);
                    return;
                }
                ShaderVariant updated = entries.FirstOrDefault(v =>
                    v.FilePath.Equals(selection.Active.FilePath, StringComparison.OrdinalIgnoreCase) && v.Name == selection.Active.Name);
                if (updated != null)
                {
                    await ActivateAsync(updated, focusProgram: false);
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
            return selected == null ? Task.CompletedTask : ActivateAsync(pendingProgram ?? selected);
        }

        private void UpdatePartChoices(ShaderVariant program)
        {
            if (displayedProgram == program) { return; }
            displayedProgram = program;
            pendingProgram = null;
            partChoices.Children.Clear();
            partChoices.Visibility = Visibility.Collapsed;
            if (program?.Sources == null || program.Sources.RepeatedParts.Count == 0) { return; }

            pendingProgram = program;
            partChoices.Visibility = Visibility.Visible;
            var heading = new TextBlock { Text = "Repeated sources · choose a part, then Activate", TextWrapping = TextWrapping.Wrap };
            heading.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.ToolWindowTextKey);
            _=partChoices.Children.Add(heading);
            foreach (var group in program.Sources.RepeatedParts.GroupBy(part => part.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                string path = group.Key;
                string file = Path.GetFileName(path);
                var picker = new ComboBox { Margin = new Thickness(0, 4, 0, 0), ToolTip = path };
                System.Windows.Automation.AutomationProperties.SetName(picker, "Editing context for " + file);
                _=picker.Items.Add(new ComboBoxItem { Content = file + " · Automatic" });
                picker.SelectedIndex = 0;
                foreach (var part in group)
                {
                    string lines = part.ToLine is int end ? $"lines {part.FromLine}–{end}" :
                        part.FromLine == 1 ? "whole file" : $"from line {part.FromLine}";
                    var item = new ComboBoxItem { Content = $"Part {part.Index + 1} · {file} · {lines}", Tag = part.Index };
                    _=picker.Items.Add(item);
                    if (part.Preferred) { picker.SelectedItem = item; }
                }
                picker.SelectionChanged += (_, __) =>
                {
                    if (displayedProgram == program && picker.SelectedItem is ComboBoxItem item)
                    {
                        pendingProgram = pendingProgram.WithPreferredPart(path, item.Tag as int?);
                    }
                };
                _=partChoices.Children.Add(picker);
            }
        }

        private async Task DeactivateSelectedAsync()
        {
            var client = ShaderLanguageClient.Instance;
            if (selected?.Sources == null || client?.Selection.IsProgramActive(selected) != true) { return; }
            activationVersion++;
            InvalidateProgramCheck();
            await client.DeactivateProgramAsync(selected, lifetime.Token);
        }

        private async Task ActivateAsync(ShaderVariant variant, bool focusProgram = true)
        {
            // A second activation during a cold start must wait for the first program to connect.
            long intent = activationVersion;
            await activationGate.WaitAsync(lifetime.Token);
            try
            {
                if (intent == activationVersion && attached && !disposed)
                {
                    await ActivateCoreAsync(variant, focusProgram, intent);
                }
            }
            finally { _=activationGate.Release(); }
        }

        private async Task ActivateCoreAsync(ShaderVariant variant, bool focusProgram, long intent)
        {
            InvalidateProgramCheck();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, BackgroundWork.Token);
            ShaderLanguageClient client = await ShaderLanguageClient.StartForVariantAsync(variant, cancellation.Token);
            if (intent != activationVersion || !attached || disposed) { return; }
            await client.SetVariantAsync(variant, cancellation.Token);
            if (intent != activationVersion || !attached || disposed) { return; }
            UpdateStatus();
            if (!focusProgram || variant.Sources == null) { return; }

            // A shared file in a background tab should not keep an unrelated editor in front.
            string current = await WorkspaceContext.GetActiveFileAsync();
            if (intent == activationVersion && !variant.IsSameProgram(client.Selection.ForSource(current)))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellation.Token);
                VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider, ShaderLanguageClient.ActivationFile(variant));
            }
        }

        private void UpdateProgramButtons()
        {
            var selection = ShaderLanguageClient.Instance?.Selection;
            var current = selected?.Sources == null ? null : selection?.Programs.FirstOrDefault(selected.IsSameProgram);
            UpdatePartChoices(current ?? selected);
            bool running = current != null;
            deactivateButton.IsEnabled = running;
            activateButton.IsEnabled = selected != null;
            activateButton.ToolTip = selected?.Sources == null ?
                (selection?.Programs.Count > 0 ? "Stop all programs and use the selected variant" : "Use the selected entry point, stage and macros") :
                running ? "Give this program priority for shared files" :
                "Activate this program alongside other entry files. Only one variant per entry can be active.";
            checkProgramButton.IsEnabled = programCheck == null && ShaderLanguageClient.Instance?.IsReady == true && selected?.CanCheckProgram == true;
        }

        private void ClearProgramResults()
        {
            ShaderEditorBufferState.SourceChanged -= sourceChanged;
            sourceChanged = null;
            detail.Visibility = Visibility.Visible;
            programDiagnostics.Items.Clear();
            programSummary.Visibility = programDiagnostics.Visibility = Visibility.Collapsed;
        }

        private void WatchProgramInputs()
        {
            // Includes can be transitive and absent from the catalog. A queued notification
            // belongs only to the check that subscribed, even after its report is displayed.
            Action handler = null;
            handler = () => ShaderUiNotifications.Post(() =>
            {
                if (ReferenceEquals(sourceChanged, handler)) { InvalidateProgramCheck(); }
            });
            sourceChanged = handler;
            ShaderEditorBufferState.SourceChanged += handler;
        }

        private void InvalidateProgramCheck()
        {
            CancellationTokenSource previous = programCheck;
            programCheck = null;
            previous?.Cancel();
            ClearProgramResults();
            UpdateProgramButtons();
        }

        private async Task CheckSelectedProgramAsync()
        {
            ShaderVariant variant = selected;
            if (variant?.CanCheckProgram != true || programCheck != null) { return; }

            ShaderLanguageClient client = ShaderCommands.Client();
            if (!client.IsReady) { throw new InvalidOperationException("Open a shader or restart the language server before checking a program."); }
            using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            programCheck = request;
            ClearProgramResults();
            WatchProgramInputs();
            programSummary.Text = "Checking " + variant.Name + "…";
            detail.Visibility = Visibility.Collapsed;
            programSummary.Visibility = Visibility.Visible;
            UpdateProgramButtons();

            bool IsCurrent() => ReferenceEquals(programCheck, request) && !request.IsCancellationRequested &&
                !disposed && attached && ReferenceEquals(selected, variant) && client == ShaderLanguageClient.Instance && client.IsReady;

            try
            {
                JToken result = await client.RequestAsync("shaderTools/checkProgram", variant.ToProgramCheck(), request.Token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsCurrent()) { ShowProgramResults(result); }
                else if (ReferenceEquals(programCheck, request)) { ClearProgramResults(); }
            }
            catch
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (ReferenceEquals(programCheck, request)) { ClearProgramResults(); }
                if (IsCurrent()) { throw; }
            }
            finally
            {
                if (ReferenceEquals(programCheck, request))
                {
                    programCheck = null;
                    UpdateProgramButtons();
                }
            }
        }

        private void ShowProgramResults(JToken result)
        {
            if (result is not JObject report || report["diagnostics"] is not JArray diagnostics)
            {
                throw new InvalidOperationException("The program check returned no diagnostic report.");
            }

            int errors = 0, warnings = 0;
            foreach (JObject diagnostic in diagnostics.OfType<JObject>())
            {
                int? severity = (int?)diagnostic["severity"];
                if (severity == 1) { errors++; }
                else if (severity == 2) { warnings++; }
                else { continue; }

                string file = (string)diagnostic["file"];
                int? line = (int?)diagnostic["line"];
                int? programLine = (int?)diagnostic["programLine"];
                bool mapped = line >= 0 && line < int.MaxValue && Uri.TryCreate(file, UriKind.Absolute, out Uri uri) && uri.IsFile;
                string location = mapped ? Path.GetFileName(file) + ":" + (line + 1) :
                    programLine >= 0 && programLine < int.MaxValue ? "Program line " + (programLine + 1) : "Program";
                string message = ((string)diagnostic["message"] ?? "").Trim();
                string text = (severity == 1 ? "Error" : "Warning") + " · " + location + " · " + message;
                var row = new TreeViewItem
                {
                    Header = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    ToolTip = mapped ? file + ":" + (line + 1) + Environment.NewLine + message : text,
                    Tag = mapped ? (object)(file, line.Value) : null,
                };
                if (diagnostic["candidates"] is JArray candidates)
                {
                    row.ToolTip = "Several source lines have this compiler line number. Double-click a location to open it.";
                    foreach (var candidate in candidates.OfType<JObject>())
                    {
                        if (candidate.Value<string>("file") is not string path || (int?)candidate["line"] is not int number ||
                            number < 0 || !Uri.TryCreate(path, UriKind.Absolute, out var source) || !source.IsFile) { continue; }
                        _=row.Items.Add(new TreeViewItem
                        {
                            Header = Path.GetFileName(path) + ":" + (number + 1),
                            ToolTip = path,
                            Tag = (path, number)
                        });
                    }
                    row.IsExpanded = true;
                }
                _=programDiagnostics.Items.Add(row);
            }

            programSummary.Text = $"{errors} {(errors == 1 ? "error" : "errors")} · {warnings} {(warnings == 1 ? "warning" : "warnings")}";
            programDiagnostics.Visibility = programDiagnostics.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private Task NavigateProgramDiagnosticAsync() =>
            (programDiagnostics.SelectedItem as TreeViewItem)?.Tag is ValueTuple<string, int> location
                ? WorkspaceContext.OpenFileAsync(location.Item1, location.Item2) : Task.CompletedTask;
        private async Task ClearVariantAsync()
        {
            activationVersion++;
            InvalidateProgramCheck();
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
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposed)
            {
                return;
            }

            disposed = true;
            lifetime.Cancel();
            Detach();
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
        }
    }
}
