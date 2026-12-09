using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using System.Diagnostics;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Desktop.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class SchemaComparisonWindow : Window
{
    private sealed record DifferenceGroup(string Title, IReadOnlyList<object> Items);

    private readonly IFirebirdSessionManager _sessions;
    private readonly FirebirdSqlSyntaxColorizer _migrationColorizer;
    private readonly DispatcherTimer _operationClock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _operationDuration = new();
    private DateTime _operationStarted;
    private CancellationTokenSource? _comparison;
    private bool _applying;
    private IReadOnlyList<SchemaDifference> _differences = [];
    private string _migrationText = string.Empty;
    private readonly DefinitionChangeColorizer _sourceChanges = new();
    private readonly DefinitionChangeColorizer _targetChanges = new();
    private IReadOnlyList<SchemaDefinitionChange> _definitionChanges = [];
    private int _changeIndex;

    internal event Action<ConnectionSessionInfo, bool>? MigrationStateChanged;
    internal event Action<ConnectionSessionInfo>? MigrationApplied;

    public SchemaComparisonWindow(IFirebirdSessionManager sessions, Guid? selected, Action<string> copy)
    {
        InitializeComponent();
        _operationClock.Tick += (_, _) => UpdateOperationTimestamp(false);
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
        foreach (var editor in new[] { SourceDefinition, TargetDefinition })
            editor.TextArea.TextView.LineTransformers.Insert(
                0, new FirebirdSqlSyntaxColorizer(() => ActualThemeVariant == ThemeVariant.Dark));
        SourceDefinition.TextArea.TextView.LineTransformers.Add(_sourceChanges);
        TargetDefinition.TextArea.TextView.LineTransformers.Add(_targetChanges);
        PreviousChange.Click += (_, _) => NavigateChange(_changeIndex - 1);
        NextChange.Click += (_, _) => NavigateChange(_changeIndex + 1);
        _migrationColorizer = new FirebirdSqlSyntaxColorizer(() => ActualThemeVariant == ThemeVariant.Dark);
        MigrationSql.TextArea.TextView.LineTransformers.Insert(0, _migrationColorizer);

        SourceBox.SelectionChanged += (_, _) => { MigrationTimestamp.IsVisible = false; ResetResult(); };
        TargetBox.SelectionChanged += (_, _) => { MigrationTimestamp.IsVisible = false; ResetResult(); };
        DifferenceList.SelectionChanged += (_, _) => ShowSelectedDifference();
        DifferenceTree.SelectionChanged += (_, _) => ShowSelectedDifference();
        PendingOnly.IsCheckedChanged += (_, _) => ShowDifferences();
        FlatView.IsCheckedChanged += (_, _) =>
        {
            DifferenceList.IsVisible = FlatView.IsChecked == true;
            DifferenceTree.IsVisible = !DifferenceList.IsVisible;
            ShowSelectedDifference();
        };
        CompareButton.Click += async (_, _) => await CompareAsync();
        CopyButton.Click += (_, _) => copy(_migrationText);
        ApplyButton.Click += async (_, _) => await ApplyAsync();
        CloseButton.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = _applying;
        Closed += (_, _) =>
        {
            _operationClock.Stop();
            _comparison?.Cancel();
        };
        ResetResult();
    }

    private bool HasPair => SourceBox.SelectedItem is ConnectionSessionInfo source &&
        TargetBox.SelectedItem is ConnectionSessionInfo target && source.ProfileId != target.ProfileId;

    private void ShowSelectedDifference()
    {
        var selected = FlatView.IsChecked == true ? DifferenceList.SelectedItem : DifferenceTree.SelectedItem;
        var item = selected as SchemaDifference;
        SourceDefinition.Text = item is null ? string.Empty : item.SourceDefinition ?? T("SchemaObjectAbsent");
        TargetDefinition.Text = item is null ? string.Empty : item.TargetDefinition ?? T("SchemaObjectAbsent");
        _definitionChanges = item?.SourceDefinition is { } source && item.TargetDefinition is { } target
            ? SchemaDefinitionDiff.Compare(source, target) : [];
        _sourceChanges.Lines = _definitionChanges.SelectMany(change =>
            Enumerable.Range(change.SourceStart, change.SourceCount)).ToHashSet();
        _targetChanges.Lines = _definitionChanges.SelectMany(change =>
            Enumerable.Range(change.TargetStart, change.TargetCount)).ToHashSet();
        SourceDefinition.TextArea.TextView.Redraw();
        TargetDefinition.TextArea.TextView.Redraw();
        _changeIndex = 0;
        PreviousChange.IsEnabled = NextChange.IsEnabled = _definitionChanges.Count > 0;
        ChangePosition.Text = _definitionChanges.Count == 0 ? string.Empty : T("SchemaChangePosition", 1, _definitionChanges.Count);
        if (_definitionChanges.Count > 0)
            NavigateChange(0);
        DependencyStatus.Text = item?.ScriptIssue is { } issue
            ? T("SchemaInvalidCatalogSource", issue)
            : item is { BlockingDependencies.Count: > 0 }
            ? T("SchemaDependencyDetails", string.Join(", ", item.BlockingDependencies.Select(DescribeDependency)))
            : item is { Sql: null } ? T(item.Change == SchemaChange.TargetOnly ? "SchemaTargetOnlyReview" : "SchemaManualDetails") : null;
        DependencyStatus.IsVisible = DependencyStatus.Text is not null;
        ToolTip.SetTip(DependencyStatus, DependencyStatus.Text);
    }

    private void NavigateChange(int index)
    {
        if (_definitionChanges.Count == 0) return;
        _changeIndex = (index + _definitionChanges.Count) % _definitionChanges.Count;
        var change = _definitionChanges[_changeIndex];
        SourceDefinition.ScrollToLine(Math.Clamp(change.SourceStart, 1, SourceDefinition.Document.LineCount));
        TargetDefinition.ScrollToLine(Math.Clamp(change.TargetStart, 1, TargetDefinition.Document.LineCount));
        ChangePosition.Text = T("SchemaChangePosition", _changeIndex + 1, _definitionChanges.Count);
    }

    private sealed class DefinitionChangeColorizer : DocumentColorizingTransformer
    {
        private static readonly IBrush Changed = new SolidColorBrush(Color.Parse("#806E5920"));
        public HashSet<int> Lines { get; set; } = [];

        protected override void ColorizeLine(DocumentLine line)
        {
            if (Lines.Contains(line.LineNumber) && line.Length > 0)
                ChangeLinePart(line.Offset, line.EndOffset,
                    element => element.TextRunProperties.SetBackgroundBrush(Changed));
        }
    }

    private static string DescribeDependency(SchemaDependency dependency)
    {
        var kind = T($"SchemaObject{dependency.Object}");
        if (dependency.Arguments is { } arguments && dependency.RequiredArguments is { } minimum &&
            dependency.MaximumArguments is { } maximum)
        {
            var expected = minimum == maximum ? minimum.ToString() : $"{minimum}–{maximum}";
            return T("SchemaIncompatibleProcedureCall", dependency.Name, arguments, expected);
        }
        return $"{kind} {dependency.Name}" + (dependency.Column is null ? string.Empty : $".{dependency.Column}");
    }

    private static string DifferenceStatus(SchemaDifference item) =>
        T(item.BlockingDependencies.Count > 0 ? "SchemaDependencyPending" :
            item.Sql is null ? "SchemaManual" : "SchemaSqlAvailable");

    private void ResetResult()
    {
        ToolTip.SetTip(ResultStatus, null);
        OperationTimestamp.IsVisible = false;
        _differences = [];
        PendingOnly.IsChecked = false;
        PendingOnly.IsVisible = false;
        DifferenceList.SelectedIndex = -1;
        DifferenceList.ItemsSource = null;
        DifferenceTree.SelectedItem = null;
        DifferenceTree.ItemsSource = null;
        _migrationText = string.Empty;
        SetMigrationDocument(new TextDocument(), null);
        MigrationStatus.Text = T("SchemaReviewSql");
        CopyButton.IsEnabled = false;
        ApplyButton.IsEnabled = false;
        CompareButton.IsEnabled = HasPair;
        ResultStatus.Text = T(HasPair ? "SchemaReady" : "SchemaSelectPair");
    }

    private void SetMigrationDocument(TextDocument document, FirebirdSqlSyntaxColorizer.Highlighting? highlighting)
    {
        document.SetOwnerThread(Thread.CurrentThread);
        _migrationColorizer.UsePreparedHighlighting(document, highlighting);
        MigrationSql.Document = document;
    }

    private async Task CompareAsync(int? appliedCommands = null)
    {
        if (_comparison is not null || !HasPair)
            return;

        var source = (ConnectionSessionInfo)SourceBox.SelectedItem!;
        var target = (ConnectionSessionInfo)TargetBox.SelectedItem!;
        if (appliedCommands is null)
            MigrationTimestamp.IsVisible = false;
        using var lifetime = new CancellationTokenSource();
        _comparison = lifetime;
        var token = lifetime.Token;
        ResetResult();
        SourceBox.IsEnabled = TargetBox.IsEnabled = CompareButton.IsEnabled = false;
        ResultStatus.Text = T("SchemaReading");
        OperationProgress.IsIndeterminate = true;
        OperationProgress.IsVisible = true;
        OperationDetail.IsVisible = false;
        StartOperationClock();
        try
        {
            var (result, document, highlighting) = await Task.Run(async () =>
            {
                var snapshots = await Task.WhenAll(_sessions.GetSchemaSnapshotAsync(source, token),
                    _sessions.GetSchemaSnapshotAsync(target, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var comparison = FirebirdSchemaComparison.Compare(snapshots[0], snapshots[1]);
                token.ThrowIfCancellationRequested();
                var prepared = FirebirdSqlSyntaxColorizer.Prepare(comparison.MigrationSql, token);
                token.ThrowIfCancellationRequested();
                var preview = new TextDocument(comparison.MigrationSql);
                preview.SetOwnerThread(null);
                return (comparison, preview, prepared);
            }, token);
            if (token.IsCancellationRequested)
                return;
            _differences = result.Differences;
            var withSql = result.Differences.Count(item => item.Sql is not null);
            var manual = result.Differences.Count - withSql;
            PendingOnly.Content = T("SchemaPendingCount", manual);
            PendingOnly.IsVisible = manual > 0;
            if (appliedCommands is not null)
            {
                PendingOnly.IsChecked = manual > 0;
                ComparisonTabs.SelectedIndex = 0;
            }
            ShowDifferences();
            _migrationText = result.MigrationSql;
            SetMigrationDocument(document, highlighting);
            MigrationStatus.Text = T("SchemaMigrationCounts", withSql, manual);
            CopyButton.IsEnabled = result.MigrationSql.Length > 0;
            ApplyButton.IsEnabled = CopyButton.IsEnabled;
            var summary = result.Differences.Count == 0 ? T("SchemaNoDifferences") :
                T("SchemaDifferenceCount", result.Differences.Count, withSql);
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
            OperationProgress.IsVisible = false;
            FinishOperationClock();
            if (!token.IsCancellationRequested)
            {
                SourceBox.IsEnabled = TargetBox.IsEnabled = true;
                CompareButton.IsEnabled = HasPair;
            }
        }
    }

    private void ShowDifferences()
    {
        var items = PendingOnly.IsChecked == true ? _differences.Where(item => item.Sql is null).ToArray() : _differences;
        DifferenceList.ItemsSource = items;
        DifferenceList.SelectedIndex = items.Count == 0 ? -1 : 0;
        var groups = items.GroupBy(item => item.Object is SchemaObject.Column or SchemaObject.Constraint
                ? SchemaObject.Table : item.Object)
            .OrderBy(group => group.Key).Select(CreateDifferenceGroup).ToArray();
        DifferenceTree.ItemsSource = groups;
        if (PendingOnly.IsChecked != true)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(DifferenceTree.ItemsSource, groups) || !DifferenceTree.IsVisible)
                return;
            DifferenceTree.UpdateLayout();
            if (DifferenceTree.ContainerFromIndex(0) is not TreeViewItem category)
                return;
            category.IsExpanded = true;
            DifferenceTree.UpdateLayout();
            if (category.ContainerFromIndex(0) is TreeViewItem table && table.Header is DifferenceGroup)
                table.IsExpanded = true;

            var first = groups[0].Items.FirstOrDefault();
            DifferenceTree.SelectedItem = first is DifferenceGroup tableGroup ? tableGroup.Items.FirstOrDefault() : first;
        }, DispatcherPriority.Loaded);
    }

    private static DifferenceGroup CreateDifferenceGroup(IGrouping<SchemaObject, SchemaDifference> group)
    {
        var title = T(group.Key switch
        {
            SchemaObject.Table => "Tables",
            SchemaObject.View => "Views",
            SchemaObject.Procedure => "Procedures",
            SchemaObject.ProcedureParameterComment => "SchemaParameterComments",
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

        var sql = _migrationText;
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

            MigrationStateChanged?.Invoke(target, true);
            ResultStatus.Text = T("SchemaApplying", target.ProfileName);
            ToolTip.SetTip(ResultStatus, null);
            OperationProgress.IsIndeterminate = true;
            OperationProgress.IsVisible = true;
            OperationDetail.Text = T("SchemaApplying", target.ProfileName);
            OperationDetail.IsVisible = true;
            StartOperationClock();
            var elapsed = Stopwatch.StartNew();
            var lastUpdate = TimeSpan.FromMilliseconds(-250);
            appliedCommands = await Task.Run(() => FirebirdSchemaComparison.ApplyAsync(_sessions, target, sql,
                CancellationToken.None, progress =>
                {
                    var now = elapsed.Elapsed;
                    if (!progress.Committing && progress.Completed > 0 && now - lastUpdate < TimeSpan.FromMilliseconds(250))
                        return;
                    lastUpdate = now;
                    var firstLine = progress.CurrentSql?.TrimStart().Split('\n', 2)[0].Trim();
                    if (firstLine?.Length > 100)
                        firstLine = firstLine[..100] + "…";
                    var remaining = progress.Completed > 0
                        ? TimeSpan.FromSeconds(Math.Min(TimeSpan.FromDays(365).TotalSeconds,
                            now.TotalSeconds / progress.Completed * (progress.Total - progress.Completed)))
                        : (TimeSpan?)null;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_applying) return;
                        OperationProgress.IsIndeterminate = progress.Committing;
                        OperationProgress.Value = 100.0 * progress.Completed / progress.Total;
                        OperationDetail.Text = progress.Committing ? T("SchemaCommitting") :
                            T("SchemaApplyProgress", progress.Completed, progress.Total, firstLine ?? "",
                                remaining is null ? T("SchemaTimeEstimating") : FormatRemaining(remaining.Value));
                    });
                }));
            MigrationApplied?.Invoke(target);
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
            if (confirmed)
                MigrationStateChanged?.Invoke(target, false);
            OperationProgress.IsVisible = OperationDetail.IsVisible = false;
            if (confirmed)
            {
                FinishOperationClock();
                MigrationTimestamp.Text = T("SchemaMigrationTimestamp", OperationTimestamp.Text);
                MigrationTimestamp.IsVisible = true;
                OperationTimestamp.IsVisible = false;
            }
            CloseButton.IsEnabled = SourceBox.IsEnabled = TargetBox.IsEnabled = true;
            CompareButton.IsEnabled = HasPair;
            ApplyButton.IsEnabled = !confirmed && CopyButton.IsEnabled;
        }

        if (appliedCommands is not null)
            await CompareAsync(appliedCommands);
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        if (remaining.TotalHours >= 1)
            return T("SchemaTimeHours", Math.Ceiling(remaining.TotalHours));
        if (remaining.TotalMinutes >= 1)
            return T("SchemaTimeMinutes", Math.Ceiling(remaining.TotalMinutes));
        return T("SchemaTimeSeconds", Math.Ceiling(remaining.TotalSeconds));
    }

    private void StartOperationClock()
    {
        _operationStarted = DateTime.Now;
        _operationDuration.Restart();
        OperationTimestamp.IsVisible = true;
        UpdateOperationTimestamp(false);
        _operationClock.Start();
    }

    private void FinishOperationClock()
    {
        _operationClock.Stop();
        _operationDuration.Stop();
        UpdateOperationTimestamp(true);
    }

    private void UpdateOperationTimestamp(bool finished) =>
        OperationTimestamp.Text = T(finished ? "SchemaOperationFinishedTime" : "SchemaOperationCurrentTime",
            _operationStarted.ToString("G"), DateTime.Now.ToString("G"),
            TimeSpan.FromSeconds(Math.Floor(_operationDuration.Elapsed.TotalSeconds)).ToString("c"));
}
