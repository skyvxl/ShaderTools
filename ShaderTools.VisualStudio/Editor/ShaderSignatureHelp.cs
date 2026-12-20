using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;
using ShaderTools.VisualStudio.LanguageClient;
using System;
using System.ComponentModel.Composition;

namespace ShaderTools.VisualStudio.Editor
{
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType(ShaderContentTypes.Glsl)]
    [TextViewRole(PredefinedTextViewRoles.Editable)]
    internal sealed class ShaderSignatureHelp : IWpfTextViewCreationListener
    {
        [Import] internal ISignatureHelpBroker Broker { get; set; }

        public void TextViewCreated(IWpfTextView view)
        {
            view.TextBuffer.Changed += OnChanged;
            view.Closed += OnClosed;

            void OnClosed(object sender, EventArgs e)
            {
                view.TextBuffer.Changed -= OnChanged;
                view.Closed -= OnClosed;
            }

            // Undo can remove the opening parenthesis without sending Backspace to the LSP client.
            void OnChanged(object sender, TextContentChangedEventArgs e)
            {
                if (!ThreadHelper.CheckAccess() || view.IsClosed) { return; }
                foreach (ITextChange change in e.Changes)
                {
                    if (change.OldLength == 0 || change.NewLength != 0 ||
                        (change.OldLength == 1 && e.Before[change.OldPosition] != '(')) { continue; }
                    if (!Broker.IsSignatureHelpActive(view)) { return; }
                    foreach (ISignatureHelpSession session in Broker.GetSessions(view))
                    {
                        SnapshotPoint? trigger = session.GetTriggerPoint(e.Before);
                        if (trigger is { } point && point.Position > 0 &&
                            change.OldSpan.Contains(point.Position - 1) && e.Before[point.Position - 1] == '(')
                        {
                            session.Dismiss();
                            return;
                        }
                    }
                }
            }
        }
    }
}
