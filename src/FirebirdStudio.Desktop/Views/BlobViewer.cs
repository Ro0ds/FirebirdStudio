using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal static class BlobViewer
{
    internal static readonly Cursor OpenCursor = new(StandardCursorType.Hand);
    internal const string Marker = "BLOB ↗";

    public static Control Cell(BlobCell blob)
    {
        var text = new TextBlock { Text = Marker, Cursor = OpenCursor, Classes = { "information" } };
        ToolTip.SetTip(text, T("OpenBlobHint"));
        text.DoubleTapped += async (_, e) =>
        {
            e.Handled = true;
            await ShowAsync(text, blob);
        };
        return text;
    }

    public static async Task ShowAsync(Control origin, BlobCell cell)
    {
        if (TopLevel.GetTopLevel(origin) is not Window owner)
            return;
        var text = new TextBox { IsReadOnly = true, AcceptsReturn = true, FontFamily = new("monospace") };
        var status = new TextBlock { Text = T("Loading") };
        var panel = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(status, Dock.Top);
        panel.Children.Add(status);
        panel.Children.Add(text);
        var viewer = new Window
        {
            Title = $"BLOB · {cell.ColumnName}", Width = 750, Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel
        };
        using var lifetime = new CancellationTokenSource();
        viewer.Closed += (_, _) => lifetime.Cancel();
        var dialog = viewer.ShowDialog(owner);
        try
        {
            var preview = await Task.Run(() => cell.ReadAsync(lifetime.Token));
            if (!lifetime.IsCancellationRequested)
            {
                text.Text = preview.Content;
                status.Text = preview.IsTruncated ? T("BlobPreviewLimit") : null;
                status.IsVisible = preview.IsTruncated;
            }
        }
        catch (Exception exception)
        {
            if (!lifetime.IsCancellationRequested)
                status.Text = T("BlobReadFailed", exception.Message);
        }
        await dialog;
    }
}
