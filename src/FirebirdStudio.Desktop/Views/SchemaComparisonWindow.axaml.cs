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
    private sealed record DifferenceGroup(string Title, IReadOnlyList<object> Items);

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
                item.Name, DifferenceStatus(item));
            var text = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(text, label);
            return text;
        });
        DifferenceTree.DataTemplates.Add(new FuncTreeDataTemplate<DifferenceGroup>((group, _) =>
            new TextBlock { Text = group?.Title, Classes = { "panel-title" } }, group => group?.Items ?? []));
        DifferenceTree.DataTemplates.Add(new FuncDataTemplate<SchemaDifference>((item, _) =>
        {
            if (item is null)
                return new TextBlock();

            var name = new TextBlock { Text = item.Name, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(name, item.Name);
            var status = $"{T($"SchemaObject{item.Object}")} · {T($"SchemaChange{item.Change}")} · " +
                DifferenceStatus(item);
            return new StackPanel
            {
                Spacing = 2,
                Children = { name, new TextBlock { Text = status, Classes = { "secondary" }, TextWrapping = TextWrapping.Wrap } }
            };
        }));
        foreach (var editor in new[] { SourceDefinition, TargetDefinition, MigrationSql })
            editor.TextArea.TextView.LineTransformers.Insert(
                0, new FirebirdSqlSyntaxColorizer(() => ActualThemeVariant == ThemeVariant.Dark));

        SourceBox.SelectionChanged += (_, _) => ResetResult();
        TargetBox.SelectionChanged += (_, _) => ResetResult();
        DifferenceList.SelectionChanged += (_, _) => ShowSelectedDifference();
        DifferenceTree.SelectionChanged += (_, _) => ShowSelectedDifference();
        FlatView.IsCheckedChanged += (_, _) =>
        {
            DifferenceList.IsVisible = FlatView.IsChecked == true;
            DifferenceTree.IsVisible = !DifferenceList.IsVisible;
            ShowSelectedDifference();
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

    private void ShowSelectedDifference()
    {
        var selected = FlatView.IsChecked == true ? DifferenceList.SelectedItem : DifferenceTree.SelectedItem;
        var item = selected as SchemaDifference;
        SourceDefinition.Text = item?.SourceDefinition ?? string.Empty;
        TargetDefinition.Text = item?.TargetDefinition ?? string.Empty;
        DependencyStatus.Text = item is { BlockingDependencies.Count: > 0 }
            ? T("SchemaDependencyDetails", string.Join(", ", item.BlockingDependencies.Select(DescribeDependency)))
            : null;
        DependencyStatus.IsVisible = DependencyStatus.Text is not null;
        ToolTip.SetTip(DependencyStatus, DependencyStatus.Text);
    }

    private static string DescribeDependency(SchemaDependency dependency)
    {
        var kind = T($"SchemaObject{dependency.Object}");
        return dependency.Arguments is { } arguments
            ? T("SchemaIncompatibleProcedureCall", dependency.Name, arguments)
            : $"{kind} {dependency.Name}" + (dependency.Column is null ? string.Empty : $".{dependency.Column}");
    }

    private static string DifferenceStatus(SchemaDifference item) =>
        T(item.BlockingDependencies.Count > 0 ? "SchemaDependencyPending" :
            item.Sql is null ? "SchemaManual" : "SchemaSqlAvailable");

    private void ResetResult()
    {
        ToolTip.SetTip(ResultStatus, null);
        DifferenceList.SelectedIndex = -1;
        DifferenceList.ItemsSource = null;
        DifferenceTree.SelectedItem = null;
        DifferenceTree.ItemsSource = null;
        MigrationSql.Text = string.Empty;
        CopyButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        CompareButton.IsEnabled = HasPair;
        ResultStatus.Text = T(HasPair ? "SchemaReady" : "SchemaSelectPair");
    }

    private async Task CompareAsync(int? appliedCommands = null)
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
            DifferenceTree.ItemsSource = result.Differences
                .GroupBy(item => item.Object switch
                {
                    SchemaObject.Column or SchemaObject.Constraint => SchemaObject.Table,
                    _ => item.Object
                })
                .OrderBy(group => group.Key)
                .Select(CreateDifferenceGroup)
                .ToArray();
            MigrationSql.Text = result.MigrationSql;
            CopyButton.IsEnabled = result.MigrationSql.Length > 0;
            ApplyButton.IsEnabled = CopyButton.IsEnabled;
            var summary = result.Differences.Count == 0 ? T("SchemaNoDifferences") :
                T("SchemaDifferenceCount", result.Differences.Count, result.Differences.Count(item => item.Sql is not null));
            ResultStatus.Text = appliedCommands is { } count
                ? T("SchemaApplyChecked", count, result.Differences.Count)
                : summary;
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
                ResultStatus.Text = appliedCommands is { } count
                    ? T("SchemaApplyCheckFailed", count, exception.Message)
                    : T("SchemaCompareFailed", exception.Message);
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

    private static DifferenceGroup CreateDifferenceGroup(IGrouping<SchemaObject, SchemaDifference> group)
    {
        var title = T(group.Key switch
        {
            SchemaObject.Table => "Tables",
            SchemaObject.View => "Views",
            SchemaObject.Procedure => "Procedures",
            SchemaObject.Trigger => "Triggers",
            SchemaObject.Generator => "SchemaGenerators",
            SchemaObject.Exception => "SchemaExceptions",
            SchemaObject.Index => "Indexes",
            _ => $"SchemaObject{group.Key}"
        });
        IReadOnlyList<object> items = group.Key == SchemaObject.Table
            ? group.GroupBy(item => item.TableName ?? item.Name, StringComparer.Ordinal)
                .OrderBy(table => table.Key, StringComparer.Ordinal)
                .Select(table => table.Count() == 1 && table.First().Object == SchemaObject.Table
                    ? (object)table.First()
                    : new DifferenceGroup(T("SchemaGroupCount", table.Key, table.Count()), table.ToArray()))
                .ToArray()
            : group.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        return new DifferenceGroup(T("SchemaGroupCount", title, items.Count), items);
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
        int? appliedCommands = null;
        try
        {
            confirmed = await MainWindow.ConfirmConnectionActionAsync(this, T("SchemaApplySql"),
                T("SchemaApplyConfirm", target.ProfileName), T("SchemaApplySql"));
            if (!confirmed)
                return;

            ResultStatus.Text = T("SchemaApplying", target.ProfileName);
            ToolTip.SetTip(ResultStatus, null);
            appliedCommands = await Task.Run(() => FirebirdSchemaComparison.ApplyAsync(_sessions, target, sql, CancellationToken.None));
            _appliedTargets.Add(target.ProfileId);
        }
        catch (SchemaMigrationException exception)
        {
            ResultStatus.Text = T("SchemaApplyFailedAtLine", exception.Command.Line, exception.Message);
            ToolTip.SetTip(ResultStatus, exception.Command.Sql);
        }
        catch (FirebirdSqlScriptParseException exception)
        {
            ResultStatus.Text = T("SchemaApplyFailedAtLine", exception.Line, exception.Message);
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

        if (appliedCommands is not null)
            await CompareAsync(appliedCommands);
    }
}
