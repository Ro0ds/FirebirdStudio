using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Styling;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Desktop.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class SchemaComparisonWindow : Window
{
    private readonly IFirebirdSessionManager _sessions;
    private readonly HashSet<Guid> _appliedTargets = [];
    private CancellationTokenSource? _comparison;
    private bool _applying;

    internal IReadOnlySet<Guid> AppliedTargets => _appliedTargets;

    public SchemaComparisonWindow(IFirebirdSessionManager sessions, Guid? selected, Action<string> copy)
    {
        InitializeComponent();
        _sessions = sessions;
        var connections = sessions.GetActiveSessions();
        var connectionTemplate = new FuncDataTemplate<ConnectionSessionInfo>((item, _) =>
            new TextBlock { Text = item?.ProfileName, TextTrimming = TextTrimming.CharacterEllipsis });
        SourceBox.ItemTemplate = connectionTemplate;
        TargetBox.ItemTemplate = connectionTemplate;
        SourceBox.ItemsSource = connections;
        TargetBox.ItemsSource = connections;
        var source = connections.FirstOrDefault(item => item.ProfileId == selected) ?? connections.FirstOrDefault();
        SourceBox.SelectedItem = source;
        TargetBox.SelectedItem = connections.FirstOrDefault(item => item.ProfileId != source?.ProfileId);
        DifferenceList.ItemTemplate = new FuncDataTemplate<SchemaDifference>((item, _) =>
        {
            if (item is null)
                return new TextBlock();

            var label = T("SchemaDifference", T($"SchemaChange{item.Change}"), T($"SchemaObject{item.Object}"),
                item.Name, T(item.Sql is null ? "SchemaManual" : "SchemaSqlAvailable"));
            var text = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(text, label);
            return text;
        });
        foreach (var editor in new[] { SourceDefinition, TargetDefinition, MigrationSql })
            editor.TextArea.TextView.LineTransformers.Insert(
                0, new FirebirdSqlSyntaxColorizer(() => ActualThemeVariant == ThemeVariant.Dark));

        SourceBox.SelectionChanged += (_, _) => ResetResult();
        TargetBox.SelectionChanged += (_, _) => ResetResult();
        DifferenceList.SelectionChanged += (_, _) =>
        {
            var item = DifferenceList.SelectedItem as SchemaDifference;
            SourceDefinition.Text = item?.SourceDefinition ?? string.Empty;
            TargetDefinition.Text = item?.TargetDefinition ?? string.Empty;
        };
        CompareButton.Click += async (_, _) => await CompareAsync();
        CopyButton.Click += (_, _) => copy(MigrationSql.Text);
        ApplyButton.Click += async (_, _) => await ApplyAsync();
        CloseButton.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = _applying;
        Closed += (_, _) => _comparison?.Cancel();
        ResetResult();
    }

    private bool HasPair => SourceBox.SelectedItem is ConnectionSessionInfo source &&
        TargetBox.SelectedItem is ConnectionSessionInfo target && source.ProfileId != target.ProfileId;

    private void ResetResult()
    {
        DifferenceList.SelectedIndex = -1;
        DifferenceList.ItemsSource = null;
        MigrationSql.Text = string.Empty;
        CopyButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        CompareButton.IsEnabled = HasPair;
        ResultStatus.Text = T(HasPair ? "SchemaReady" : "SchemaSelectPair");
    }

    private async Task CompareAsync(bool afterApply = false)
    {
        if (_comparison is not null || !HasPair)
            return;

        var source = (ConnectionSessionInfo)SourceBox.SelectedItem!;
        var target = (ConnectionSessionInfo)TargetBox.SelectedItem!;
        using var lifetime = new CancellationTokenSource();
        _comparison = lifetime;
        var token = lifetime.Token;
        ResetResult();
        SourceBox.IsEnabled = TargetBox.IsEnabled = CompareButton.IsEnabled = false;
        ResultStatus.Text = T("SchemaReading");
        try
        {
            var result = await Task.Run(async () =>
            {
                var snapshots = await Task.WhenAll(_sessions.GetSchemaSnapshotAsync(source, token),
                    _sessions.GetSchemaSnapshotAsync(target, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return FirebirdSchemaComparison.Compare(snapshots[0], snapshots[1]);
            }, token);
            if (token.IsCancellationRequested)
                return;
            DifferenceList.ItemsSource = result.Differences;
            if (result.Differences.Count > 0)
                DifferenceList.SelectedIndex = 0;
            MigrationSql.Text = result.MigrationSql;
            CopyButton.IsEnabled = result.MigrationSql.Length > 0;
            ApplyButton.IsEnabled = CopyButton.IsEnabled;
            var summary = result.Differences.Count == 0 ? T("SchemaNoDifferences") :
                T("SchemaDifferenceCount", result.Differences.Count, result.Differences.Count(item => item.Sql is not null));
            ResultStatus.Text = afterApply ? T("SchemaApplyChecked", summary) : summary;
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
                ResultStatus.Text = T(afterApply ? "SchemaApplyCheckFailed" : "SchemaCompareFailed", exception.Message);
        }
        finally
        {
            _comparison = null;
            if (!token.IsCancellationRequested)
            {
                SourceBox.IsEnabled = TargetBox.IsEnabled = true;
                CompareButton.IsEnabled = HasPair;
            }
        }
    }

    private async Task ApplyAsync()
    {
        if (_applying || _comparison is not null || !ApplyButton.IsEnabled ||
            TargetBox.SelectedItem is not ConnectionSessionInfo target)
            return;

        var sql = MigrationSql.Text;
        _applying = true;
        ApplyButton.IsEnabled = CloseButton.IsEnabled = CompareButton.IsEnabled = SourceBox.IsEnabled = TargetBox.IsEnabled = false;
        var confirmed = false;
        var applied = false;
        try
        {
            confirmed = await MainWindow.ConfirmConnectionActionAsync(this, T("SchemaApplySql"),
                T("SchemaApplyConfirm", target.ProfileName), T("SchemaApplySql"));
            if (!confirmed)
                return;

            ResultStatus.Text = T("SchemaApplying", target.ProfileName);
            await Task.Run(() => FirebirdSchemaComparison.ApplyAsync(_sessions, target, sql, CancellationToken.None));
            _appliedTargets.Add(target.ProfileId);
            applied = true;
        }
        catch (Exception exception)
        {
            ResultStatus.Text = T("SchemaApplyFailed", exception.Message);
        }
        finally
        {
            _applying = false;
            CloseButton.IsEnabled = SourceBox.IsEnabled = TargetBox.IsEnabled = true;
            CompareButton.IsEnabled = HasPair;
            ApplyButton.IsEnabled = !confirmed && CopyButton.IsEnabled;
        }

        if (applied)
            await CompareAsync(afterApply: true);
    }
}
