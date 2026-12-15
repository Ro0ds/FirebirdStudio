using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class GeneratorSyncWindow : Window
{
    private readonly IFirebirdSessionManager _sessions;
    private CancellationTokenSource? _scan;
    private GeneratorSyncPreview? _preview;
    private bool _applying;
    private bool _closed;

    public GeneratorSyncWindow(IFirebirdSessionManager sessions, Guid? selected)
    {
        InitializeComponent();
        _sessions = sessions;
        var connections = sessions.GetActiveSessions();
        Connections.ItemTemplate = new FuncDataTemplate<ConnectionSessionInfo>((item, _) =>
            new TextBlock { Text = item?.ProfileName });
        Connections.ItemsSource = connections;
        Connections.SelectedItem = connections.FirstOrDefault(item => item.ProfileId == selected) ?? connections.FirstOrDefault();
        Entries.ItemTemplate = new FuncDataTemplate<GeneratorSyncEntry>((entry, _) =>
        {
            if (entry is null)
                return new TextBlock();
            var values = new[]
            {
                entry.Generator, entry.Table is null ? "" : $"{entry.Table}.{entry.Column}",
                FormatValue(entry.Current), FormatValue(entry.HighestId), FormatValue(entry.Proposed), FormatValue(entry.NextId),
                T($"GeneratorSync{entry.Status}")
            };
            var row = new Grid { ColumnDefinitions = new("2*,2*,*,*,*,*,1.4*"), ColumnSpacing = 8, Margin = new Thickness(0, 3) };
            for (var index = 0; index < values.Length; index++)
            {
                var cell = new TextBlock { Text = values[index], TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(cell, index == values.Length - 1 ? entry.Details ?? values[index] : values[index]);
                Grid.SetColumn(cell, index);
                row.Children.Add(cell);
            }
            return row;
        });
        Connections.SelectionChanged += (_, _) => ResetPreview();
        Entries.SelectionChanged += (_, _) =>
        {
            Confirm.IsChecked = false;
            UpdateControls();
        };
        Confirm.IsCheckedChanged += (_, _) => UpdateControls();
        ScanButton.Click += async (_, _) => await ScanAsync();
        ApplyButton.Click += async (_, _) => await ApplyAsync();
        CloseButton.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = _applying;
        Closed += (_, _) =>
        {
            _closed = true;
            _scan?.Cancel();
        };
        ResetPreview();
    }

    private static string FormatValue(long? value) => value?.ToString("N0") ?? "–";

    private void ResetPreview()
    {
        _preview = null;
        Entries.ItemsSource = null;
        Status.Text = Connections.SelectedItem is null ? T("GeneratorSyncConnect") : T("GeneratorSyncIntro");
        UpdateControls();
    }

    private void UpdateControls()
    {
        var busy = _scan is not null || _applying;
        Connections.IsEnabled = Entries.IsEnabled = !busy;
        ScanButton.IsEnabled = !busy && Connections.SelectedItem is not null;
        CloseButton.IsEnabled = !_applying;
        Progress.IsVisible = busy;
        var selected = Entries.SelectedItem as GeneratorSyncEntry;
        Confirm.IsEnabled = !busy && _preview?.IsSingleUser == true && selected?.Status == GeneratorSyncStatus.Ready;
        ApplyButton.IsEnabled = Confirm.IsEnabled && Confirm.IsChecked == true;
        SelectionDetails.Text = selected?.Details;
        SelectionDetails.IsVisible = SelectionDetails.Text is not null;
    }

    private async Task ScanAsync()
    {
        if (_scan is not null || Connections.SelectedItem is not ConnectionSessionInfo session)
            return;

        ResetPreview();
        using var scan = new CancellationTokenSource();
        _scan = scan;
        Status.Text = T("GeneratorSyncScanning");
        UpdateControls();
        try
        {
            _preview = await Task.Run(() => _sessions.PreviewGeneratorSyncAsync(session, scan.Token));
            if (_closed)
                return;
            Entries.ItemsSource = _preview.Entries.OrderBy(entry => entry.Status).ToArray();
            var count = _preview.Entries.Count(entry => entry.Status == GeneratorSyncStatus.Ready);
            Status.Text = T("GeneratorSyncSummary", count, _preview.Entries.Count);
            if (!_preview.IsSingleUser)
                Status.Text += " " + T("GeneratorSyncMaintenance");
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!_closed)
                Status.Text = T("GeneratorSyncReadFailedMessage", exception.Message);
        }
        finally
        {
            _scan = null;
            if (!_closed)
                UpdateControls();
        }
    }

    private async Task ApplyAsync()
    {
        if (!ApplyButton.IsEnabled || Connections.SelectedItem is not ConnectionSessionInfo session ||
            Entries.SelectedItem is not GeneratorSyncEntry selected || _preview is not { } preview)
            return;

        _applying = true;
        Status.Text = T("GeneratorSyncApplying", selected.Generator);
        UpdateControls();
        try
        {
            var result = await Task.Run(() => _sessions.ApplyGeneratorSyncAsync(session, selected, CancellationToken.None));
            if (result == GeneratorSyncResult.Applied)
            {
                var updated = selected with
                {
                    Current = selected.Proposed, Proposed = null, NextId = null, Status = GeneratorSyncStatus.UpToDate
                };
                _preview = preview with { Entries = preview.Entries.Select(entry => entry == selected ? updated : entry).ToArray() };
                Entries.ItemsSource = _preview.Entries.OrderBy(entry => entry.Status).ToArray();
                Entries.SelectedItem = updated;
                Status.Text = T("GeneratorSyncApplied", updated.Generator, FormatValue(updated.Current));
            }
            else
            {
                _preview = null;
                Entries.ItemsSource = null;
                Status.Text = T(result == GeneratorSyncResult.RequiresSingleUser ? "GeneratorSyncMaintenance" : $"GeneratorSync{result}");
            }
        }
        catch (Exception exception)
        {
            _preview = null;
            Entries.ItemsSource = null;
            Status.Text = T("GeneratorSyncApplyFailed", exception.Message);
        }
        finally
        {
            _applying = false;
            Confirm.IsChecked = false;
            UpdateControls();
        }
    }
}
