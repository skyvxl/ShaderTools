using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Utilities;
using Newtonsoft.Json.Linq;
using ShaderTools.Core.Protocol;
using ShaderTools.VisualStudio.LanguageClient;
using ShaderTools.VisualStudio.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ShaderTools.VisualStudio.Editor
{
    [Export(typeof(INavigableSymbolSourceProvider))]
    [Export(typeof(ShaderNavigableSymbolSourceProvider))]
    [Name("Shader Tools navigation")]
    [ContentType(ShaderContentTypes.Glsl)]
    [ContentType(ShaderContentTypes.Hlsl)]
    [ContentType(ShaderContentTypes.Wgsl)]
    [Order(Before = "default")]
    internal sealed class ShaderNavigableSymbolSourceProvider : INavigableSymbolSourceProvider
    {
        [Import] internal ShaderEditorBufferManager Buffers { get; set; }
        [Import] internal ITextStructureNavigatorSelectorService Navigators { get; set; }

        public INavigableSymbolSource TryCreateNavigableSymbolSource(ITextView textView, ITextBuffer buffer)
        {
            return new ShaderNavigableSymbolSource(textView as IWpfTextView, buffer,
                Buffers.GetOrCreate(buffer), Navigators.GetTextStructureNavigator(buffer));
        }
    }

    internal sealed class ShaderNavigableSymbolSource : INavigableSymbolSource
    {
        private readonly IWpfTextView view;
        private readonly ITextBuffer buffer;
        private readonly ShaderEditorBufferState document;
        private readonly ITextStructureNavigator navigator;
        private volatile bool disposed;

        internal ShaderNavigableSymbolSource(IWpfTextView view, ITextBuffer buffer, ShaderEditorBufferState document,
            ITextStructureNavigator navigator)
        {
            this.view = view;
            this.buffer = buffer;
            this.document = document;
            this.navigator = navigator;
        }

        public async Task<INavigableSymbol> GetNavigableSymbolAsync(SnapshotSpan triggerSpan, CancellationToken token)
        {
            ITextSnapshot snapshot = triggerSpan.Snapshot;
            ShaderLanguageClient client = ShaderLanguageClient.Instance;
            string uri = document.DocumentUri;
            if (disposed || snapshot.Length == 0 || snapshot != buffer.CurrentSnapshot ||
                string.IsNullOrEmpty(uri) || client?.IsReady != true)
            {
                return null;
            }

            ITextSnapshotLine line = triggerSpan.Start.GetContainingLine();
            using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(token);
            request.CancelAfter(TimeSpan.FromSeconds(3));
            bool IsCurrent() => !disposed && snapshot == buffer.CurrentSnapshot &&
                ShaderEditorBufferState.UriEquals(uri, document.DocumentUri);
            try
            {
                JToken result = await client.RequestAsync("textDocument/definition", new JObject
                {
                    ["textDocument"] = new JObject { ["uri"] = uri },
                    ["position"] = new JObject
                    {
                        ["line"] = line.LineNumber,
                        ["character"] = triggerSpan.Start.Position - line.Start.Position
                    }
                }, request.Token).ConfigureAwait(false);
                if (request.IsCancellationRequested || !IsCurrent())
                {
                    return null;
                }

                DefinitionLocation[] targets = DefinitionLocation.Read(result).ToArray();
                if (targets.Length == 0 || (targets.Length > 1 && view == null))
                {
                    return null;
                }

                SnapshotSpan symbolSpan = FindSymbolSpan(triggerSpan, targets);
                return request.IsCancellationRequested || !IsCurrent() ? null :
                    new ShaderNavigableSymbol(view, symbolSpan, uri, targets, IsCurrent);
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or
                StreamJsonRpc.RemoteInvocationException or StreamJsonRpc.ConnectionLostException)
            {
                // Navigation is queried while Ctrl is held, including during LSP startup/restarts.
                return null;
            }
        }

        private SnapshotSpan FindSymbolSpan(SnapshotSpan triggerSpan, DefinitionLocation[] targets)
        {
            foreach (DefinitionLocation target in targets)
            {
                if (LspTextRange.TryParse(target.OriginRange, out LspTextRange origin) &&
                    origin.TryGetSpan(triggerSpan.Snapshot, out Span span) && span.Contains(triggerSpan.Start.Position))
                {
                    return new SnapshotSpan(triggerSpan.Snapshot, span);
                }
            }

            TextExtent word = navigator.GetExtentOfWord(triggerSpan.Start);
            return word.IsSignificant ? word.Span : triggerSpan;
        }

        public void Dispose() { disposed = true; }
    }

    internal sealed class ShaderNavigableSymbol : INavigableSymbol
    {
        private readonly IWpfTextView view;
        private readonly string documentUri;
        private readonly DefinitionLocation[] targets;
        private readonly Func<bool> isCurrent;

        internal ShaderNavigableSymbol(IWpfTextView view, SnapshotSpan span, string documentUri,
            DefinitionLocation[] targets, Func<bool> isCurrent)
        {
            this.view = view;
            SymbolSpan = span;
            this.documentUri = documentUri;
            this.targets = targets;
            this.isCurrent = isCurrent;
        }

        public SnapshotSpan SymbolSpan { get; }
        public IEnumerable<INavigableRelationship> Relationships => new[] { PredefinedNavigableRelationships.Definition };

        public void Navigate(INavigableRelationship relationship)
        {
            if (relationship?.Name != PredefinedNavigableRelationships.Definition.Name || !isCurrent())
            {
                return;
            }

            if (targets.Length == 1)
            {
                OpenTarget(targets[0]);
                return;
            }

            BackgroundWork.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(BackgroundWork.Token);
                if (isCurrent() && !view.IsClosed)
                {
                    ShowTargets();
                }
            }, "ShaderTools/ChooseDefinition");
        }

        private void OpenTarget(DefinitionLocation target)
        {
            BackgroundWork.Run(async () =>
            {
                if (isCurrent())
                {
                    await WorkspaceContext.OpenFileAsync(target.FilePath, target.Line, target.Character);
                }
            }, "ShaderTools/Navigate");
        }

        private void ShowTargets()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var menu = new ContextMenu
            {
                PlacementTarget = view.VisualElement,
                Placement = PlacementMode.Bottom,
                PlacementRectangle = GetAnchor(),
                StaysOpen = false,
                MaxHeight = 360
            };
            AutomationProperties.SetName(menu, "Shader definitions");
            string documentPath = Uri.TryCreate(documentUri, UriKind.Absolute, out Uri uri) && uri.IsFile ? uri.LocalPath : null;
            foreach (DefinitionLocation target in targets)
            {
                long line = (long)target.Line + 1;
                long column = (long)target.Character + 1;
                string detail = GetTargetDetail(target, documentPath);
                var item = new MenuItem
                {
                    Header = new TextBlock
                    {
                        Text = $"{Path.GetFileName(target.FilePath)} ({line}, {column})   {detail}",
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 600
                    },
                    ToolTip = $"{target.FilePath} ({line}, {column})"
                };
                AutomationProperties.SetName(item, $"{target.FilePath}, line {line}, column {column}. {detail}");
                item.Click += (_, _) => OpenTarget(target);
                menu.Items.Add(item);
            }

            menu.Opened += (_, _) => ((MenuItem)menu.Items[0]).Focus();
            menu.IsOpen = true;
        }

        private Rect GetAnchor()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SnapshotPoint start = SymbolSpan.Start;
            if (start.Snapshot == view.TextSnapshot && view.TryGetTextViewLines(out ITextViewLineCollection lines))
            {
                ITextViewLine line = lines.GetTextViewLineContainingBufferPosition(start);
                if (line != null)
                {
                    TextBounds bounds = line.GetCharacterBounds(start);
                    return new Rect(bounds.Left - view.ViewportLeft, bounds.Top - view.ViewportTop,
                        bounds.Width, bounds.Height);
                }
            }

            return new Rect(0, 0, 1, 1);
        }

        private string GetTargetDetail(DefinitionLocation target, string documentPath)
        {
            ITextSnapshot snapshot = SymbolSpan.Snapshot;
            if (StringComparer.OrdinalIgnoreCase.Equals(documentPath, target.FilePath) && target.Line < snapshot.LineCount)
            {
                ITextSnapshotLine line = snapshot.GetLineFromLineNumber(target.Line);
                return snapshot.GetText(line.Start.Position, Math.Min(line.Length, 200)).Trim();
            }

            return Path.GetDirectoryName(target.FilePath);
        }
    }
}
