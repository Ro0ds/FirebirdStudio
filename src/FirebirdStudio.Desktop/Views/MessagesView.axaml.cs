using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using FirebirdStudio.Desktop.Services;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MessagesView : UserControl
{
    internal event EventHandler? ClearRequested;
    internal event Action<string>? CopyDetailsRequested;

    private readonly MessageDetailsColorizer _detailsColorizer;

    public MessagesView()
    {
        InitializeComponent();
        _detailsColorizer = new MessageDetailsColorizer(this);
        MessageDetailsText.TextArea.TextView.LineTransformers.Add(_detailsColorizer);
        ActualThemeVariantChanged += (_, _) => MessageDetailsText.TextArea.TextView.Redraw();
        MessageLogItems.SelectionChanged += (_, _) => UpdateDetails();
        FullExceptionToggle.IsCheckedChanged += (_, _) => UpdateExceptionVisibility();
        ClearMessagesButton.Click += (_, _) => ClearRequested?.Invoke(this, EventArgs.Empty);
        CopyMessageDetailsButton.Click += (_, _) =>
        {
            if (MessageLogItems.SelectedItem is StudioMessageEntry entry)
                CopyDetailsRequested?.Invoke(entry.Details);
        };
        CloseMessageDetailsButton.Click += (_, _) =>
        {
            MessageLogItems.SelectedItem = null;
            MessageLogItems.Focus();
        };
    }

    internal TextBlock CurrentStatus => StatusText;

    internal void BindEntries(IEnumerable<StudioMessageEntry> entries) => MessageLogItems.ItemsSource = entries;

    internal void ShowLatest()
    {
        MessageLogItems.SelectedItem = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (MessageLogItems.ItemCount > 0)
                MessageLogItems.ScrollIntoView(0);
        }, DispatcherPriority.Loaded);
    }

    internal void ShowEntry(StudioMessageEntry entry)
    {
        MessageLogItems.SelectedItem = entry;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(MessageLogItems.SelectedItem, entry))
                MessageLogItems.ScrollIntoView(entry);
        }, DispatcherPriority.Loaded);
    }

    private void UpdateDetails()
    {
        var entry = MessageLogItems.SelectedItem as StudioMessageEntry;
        _detailsColorizer.Entry = entry;
        MessageDetailsText.Text = entry?.Details ?? string.Empty;
        MessageDetailsText.CaretOffset = 0;
        var diagnostic = entry?.Diagnostic;
        PrimaryDiagnosticText.Text = diagnostic ?? string.Empty;
        PrimaryDiagnosticText.CaretIndex = 0;
        FullExceptionToggle.IsVisible = !string.IsNullOrEmpty(diagnostic);
        FullExceptionToggle.IsChecked = false;
        UpdateExceptionVisibility();
        MessageDetailsPane.IsVisible = entry is not null;
        MessageWorkspace.ColumnDefinitions[1].Width = entry is null ? GridLength.Auto : new GridLength(1.15, GridUnitType.Star);
        MessageDetailsText.ScrollToLine(1);
        MessageDetailsText.TextArea.TextView.Redraw();
    }

    private void UpdateExceptionVisibility()
    {
        var hasDiagnostic = FullExceptionToggle.IsVisible;
        var expanded = FullExceptionToggle.IsChecked == true;
        PrimaryDiagnosticText.IsVisible = hasDiagnostic;
        FullMessageDetails.IsVisible = !hasDiagnostic || expanded;
        MessageDetailsLayout.RowDefinitions[1].Height = hasDiagnostic ? GridLength.Star : GridLength.Auto;
        MessageDetailsLayout.RowDefinitions[2].Height = expanded ? new GridLength(2, GridUnitType.Star) :
            hasDiagnostic ? GridLength.Auto : GridLength.Star;
    }

    private sealed class MessageDetailsColorizer(MessagesView owner) : DocumentColorizingTransformer
    {
        internal StudioMessageEntry? Entry { get; set; }

        protected override void ColorizeLine(DocumentLine line)
        {
            if (Entry is not { } entry || line.Length == 0)
                return;

            var text = CurrentContext.Document.GetText(line.Offset, line.Length).AsSpan().TrimStart();
            var stackTrace = entry.IsError && (text.StartsWith("at ", StringComparison.Ordinal) ||
                text.StartsWith("--- ", StringComparison.Ordinal) ||
                text.StartsWith("---> ", StringComparison.Ordinal) ||
                text.StartsWith("<<<", StringComparison.Ordinal));
            var start = line.Offset;
            var end = line.EndOffset;
            var emphasize = line.LineNumber == 1;
            if (entry.DiagnosticRange is { } diagnostic)
            {
                var diagnosticStart = Math.Max(start, diagnostic.Start);
                var diagnosticEnd = Math.Min(end, diagnostic.Start + diagnostic.Length);
                emphasize = diagnosticStart < diagnosticEnd;
                if (emphasize)
                {
                    start = diagnosticStart;
                    end = diagnosticEnd;
                }
            }
            var brushKey = (emphasize, entry.Severity, stackTrace) switch
            {
                (true, "Error", _) => "StudioErrorBrush",
                (true, "Warning", _) => "StudioInformationBrush",
                (true, "Success", _) => "StudioSuccessBrush",
                (_, _, true) => "StudioSecondaryTextBrush",
                _ => null
            };

            if (brushKey is null ||
                !owner.TryFindResource(brushKey, owner.ActualThemeVariant, out var resource) || resource is not IBrush brush)
                return;

            ChangeLinePart(start, end, element =>
            {
                element.TextRunProperties.SetForegroundBrush(brush);
                if (emphasize)
                {
                    var typeface = element.TextRunProperties.Typeface;
                    element.TextRunProperties.SetTypeface(new Typeface(
                        typeface.FontFamily, typeface.Style, FontWeight.SemiBold, typeface.Stretch));
                }
            });
        }
    }
}
