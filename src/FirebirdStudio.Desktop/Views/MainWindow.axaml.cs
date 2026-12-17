using System.Text.RegularExpressions;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Core.Database;
using FirebirdStudio.Infrastructure.Connections;
using FirebirdStudio.Desktop.Services;
using FirebirdStudio.Desktop.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private readonly ConnectionProfileManager _profileManager;
    private readonly IFirebirdSessionManager _sessionManager;
    private readonly ISecureCredentialStore _credentialStore;
    private readonly StudioPreferencesStore _preferencesStore;
    private readonly Task<StudioPreferences>? _startupPreferences;
    private readonly GitHubReleaseChecker _releaseChecker = new();
    private readonly GitHubUpdateDownloader _updateDownloader = new();
    private readonly SemaphoreSlim _updateCheckGate = new(1, 1);
    private readonly CancellationTokenSource _updateCheckLifetime = new();
    private Task _updateCheckTask = Task.CompletedTask;
    private string? _lastNotifiedReleaseTag;
    private bool _isPreparedForUpdateShutdown;
    private readonly QueryHistoryStore _queryHistoryStore = new();
    private readonly SqlEditorRecoveryStore _sqlEditorRecoveryStore = new();
    private StudioPreferences _preferences = StudioPreferences.Default;
    private readonly ObservableCollection<ConnectionListItem> _connectionItems = [];
    private readonly HashSet<Guid> _pendingConnectionChanges = [];
    private SchemaComparisonWindow? _schemaComparison;
    private ConnectionProfile? _migrationTarget;
    private readonly BatchObservableCollection<DatabaseMetadataObject> _metadataObjects = [];
    private CancellationTokenSource? _metadataLoadingCancellation;
    private readonly Dictionary<string, CancellationTokenSource> _metadataCategoryCancellations = new(StringComparer.OrdinalIgnoreCase);
    private int _metadataLoadGeneration;
    private readonly ObservableCollection<QueryHistoryEntry> _queryHistory = [];
    private bool _sqlQueueClosed;
    private CancellationTokenSource? _recoverySaveCancellation;
    private Task _recoverySaveTask = Task.CompletedTask;
    private CancellationTokenSource? _footerNotificationCancellation;
    private readonly MenuItem _connectionContextEditItem;
    private readonly MenuItem _connectionContextConnectItem;
    private readonly MenuItem _connectionContextDisconnectItem;
    private readonly MenuItem _connectionContextDeleteItem;
    private bool _isRestoringEditors;
    private readonly HashSet<string> _loadingMetadataCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadedMetadataCategories = new(StringComparer.OrdinalIgnoreCase);
    private bool _isMetadataSearchActive;
    private bool _isMetadataRefreshRunning;
    private CancellationTokenSource? _metadataSearchCancellation;
    private const int TableDataPageSize = 200;
    private readonly Dictionary<Guid, IReadOnlyList<DatabaseMetadataObject>> _completionMetadataCache = [];
    private readonly Dictionary<Guid, IReadOnlyList<DatabaseMetadataObject>> _completionDomainCache = [];
    private CompletionWindow? _completionWindow;
    private readonly ListBox _connectionsList;
    private readonly Button _editSelectedConnectionButton;
    private readonly Button _connectionSessionButton;
    private readonly TreeView _metadataTree;
    private readonly TextBox _metadataSearchBox;
    private readonly ComboBox _metadataSearchKindFilter;
    private readonly Button _clearMetadataSearchButton;
    private readonly TextBlock _metadataConnectionText;
    private readonly TextBlock _metadataEmptyText;
    private readonly Button _refreshMetadataButton;
    private readonly MenuItem _refreshMetadataMenuItem;
    private readonly MenuItem _organizeMetadataMenuItem;
    private readonly MenuItem _moveCategoryUpMenuItem;
    private readonly MenuItem _moveCategoryDownMenuItem;
    private readonly MenuItem _executeButton;
    private readonly Button _executeQueryAction;
    private readonly MenuItem _sqlAutocompleteMenuItem;
    private readonly MenuItem _cancelQueryButton;
    private readonly MenuItem _queryQueueMenuItem;
    private readonly QueryHistoryView _dockedQueryHistory;
    private readonly QueryHistoryView _tabbedQueryHistory;
    private readonly TabControl _editorTabs;
    private readonly List<SqlEditorState> _sqlEditors = [];
    private TabItem? _lastActiveSqlTab;
    private readonly List<AvaloniaEdit.TextEditor> _readOnlySqlEditors = [];
    private readonly Dictionary<TabItem, TableInspectorView> _tableInspectors = [];
    private readonly TabItem _addSqlEditorTab;
    private readonly Grid _workspaceGrid;
    private readonly GridSplitter _historySplitter;
    private readonly Border _queryHistoryPanel;
    private readonly Button _expandHistoryDockButton;
    private GridLength _expandedHistoryDockWidth = new(300);
    private bool _isHistoryDockCollapsed;
    private readonly TabItem _queryHistoryTab;
    private readonly MenuItem _historyDockRightMenuItem;
    private readonly MenuItem _historyDockTabMenuItem;
    private readonly MenuItem _toggleThemeMenuItem;
    private readonly MenuItem _checkForUpdatesMenuItem;
    private readonly MenuItem _editButton;
    private readonly MenuItem _removeButton;
    private readonly MenuItem _connectButton;
    private readonly MenuItem _disconnectButton;
    private TextBlock _statusText => _messagesView.CurrentStatus;
    private MessagesView _messagesView => GetSqlOutput(_displayedSqlEditor).Messages;
    private readonly TabControl _resultsMessagesTabs;
    private readonly TabItem _resultsTab;
    private readonly TabItem _messagesTab;
    private readonly TextBlock _footerNotificationText;
    private readonly TextBlock _queryExecutionStatusText;
    private readonly Button _queryQueueButton;
    private readonly TranslateTransform _queryActivityMotion = new();
    private readonly double _queryActivityTravel;
    private readonly TextBlock _connectionStateText;
    private readonly Version _currentVersion;

    private ConnectionProfile? SelectedConnection => (_connectionsList.SelectedItem as ConnectionListItem)?.Profile;

    public MainWindow() : this(new StudioPreferencesStore(), null)
    {
    }

    internal MainWindow(StudioPreferencesStore preferencesStore, Task<StudioPreferences>? startupPreferences)
    {
        _preferencesStore = preferencesStore;
        _startupPreferences = startupPreferences;
        InitializeComponent();

        var sqlEditor = this.FindControl<AvaloniaEdit.TextEditor>("SqlEditor")!;
        var sqlEditorTab = this.FindControl<TabItem>("SqlEditorTab")!;
        ConfigureSqlEditorTab(sqlEditorTab, sqlEditor);
        _lastActiveSqlTab = sqlEditorTab;
        ApplySqlSyntaxHighlighting(sqlEditor);

        var repository = new JsonConnectionProfileRepository();
        _profileManager = new ConnectionProfileManager(repository);
        _sessionManager = new FirebirdSessionManager(_databaseOperations);
        _credentialStore = new LatchkeySecureCredentialStore();

        _connectionsList = this.FindControl<ListBox>("ConnectionsList")!;
        _editSelectedConnectionButton = this.FindControl<Button>("EditSelectedConnectionButton")!;
        _connectionSessionButton = this.FindControl<Button>("ConnectionSessionButton")!;
        this.FindControl<Button>("NewConnectionButton")!.Click += OnAddConnectionClick;
        _editSelectedConnectionButton.Click += OnEditConnectionClick;
        _connectionSessionButton.Click += OnConnectionSessionClick;
        var createConnectionContextItem = new MenuItem { Header = T("CreateConnectionDialog") };
        _connectionContextEditItem = new MenuItem { Header = T("EditConnectionDialog"), IsEnabled = false };
        _connectionContextConnectItem = new MenuItem { Header = T("ConnectToDatabase"), IsEnabled = false };
        _connectionContextDisconnectItem = new MenuItem { Header = T("DisconnectFromDatabase"), IsEnabled = false };
        _connectionContextDeleteItem = new MenuItem { Header = T("DeleteConnection"), IsEnabled = false };
        _connectionsList.ContextMenu = new ContextMenu
        {
            Items =
            {
                createConnectionContextItem,
                new Separator(),
                _connectionContextEditItem,
                _connectionContextConnectItem,
                _connectionContextDisconnectItem,
                new Separator(),
                _connectionContextDeleteItem
            }
        };
        _metadataTree = this.FindControl<TreeView>("MetadataTree")!;
        _metadataSearchBox = this.FindControl<TextBox>("MetadataSearchBox")!;
        _metadataSearchKindFilter = this.FindControl<ComboBox>("MetadataSearchKindFilter")!;
        _clearMetadataSearchButton = this.FindControl<Button>("ClearMetadataSearchButton")!;
        _metadataConnectionText = this.FindControl<TextBlock>("MetadataConnectionText")!;
        _metadataEmptyText = this.FindControl<TextBlock>("MetadataEmptyText")!;
        _refreshMetadataButton = this.FindControl<Button>("RefreshMetadataButton")!;
        _refreshMetadataMenuItem = this.FindControl<MenuItem>("RefreshMetadataMenuItem")!;
        _organizeMetadataMenuItem = this.FindControl<MenuItem>("OrganizeMetadataMenuItem")!;
        _moveCategoryUpMenuItem = this.FindControl<MenuItem>("MoveCategoryUpMenuItem")!;
        _moveCategoryDownMenuItem = this.FindControl<MenuItem>("MoveCategoryDownMenuItem")!;
        _executeButton = this.FindControl<MenuItem>("ExecuteMenuItem")!;
        _executeQueryAction = this.FindControl<Button>("ExecuteQueryButton")!;
        _sqlAutocompleteMenuItem = this.FindControl<MenuItem>("SqlAutocompleteMenuItem")!;
        _sqlAutocompleteMenuItem.Click += async (_, _) => await ShowSqlCompletionAsync();
        this.FindControl<MenuItem>("FormatSqlMenuItem")!.Click += (_, _) => FormatActiveSql();
        _cancelQueryButton = this.FindControl<MenuItem>("CancelQueryMenuItem")!;
        _dockedQueryHistory = this.FindControl<QueryHistoryView>("DockedQueryHistory")!;
        _tabbedQueryHistory = this.FindControl<QueryHistoryView>("TabbedQueryHistory")!;
        _editorTabs = this.FindControl<TabControl>("EditorTabs")!;
        _addSqlEditorTab = this.FindControl<TabItem>("AddSqlEditorTab")!;
        _editorTabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.Source, _editorTabs) && _editorTabs.SelectedItem is TabItem selected &&
                _sqlEditors.FirstOrDefault(item => ReferenceEquals(item.Tab, selected)) is { } editor)
            {
                _lastActiveSqlTab = selected;
                if (_displayedSqlEditor is not null)
                {
                    ShowSqlOutput(editor);
                    UpdateActionAvailability();
                }
            }

            if (!_isRestoringEditors && !ReferenceEquals(_editorTabs.SelectedItem, _addSqlEditorTab))
                ScheduleSqlEditorRecoverySave(showNotification: false);
        };
        if (_addSqlEditorTab.Header is Grid addEditorHeader &&
            addEditorHeader.Children.OfType<Button>().FirstOrDefault() is { } addEditorButton)
            addEditorButton.Click += (_, _) => CreateSqlEditorTab();
        _workspaceGrid = this.FindControl<Grid>("WorkspaceGrid")!;
        _historySplitter = this.FindControl<GridSplitter>("HistorySplitter")!;
        _queryHistoryPanel = this.FindControl<Border>("QueryHistoryPanel")!;
        _expandHistoryDockButton = this.FindControl<Button>("ExpandHistoryDockButton")!;
        _queryHistoryTab = this.FindControl<TabItem>("QueryHistoryTab")!;
        _historyDockRightMenuItem = this.FindControl<MenuItem>("HistoryDockRightMenuItem")!;
        _historyDockTabMenuItem = this.FindControl<MenuItem>("HistoryDockTabMenuItem")!;
        _toggleThemeMenuItem = this.FindControl<MenuItem>("ToggleThemeMenuItem")!;
        _checkForUpdatesMenuItem = this.FindControl<MenuItem>("CheckForUpdatesMenuItem")!;
        _editButton = this.FindControl<MenuItem>("EditConnectionMenuItem")!;
        _removeButton = this.FindControl<MenuItem>("RemoveConnectionMenuItem")!;
        _connectButton = this.FindControl<MenuItem>("ConnectMenuItem")!;
        _disconnectButton = this.FindControl<MenuItem>("DisconnectMenuItem")!;
        _resultsMessagesTabs = this.FindControl<TabControl>("ResultsMessagesTabs")!;
        _resultsTab = this.FindControl<TabItem>("ResultsTab")!;
        _messagesTab = this.FindControl<TabItem>("MessagesTab")!;
        _sqlResultsHost = this.FindControl<Grid>("SqlResultsHost")!;
        _sqlMessagesHost = this.FindControl<Grid>("SqlMessagesHost")!;
        ShowSqlOutput(_sqlEditors[0]);
        var toggleConnectionDisplayButton = this.FindControl<Button>("ToggleConnectionDisplayButton")!;
        toggleConnectionDisplayButton.Click += async (_, _) =>
            await SetConnectionDisplayModeAsync(_preferences.ConnectionDisplayMode == "Detailed" ? "Minimal" : "Detailed");
        _footerNotificationText = this.FindControl<TextBlock>("FooterNotificationText")!;
        _queryExecutionStatusText = this.FindControl<TextBlock>("QueryExecutionStatusText")!;
        _queryQueueButton = this.FindControl<Button>("QueryQueueButton")!;
        _queryQueueMenuItem = this.FindControl<MenuItem>("QueryQueueMenuItem")!;
        var queryActivityMarker = this.FindControl<Border>("QueryActivityMarker")!;
        queryActivityMarker.RenderTransform = _queryActivityMotion;
        _queryActivityTravel = this.FindControl<Border>("QueryActivityTrack")!.Width - queryActivityMarker.Width;
        _queryQueueButton.Click += async (_, _) => await ShowQueryQueueAsync();
        _queryQueueMenuItem.Click += async (_, _) => await ShowQueryQueueAsync();
        _queryProgressTimer.Tick += (_, _) => UpdateSqlProgress();
        InitializeDatabaseAvailability();
        _connectionStateText = this.FindControl<TextBlock>("ConnectionStateText")!;
        _currentVersion = GitHubReleaseChecker.NormalizeVersion(
            typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 1, 0));
        Title = $"Firebird Studio - {_currentVersion}";

        _connectionsList.ItemsSource = _connectionItems;
        var detailedConnectionsMenuItem = this.FindControl<MenuItem>("ConnectionDisplayDetailedMenuItem")!;
        var minimalConnectionsMenuItem = this.FindControl<MenuItem>("ConnectionDisplayMinimalMenuItem")!;
        detailedConnectionsMenuItem.Click += async (_, _) => await SetConnectionDisplayModeAsync("Detailed");
        minimalConnectionsMenuItem.Click += async (_, _) => await SetConnectionDisplayModeAsync("Minimal");
        _metadataTree.ItemsSource = _metadataObjects;
        foreach (var history in new[] { _dockedQueryHistory, _tabbedQueryHistory })
        {
            history.RestoreRequested += RestoreQueryFromHistory;
            history.ClearRequested += async (_, _) => await ClearQueryHistoryAsync();
            history.ScopeChanged += SetQueryHistoryScope;
        }
        _dockedQueryHistory.ShowDockControls();
        _dockedQueryHistory.CollapseRequested += (_, _) => SetHistoryDockCollapsed(true);
        _expandHistoryDockButton.Click += (_, _) => SetHistoryDockCollapsed(false);
        _refreshMetadataButton.Click += OnRefreshMetadataClick;
        _moveCategoryUpMenuItem.Click += OnMoveCategoryUpClick;
        _moveCategoryDownMenuItem.Click += OnMoveCategoryDownClick;
        _executeButton.Click += OnExecuteClick;
        InitializeSqlEditorActions();
        this.FindControl<MenuItem>("ExecuteSqlScriptMenuItem")!.Click += async (_, _) => await ExecuteSelectedSqlAsync(asScript: true);
        _cancelQueryButton.Click += OnCancelQueryClick;
        _executeQueryAction.Click += OnExecuteClick;
        this.FindControl<Button>("CancelQueryButton")!.Click += OnCancelQueryClick;
        this.FindControl<Button>("FormatQueryButton")!.Click += (_, _) => FormatActiveSql();
        _connectionsList.SelectionChanged += OnSelectionChanged;
        _connectionsList.DoubleTapped += OnConnectionsDoubleTapped;
        _connectionsList.AddHandler(InputElement.KeyDownEvent, OnConnectionsKeyDown, RoutingStrategies.Tunnel);
        _connectionsList.PointerPressed += OnConnectionsPointerPressed;
        createConnectionContextItem.Click += OnAddConnectionClick;
        _connectionContextEditItem.Click += OnEditConnectionClick;
        _connectionContextConnectItem.Click += OnConnectClick;
        _connectionContextDisconnectItem.Click += OnDisconnectClick;
        _connectionContextDeleteItem.Click += OnRemoveConnectionClick;
        _metadataSearchBox.TextChanged += OnMetadataSearchChanged;
        _metadataSearchKindFilter.SelectionChanged += OnMetadataSearchChanged;
        _clearMetadataSearchButton.Click += (_, _) =>
        {
            _metadataSearchBox.Focus();
            _metadataSearchBox.Clear();
        };
        _metadataTree.SelectionChanged += OnMetadataSelectionChanged;
        _metadataTree.AddHandler(InputElement.DoubleTappedEvent, OnMetadataDoubleTapped,
            RoutingStrategies.Bubble, handledEventsToo: true);
        this.FindControl<MenuItem>("AddConnectionMenuItem")!.Click += OnAddConnectionClick;
        this.FindControl<MenuItem>("GeneratorSyncMenuItem")!.Click += async (_, _) =>
            await new GeneratorSyncWindow(_sessionManager, SelectedConnection?.Id).ShowDialog(this);
        this.FindControl<MenuItem>("CompareSchemasMenuItem")!.Click += (_, _) =>
        {
            if (_schemaComparison is { } existing)
            {
                existing.Activate();
                return;
            }
            var comparison = new SchemaComparisonWindow(_sessionManager, SelectedConnection?.Id,
                async sql => await CopyToClipboardAsync(sql, T("SchemaCopySql"), T("SchemaSqlCopied")));
            _schemaComparison = comparison;
            comparison.MigrationStateChanged += (session, active) =>
            {
                _migrationTarget = active
                    ? _connectionItems.FirstOrDefault(item => item.Profile.Id == session.ProfileId)?.Profile
                    : null;
                UpdateMigrationWarning();
            };
            comparison.MigrationApplied += async session =>
            {
                foreach (var item in _connectionItems.Where(item => IsMigrating(item.Profile)))
                {
                    _completionMetadataCache.Remove(item.Profile.Id);
                    _completionDomainCache.Remove(item.Profile.Id);
                }
                if (SelectedConnection is { } profile && IsMigrating(profile) &&
                    _sessionManager.GetActiveSessions().Any(item => item.ProfileId == profile.Id))
                    await RefreshMetadataAsync(profile);
            };
            comparison.Closed += (_, _) => _schemaComparison = null;
            comparison.Show(this);
        };
        this.FindControl<Button>("ShowMigrationButton")!.Click += (_, _) => _schemaComparison?.Activate();
        Closing += (_, args) =>
        {
            if (_finishingRecordDeletion)
            {
                args.Cancel = true;
                return;
            }
            if (_migrationTarget is null) return;
            args.Cancel = true;
            ShowFooterNotification(T("SchemaMigrationCloseWarning", _migrationTarget.Name), "warning");
        };
        this.FindControl<MenuItem>("ExitMenuItem")!.Click += (_, _) => Close();
        _editButton.Click += OnEditConnectionClick;
        _removeButton.Click += OnRemoveConnectionClick;
        _connectButton.Click += OnConnectClick;
        _disconnectButton.Click += OnDisconnectClick;
        _refreshMetadataMenuItem.Click += OnRefreshMetadataClick;
        this.FindControl<MenuItem>("SettingsMenuItem")!.Click += OnSettingsClick;
        this.FindControl<MenuItem>("CreateDatabaseMenuItem")!.Click += OnCreateDatabaseClick;
        _toggleThemeMenuItem.Click += async (_, _) =>
            await SetThemeAsync(_preferences.Theme == "Dark" ? "Light" : "Dark");
        _checkForUpdatesMenuItem.Click += async (_, _) =>
            await CheckForUpdatesAsync(manual: true, cancellationToken: _updateCheckLifetime.Token);
        this.FindControl<MenuItem>("AboutMenuItem")!.Click += async (_, _) =>
            await new AboutWindow(_currentVersion).ShowDialog(this);
        _historyDockRightMenuItem.Click += (_, _) => SetHistoryDockMode(true);
        _historyDockTabMenuItem.Click += (_, _) => SetHistoryDockMode(false);
        ApplyExecuteSqlShortcut();
        KeyDown += OnWindowKeyDown;
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        try
        {
            _preferences = await (_startupPreferences ?? _preferencesStore.LoadAsync());
            if (_preferences.Theme == "Default")
                _preferences = _preferences with { Theme = "Light" };
            ApplyTheme();
            ApplyConnectionDisplayMode();
            ApplyExecuteSqlShortcut();
            ApplyExperimentalGridPreference();
            SetHistoryDockMode(true);
        }
        catch (Exception exception)
        {
            ReportError(T("SettingsLoadError"), exception);
        }

        try
        {
            var history = await _queryHistoryStore.LoadAsync();
            _queryHistory.Clear();
            foreach (var entry in history)
                _queryHistory.Add(entry);
            RefreshQueryHistory();
        }
        catch (Exception exception)
        {
            ReportError(T("LoadingHistory"), exception);
        }

        try
        {
            var profiles = await _profileManager.GetAllAsync();
            _connectionItems.Clear();
            foreach (var profile in profiles.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                _connectionItems.Add(new ConnectionListItem(profile));

            _statusText.Text = T("SavedProfilesLoaded", _connectionItems.Count);
            UpdateConnectionState();
        }
        catch (Exception exception)
        {
            ReportError(T("LoadingProfiles"), exception);
        }

        try
        {
            await RestoreSqlEditorRecoveryAsync();
        }
        catch (Exception exception)
        {
            ReportError(T("SqlEditorRecovery"), exception);
        }

        // This loop checks once immediately, then every 24 hours without blocking startup.
        _updateCheckTask = RunUpdateCheckLoopAsync(_updateCheckLifetime.Token);
    }

    private async Task RunUpdateCheckLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await CheckForUpdatesAsync(manual: false, cancellationToken: cancellationToken);
            try
            {
                await Task.Delay(TimeSpan.FromHours(24), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task CheckForUpdatesAsync(bool manual, CancellationToken cancellationToken)
    {
        bool acquired;
        try
        {
            acquired = await _updateCheckGate.WaitAsync(0, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (!acquired)
        {
            if (manual)
                ShowFooterNotification(T("UpdateCheckRunning"), "information");
            return;
        }

        try
        {
            if (manual)
                ShowFooterNotification(T("CheckingUpdatesStatus"), "information");

            var latestRelease = await _releaseChecker.GetLatestStableReleaseAsync(cancellationToken);
            if (latestRelease is null)
            {
                if (manual)
                    ShowFooterNotification(T("NoStableRelease"), "information");
                return;
            }

            var assemblyVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0);
            var currentVersion = GitHubReleaseChecker.NormalizeVersion(assemblyVersion);
            if (latestRelease.Version <= currentVersion)
            {
                if (manual)
                    ShowFooterNotification(T("AppUpToDate"), "success");
                return;
            }

            if (string.Equals(_lastNotifiedReleaseTag, latestRelease.TagName, StringComparison.OrdinalIgnoreCase))
                return;

            _lastNotifiedReleaseTag = latestRelease.TagName;
            await ShowUpdateAvailableDialogAsync(latestRelease, currentVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (manual)
                ReportError(T("CheckingUpdates"), exception);
            else
                AddMessage("Warning", T("AutomaticUpdateCheck"), exception.Message);
        }
        finally
        {
            _updateCheckGate.Release();
        }
    }

    private async Task ShowUpdateAvailableDialogAsync(AvailableRelease release, Version currentVersion)
    {
        var notes = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? T("NoReleaseNotes")
            : release.ReleaseNotes.Trim();
        if (notes.Length > 8_000)
            notes = notes[..8_000] + Environment.NewLine + T("ReleaseNotesTruncated");

        var dialog = new Window
        {
            Title = T("UpdateAvailable"),
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 620,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var viewReleaseButton = CreateDialogButton(T("ViewRelease"), () =>
        {
            dialog.Close();
            try
            {
                Process.Start(new ProcessStartInfo(release.HtmlUrl.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                ReportError(T("OpeningReleasePage"), exception);
            }
        });
        var laterButton = CreateDialogButton(T("Later"), () => dialog.Close());
        var downloadButton = CreateDialogButton(T("DownloadUpdate"), () =>
        {
            dialog.Close();
            _ = DownloadUpdateAsync(release);
        });

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = T("NewVersionAvailable", release.TagName, currentVersion),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock { Text = T("ReleaseNotes"), FontWeight = FontWeight.SemiBold },
                new ScrollViewer
                {
                    MaxHeight = 300,
                    Content = new TextBlock { Text = notes, TextWrapping = TextWrapping.Wrap }
                },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { laterButton, viewReleaseButton, downloadButton }
                }
            }
        };

        await dialog.ShowDialog(this);
    }

    private async Task DownloadUpdateAsync(AvailableRelease release)
    {
        using var cancellation = new CancellationTokenSource();
        DownloadedUpdate? downloadedUpdate = null;
        var installRequested = false;
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 12
        };
        var statusText = new TextBlock
        {
            Text = T("PreparingDownload"),
            TextWrapping = TextWrapping.Wrap
        };
        string? downloadDirectory = null;
        var openFolderButton = CreateDialogButton(T("OpenDownloadFolder"), () =>
        {
            if (downloadDirectory is not { } directory || !Directory.Exists(directory))
                return;

            try
            {
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                ReportError(T("OpeningDownloadFolder"), exception);
            }
        });
        openFolderButton.IsVisible = false;

        var dialog = new Window
        {
            Title = T("DownloadAppVersion", release.Version),
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var installButton = CreateDialogButton(T("InstallRestart"), () =>
        {
            installRequested = true;
            dialog.Close();
        });
        installButton.IsVisible = false;

        var cancelButton = new Button { Content = T("CancelDownload") };
        var downloadFinished = false;
        cancelButton.Click += (_, _) =>
        {
            if (downloadFinished)
                dialog.Close();
            else
                cancellation.Cancel();
        };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = T("DownloadingAppVersion", release.Version),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                },
                statusText,
                progressBar,
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { installButton, openFolderButton, cancelButton }
                }
            }
        };

        dialog.Closed += (_, _) => cancellation.Cancel();
        dialog.Opened += async (_, _) =>
        {
            try
            {
                var progress = new Progress<UpdateDownloadProgress>(value =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!dialog.IsVisible)
                            return;
                        progressBar.Value = value.Percentage;
                        statusText.Text = value.TotalBytes > 0
                            ? T("DownloadProgress", value.Percentage, FormatBytes(value.BytesReceived), FormatBytes(value.TotalBytes))
                            : T("DownloadBytes", FormatBytes(value.BytesReceived));
                    }));

                downloadedUpdate = await _updateDownloader.DownloadAsync(
                    release, progress, cancellation.Token);

                progressBar.Value = 100;
                downloadDirectory = downloadedUpdate.DirectoryPath;
                openFolderButton.IsVisible = true;

                var updaterExecutable = GetUpdaterExecutablePath();
                if (File.Exists(updaterExecutable))
                {
                    statusText.Text = T("VerifiedDownloadReady", downloadedUpdate.FileName);
                    installButton.IsVisible = true;
                }
                else
                {
                    var reason = T("DevelopmentUpdateNotice");
                    statusText.Text = T("VerifiedDownloadManual", reason, downloadedUpdate.FileName);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (dialog.IsVisible)
                {
                    statusText.Text = T("DownloadCancelled");
                }
            }
            catch (Exception exception)
            {
                if (dialog.IsVisible)
                {
                    statusText.Text = T("DownloadFailed", exception.Message);
                    ReportError(T("DownloadingUpdate"), exception);
                }
            }
            finally
            {
                downloadFinished = true;
                cancelButton.Content = T("Close");
            }
        };

        await dialog.ShowDialog(this);

        if (installRequested && downloadedUpdate is not null)
        {
            try
            {
                StartExternalUpdater(downloadedUpdate);
                await PrepareForUpdateShutdownAsync();
                Close();
            }
            catch (Exception exception)
            {
                ReportError(T("StartingUpdater"), exception);
            }
        }
    }

    private static string GetUpdaterExecutablePath() =>
        Path.Combine(
            AppContext.BaseDirectory,
            "Updater",
            OperatingSystem.IsWindows() ? "FirebirdStudio.Updater.exe" : "FirebirdStudio.Updater");

    private void StartExternalUpdater(DownloadedUpdate update)
    {
        if (HasSqlWork)
            throw new InvalidOperationException(T("WaitToInstallUpdate"));

        var installDirectory = Path.GetFullPath(AppContext.BaseDirectory);
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new InvalidOperationException("The current application executable path could not be determined.");

        executablePath = Path.GetFullPath(executablePath);
        var relativeExecutablePath = Path.GetRelativePath(installDirectory, executablePath);
        if (Path.IsPathRooted(relativeExecutablePath) ||
            relativeExecutablePath.Equals("..", StringComparison.Ordinal) ||
            relativeExecutablePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Automatic installation is available for packaged installations, not for applications started through the .NET development host.");

        var bundledUpdaterDirectory = Path.Combine(installDirectory, "Updater");
        var bundledUpdaterExecutable = GetUpdaterExecutablePath();
        if (!File.Exists(bundledUpdaterExecutable))
            throw new FileNotFoundException(
                "The external updater application is missing from this installation.",
                bundledUpdaterExecutable);

        // Run from the writable cache, not from the directory that the updater must replace.
        var updaterRuntimeDirectory = Path.Combine(update.DirectoryPath, "UpdaterRuntime");
        if (Directory.Exists(updaterRuntimeDirectory))
            Directory.Delete(updaterRuntimeDirectory, recursive: true);
        CopyDirectory(bundledUpdaterDirectory, updaterRuntimeDirectory);

        var updaterExecutable = Path.Combine(
            updaterRuntimeDirectory,
            OperatingSystem.IsWindows() ? "FirebirdStudio.Updater.exe" : "FirebirdStudio.Updater");
        if (!File.Exists(updaterExecutable))
            throw new FileNotFoundException("The copied updater executable is missing.", updaterExecutable);

        var startInfo = new ProcessStartInfo(updaterExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = installDirectory
        };
        AddArgument(startInfo, "--parent-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        AddArgument(startInfo, "--archive", update.FilePath);
        AddArgument(startInfo, "--expected-size", update.SizeBytes.ToString(CultureInfo.InvariantCulture));
        AddArgument(startInfo, "--expected-sha256", update.Sha256);
        AddArgument(startInfo, "--install-dir", installDirectory);
        AddArgument(startInfo, "--app-path", executablePath);
        AddArgument(startInfo, "--log-path", Path.Combine(update.DirectoryPath, "updater.log"));

        _ = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The operating system did not start the external updater.");
    }

    private static void AddArgument(ProcessStartInfo startInfo, string name, string value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(value);
    }

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var directory in Directory.EnumerateDirectories(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, directory);
            Directory.CreateDirectory(Path.Combine(destinationDirectory, relativePath));
        }

        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDirectory, file);
            var destinationPath = Path.Combine(destinationDirectory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(file, destinationPath, overwrite: true);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(destinationPath, File.GetUnixFileMode(file));
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.##} {units[unit]}";
    }

    private async void OnAddConnectionClick(object? sender, RoutedEventArgs e) =>
        await ShowConnectionEditorAsync(new ConnectionProfile());

    private async void OnCreateDatabaseClick(object? sender, RoutedEventArgs e)
    {
        var source = SelectedConnection;
        var session = _sessionManager.GetActiveSessions().FirstOrDefault(item => item.ProfileId == source?.Id);
        if (session is null && !EmbeddedFirebirdInstaller.IsSupported)
            return;

        string? savedPassword = null;
        if (session is not null && source is not null && source.EmbeddedEngineVersion is null)
        {
            try
            {
                savedPassword = await _credentialStore.GetPasswordAsync(source.Id);
            }
            catch (Exception exception)
            {
                ReportError(T("AccessingCredentialStore"), exception);
            }
        }

        var result = await new CreateDatabaseWindow(session is null ? null : source, session?.ServerVersion, savedPassword, _databaseOperations,
                ((App)Avalonia.Application.Current!).EmbeddedEngines)
            .ShowDialog<CreatedDatabase?>(this);
        if (result is null)
            return;

        if (result.NewProfile is { } profile)
        {
            try
            {
                await _profileManager.SaveAsync(profile);
                _connectionItems.Add(new ConnectionListItem(profile));
            }
            catch (Exception exception)
            {
                ReportError(T("CreatedDatabaseProfileFailed", result.Path), exception);
                return;
            }
        }

        var message = T("DatabaseCreated", result.Path);
        _statusText.Text = message;
        AddMessage("Success", T("CreateDatabase"), message);
        ShowFooterNotification(T("CreateDatabaseSucceeded"), "success");
    }

    private async void OnEditConnectionClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedConnection is { } profile)
            await ShowConnectionEditorAsync(profile);
    }

    private async Task ShowConnectionEditorAsync(ConnectionProfile profile)
    {
        var editor = new ConnectionEditorWindow(profile, _profileManager, new FirebirdConnectionTester(_databaseOperations));
        await editor.ShowDialog(this);

        if (editor.SavedProfile is not { } savedProfile)
            return;

        var row = _connectionItems.FirstOrDefault(item => item.Profile.Id == savedProfile.Id);
        if (row is null)
        {
            row = new ConnectionListItem(savedProfile);
            _connectionItems.Add(row);
        }
        else
        {
            row.UpdateProfile(savedProfile);
        }

        _connectionsList.SelectedItem = row;
        UpdateConnectionState();
        _statusText.Text = T("ProfileSaved", savedProfile.Name);
    }

    private async void OnRemoveConnectionClick(object? sender, RoutedEventArgs e)
    {
        if (_connectionsList.SelectedItem is not ConnectionListItem row)
            return;

        var profile = row.Profile;
        if (_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
        {
            _statusText.Text = T("DisconnectBeforeRemoving");
            return;
        }

        if (!await ConfirmDeleteConnectionAsync(profile))
            return;

        try
        {
            // Remove the profile first. If persistence fails, keep its saved credential intact.
            await _profileManager.DeleteAsync(profile.Id);
            _connectionItems.Remove(row);

            try
            {
                await _credentialStore.DeletePasswordAsync(profile.Id);
                _statusText.Text = T("ProfileRemoved", profile.Name);
            }
            catch (Exception credentialException)
            {
                ReportError(T("RemovingCredential", profile.Name), credentialException);
            }
        }
        catch (Exception exception)
        {
            ReportError(T("RemovingProfile", profile.Name), exception);
        }
    }

    private Task<bool> ConfirmDeleteConnectionAsync(ConnectionProfile profile) =>
        ConfirmConnectionActionAsync(T("DeleteConnection"), T("ConfirmDeleteConnection", profile.Name), T("Delete"));

    private Task<bool> ConfirmConnectionActionAsync(string title, string message, string action) =>
        ConfirmConnectionActionAsync(this, title, message, action);

    internal static Task<bool> ConfirmConnectionActionAsync(Window owner, string title, string message, string action)
    {
        var confirmation = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        void CloseConfirmation(bool result) => confirmation.Close(result);

        confirmation.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children =
                    {
                        CreateDialogButton(T("Cancel"), () => CloseConfirmation(false)),
                        CreateDialogButton(action, () => CloseConfirmation(true))
                    }
                }
            }
        };

        return confirmation.ShowDialog<bool>(owner);
    }

    private static Button CreateDialogButton(string text, Action onClick)
    {
        var button = new Button { Content = text, MinWidth = 84 };
        button.Click += (_, _) => onClick();
        return button;
    }

    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedConnection is { } profile)
            await ConnectProfileAsync(profile);
    }

    private void OnConnectionsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_connectionsList).Properties.IsRightButtonPressed)
            return;

        if (e.Source is Visual source)
        {
            var item = source as ListBoxItem ?? source.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
            if (item?.DataContext is ConnectionListItem row)
                _connectionsList.SelectedItem = row;
        }

        UpdateActionAvailability();
    }

    private async void OnConnectionsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source)
            return;

        var item = source as ListBoxItem ?? source.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        if (item?.DataContext is not ConnectionListItem row)
            return;

        e.Handled = true;
        if (row.IsConnected)
            await DisconnectProfileAsync(row.Profile, fromDoubleClick: true);
        else
            await ConnectProfileAsync(row.Profile, promptForPassword: _preferences.ShowConnectionDialogsOnDoubleClick);
    }

    private async void OnConnectionsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || SelectedConnection is not { } profile)
            return;

        e.Handled = true;
        await ConnectProfileAsync(profile);
    }

    private async void OnConnectionSessionClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedConnection is not { } profile)
            return;

        if (_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
            await DisconnectProfileAsync(profile);
        else
            await ConnectProfileAsync(profile);
    }

    private async Task ConnectProfileAsync(ConnectionProfile profile, bool promptForPassword = true)
    {
        if (_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
        {
            _statusText.Text = T("AlreadyConnected", profile.Name);
            return;
        }

        if (!_pendingConnectionChanges.Add(profile.Id))
            return;

        UpdateActionAvailability();
        try
        {
            await OpenConnectionAsync(profile, promptForPassword);
        }
        finally
        {
            _pendingConnectionChanges.Remove(profile.Id);
            UpdateConnectionState();
        }
    }

    private async Task OpenConnectionAsync(ConnectionProfile profile, bool promptForPassword)
    {
        string? savedPassword = null;
        string? credentialStoreNotice = null;
        try
        {
            savedPassword = await _credentialStore.GetPasswordAsync(profile.Id);
        }
        catch (Exception exception)
        {
            credentialStoreNotice = T("CredentialStoreUnavailable", exception.Message);
            ReportError(T("AccessingCredentialStore"), exception);
        }

        ConnectionPasswordWindow? passwordPrompt = null;
        var password = savedPassword;
        if (promptForPassword || string.IsNullOrEmpty(password))
        {
            passwordPrompt = new ConnectionPasswordWindow(profile.Name, savedPassword, credentialStoreNotice);
            await passwordPrompt.ShowDialog(this);
            password = passwordPrompt.Password;
        }

        if (password is null)
            return;

        _statusText.Text = T("ConnectingToProfile", profile.Name);
        try
        {
            var resolved = await ((App)Avalonia.Application.Current!).EmbeddedEngines.ResolveAsync(profile,
                new Progress<string>(version => _statusText.Text = T("DownloadingFirebirdEngine", version)));
            var result = await _sessionManager.ConnectAsync(resolved, password);
            if (result.Succeeded)
            {
                _statusText.Text = result.Message;
                AddMessage("Success", T("ConnectionToProfile", profile.Name), result.Message);
                ShowFooterNotification(T("ConnectionEstablished"), "success");
            }
            else
                ReportError(T("ConnectionToProfile", profile.Name), result.Diagnostics ?? result.Message);
            UpdateConnectionState();

            if (result.Succeeded)
            {
                if (result.Session is { } session && _connectionItems.FirstOrDefault(row => row.Profile.Id == profile.Id) is { } row)
                    await ObserveAvailabilityAsync(row, session);

                if (SelectedConnection?.Id == profile.Id)
                {
                    _statusText.Text = T("ConnectedLoadingObjects");
                    AddMessage("Information", T("DatabaseMetadata"), T("LoadingFirstMetadata"));
                    await RefreshMetadataAsync(profile);
                }

                if (passwordPrompt is null)
                    return;

                try
                {
                    if (passwordPrompt.RememberPassword && password.Length > 0)
                    {
                        await _credentialStore.SavePasswordAsync(profile.Id, password);
                        _statusText.Text = T("PasswordSaved");
                    }
                    else if (passwordPrompt.RememberPassword)
                    {
                        await _credentialStore.DeletePasswordAsync(profile.Id);
                        _statusText.Text = T("EmptyPasswordNotSaved");
                    }
                    else if (savedPassword is not null)
                    {
                        await _credentialStore.DeletePasswordAsync(profile.Id);
                        _statusText.Text = T("PasswordRemoved");
                    }
                }
                catch (Exception exception)
                {
                    ReportError(T("UpdatingCredential"), exception);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _statusText.Text = T("ConnectCancelled");
        }
        catch (Exception exception)
        {
            ReportError(T("ConnectionToProfile", profile.Name), exception, password);
        }
        finally
        {
            password = string.Empty;
            savedPassword = null;
            credentialStoreNotice = null;
            passwordPrompt?.ClearCapturedPassword();
        }
    }

    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedConnection is { } profile)
            await DisconnectProfileAsync(profile);
    }

    private async Task DisconnectProfileAsync(ConnectionProfile profile, bool fromDoubleClick = false)
    {
        var activeSession = _sessionManager.GetActiveSessions().FirstOrDefault(session => session.ProfileId == profile.Id);
        if (activeSession is null)
            return;
        using var admission = _sessionManager.TryTrackSessionWork(activeSession, DatabaseWorkKind.Attachment);
        if (admission is null)
        {
            ShowFooterNotification(T("AdministrativeDatabaseReserved"), "warning");
            return;
        }
        if (!_pendingConnectionChanges.Add(profile.Id))
            return;

        UpdateActionAvailability();
        try
        {
            if (fromDoubleClick)
            {
                if (_preferences.ShowConnectionDialogsOnDoubleClick &&
                    !await ConfirmConnectionActionAsync(T("Disconnect"), T("ConfirmDisconnectConnection", profile.Name), T("Disconnect")))
                    return;

                if (!await SaveSqlEditorRecoveryNowAsync(confirmation: null))
                    return;
            }

            if (SelectedConnection?.Id == profile.Id)
            {
                CancelMetadataLoading();
                _metadataSearchCancellation?.Cancel();
            }

            await Task.WhenAll(_sqlEditors.Where(editor => editor.Pages?.ProfileId == profile.Id)
                .Select(editor => CloseSqlResultPagesAsync(editor, keepHistory: true)));
            await _sessionManager.DisconnectAsync(profile.Id);
            foreach (var (tab, inspector) in _tableInspectors.Where(item => item.Value.Profile.Id == profile.Id).ToArray())
                CloseTableDetailsTab(tab, inspector);
            if (SelectedConnection?.Id == profile.Id)
            {
                CancelMetadataLoading();
                ResetMetadataSearch();
                _metadataObjects.Clear();
            }
            _statusText.Text = T("DisconnectedFromProfile", profile.Name);
            ReportInformation(T("DatabaseConnection"), _statusText.Text);
        }
        catch (Exception exception)
        {
            ReportError(T("DisconnectingFromProfile", profile.Name), exception);
        }
        finally
        {
            _pendingConnectionChanges.Remove(profile.Id);
            UpdateConnectionState();
        }
    }

    private async void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateMigrationWarning();
        CancelMetadataLoading();
        ResetMetadataSearch();
        _metadataObjects.Clear();
        _completionWindow?.Close();
        UpdateActionAvailability();

        if (_connectionsList.SelectedItem is ConnectionListItem { IsConnected: true } row)
            await RefreshMetadataAsync(row.Profile);
    }

    private bool IsMigrating(ConnectionProfile profile) =>
        _migrationTarget is { } target && MigrationTargetMatcher.Matches(target, profile);

    private void UpdateMigrationWarning()
    {
        var warning = this.FindControl<Border>("MigrationWarning")!;
        warning.IsVisible = SelectedConnection is { } profile && IsMigrating(profile);
        if (warning.IsVisible)
            this.FindControl<TextBlock>("MigrationWarningText")!.Text =
                T("SchemaMigrationWarning", SelectedConnection!.Name);
    }

    private void UpdateActionAvailability()
    {
        var selected = SelectedConnection;
        var sessions = _sessionManager.GetActiveSessions();
        var selectedSession = sessions.FirstOrDefault(session => session.ProfileId == selected?.Id);
        var isConnected = selectedSession is not null;
        var canChange = selected is not null && !_pendingConnectionChanges.Contains(selected.Id);

        _editButton.IsEnabled = canChange;
        _removeButton.IsEnabled = canChange && !isConnected;
        _connectButton.IsEnabled = canChange && !isConnected;
        _disconnectButton.IsEnabled = canChange && isConnected;
        this.FindControl<MenuItem>("CreateDatabaseMenuItem")!.IsEnabled =
            EmbeddedFirebirdInstaller.IsSupported || (canChange && isConnected);
        _connectionContextEditItem.IsEnabled = _editButton.IsEnabled;
        _connectionContextDeleteItem.IsEnabled = _removeButton.IsEnabled;
        _connectionContextConnectItem.IsEnabled = _connectButton.IsEnabled;
        _connectionContextDisconnectItem.IsEnabled = _disconnectButton.IsEnabled;
        _editSelectedConnectionButton.IsEnabled = _editButton.IsEnabled;
        _connectionSessionButton.IsEnabled = canChange;
        _connectionSessionButton.Content = isConnected ? T("Disconnect") : T("Connect");
        ToolTip.SetTip(_connectionSessionButton,
            isConnected ? T("DisconnectSelected") : T("ConnectSelected"));

        _refreshMetadataButton.IsEnabled = isConnected && !_isMetadataRefreshRunning;
        _refreshMetadataMenuItem.IsEnabled = _refreshMetadataButton.IsEnabled;
        _metadataSearchBox.IsEnabled = isConnected;
        _metadataSearchKindFilter.IsEnabled = isConnected;
        _clearMetadataSearchButton.IsEnabled = isConnected && !string.IsNullOrEmpty(_metadataSearchBox.Text);
        _metadataConnectionText.Text = isConnected ? selected?.Name : null;
        if (!isConnected)
            _metadataEmptyText.Text = T("ConnectToBrowse");
        _executeButton.IsEnabled = isConnected && canChange && !_sqlQueueClosed && !_displayedSqlEditor.IsClosing &&
            !_displayedSqlEditor.FinishingTransaction;
        _sqlAutocompleteMenuItem.IsEnabled = isConnected;
        UpdateSqlQueue();
        UpdateTransactionActions();
        UpdateMetadataReorderAvailability();

        _connectionStateText.Text = (selected, selectedSession) switch
        {
            ({ } profile, { } session) => T("ConnectedToServer", profile.Name, session.ServerVersion),
            ({ } profile, null) => T("NotConnectedToProfile", profile.Name),
            _ when sessions.Count > 0 => T("ActiveSessions", sessions.Count),
            _ => T("NotConnected")
        };
        var hasActiveSession = isConnected || selected is null && sessions.Count > 0;
        _connectionStateText.Classes.Set("error", !hasActiveSession);
        _connectionStateText.Classes.Set("success", hasActiveSession);
        UpdateDatabaseAvailabilityStatus();
    }

    private async void OnRefreshMetadataClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedConnection is not { } profile)
            return;

        var searchTerm = _metadataSearchBox.Text?.Trim() ?? string.Empty;
        if (searchTerm.Length >= 2)
            await SearchMetadataAsync(profile, searchTerm, debounce: false);
        else
            await RefreshMetadataAsync(profile);
    }

    private async Task RefreshMetadataAsync(ConnectionProfile profile)
    {
        if (SelectedConnection?.Id != profile.Id)
            return;

        using var measurement = PerformanceMeasurement.Start();
        CancelMetadataLoading();
        var metadataCancellation = new CancellationTokenSource();
        _metadataLoadingCancellation = metadataCancellation;
        var loadGeneration = _metadataLoadGeneration;
        _isMetadataRefreshRunning = true;
        UpdateActionAvailability();
        _metadataEmptyText.Text = T("LoadingObjects");
        _statusText.Text = T("PreparingCategories", profile.Name);
        try
        {
            // Keep provider work off the UI thread as some provider operations may perform
            // synchronous work before their asynchronous I/O completes.
            measurement?.StartDataRead();
            var categories = await Task.Run(
                () => _sessionManager.GetMetadataAsync(profile.Id, metadataCancellation.Token),
                metadataCancellation.Token);
            measurement?.FinishDataRead();
            var countElapsed = measurement?.DataElapsed;
            if (metadataCancellation.IsCancellationRequested || loadGeneration != _metadataLoadGeneration ||
                SelectedConnection is not { } currentProfile || currentProfile.Id != profile.Id)
                return;

            _metadataObjects.Clear();
            _loadedMetadataCategories.Clear();
            _loadingMetadataCategories.Clear();
            var orderedCategories = categories.OrderBy(item => GetCategoryOrderIndex(item.Name))
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var category in orderedCategories)
            {
                // Keep category nodes stable while their complete child collections are loaded.
                _metadataObjects.Add(category with
                {
                    Children = new BatchObservableCollection<DatabaseMetadataObject>()
                });
            }

            _completionMetadataCache.Remove(profile.Id);
            _completionDomainCache.Remove(profile.Id);
            UpdateMetadataReorderAvailability();

            var failedCategories = new List<string>();
            for (var index = 0; index < orderedCategories.Length; index++)
            {
                if (SelectedConnection is not { } selectedProfile || selectedProfile.Id != profile.Id)
                    return;
                var categoryName = orderedCategories[index].Name;
                _statusText.Text = T("LoadingCategoryInBackground", MetadataCategoryName(categoryName), index + 1, orderedCategories.Length);
                await LoadMetadataCategoryAsync(categoryName, updateStatus: false,
                    cancellationToken: metadataCancellation.Token, loadGeneration: loadGeneration,
                    initialMeasurement: measurement);
                if (loadGeneration != _metadataLoadGeneration)
                    return;
                if (!_loadedMetadataCategories.Contains(categoryName))
                    failedCategories.Add(MetadataCategoryName(categoryName));
            }

            _statusText.Text = failedCategories.Count == 0
                ? T("MetadataObjectsLoaded", profile.Name)
                : T("MetadataLoadPartial", string.Join(", ", failedCategories));
            _metadataEmptyText.Text = T("NoObjects");
            AddMessage(failedCategories.Count == 0 ? "Success" : "Warning", T("DatabaseMetadata"),
                failedCategories.Count == 0
                    ? T("MetadataCategoriesLoaded", orderedCategories.Length)
                    : T("InitialMetadataFailed", string.Join(", ", failedCategories)));
            if (measurement is not null && countElapsed is { } countTime && failedCategories.Count == 0)
                await ReportPerformanceAsync(measurement,
                    T("PerformanceInitialMetadata", orderedCategories.Length, countTime.TotalMilliseconds));
        }
        catch (OperationCanceledException) when (
            metadataCancellation.IsCancellationRequested || loadGeneration != _metadataLoadGeneration)
        {
            // A connection change or a newer metadata refresh superseded this metadata load.
        }
        catch (Exception exception)
        {
            if (loadGeneration == _metadataLoadGeneration)
            {
                _metadataEmptyText.Text = T("ObjectsLoadFailed");
                ReportError(T("PreparingMetadata", profile.Name), exception);
            }
        }
        finally
        {
            if (ReferenceEquals(_metadataLoadingCancellation, metadataCancellation))
                _metadataLoadingCancellation = null;
            metadataCancellation.Dispose();
            if (loadGeneration == _metadataLoadGeneration)
            {
                _isMetadataRefreshRunning = false;
                UpdateActionAvailability();
            }
        }
    }

    private void CancelMetadataLoading()
    {
        _metadataLoadGeneration++;
        var cancellation = _metadataLoadingCancellation;
        _metadataLoadingCancellation = null;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }

        foreach (var categoryCancellation in _metadataCategoryCancellations.Values)
        {
            categoryCancellation.Cancel();
            categoryCancellation.Dispose();
        }
        _metadataCategoryCancellations.Clear();

        _loadingMetadataCategories.Clear();
        _loadedMetadataCategories.Clear();
        _isMetadataRefreshRunning = false;
    }

    private async void OnMetadataSearchChanged(object? sender, EventArgs e)
    {
        _clearMetadataSearchButton.IsEnabled = _metadataSearchBox.IsEnabled && !string.IsNullOrEmpty(_metadataSearchBox.Text);
        var searchTerm = _metadataSearchBox.Text?.Trim() ?? string.Empty;
        if (SelectedConnection is not { } profile ||
            !_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
            return;

        if (searchTerm.Length >= 2)
        {
            await SearchMetadataAsync(profile, searchTerm, debounce: true);
            return;
        }

        _metadataSearchCancellation?.Cancel();
        if (_isMetadataSearchActive)
        {
            _isMetadataSearchActive = false;
            await RefreshMetadataAsync(profile);
        }
        if (searchTerm.Length == 1 && string.Equals(_metadataSearchBox.Text?.Trim(), searchTerm, StringComparison.Ordinal))
            _statusText.Text = T("ObjectSearchMinLength");
    }

    private async Task SearchMetadataAsync(ConnectionProfile profile, string searchTerm, bool debounce)
    {
        _metadataSearchCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _metadataSearchCancellation = cancellation;
        var kindFilter = GetSelectedMetadataKindFilter();
        try
        {
            if (debounce)
                await Task.Delay(300, cancellation.Token);
            using var measurement = PerformanceMeasurement.Start();
            _metadataEmptyText.Text = T("SearchingObjects");
            _statusText.Text = T("SearchingObjectsFor", searchTerm);
            measurement?.StartDataRead();
            var results = await Task.Run(
                () => _sessionManager.SearchMetadataAsync(profile.Id, searchTerm, cancellation.Token, kindFilter),
                cancellation.Token);
            measurement?.FinishDataRead();
            if (cancellation.IsCancellationRequested ||
                SelectedConnection is not { } currentProfile || currentProfile.Id != profile.Id ||
                !string.Equals(_metadataSearchBox.Text?.Trim(), searchTerm, StringComparison.Ordinal) ||
                !string.Equals(GetSelectedMetadataKindFilter(), kindFilter, StringComparison.Ordinal))
                return;

            CancelMetadataLoading();
            _isMetadataSearchActive = true;
            _metadataEmptyText.Text = T("NoMatchingObjects");
            _metadataObjects.Clear();
            UpdateActionAvailability();
            const int searchUiBatchSize = 50;
            for (var index = 0; index < results.Count; index += searchUiBatchSize)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (SelectedConnection is not { } activeProfile ||
                    activeProfile.Id != profile.Id)
                    return;

                _metadataObjects.AddRange(results.Skip(index).Take(searchUiBatchSize).ToArray());
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            cancellation.Token.ThrowIfCancellationRequested();

            var filterDescription = kindFilter is null
                ? T("ObjectsAndColumns")
                : MetadataCategoryName(kindFilter).ToLower(Culture);
            _statusText.Text = results.Count == 0
                ? T("NoObjectsMatchingTerm", filterDescription, searchTerm)
                : T("ObjectsMatchingTerm", results.Count, filterDescription, searchTerm);
            if (measurement is not null)
                await ReportPerformanceAsync(measurement,
                    T("PerformanceMetadataSearch", kindFilter is null ? T("AllObjectTypes") : MetadataCategoryName(kindFilter), results.Count));
        }
        catch (OperationCanceledException)
        {
            // A newer search term superseded this request.
        }
        catch (Exception exception)
        {
            if (!cancellation.IsCancellationRequested)
            {
                _metadataEmptyText.Text = T("ObjectsSearchFailed");
                ReportError(T("SearchingMetadata", searchTerm), exception);
            }
        }
        finally
        {
            if (ReferenceEquals(_metadataSearchCancellation, cancellation))
                _metadataSearchCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ResetMetadataSearch()
    {
        _metadataSearchCancellation?.Cancel();
        _isMetadataSearchActive = false;
        _metadataSearchBox.Clear();
    }

    private string? GetSelectedMetadataKindFilter() =>
        (_metadataSearchKindFilter.SelectedItem as ComboBoxItem)?.Tag as string;

    private async void OnMetadataSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateMetadataReorderAvailability();
        if (!_isMetadataRefreshRunning &&
            _metadataTree.SelectedItem is DatabaseMetadataObject { Kind: "Category" } category &&
            !_loadedMetadataCategories.Contains(category.Name) && !_loadingMetadataCategories.Contains(category.Name))
        {
            await LoadMetadataCategoryAsync(category.Name);
            return;
        }

        if (_metadataTree.SelectedItem is DatabaseMetadataObject { Kind: "Column", ParentName: not null } column)
        {
            var relationKind = column.ParentKind ?? GetOwningRelationKind(column.ParentName);
            await ShowTableDetailsAsync(new DatabaseMetadataObject(relationKind, column.ParentName, null,
                T("OpenedFromColumn", column.Name)));
            return;
        }

        if (_metadataTree.SelectedItem is DatabaseMetadataObject { Kind: "Tables" or DatabaseMetadataObject.SystemTablesKind or "Views" } table)
        {
            await ShowTableDetailsAsync(table);
            return;
        }

    }

    private async void OnConstraintDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: DatabaseMetadataObject constraint } &&
            !string.IsNullOrWhiteSpace(constraint.ParentName))
        {
            await ShowTableDetailsAsync(new DatabaseMetadataObject(
                "Tables", constraint.ParentName, null, T("OpenedFromConstraint", constraint.Name)),
                (sender as ListBox)?.Tag as ConnectionProfile);
        }
    }

    private async void OnMetadataDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source ||
            source.GetSelfAndVisualAncestors().OfType<TreeViewItem>().FirstOrDefault()?.DataContext is not DatabaseMetadataObject item)
            return;

        // The tree consumes a double-tap on headers with children to toggle expansion.
        if (e.Handled && item.Kind != "Generators")
            return;

        await OpenMetadataObjectAsync(item);
    }

    private string GetOwningRelationKind(string? relationName)
    {
        if (string.IsNullOrWhiteSpace(relationName))
            return "Tables";

        var views = _metadataObjects.FirstOrDefault(category =>
            category.Kind == "Category" && category.Name.Equals("Views", StringComparison.OrdinalIgnoreCase));
        return views?.Children?.Any(view => view.Name.Equals(relationName, StringComparison.OrdinalIgnoreCase)) == true
            ? "Views"
            : "Tables";
    }

    private async Task OpenMetadataObjectAsync(DatabaseMetadataObject item)
    {
        switch (item.Kind)
        {
            case "Tables":
            case DatabaseMetadataObject.SystemTablesKind:
            case "Views":
                await ShowTableDetailsAsync(item);
                return;
            case "Column" when item.ParentName is not null:
            case "Constraint" when item.ParentName is not null:
            case "Primary key" when item.ParentName is not null:
            case "Foreign key" when item.ParentName is not null:
            case "Constraint column" when item.ParentName is not null:
            case "Constraint group" when item.ParentName is not null:
            case "Check source" when item.ParentName is not null:
            case "View relation" when item.ParentName is not null:
            case "View source" when item.ParentName is not null:
                var relationKind = item.ParentKind ?? (item.Kind == "View source" ? "Views" : GetOwningRelationKind(item.ParentName));
                await ShowTableDetailsAsync(new DatabaseMetadataObject(
                    relationKind, item.ParentName, null, T("OpenedFromMetadata", item.Kind.ToLowerInvariant(), item.Name)));
                return;
            case "Index segment" when item.ParentName is not null:
            case "Index expression" when item.ParentName is not null:
                await ShowMetadataObjectDetailsAsync(new DatabaseMetadataObject(
                    "Indexes", item.ParentName, null, T("OpenedFromIndex", item.Name)));
                return;
            case "Procedure parameter":
            case "Procedure parameter group":
            case "Procedure source":
                if (item.ParentName is not null)
                    await ShowMetadataObjectDetailsAsync(new DatabaseMetadataObject(
                        "Procedures", item.ParentName, null, T("OpenedFromMetadata", item.Kind.ToLowerInvariant(), item.Name)));
                return;
            case "Trigger source":
            case "Trigger properties":
                if (item.ParentName is not null)
                    await ShowMetadataObjectDetailsAsync(new DatabaseMetadataObject(
                        "Triggers", item.ParentName, null, T("OpenedFromTrigger")));
                return;
            case "Domain properties":
            case "Domain default":
            case "Domain validation":
                if (item.ParentName is not null)
                    await ShowMetadataObjectDetailsAsync(new DatabaseMetadataObject(
                        "Domains", item.ParentName, null, T("OpenedFromMetadata", item.Kind.ToLowerInvariant(), item.Name)));
                return;
            case "Generator value" when item.ParentName is not null:
                await ShowMetadataObjectDetailsAsync(new DatabaseMetadataObject("Generators", item.ParentName, null, ""));
                return;
            case "Procedures":
            case "Triggers":
            case "Indexes":
            case "Domains":
            case "Generators":
            case "Functions":
            case "Udfs":
            case "NativeFunctions":
                await ShowMetadataObjectDetailsAsync(item);
                return;
        }
    }

    private async Task LoadMetadataObjectChildrenAsync(DatabaseMetadataObject item)
    {
        if (item.Children is not null || SelectedConnection is not { } profile)
            return;

        try
        {
            var details = await Task.Run(
                () => _sessionManager.GetMetadataObjectDetailsAsync(profile.Id, item.Kind, item.Name));
            if (SelectedConnection is not { } currentProfile || currentProfile.Id != profile.Id)
                return;
            var description = item.Details;
            if (item.Kind == "Procedures" && details.Count == 0)
                description += T("DuplicateProcedureDetails");
            else if (item.Kind == "Indexes")
                description += T("IndexSegments", details.Count);
            else if (item.Kind == "Procedures")
                description += T("DetailGroups", details.Count);
            else if (item.Kind == "Triggers")
                description += T("SourceLoaded");

            UpdateMetadataObjectNode(item, item with { Details = description, Children = details });
            _statusText.Text = T("MetadataDetailsLoaded", details.Count, item.Kind.ToLowerInvariant(), item.Name);
        }
        catch (Exception exception)
        {
            ReportError(T("LoadingMetadataDetails", item.Kind, item.Name), exception);
        }
    }

    private void UpdateMetadataObjectNode(DatabaseMetadataObject original, DatabaseMetadataObject updated)
    {
        var category = _metadataObjects.FirstOrDefault(item => item.Kind == "Category" &&
            string.Equals(item.Name, original.Kind, StringComparison.OrdinalIgnoreCase));
        if (category?.Children is not ObservableCollection<DatabaseMetadataObject> children)
            return;
        var index = children.IndexOf(original);
        if (index >= 0) children[index] = updated;
    }

    private async Task LoadMetadataCategoryAsync(
        string categoryName,
        bool updateStatus = true,
        CancellationToken cancellationToken = default,
        int? loadGeneration = null,
        PerformanceMeasurement? initialMeasurement = null)
    {
        if (!cancellationToken.CanBeCanceled && _metadataLoadingCancellation is not null)
            cancellationToken = _metadataLoadingCancellation.Token;
        var generation = loadGeneration ?? _metadataLoadGeneration;
        if (SelectedConnection is not { } profile ||
            string.IsNullOrWhiteSpace(categoryName) || !_loadingMetadataCategories.Add(categoryName))
            return;

        using var categoryCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _metadataCategoryCancellations[categoryName] = categoryCancellation;
        var categoryToken = categoryCancellation.Token;

        var categoryIndex = _metadataObjects.ToList().FindIndex(item =>
            item.Kind == "Category" && string.Equals(item.Name, categoryName, StringComparison.OrdinalIgnoreCase));
        if (categoryIndex < 0)
        {
            _loadingMetadataCategories.Remove(categoryName);
            _metadataCategoryCancellations.Remove(categoryName);
            return;
        }

        using var categoryMeasurement = updateStatus ? PerformanceMeasurement.Start() : null;
        var measurement = initialMeasurement ?? categoryMeasurement;
        if (updateStatus)
            _statusText.Text = T("LoadingCategory", MetadataCategoryName(categoryName));
        try
        {
            // Some Firebird provider operations can still perform synchronous work internally.
            // Read the complete category off the UI thread.
            measurement?.StartDataRead();
            var objects = await Task.Run(
                () => _sessionManager.GetMetadataCategoryAsync(profile.Id, categoryName, categoryToken),
                categoryToken);
            measurement?.FinishDataRead();
            categoryToken.ThrowIfCancellationRequested();
            if (generation != _metadataLoadGeneration ||
                SelectedConnection is not { } currentProfile || currentProfile.Id != profile.Id)
                return;
            categoryIndex = _metadataObjects.ToList().FindIndex(item =>
                item.Kind == "Category" && string.Equals(item.Name, categoryName, StringComparison.OrdinalIgnoreCase));
            if (categoryIndex < 0)
                return;

            var category = _metadataObjects[categoryIndex];
            if (category.Children is not BatchObservableCollection<DatabaseMetadataObject> children)
            {
                // Categories are initialized with observable children before loading begins.
                // Keep a defensive fallback for metadata providers that omit child collections.
                children = new BatchObservableCollection<DatabaseMetadataObject>();
                category = category with { Children = children };
                _metadataObjects[categoryIndex] = category;
            }
            else
            {
                children.Clear();
            }

            children.AddRange(objects);
            _loadedMetadataCategories.Add(categoryName);

            if (updateStatus)
                _statusText.Text = T("AllObjectsLoaded", objects.Count, MetadataCategoryName(categoryName));
            if (categoryMeasurement is not null)
                await ReportPerformanceAsync(categoryMeasurement,
                    T("PerformanceMetadataCategory", MetadataCategoryName(categoryName), objects.Count));
        }
        catch (OperationCanceledException) when (
            categoryToken.IsCancellationRequested || generation != _metadataLoadGeneration)
        {
            // The connection changed or a newer metadata refresh superseded this category load.
        }
        catch (Exception exception)
        {
            if (generation == _metadataLoadGeneration)
                ReportError(T("LoadingCategoryContext", categoryName), exception);
        }
        finally
        {
            if (ReferenceEquals(_metadataCategoryCancellations.GetValueOrDefault(categoryName), categoryCancellation))
                _metadataCategoryCancellations.Remove(categoryName);
            if (generation == _metadataLoadGeneration)
            {
                _loadingMetadataCategories.Remove(categoryName);
                UpdateMetadataReorderAvailability();
            }
        }
    }

    private void UpdateMetadataReorderAvailability()
    {
        if (_metadataTree.SelectedItem is not DatabaseMetadataObject { Kind: "Category" } selected)
        {
            _organizeMetadataMenuItem.IsEnabled = false;
            _moveCategoryUpMenuItem.IsEnabled = false;
            _moveCategoryDownMenuItem.IsEnabled = false;
            return;
        }

        var index = _metadataObjects.IndexOf(selected);
        _moveCategoryUpMenuItem.IsEnabled = index > 0;
        _moveCategoryDownMenuItem.IsEnabled = index >= 0 && index < _metadataObjects.Count - 1;
        _organizeMetadataMenuItem.IsEnabled = _moveCategoryUpMenuItem.IsEnabled || _moveCategoryDownMenuItem.IsEnabled;
    }

    private async void OnMoveCategoryUpClick(object? sender, RoutedEventArgs e) =>
        await MoveSelectedCategoryAsync(-1);

    private async void OnMoveCategoryDownClick(object? sender, RoutedEventArgs e) =>
        await MoveSelectedCategoryAsync(1);

    private async Task MoveSelectedCategoryAsync(int offset)
    {
        if (_metadataTree.SelectedItem is not DatabaseMetadataObject { Kind: "Category" } selected)
            return;

        var currentIndex = _metadataObjects.IndexOf(selected);
        var targetIndex = currentIndex + offset;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= _metadataObjects.Count)
            return;

        _metadataObjects.Move(currentIndex, targetIndex);
        UpdateMetadataReorderAvailability();
        _preferences = _preferences with
        {
            MetadataCategoryOrder = _metadataObjects.Select(item => item.Name).ToArray()
        };
        await SavePreferencesAsync(T("CategoryOrderSaved"));
    }

    private void ClearMessages()
    {
        GetSqlOutput(_displayedSqlEditor).Entries.Clear();
        _statusText.Text = T("MessagesCleared");
        _messagesView.ShowLatest();
    }

    private async Task ClearQueryHistoryAsync()
    {
        if (HasSqlWork)
        {
            ShowFooterNotification(T("WaitToClearHistory"), "information");
            return;
        }

        var editorId = _showAllQueryHistory ? (Guid?)null : GetHistoryEditorTab().HistoryId;
        await _historyChanges.WaitAsync();
        try
        {
            var retained = editorId is { } id
                ? _queryHistory.Where(entry => entry.EditorId != id).ToArray()
                : [];
            await _queryHistoryStore.SaveAsync(retained);
            _queryHistory.Clear();
            foreach (var entry in retained)
                _queryHistory.Add(entry);
            RefreshQueryHistory();
            _statusText.Text = T("HistoryClearedStatus");
            ShowFooterNotification(T("HistoryCleared"), "success");
        }
        catch (Exception exception)
        {
            ReportError(T("ClearingHistory"), exception);
        }
        finally { _historyChanges.Release(); }
    }

    private async Task ClearResultsAsync(SqlEditorState editor)
    {
        if (editor.Running is not null)
        {
            ShowFooterNotification(T("WaitToClearResults"), "information");
            return;
        }

        GetSqlOutput(editor).Results.Reset();
        _statusText.Text = T("ResultsClearedStatus");
        ShowFooterNotification(T("ResultsCleared"), "success");
        await CloseSqlResultPagesAsync(editor);
    }

    private async Task CopyToClipboardAsync(string text, string errorContext, string successMessage)
    {
        if (Clipboard is not { } clipboard)
        {
            ReportError(errorContext, T("ClipboardUnavailable"));
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            ShowFooterNotification(successMessage, "success");
        }
        catch (Exception exception)
        {
            ReportError(errorContext, exception);
        }
    }

    private void FormatActiveSql()
    {
        var editor = GetActiveSqlEditorTab().Editor;
        var selectionStart = editor.SelectionStart;
        var selectionLength = editor.SelectionLength;
        var hasSelection = selectionLength > 0;
        var source = hasSelection ? editor.SelectedText : editor.Document.Text;

        if (string.IsNullOrWhiteSpace(source))
        {
            ReportInformation(T("SqlFormatting"), T("NoSqlToFormat"));
            return;
        }

        var formatted = FirebirdSqlFormatter.Format(source, _preferences.SqlFormatter);
        if (string.Equals(source, formatted, StringComparison.Ordinal))
        {
            _statusText.Text = T("SqlAlreadyFormatted");
            return;
        }

        if (hasSelection)
        {
            editor.Document.Replace(selectionStart, selectionLength, formatted);
            editor.CaretOffset = Math.Min(selectionStart + formatted.Length, editor.Document.TextLength);
        }
        else
        {
            var previousCaretOffset = editor.CaretOffset;
            editor.Document.Replace(0, editor.Document.TextLength, formatted);
            editor.CaretOffset = Math.Min(previousCaretOffset, editor.Document.TextLength);
        }

        _editorTabs.SelectedItem = GetActiveSqlEditorTab().Tab;
        _statusText.Text = hasSelection
            ? T("SelectedSqlFormatted")
            : T("EditorSqlFormatted");
        ShowFooterNotification(T("SqlFormatted"), "success");
    }

    private async void OnExecuteClick(object? sender, RoutedEventArgs e) => await ExecuteSelectedSqlAsync();

    private async Task ExecuteSelectedSqlAsync(bool asScript = false)
    {
        var editor = GetActiveSqlEditorTab();
        if (_sqlQueueClosed || editor.IsClosing || editor.FinishingTransaction)
            return;
        asScript |= editor.IsScript;

        if (SelectedConnection is not { } profile ||
            _pendingConnectionChanges.Contains(profile.Id) ||
            _sessionManager.GetActiveSessions().FirstOrDefault(item => item.ProfileId == profile.Id) is not { } session)
        {
            ReportError(T("SqlExecution"), T("NoConnectionForSql"));
            return;
        }

        string sql;
        IReadOnlyList<FirebirdSqlScriptStatement>? script = null;
        try
        {
            if (asScript)
            {
                var textEditor = editor.Editor;
                var hasSelection = !string.IsNullOrWhiteSpace(textEditor.SelectedText);
                sql = hasSelection ? textEditor.SelectedText : textEditor.Document.Text;
                var firstLine = hasSelection ? textEditor.Document.GetLineByOffset(textEditor.SelectionStart).LineNumber : 1;
                script = FirebirdSqlScriptParser.Parse(sql, firstLine);
                if (editor.ManualTransactions &&
                    script.FirstOrDefault(statement => statement.Control != SqlScriptTransactionControl.None) is { } boundary)
                    throw new FirebirdSqlScriptParseException(boundary.Line, T("UseEditorTransactionButtons"));
            }
            else
                sql = GetSqlToExecute();
        }
        catch (FirebirdSqlScriptParseException exception)
        {
            ReportError(T("ExecuteSqlScript"), T("SqlScriptParseError", exception.Line, exception.Message), editor);
            return;
        }
        catch (InvalidOperationException exception)
        {
            ReportError(T("QueryCouldNotStart"), exception.Message);
            return;
        }

        if (string.IsNullOrWhiteSpace(sql) || script is { Count: 0 })
        {
            ReportInformation(T("SqlExecution"), T("NoSqlToExecute"));
            return;
        }

        var parameterNames = script is null
            ? FirebirdSqlParameterParser.FindNames(sql)
            : script.SelectMany(FindScriptParameterNames).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        IReadOnlyDictionary<string, object?>? parameterValues = null;
        if (parameterNames.Count > 0)
        {
            parameterValues = await ShowSqlParametersDialogAsync(parameterNames);
            if (parameterValues is null)
            {
                _statusText.Text = T("ParametersCancelled");
                return;
            }
        }

        if (_sqlQueueClosed || editor.IsClosing || editor.FinishingTransaction || !_sqlEditors.Contains(editor))
            return;

        if (!TryQueueSql(editor, [new QueuedSqlExecution(session, sql, parameterValues)
        {
            Script = script is null ? null : BindScriptCommands(script, parameterValues)
        }]))
            return;
        await StartSqlQueueAsync(editor);
    }

    private async Task StartSqlQueueAsync(SqlEditorState editor)
    {
        if (editor.QueueTask is { IsCompleted: false })
        {
            UpdateSqlQueue();
            return;
        }

        var runner = RunSqlQueueAsync(editor);
        editor.QueueTask = runner;
        try { await runner; }
        finally
        {
            if (ReferenceEquals(editor.QueueTask, runner))
                editor.QueueTask = null;
            UpdateActionAvailability();
        }
    }

    private static IReadOnlyList<string> FindScriptParameterNames(FirebirdSqlScriptStatement statement) =>
        FirebirdSqlScriptParser.HasPsqlVariables(statement.Sql) ? [] : FirebirdSqlParameterParser.FindNames(statement.Sql);

    private async Task ExecuteQueuedSqlAsync(SqlEditorState editor, QueuedSqlExecution request)
    {
        var output = GetSqlOutput(editor);
        var context = request.BatchFileName ?? T("SqlExecution");
        var profileId = request.Session.ProfileId;
        var requestProfile = _connectionItems.FirstOrDefault(item => item.Profile.Id == profileId)?.Profile;
        if (requestProfile is not null && IsMigrating(requestProfile))
        {
            var warning = T("SchemaMigrationWarning", request.Session.ProfileName);
            AddMessage("Warning", T("SqlExecution"), warning, editor);
            ShowFooterNotification(warning, "warning");
        }
        var sql = request.Sql;
        var script = request.Script;
        var manual = editor.ManualTransactions;
        var hasBoundaries = script?.Any(command => command.Control != SqlScriptTransactionControl.None) == true;
        var scriptCompleted = 0;
        using var measurement = PerformanceMeasurement.Start();
        var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        request.StartedAt = DateTimeOffset.Now;
        request.StartTimestamp = Stopwatch.GetTimestamp();
        request.Cancellation = cancellation;
        editor.Running = request;
        var succeeded = false;
        var cancelled = false;
        var outcome = string.Empty;
        try
        {
            await CloseSqlResultPagesAsync(editor);
            cancellationToken.ThrowIfCancellationRequested();
            if (_pendingConnectionChanges.Contains(profileId))
                throw new OperationCanceledException();
            if (manual && script is null && FirebirdSqlScriptParser.IsTransactionCommand(sql))
                throw new InvalidOperationException(T("UseEditorTransactionButtons"));

            output.ResultSession = request.Session;
            output.Results.ShowRunning();
            output.Messages.CurrentStatus.Text = T("ExecutingOnProfile", request.Session.ProfileName);
            UpdateActionAvailability();
            measurement?.StartDataRead();
            var transaction = await GetEditorTransactionAsync(editor, request.Session, cancellationToken);
            output.Results.SetRecordTransactionOpen(transaction?.IsOpen == true);
            if (transaction is not null)
            {
                editor.TransactionMayHaveWrites |= script is null
                    ? !SqlCompletionCatalog.IsSelect(sql)
                    : script.Any(command => !SqlCompletionCatalog.IsSelect(command.Sql));
            }
            // A provider may block before returning an incomplete task, including
            // while starting a transaction or waiting for the statement result.
            SqlExecutionResult result;
            var scriptResults = script is null ? null : new List<ScriptQueryResult>();
            if (script is not null)
            {
                result = await Task.Run(() => _sessionManager.ExecuteScriptAsync(request.Session, script,
                    async (index, commandResult) =>
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            var command = script[index];
                            var commandContext = T("SqlScriptCommandProgress", index + 1, script.Count, command.Line);
                            if (request.BatchFileName is { } fileName)
                                commandContext = $"{fileName} · {commandContext}";
                            if (commandResult is null)
                            {
                                output.Messages.CurrentStatus.Text = commandContext;
                                return;
                            }

                            scriptCompleted = index + 1;
                            if (commandResult.Columns.Count > 0)
                                scriptResults!.Add(new ScriptQueryResult(index + 1, command.Line, commandResult));
                            if (SqlCompletionCatalog.MayChangeSchema(command.Sql))
                            {
                                _completionMetadataCache.Remove(profileId);
                                _completionDomainCache.Remove(profileId);
                            }
                            var details = command.Control switch
                            {
                                SqlScriptTransactionControl.Commit => T("SqlTransactionCommitted"),
                                SqlScriptTransactionControl.Rollback => T("SqlTransactionRolledBack"),
                                _ => DescribeSqlResult(commandResult)
                            };
                            AddMessage("Success", commandContext, details, editor);
                        });
                    }, cancellationToken, transaction), cancellationToken);
            }
            else if (SqlCompletionCatalog.IsSelect(sql))
            {
                var executionSql = FirebirdSqlParameterParser.NormalizePlaceholders(sql);
                var pages = new SqlResultPages(_sessionManager, request, executionSql, _preferences.SqlResultPageSize, transaction);
                editor.Pages = pages;
                editor.PageHistory = new SqlResultPageHistory();
                result = await pages.ReadAsync(cancellationToken);
                if (!ReferenceEquals(editor.Pages, pages))
                    throw new OperationCanceledException();
            }
            else
            {
                var executionSql = FirebirdSqlParameterParser.NormalizePlaceholders(sql);
                result = await Task.Run(() => transaction is not null
                    ? transaction.ExecuteAsync(executionSql, request.Parameters, cancellationToken)
                    : _sessionManager.ExecuteSqlAsync(profileId, executionSql, cancellationToken, request.Parameters,
                        request.Session, allowParallel: true), cancellationToken);
            }
            measurement?.FinishDataRead();
            succeeded = true;
            if (script is null && SqlCompletionCatalog.MayChangeSchema(sql))
            {
                _completionMetadataCache.Remove(profileId);
                _completionDomainCache.Remove(profileId);
            }
            outcome = script is null ? DescribeSqlResult(result) :
                T(manual ? "SqlScriptCompletedManual" : hasBoundaries ? "SqlScriptCompletedExplicit" : "SqlScriptCompleted",
                    scriptCompleted);
            if (script is null && manual)
                outcome += $" · {T("SqlTransactionPending")}";
            if (editor.Pages is { } resultPages)
                await ShowSqlResultPageAsync(editor, resultPages, result);
            else if (scriptResults is { Count: > 0 })
                output.Results.ShowScriptResults(scriptResults);
            else
                output.Results.ShowResult(result);
            output.Messages.CurrentStatus.Text = outcome;
            AddMessage("Success", context, outcome, editor);
            SelectSqlOutputTab(editor, showMessages: request.BatchFileName is not null);
            if (ReferenceEquals(_displayedSqlEditor, editor))
                ShowFooterNotification(T("QuerySucceeded"), "success");
            if (measurement is not null && result.Columns.Count > 0)
            {
                var workload = T("PerformanceSqlResults", result.Rows.Count, result.Columns.Count);
                if (result.HasMoreRows)
                    workload += $" · {T("PartialPreview")}";
                await ReportPerformanceAsync(measurement, workload, editor);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException ||
            (script is not null && cancellationToken.IsCancellationRequested && exception is not AggregateException))
        {
            await CloseSqlResultPagesAsync(editor);
            succeeded = false;
            cancelled = true;
            outcome = script is null ? T("QueryCancelledStatus") :
                T(manual ? "SqlScriptCancelledManual" : hasBoundaries ? "SqlScriptCancelledExplicit" : "SqlScriptCancelled",
                    scriptCompleted, script.Count);
            output.Results.ShowCancelled();
            ReportInformation(context, outcome, editor);
        }
        catch (Exception exception)
        {
            await CloseSqlResultPagesAsync(editor);
            succeeded = false;
            outcome = script is null ? exception.Message :
                T(manual ? "SqlScriptFailedManual" : hasBoundaries ? "SqlScriptFailedExplicit" : "SqlScriptFailed",
                    Math.Min(scriptCompleted + 1, script.Count), script.Count,
                    script[Math.Min(scriptCompleted, script.Count - 1)].Line, scriptCompleted);
            output.Results.ShowFailed();
            ReportError(request.BatchFileName is not null ? $"{context} · {outcome}" :
                script is null ? T(manual ? "SqlExecution" : "SqlExecutionRollback") : outcome, exception, editor: editor);
        }
        finally
        {
            request.Succeeded = succeeded;
            await request.CancellationRequest;
            editor.Running = null;
            request.Cancellation = null;
            UpdateSqlQueue();
            cancellation.Dispose();
            var entry = new QueryHistoryEntry(
                DateTimeOffset.UtcNow, profileId, request.Session.ProfileName, sql, succeeded, outcome)
            {
                Cancelled = cancelled,
                EditorId = editor.HistoryId
            };
            await AppendQueryHistoryAsync(editor, entry);

            UpdateActionAvailability();
        }
    }

    private static string DescribeSqlResult(SqlExecutionResult result) => result.Columns.Count > 0
        ? T("RowsReturnedInTime", result.Rows.Count, result.Elapsed.TotalMilliseconds)
        : result.RowsAffected >= 0
            ? T("RowsAffectedInTime", result.RowsAffected, result.Elapsed.TotalMilliseconds)
            : T("StatementTime", result.Elapsed.TotalMilliseconds);

    private async Task<IReadOnlyDictionary<string, object?>?> ShowSqlParametersDialogAsync(IReadOnlyList<string> names, string? fileName = null)
    {
        (string Id, string Label)[] parameterTypes =
        [
            ("Text", T("ParameterText")), ("Integer", T("ParameterInteger")),
            ("Decimal", T("ParameterDecimal")), ("Date", T("ParameterDate")),
            ("Time", T("ParameterTime")), ("Timestamp", T("ParameterTimestamp")),
            ("Boolean", T("ParameterBoolean")), ("NULL", T("ParameterNULL"))
        ];
        var entries = new List<(string Name, TextBox Value, ComboBox Type)>();
        var fields = new StackPanel { Spacing = 8 };
        foreach (var name in names)
        {
            var value = new TextBox { PlaceholderText = T("ParameterPlaceholder", name), MinWidth = 210 };
            var type = new ComboBox
            {
                ItemsSource = parameterTypes.Select(option => new ComboBoxItem { Content = option.Label, Tag = option.Id }).ToArray(),
                SelectedIndex = 0,
                MinWidth = 115
            };
            var row = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = $":{name}", Width = 130, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
                    value,
                    type
                }
            };
            fields.Children.Add(row);
            entries.Add((name, value, type));
        }

        var error = new TextBlock { Foreground = Avalonia.Media.Brushes.IndianRed, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var cancel = new Button { Content = T("Cancel"), MinWidth = 90 };
        var execute = new Button { Content = T("Execute"), MinWidth = 90 };
        var dialog = new Window
        {
            Title = fileName is null ? T("SqlParameters") : $"{T("SqlParameters")} · {fileName}",
            Width = 560,
            Height = Math.Min(620, 170 + names.Count * 48),
            MinHeight = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true,
            Content = new DockPanel
            {
                Margin = new Avalonia.Thickness(14),
                LastChildFill = true,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, execute }
                    },
                    new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock { Text = T("SqlParametersHelp"), TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                            new ScrollViewer { Content = fields, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
                            error
                        }
                    }
                }
            }
        };
        DockPanel.SetDock((StackPanel)((DockPanel)dialog.Content).Children[0], Dock.Bottom);
        cancel.Click += (_, _) => dialog.Close(null);
        execute.Click += (_, _) =>
        {
            try
            {
                var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in entries)
                {
                    var type = (entry.Type.SelectedItem as ComboBoxItem)?.Tag as string ?? "Text";
                    values[entry.Name] = ParseSqlParameterValue(entry.Value.Text ?? string.Empty, type);
                }
                dialog.Close(values);
            }
            catch (Exception exception) when (exception is FormatException or OverflowException)
            {
                error.Text = T("InvalidParameter", exception.Message);
            }
        };
        return await dialog.ShowDialog<Dictionary<string, object?>>(this);
    }

    private static object ParseSqlParameterValue(string value, string type) => type switch
    {
        "Integer" => long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
        "Decimal" => decimal.Parse(value, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture),
        "Date" => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces).Date,
        "Time" => TimeSpan.Parse(value, CultureInfo.InvariantCulture),
        "Timestamp" => DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces),
        "Boolean" => bool.Parse(value),
        "NULL" => DBNull.Value,
        _ => value
    };

    private void OnCancelQueryClick(object? sender, RoutedEventArgs e)
    {
        RequestQueryCancellation(_displayedSqlEditor);
        UpdateSqlQueue();
    }

    private void RequestQueryCancellation(SqlEditorState editor)
    {
        if (editor.Running is not { Cancellation: { IsCancellationRequested: false } cancellation } request)
            return;

        var output = GetSqlOutput(editor);
        output.Messages.CurrentStatus.Text = T("CancellationRequested");
        output.Results.ShowCancelling();
        request.CancellationRequest = CancelQueryAsync(editor, cancellation);
    }

    private async Task CancelQueryAsync(SqlEditorState editor, CancellationTokenSource cancellation)
    {
        try { await cancellation.CancelAsync(); }
        catch (AggregateException exception)
        {
            AddMessage("Warning", T("CancellingQuery"), exception.Message, editor);
        }
    }

    private void RestoreQueryFromHistory(QueryHistoryEntry entry)
    {
        var editorTab = GetHistoryEditorTab();
        editorTab.Editor.Document.Replace(0, editorTab.Editor.Document.TextLength, entry.Sql);
        _editorTabs.SelectedItem = editorTab.Tab;
        editorTab.Editor.CaretOffset = 0;
        Dispatcher.UIThread.Post(() => editorTab.Editor.TextArea.Focus(), DispatcherPriority.Input);
        _statusText.Text = T("RestoredQuery", entry.ExecutedAt.ToLocalTime(), entry.ProfileName);
    }

    private SqlEditorState GetHistoryEditorTab() =>
        _sqlEditors.FirstOrDefault(item => ReferenceEquals(item.Tab, _lastActiveSqlTab)) ?? GetActiveSqlEditorTab();

    private async void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_preferences, ((App)Avalonia.Application.Current!).Appearance);
        var changes = await dialog.ShowDialog<SettingsChanges?>(this);
        if (changes is null)
            return;

        var updatedPreferences = _preferences with
        {
            ExecuteSqlShortcut = changes.ExecuteShortcut.ToString(),
            InterfaceLanguage = changes.InterfaceLanguage,
            DownloadAllEmbeddedEngines = changes.DownloadAllEmbeddedEngines,
            ShowConnectionDialogsOnDoubleClick = changes.ShowConnectionDialogsOnDoubleClick,
            SqlResultPageSize = changes.SqlResultPageSize,
            SqlFormatter = changes.SqlFormatter,
            EnableExperimentalFeatures = changes.EnableExperimentalFeatures,
            LightThemeColors = changes.Light,
            DarkThemeColors = changes.Dark
        };
        if (updatedPreferences == _preferences)
            return;

        var experimentalFeaturesChanged =
            _preferences.EnableExperimentalFeatures != updatedPreferences.EnableExperimentalFeatures;
        _preferences = updatedPreferences;
        if (experimentalFeaturesChanged)
            ApplyExperimentalGridPreference();
        ApplyTheme();
        ApplyExecuteSqlShortcut();
        await SavePreferencesAsync(T(changes.InterfaceLanguage == Culture.Name ? "SettingsSaved" : "SettingsSavedRestart"));
    }

    private void ApplyExperimentalGridPreference()
    {
        foreach (var editor in _sqlEditors)
            editor.Output?.Results.SetExperimentalGridEnabled(_preferences.EnableExperimentalFeatures);
        UpdateTableDataGridMode();
    }

    private void ApplyExecuteSqlShortcut()
    {
        var shortcut = _preferences.ExecuteSqlKey;
        _executeButton.InputGesture = new KeyGesture(shortcut);
        this.FindControl<TextBlock>("ExecuteShortcutText")!.Text = shortcut.ToString();
        ToolTip.SetTip(_executeQueryAction, GetSqlExecutionHint(shortcut));
    }

    private static string GetSqlExecutionHint(Key shortcut) =>
        T("ExecuteSqlHint", shortcut);

    private async Task SetThemeAsync(string theme)
    {
        if (theme is not ("Light" or "Dark"))
            return;

        _preferences = _preferences with { Theme = theme };
        ApplyTheme();
        await SavePreferencesAsync(T("ThemeChanged", ThemeName(theme)));
    }

    private void ApplyTheme()
    {
        var app = (App)Avalonia.Application.Current!;
        var overrides = _preferences.Theme == "Dark" ? _preferences.DarkThemeColors : _preferences.LightThemeColors;
        app.Appearance.Apply(_preferences.Theme, overrides);
        app.RequestedThemeVariant = _preferences.Theme switch
        {
            "Light" => ThemeVariant.Light,
            _ => ThemeVariant.Dark
        };

        foreach (var editor in _sqlEditors)
            editor.Editor.TextArea.TextView.Redraw();
        foreach (var editor in _readOnlySqlEditors)
            editor.TextArea.TextView.Redraw();
    }

    private void ApplySqlSyntaxHighlighting(AvaloniaEdit.TextEditor editor)
    {
        // AvaloniaEdit applies the selection foreground after syntax colors.
        editor.TextArea.TextView.LineTransformers.Insert(
            0, new FirebirdSqlSyntaxColorizer(() => _preferences.Theme == "Dark"));
    }

    private void ApplyConnectionDisplayMode()
    {
        var showDetails = _preferences.ConnectionDisplayMode == "Detailed";
        _connectionsList.Classes.Set("detailed", showDetails);
        this.FindControl<MenuItem>("ConnectionDisplayDetailedMenuItem")!.IsChecked = showDetails;
        this.FindControl<MenuItem>("ConnectionDisplayMinimalMenuItem")!.IsChecked = !showDetails;
        var toggleButton = this.FindControl<Button>("ToggleConnectionDisplayButton")!;
        toggleButton.Content = T(showDetails ? "Minimal" : "Detailed");
        ToolTip.SetTip(toggleButton, showDetails
            ? T("SwitchToCompact")
            : T("SwitchToDetailed"));
    }

    private async Task SetConnectionDisplayModeAsync(string mode)
    {
        if (mode is not ("Detailed" or "Minimal") ||
            mode == _preferences.ConnectionDisplayMode)
            return;

        var previousPreferences = _preferences;
        _preferences = _preferences with { ConnectionDisplayMode = mode };
        try
        {
            await _preferencesStore.SaveAsync(_preferences);
            ApplyConnectionDisplayMode();
            _statusText.Text = mode == "Detailed"
                ? T("DetailedModeEnabled")
                : T("MinimalModeEnabled");
        }
        catch (Exception exception)
        {
            _preferences = previousPreferences;
            ApplyConnectionDisplayMode();
            ReportError(T("SavingConnectionMode"), exception);
        }
    }

    private void SetHistoryDockMode(bool dockRight)
    {
        _historyDockRightMenuItem.IsChecked = dockRight;
        _historyDockTabMenuItem.IsChecked = !dockRight;
        if (_queryHistoryPanel.IsVisible != dockRight)
        {
            if (dockRight)
            {
                _dockedQueryHistory.SelectedEntry = _tabbedQueryHistory.SelectedEntry;
                if (ReferenceEquals(_editorTabs.SelectedItem, _queryHistoryTab))
                    _editorTabs.SelectedItem = GetHistoryEditorTab().Tab;
            }
            else
            {
                _tabbedQueryHistory.SelectedEntry = _dockedQueryHistory.SelectedEntry;
                if (!_isHistoryDockCollapsed)
                    _expandedHistoryDockWidth = _workspaceGrid.ColumnDefinitions[2].Width;
            }
        }
        ApplyHistoryDockLayout(dockRight);
    }

    private void SetHistoryDockCollapsed(bool collapse)
    {
        if (collapse)
            _expandedHistoryDockWidth = _workspaceGrid.ColumnDefinitions[2].Width;
        _isHistoryDockCollapsed = collapse;
        ApplyHistoryDockLayout(true);
        if (collapse)
            _expandHistoryDockButton.Focus();
        else
            _dockedQueryHistory.FocusCollapseAction();
    }

    private void ApplyHistoryDockLayout(bool dockRight)
    {
        var dockExpanded = dockRight && !_isHistoryDockCollapsed;
        _queryHistoryPanel.IsVisible = dockRight;
        _dockedQueryHistory.IsVisible = dockExpanded;
        _expandHistoryDockButton.IsVisible = dockRight && _isHistoryDockCollapsed;
        _historySplitter.IsVisible = dockExpanded;
        _queryHistoryTab.IsVisible = !dockRight;
        _workspaceGrid.ColumnDefinitions[1].Width = new GridLength(dockExpanded ? 5 : 0);
        var historyColumn = _workspaceGrid.ColumnDefinitions[2];
        historyColumn.MinWidth = dockExpanded ? 220 : 0;
        historyColumn.Width = dockExpanded ? _expandedHistoryDockWidth : new GridLength(dockRight ? 36 : 0);
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            await OpenSqlScriptAsync();
            return;
        }

        if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            await SaveSqlEditorRecoveryNowAsync(T("EditorSaved"));
            return;
        }

        if (e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            await ShowSqlCompletionAsync();
            return;
        }

        if (e.Key == Key.F && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            FormatActiveSql();
            return;
        }

        if (e.Key != _executeButton.InputGesture?.Key || e.KeyModifiers != KeyModifiers.None)
            return;

        e.Handled = true;
        await ExecuteSelectedSqlAsync();
    }

    private async Task ShowSqlCompletionAsync()
    {
        if (await TryShowSlashCompletionAsync(GetActiveSqlEditorTab().Editor))
            return;

        if (SelectedConnection is not { } profile ||
            !_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
        {
            _statusText.Text = T("ConnectForCompletion");
            return;
        }

        try
        {
            var editor = GetActiveSqlEditorTab().Editor;
            var caretOffset = editor.CaretOffset;
            var documentText = editor.Document.Text;
            if (!_completionMetadataCache.TryGetValue(profile.Id, out var schema))
            {
                _statusText.Text = T("LoadingCompletionMetadata");
                schema = await Task.Run(() => _sessionManager.GetSqlCompletionMetadataAsync(profile.Id));
                _completionMetadataCache[profile.Id] = schema;
            }

            IReadOnlyList<DatabaseMetadataObject> completionSchema = schema;
            var domainSearchDeferred = SqlCompletionCatalog.NeedsDomainSuggestions(documentText, caretOffset) &&
                SqlCompletionCatalog.GetPrefix(documentText, caretOffset).Length == 0;
            if (SqlCompletionCatalog.NeedsDomainSuggestions(documentText, caretOffset) && !domainSearchDeferred)
            {
                if (!_completionDomainCache.TryGetValue(profile.Id, out var domains))
                {
                    _statusText.Text = T("LoadingCompletionDomains");
                    domains = await Task.Run(() => _sessionManager.GetSqlCompletionDomainsAsync(profile.Id));
                    _completionDomainCache[profile.Id] = domains;
                }
                completionSchema = schema.Concat(domains).ToArray();
            }

            if (SelectedConnection is not { } currentProfile || currentProfile.Id != profile.Id)
                return;

            var suggestions = SqlCompletionCatalog.Build(documentText, caretOffset, completionSchema);
            if (suggestions.Count == 0)
            {
                _statusText.Text = T("NoSqlSuggestions");
                return;
            }

            _completionWindow?.Close();
            var completionWindow = new CompletionWindow(editor.TextArea);
            _completionWindow = completionWindow;
            completionWindow.Closed += (_, _) =>
            {
                if (ReferenceEquals(_completionWindow, completionWindow)) _completionWindow = null;
            };
            foreach (var suggestion in suggestions)
                completionWindow.CompletionList.CompletionData.Add(new SqlCompletionData(suggestion));
            completionWindow.Show();
            _statusText.Text = T("SqlSuggestionsCount", suggestions.Count, profile.Name) +
                (domainSearchDeferred ? T("DomainSearchTip") : string.Empty);
        }
        catch (Exception exception)
        {
            ReportError(T("SqlAutocomplete"), exception);
        }
    }

    private string GetSqlToExecute()
    {
        var editor = GetActiveSqlEditorTab().Editor;
        if (!string.IsNullOrWhiteSpace(editor.SelectedText))
        {
            var selectedSql = editor.SelectedText.Trim();
            EnsureMultipleStatementsAreSeparated(selectedSql);
            if (SplitSqlStatements(selectedSql).Count > 1)
                throw new InvalidOperationException(T("SelectOneStatement"));
            return selectedSql;
        }

        var documentText = editor.Document.Text;
        EnsureMultipleStatementsAreSeparated(documentText);
        var statements = SplitSqlStatements(documentText);
        if (statements.Count > 1)
            throw new InvalidOperationException(T("SelectCompleteStatement"));

        if (statements.Count == 0)
            return string.Empty;

        return statements[0].Trim();
    }


    private static void EnsureMultipleStatementsAreSeparated(string sql)
    {
        var statementStart = new Regex(
            @"\G(?:SELECT|INSERT|UPDATE|DELETE|MERGE|EXECUTE\s+(?:PROCEDURE|BLOCK|STATEMENT)|CREATE|ALTER|DROP|RECREATE|GRANT|REVOKE|COMMIT|ROLLBACK)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        var starts = 0;
        var depth = 0;
        var lineHasContent = false;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inLineComment = false;
        var inBlockComment = false;

        for (var index = 0; index < sql.Length; index++)
        {
            var current = sql[index];
            var next = index + 1 < sql.Length ? sql[index + 1] : '\0';
            if (current is '\r' or '\n')
            {
                lineHasContent = false;
                if (inLineComment) inLineComment = false;
                continue;
            }
            if (inLineComment) continue;
            if (inBlockComment)
            {
                if (current == '*' && next == '/') { inBlockComment = false; index++; }
                continue;
            }
            if (inSingleQuote)
            {
                if (current == '\'' && next == '\'') { index++; continue; }
                if (current == '\'') inSingleQuote = false;
                continue;
            }
            if (inDoubleQuote)
            {
                if (current == '"' && next == '"') { index++; continue; }
                if (current == '"') inDoubleQuote = false;
                continue;
            }
            if (current == '-' && next == '-') { inLineComment = true; index++; continue; }
            if (current == '/' && next == '*') { inBlockComment = true; index++; continue; }
            if (current == '\'') { inSingleQuote = true; continue; }
            if (current == '"') { inDoubleQuote = true; continue; }

            if (!lineHasContent && char.IsWhiteSpace(current))
                continue;
            if (!lineHasContent && depth == 0 && statementStart.IsMatch(sql, index))
                starts++;
            lineHasContent = true;

            if (current == '(') depth++;
            else if (current == ')' && depth > 0) depth--;
        }

        if (starts > 1 && SplitSqlStatements(sql).Count <= 1)
            throw new InvalidOperationException(T("SeparateStatements"));
    }

    private static IReadOnlyList<string> SplitSqlStatements(string sql)
    {
        var statements = new List<string>();
        var start = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inLineComment = false;
        var inBlockComment = false;

        for (var index = 0; index < sql.Length; index++)
        {
            var current = sql[index];
            var next = index + 1 < sql.Length ? sql[index + 1] : '\0';

            if (inLineComment)
            {
                if (current is '\r' or '\n') inLineComment = false;
                continue;
            }
            if (inBlockComment)
            {
                if (current == '*' && next == '/') { inBlockComment = false; index++; }
                continue;
            }
            if (inSingleQuote)
            {
                if (current == '\'' && next == '\'') { index++; continue; }
                if (current == '\'') inSingleQuote = false;
                continue;
            }
            if (inDoubleQuote)
            {
                if (current == '"' && next == '"') { index++; continue; }
                if (current == '"') inDoubleQuote = false;
                continue;
            }

            if (current == '-' && next == '-') { inLineComment = true; index++; continue; }
            if (current == '/' && next == '*') { inBlockComment = true; index++; continue; }
            if (current == '\'') { inSingleQuote = true; continue; }
            if (current == '"') { inDoubleQuote = true; continue; }
            if (current != ';') continue;

            AddStatement(sql[start..index], statements);
            start = index + 1;
        }

        AddStatement(sql[start..], statements);
        return statements;
    }

    private static void AddStatement(string candidate, ICollection<string> statements)
    {
        var withoutComments = Regex.Replace(candidate, @"/\*.*?\*/|--[^\r\n]*", " ", RegexOptions.Singleline);
        if (!string.IsNullOrWhiteSpace(withoutComments))
            statements.Add(candidate);
    }

    private SqlEditorState GetActiveSqlEditorTab()
    {
        if (_editorTabs.SelectedItem is TabItem selected)
        {
            var active = _sqlEditors.FirstOrDefault(item => ReferenceEquals(item.Tab, selected));
            if (active is not null)
                return active;
        }

        return _sqlEditors.FirstOrDefault(item => ReferenceEquals(item.Tab, _lastActiveSqlTab)) ?? _sqlEditors[0];
    }

    private void ConfigureSqlEditorTab(TabItem tab, AvaloniaEdit.TextEditor editor)
    {
        tab.Tag = editor;
        tab.Classes.Add("sql-editor-tab");
        _sqlEditors.Add(new SqlEditorState(tab, editor));
        editor.TextArea.TextEntered += OnSlashCompletionTextEntered;
        editor.Document.TextChanged += (_, _) =>
        {
            if (!_isRestoringEditors)
                ScheduleSqlEditorRecoverySave();
        };
        var renameItem = new MenuItem { Header = T("RenameEditorDialog") };
        renameItem.Click += async (_, _) => await RenameSqlEditorTabAsync(tab);
        var closeItem = new MenuItem { Header = T("CloseTab") };
        closeItem.Click += async (_, _) => await CloseSqlEditorTabAsync(tab);
        tab.ContextMenu = new ContextMenu { Items = { renameItem, closeItem } };
        EnableMiddleClickClose(tab, () => CloseSqlEditorTabAsync(tab));
        editor.TextArea.TextView.AddHandler(InputElement.PointerPressedEvent, async (_, args) =>
        {
            if (!args.KeyModifiers.HasFlag(KeyModifiers.Control))
                return;

            var pointerPosition = args.GetPosition(editor.TextArea.TextView);
            var position = editor.TextArea.TextView.GetPosition(pointerPosition);
            if (position is null)
                return;

            var offset = editor.Document.GetOffset(position.Value.Location);
            await OpenSqlIdentifierAsync(editor, offset);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void CreateSqlEditorTab(string? title = null, string? text = null, bool isScript = false)
    {
        var number = _sqlEditors.Count + 1;
        var editor = new AvaloniaEdit.TextEditor
        {
            ShowLineNumbers = true,
            Text = text ?? string.Empty,
            WordWrap = false,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        ApplySqlSyntaxHighlighting(editor);

        var tab = new TabItem { Header = title ?? T("NumberedEditor", number), Content = editor };
        ConfigureSqlEditorTab(tab, editor);
        MarkScriptTab(_sqlEditors[^1], isScript);
        var insertIndex = _sqlEditors.Count - 1;
        _editorTabs.Items.Insert(insertIndex, tab);
        _editorTabs.SelectedItem = tab;
        editor.Focus();
        ScheduleSqlEditorRecoverySave(showNotification: false);
    }

    private static void MarkScriptTab(SqlEditorState editor, bool isScript)
    {
        editor.IsScript = isScript;
        editor.Tab.Classes.Set("sql-script-tab", isScript);
    }

    private async Task RenameSqlEditorTabAsync(TabItem tab)
    {
        var currentName = tab.Header?.ToString() ?? T("SqlEditor");
        var nameInput = new TextBox { Text = currentName, Margin = new Avalonia.Thickness(0, 8, 0, 12) };
        var renameButton = new Button { Content = T("RenameEditor"), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, MinWidth = 90 };
        var dialog = new Window
        {
            Title = T("RenameSqlEditor"),
            Width = 360,
            Height = 145,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(14),
                Children = { new TextBlock { Text = T("EditorTitle") }, nameInput, renameButton }
            }
        };
        renameButton.Click += (_, _) => dialog.Close(true);
        var accepted = await dialog.ShowDialog<bool>(this);
        if (accepted && !string.IsNullOrWhiteSpace(nameInput.Text))
        {
            tab.Header = nameInput.Text.Trim();
            UpdateSqlQueue();
            ScheduleSqlEditorRecoverySave(showNotification: false);
        }
    }

    private async Task CloseSqlEditorTabAsync(TabItem tab)
    {
        var editorIndex = _sqlEditors.FindIndex(item => ReferenceEquals(item.Tab, tab));
        if (editorIndex < 0)
            return;

        var editor = _sqlEditors[editorIndex];
        if (editor.IsClosing || editor.FinishingTransaction)
            return;
        if ((!string.IsNullOrWhiteSpace(editor.Editor.Text) || editor.QueueTask is { IsCompleted: false } ||
                editor.Transaction?.IsOpen == true) &&
            !await ConfirmCloseSqlEditorTabAsync(tab, editor.QueueTask is { IsCompleted: false },
                editor.Transaction?.IsOpen == true || editor.ManualTransactions && editor.QueueTask is { IsCompleted: false }))
            return;
        if (editor.IsClosing || editor.FinishingTransaction || !_sqlEditors.Contains(editor))
            return;

        editor.IsClosing = true;
        StopEditorQueries(editor);
        UpdateActionAvailability();
        if (editor.QueueTask is { } runner)
            await runner;
        await CloseSqlResultPagesAsync(editor);
        if (!await FinishEditorTransactionAsync(editor, commit: false, closingEditor: true))
        {
            editor.IsClosing = false;
            UpdateActionAvailability();
            return;
        }

        editorIndex = _sqlEditors.IndexOf(editor);
        _sqlEditors.RemoveAt(editorIndex);
        _editorTabs.Items.Remove(tab);

        if (_sqlEditors.Count == 0)
        {
            // Keep one usable editor available, but do not retain the closed tab's content.
            CreateSqlEditorTab();
        }
        else
        {
            var nextIndex = Math.Min(editorIndex, _sqlEditors.Count - 1);
            _editorTabs.SelectedItem = _sqlEditors[nextIndex].Tab;
        }

        ShowSqlOutput(GetActiveSqlEditorTab());
        if (editor.Output is { } output)
        {
            _sqlResultsHost.Children.Remove(output.Results);
            _sqlMessagesHost.Children.Remove(output.Messages);
        }
        UpdateActionAvailability();
        await SaveSqlEditorRecoveryNowAsync(confirmation: null);
    }

    private async Task<bool> ConfirmCloseSqlEditorTabAsync(TabItem tab, bool hasWork, bool hasTransaction)
    {
        var cancelButton = new Button { Content = T("Cancel"), MinWidth = 90 };
        var closeButton = new Button { Content = T("CloseEditor"), MinWidth = 100 };
        var dialog = new Window
        {
            Title = T("CloseSqlEditor"),
            Width = 390,
            Height = 165,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = (hasWork ? T("ConfirmCloseEditorWithQueries", tab.Header) : T("ConfirmCloseEditor", tab.Header)) +
                            (hasTransaction ? $" {T("CloseEditorRollsBack")}" : string.Empty),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, closeButton }
                    }
                }
            }
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        closeButton.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }

    private void EnableMiddleClickClose(TabItem tab, Func<Task> closeAction)
    {
        tab.AddHandler(InputElement.PointerPressedEvent, async (_, args) =>
        {
            if (args.GetCurrentPoint(tab).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed)
                return;

            args.Handled = true;
            await closeAction();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private async Task OpenSqlIdentifierAsync(AvaloniaEdit.TextEditor editor, int offset)
    {
        if (SelectedConnection is not { } profile ||
            !_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
        {
            ShowFooterNotification(T("ConnectToNavigate"), "information");
            return;
        }

        var sqlText = editor.Text ?? string.Empty;
        if (!IsSqlIdentifierContext(sqlText, offset))
            return;

        var identifier = GetSqlIdentifierAtOffset(sqlText, offset);
        if (string.IsNullOrWhiteSpace(identifier))
            return;

        try
        {
            if (!_completionMetadataCache.TryGetValue(profile.Id, out var metadata))
            {
                metadata = await _sessionManager.GetSqlCompletionMetadataAsync(profile.Id);
                _completionMetadataCache[profile.Id] = metadata;
            }

            var matches = metadata.Where(item =>
                string.Equals(item.Name, identifier, StringComparison.OrdinalIgnoreCase)).ToArray();
            var relation = matches.FirstOrDefault(item => item.Kind is "Table" or "View");
            if (relation is not null)
            {
                await ShowTableDetailsAsync(new DatabaseMetadataObject(
                    relation.Kind == "View" ? "Views" : "Tables", relation.Name, null, T("OpenedFromSqlEditor")));
                return;
            }

            var databaseObject = matches.FirstOrDefault(item => item.Kind is "Procedure" or "Trigger" or "Index" or "Sequence" or "Exception" or "Function");
            if (databaseObject is not null)
            {
                var kind = databaseObject.Kind switch
                {
                    "Procedure" => "Procedures",
                    "Trigger" => "Triggers",
                    "Index" => "Indexes",
                    "Sequence" => "Generators",
                    _ => databaseObject.Kind + "s"
                };
                await ShowMetadataObjectDetailsAsync(new DatabaseMetadataObject(
                    kind, databaseObject.Name, null, T("OpenedObjectFromEditor", databaseObject.Kind)));
                return;
            }

            var fieldMatches = metadata
                .Where(item => item.Kind is "Table" or "View")
                .SelectMany(item => (item.Children ?? Array.Empty<DatabaseMetadataObject>())
                    .Where(field => string.Equals(field.Name, identifier, StringComparison.OrdinalIgnoreCase))
                    .Select(_ => item))
                .DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (fieldMatches.Length == 1)
            {
                var owner = fieldMatches[0];
                await ShowTableDetailsAsync(new DatabaseMetadataObject(
                    owner.Kind == "View" ? "Views" : "Tables", owner.Name, null,
                    T("OpenedFromField", identifier)));
            }
        }
        catch (Exception exception)
        {
            ReportError(T("NavigatingToObject", identifier), exception);
        }
    }

    private static bool IsSqlIdentifierContext(string sql, int offset)
    {
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inLineComment = false;
        var inBlockComment = false;

        for (var index = 0; index < Math.Min(offset, sql.Length); index++)
        {
            var current = sql[index];
            var next = index + 1 < sql.Length ? sql[index + 1] : '\0';

            if (inLineComment)
            {
                if (current is '\r' or '\n') inLineComment = false;
                continue;
            }
            if (inBlockComment)
            {
                if (current == '*' && next == '/') { inBlockComment = false; index++; }
                continue;
            }
            if (inSingleQuote)
            {
                if (current == '\'' && next == '\'') { index++; continue; }
                if (current == '\'') inSingleQuote = false;
                continue;
            }
            if (inDoubleQuote)
            {
                if (current == '"' && next == '"') { index++; continue; }
                if (current == '"') inDoubleQuote = false;
                continue;
            }

            if (current == '-' && next == '-') { inLineComment = true; index++; continue; }
            if (current == '/' && next == '*') { inBlockComment = true; index++; continue; }
            if (current == '\'') inSingleQuote = true;
            else if (current == '"') inDoubleQuote = true;
        }

        return !inSingleQuote && !inLineComment && !inBlockComment;
    }

    private static string? GetSqlIdentifierAtOffset(string sql, int offset)
    {
        if (string.IsNullOrEmpty(sql) || offset < 0 || offset > sql.Length)
            return null;

        var index = Math.Min(offset, sql.Length - 1);
        var inQuotedIdentifier = false;
        var quotedIdentifierStart = -1;
        for (var cursor = 0; cursor <= index; cursor++)
        {
            if (sql[cursor] != '"')
                continue;

            if (inQuotedIdentifier && cursor + 1 < sql.Length && sql[cursor + 1] == '"')
            {
                cursor++;
                continue;
            }

            if (!inQuotedIdentifier)
            {
                inQuotedIdentifier = true;
                quotedIdentifierStart = cursor;
                continue;
            }

            if (index <= cursor)
                return sql[(quotedIdentifierStart + 1)..cursor].Replace("\"\"", "\"", StringComparison.Ordinal);

            inQuotedIdentifier = false;
            quotedIdentifierStart = -1;
        }

        if (inQuotedIdentifier && quotedIdentifierStart >= 0)
        {
            var cursor = index + 1;
            while (cursor < sql.Length)
            {
                if (sql[cursor] == '"' && cursor + 1 < sql.Length && sql[cursor + 1] == '"')
                {
                    cursor += 2;
                    continue;
                }
                if (sql[cursor] == '"')
                    return sql[(quotedIdentifierStart + 1)..cursor].Replace("\"\"", "\"", StringComparison.Ordinal);
                cursor++;
            }
        }

        static bool IsIdentifierCharacter(char character) =>
            char.IsLetterOrDigit(character) || character is '_' or '$' or '#';

        if (!IsIdentifierCharacter(sql[index]) && index > 0 && IsIdentifierCharacter(sql[index - 1]))
            index--;
        if (!IsIdentifierCharacter(sql[index]))
            return null;

        var start = index;
        var endIndex = index;
        while (start > 0 && IsIdentifierCharacter(sql[start - 1])) start--;
        while (endIndex + 1 < sql.Length && IsIdentifierCharacter(sql[endIndex + 1])) endIndex++;
        return sql[start..(endIndex + 1)];
    }

    private AvaloniaEdit.TextEditor CreateReadOnlySqlEditor(string? source, double minHeight = 180)
    {
        var editor = new AvaloniaEdit.TextEditor
        {
            Text = source ?? string.Empty,
            IsReadOnly = true,
            ShowLineNumbers = true,
            WordWrap = false,
            MinHeight = minHeight,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        ApplySqlSyntaxHighlighting(editor);
        _readOnlySqlEditors.Add(editor);
        return editor;
    }

    private async Task ShowMetadataObjectDetailsAsync(DatabaseMetadataObject item)
    {
        if (SelectedConnection is not { } profile ||
            !_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
            return;

        var existingTab = _editorTabs.Items.OfType<TabItem>().FirstOrDefault(tab =>
            tab.Tag is MetadataObjectTabIdentity identity &&
            identity.ProfileId == profile.Id &&
            identity.Kind.Equals(item.Kind, StringComparison.OrdinalIgnoreCase) &&
            identity.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        if (existingTab is not null)
        {
            _editorTabs.SelectedItem = existingTab;
            return;
        }

        try
        {
            var details = await Task.Run(
                () => _sessionManager.GetMetadataObjectDetailsAsync(profile.Id, item.Kind, item.Name));
            if (SelectedConnection?.Id != profile.Id)
                return;
            UpdateMetadataObjectNode(item, item with { Children = details });
            var panel = new StackPanel { Spacing = 8, Margin = new Avalonia.Thickness(12) };
            panel.Children.Add(new TextBlock
            {
                Text = $"{GetMetadataDisplayKind(item.Kind)}: {item.Name}",
                Classes = { "section-title" }
            });
            if (!string.IsNullOrWhiteSpace(item.Details))
                panel.Children.Add(new TextBlock { Text = item.Details, Opacity = 0.75, TextWrapping = Avalonia.Media.TextWrapping.Wrap });

            if (details.Count == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = item.Kind == "Procedures"
                        ? T("AmbiguousProcedureMetadata")
                        : T("NoAdditionalMetadata"),
                    Opacity = 0.75,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                });
            }

            foreach (var detail in details)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = detail.Kind == "Generator value" ? T("GeneratorCurrentValue") : detail.Name,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Avalonia.Thickness(0, 6, 0, 0)
                });
                if (detail.Kind == "Function documentation" && Uri.TryCreate(detail.Details, UriKind.Absolute, out var documentation))
                {
                    panel.Children.Add(new HyperlinkButton { Content = documentation.Host, NavigateUri = documentation });
                }
                else if (detail.Kind == "Function signature")
                {
                    panel.Children.Add(CreateReadOnlySqlEditor(detail.Details, 72));
                }
                else if (detail.Kind is "Procedure source" or "Trigger source" or "View source" or "Domain default" or "Domain validation" or
                    "Function source" or "Index expression")
                {
                    panel.Children.Add(new ScrollViewer
                    {
                        MaxHeight = 400,
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                        Content = CreateReadOnlySqlEditor(FirebirdDdlPreview.FormatSource(detail.Kind, detail.Details), 220)
                    });
                }
                else
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = detail.Details,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Opacity = 0.85
                    });
                    if (detail.Children is not null)
                    {
                        foreach (var child in detail.Children)
                            panel.Children.Add(new TextBlock
                            {
                                Text = $"{child.Name}  ·  {child.Details}",
                                Margin = new Avalonia.Thickness(12, 2, 0, 2),
                                TextWrapping = Avalonia.Media.TextWrapping.Wrap
                            });
                    }
                }
            }

            var tab = new TabItem
            {
                Header = $"{GetMetadataDisplayKind(item.Kind)}: {item.Name}",
                Classes = { "inspector-tab" },
                Tag = new MetadataObjectTabIdentity(profile.Id, item.Kind, item.Name),
                Content = new ScrollViewer { Content = panel }
            };
            var closeItem = new MenuItem { Header = T("CloseTab") };
            closeItem.Click += (_, _) => CloseMetadataObjectTab(tab);
            tab.ContextMenu = new ContextMenu { Items = { closeItem } };
            EnableMiddleClickClose(tab, () => { CloseMetadataObjectTab(tab); return Task.CompletedTask; });
            var insertIndex = _sqlEditors.Count + 1;
            _editorTabs.Items.Insert(insertIndex, tab);
            _editorTabs.SelectedItem = tab;
        }
        catch (Exception exception)
        {
            ReportError(T("OpeningObject", item.Kind, item.Name), exception);
        }
    }

    private void CloseMetadataObjectTab(TabItem tab)
    {
        if (!_editorTabs.Items.Contains(tab))
            return;
        var wasSelected = ReferenceEquals(_editorTabs.SelectedItem, tab);
        _editorTabs.Items.Remove(tab);
        if (wasSelected)
            _editorTabs.SelectedItem = _sqlEditors[^1].Tab;
    }

    private void CloseTableDetailsTab(TabItem tab, TableInspectorView inspector)
    {
        inspector.Revision++;
        inspector.ReleasePage();
        _tableInspectors.Remove(tab);
        _readOnlySqlEditors.Remove(inspector.Ddl);
        CloseMetadataObjectTab(tab);
    }

    private static string GetMetadataDisplayKind(string kind) => kind switch
    {
        "Procedures" => T("Procedure"),
        "Triggers" => T("Trigger"),
        "Indexes" => T("Index"),
        "Domains" => T("Domain"),
        "Generators" => T("Generator"),
        "Functions" or "Udfs" or "NativeFunctions" => StudioText.MetadataCategoryName(kind),
        _ => kind
    };

    private sealed record MetadataObjectTabIdentity(Guid ProfileId, string Kind, string Name);

    private async Task ShowTableDetailsAsync(DatabaseMetadataObject table, ConnectionProfile? connection = null)
    {
        var profile = connection ?? SelectedConnection;
        if (profile is null || !_sessionManager.GetActiveSessions().Any(session => session.ProfileId == profile.Id))
            return;

        var existing = _tableInspectors.FirstOrDefault(item => item.Value.Profile.Id == profile.Id &&
            string.Equals(item.Value.TableName, table.Name, StringComparison.Ordinal));
        if (existing.Key is not null)
        {
            _editorTabs.SelectedItem = existing.Key;
            return;
        }

        var tableLabel = table.Kind switch
        {
            "Views" => T("View"),
            DatabaseMetadataObject.SystemTablesKind => T("SystemTable"),
            _ => T("Table")
        };
        var inspector = new TableInspectorView { Profile = profile, TableName = table.Name };
        var tab = new TabItem { Header = $"{tableLabel}: {table.Name}", Content = inspector, Classes = { "inspector-tab" } };
        ToolTip.SetTip(tab, profile.Name);
        var closeItem = new MenuItem { Header = T("CloseTab") };
        closeItem.Click += (_, _) => CloseTableDetailsTab(tab, inspector);
        tab.ContextMenu = new ContextMenu { Items = { closeItem } };
        EnableMiddleClickClose(tab, () => { CloseTableDetailsTab(tab, inspector); return Task.CompletedTask; });
        inspector.Constraints.Tag = profile;
        inspector.Constraints.DoubleTapped += OnConstraintDoubleTapped;
        inspector.EditDefinition.IsVisible = table.Kind == "Tables";
        inspector.EditDefinition.Click += async (_, _) => await EditTableDefinitionAsync(inspector, table);
        ConfigureTableRecordMenus(inspector, table);
        inspector.EditRow.Click += async (_, _) => await EditTableRowAsync(inspector);
        inspector.Data.SelectionChanged += (_, _) => UpdateEditTableRow(inspector);
        inspector.ApplyFilter.Click += async (_, _) => await ApplyTableFilterAsync(inspector);
        inspector.FilterSearch.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter || !inspector.ApplyFilter.IsEnabled)
                return;
            args.Handled = true;
            await ApplyTableFilterAsync(inspector);
        };
        inspector.AdvancedFilter.Click += async (_, _) =>
        {
            if (inspector.Page is not { Columns.Count: > 0 } page)
                return;
            var filter = await GridFilterDialog.ShowAsync(this, page.Columns,
                inspector.Filter with { Search = inspector.FilterSearch.Text?.Trim() ?? string.Empty },
                T("TableFilterScope"));
            if (filter is not null)
                await LoadTableDataPageAsync(inspector, 0, null, false, filter);
        };
        inspector.ClearFilter.Click += async (_, _) =>
        {
            inspector.FilterSearch.Text = string.Empty;
            await LoadTableDataPageAsync(inspector, 0, null, false, GridFilter.Empty);
        };
        inspector.Previous.Click += async (_, _) => await ChangeTableDataPageAsync(inspector, -1);
        inspector.Next.Click += async (_, _) => await ChangeTableDataPageAsync(inspector, 1);
        ApplySqlSyntaxHighlighting(inspector.Ddl);
        _readOnlySqlEditors.Add(inspector.Ddl);
        _tableInspectors.Add(tab, inspector);
        UpdateTableDataGridMode(inspector);
        _editorTabs.Items.Insert(_sqlEditors.Count + 1, tab);
        _editorTabs.SelectedItem = tab;
        await LoadTableInspectorDetailsAsync(inspector, table);
    }

    private async Task LoadTableInspectorDetailsAsync(TableInspectorView inspector, DatabaseMetadataObject table)
    {
        var profile = inspector.Profile;
        inspector.Title.Text = T("LoadingObjectDetails", table.Name);
        inspector.PageStatus.Text = T("Loading");
        var revision = inspector.Revision;
        try
        {
            var details = await Task.Run(
                () => _sessionManager.GetMetadataObjectDetailsAsync(profile.Id, table.Kind, table.Name));
            if (revision != inspector.Revision)
                return;

            if (SelectedConnection?.Id == profile.Id)
                UpdateMetadataObjectNode(table, table with { Children = details });
            var fields = details.Where(item => item.Kind == "Column").ToArray();
            var fieldRows = fields.Select(item => new TableFieldDisplay(
                item.Name,
                FirebirdDdlPreview.ReadDetail(item.Details, "Domain"),
                FirebirdDdlPreview.DescribeFieldType(item.Details),
                item.Details.Contains("not null", StringComparison.OrdinalIgnoreCase) ? "No" : "Yes",
                FirebirdDdlPreview.ReadDetail(item.Details, "position") ?? "?")).ToArray();
            inspector.Fields.ItemsSource = fieldRows;
            var constraints = details.FirstOrDefault(item => item.Kind == "Constraint group")?.Children
                ?? Array.Empty<DatabaseMetadataObject>();
            inspector.Constraints.ItemsSource = constraints;
            inspector.Ddl.Text = table.Kind switch
            {
                DatabaseMetadataObject.SystemTablesKind => $"-- {T("SystemTableDdlUnavailable")}",
                "Views" => FirebirdDdlPreview.FormatSource("View source",
                    details.FirstOrDefault(item => item.Kind == "View source")?.Details ?? "-- View definition is not available."),
                _ => FirebirdDdlPreview.BuildTableDdl(table.Name, fields, constraints)
            };
            inspector.Ddl.TextArea.TextView.Redraw();
            inspector.Title.Text = T("TableDetailsSummary", table.Name, fields.Length, constraints.Count);
            var filter = inspector.Filter with
            {
                Rules = inspector.Filter.Rules.Where(rule => fields.Any(field => field.Name == rule.Column)).ToArray()
            };
            await LoadTableDataPageAsync(inspector, 0, null, false, filter);
        }
        catch (Exception exception)
        {
            if (revision != inspector.Revision)
                return;
            ReportError(T("LoadingTableDetails", table.Name), exception);
            inspector.PageStatus.Text = T("LoadFailed");
        }
    }


    private void UpdateTableDataGridMode()
    {
        foreach (var inspector in _tableInspectors.Values)
            UpdateTableDataGridMode(inspector);
    }

    private void UpdateTableDataGridMode(TableInspectorView inspector)
    {
        inspector.Data.IsVisible = !_preferences.EnableExperimentalFeatures;
        if (_preferences.EnableExperimentalFeatures)
        {
            inspector.Data.ItemsSource = null;
            inspector.Data.Columns.Clear();
        }
        else if (inspector.ExperimentalGrid is { } grid)
        {
            grid.Clear();
            inspector.DataHost.Children.Remove(grid);
            inspector.ExperimentalGrid = null;
        }
        if (inspector.Page is { } page)
            DisplayTableDataPage(inspector, page);
    }

    private void DisplayTableDataPage(TableInspectorView inspector, DatabaseTableDataPage page)
    {
        if (!_preferences.EnableExperimentalFeatures)
        {
            ResultTable.Populate(inspector.Data, page.Columns, page.Rows, reuseColumns: true, blobs: page.Blobs);
            return;
        }
        if (inspector.ExperimentalGrid is null)
        {
            inspector.ExperimentalGrid = new ExperimentalResultsGrid(T("Data"), sortable: false);
            AddDataRowMenuActions(inspector.ExperimentalGrid.RowMenu, inspector);
            inspector.ExperimentalGrid.SelectionChanged += () => UpdateEditTableRow(inspector);
            inspector.ExperimentalGrid.CopyRequested += async row => await CopyToClipboardAsync(
                ResultTable.FormatClipboardRow(row), T("CopyingResultRow"), T("ResultRowCopied"));
            inspector.Data.IsVisible = false;
            inspector.DataHost.Children.Add(inspector.ExperimentalGrid);
        }
        inspector.ExperimentalGrid.ShowRows(page.Columns, page.Rows, blobs: page.Blobs);
    }

    private async Task ChangeTableDataPageAsync(TableInspectorView inspector, int direction)
    {
        var nextOffset = direction < 0 ? Math.Max(0, inspector.Offset - TableDataPageSize) :
            checked(inspector.Offset + TableDataPageSize);
        IReadOnlyList<object?>? cursorValues = null;
        var previous = direction < 0;
        if (inspector.Page?.HasStableOrder == true)
        {
            cursorValues = previous ? inspector.Page.FirstKeyValues : inspector.Page.LastKeyValues;
            if (cursorValues is null) return;
        }
        await LoadTableDataPageAsync(inspector, nextOffset, cursorValues, previous);
    }

    private Task ApplyTableFilterAsync(TableInspectorView inspector) =>
        LoadTableDataPageAsync(inspector, 0, null, false,
            inspector.Filter with { Search = inspector.FilterSearch.Text?.Trim() ?? string.Empty });

    private async Task LoadTableDataPageAsync(TableInspectorView inspector, int offset,
        IReadOnlyList<object?>? cursorValues, bool previous, GridFilter? filter = null)
    {
        filter ??= inspector.Filter;
        using var measurement = PerformanceMeasurement.Start();
        var revision = ++inspector.Revision;
        inspector.Previous.IsEnabled = inspector.Next.IsEnabled = false;
        inspector.ApplyFilter.IsEnabled = inspector.AdvancedFilter.IsEnabled = inspector.ClearFilter.IsEnabled = false;
        inspector.PageStatus.Text = T("LoadingRows", offset + 1, offset + TableDataPageSize);
        var lifetime = new CancellationTokenSource();
        inspector.PendingPageLifetime = lifetime;
        UpdateEditTableRow(inspector);
        try
        {
            measurement?.StartDataRead();
            var token = lifetime.Token;
            var ready = new TaskCompletionSource<DatabaseTableDataPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    await _sessionManager.BrowseTablePageAsync(inspector.Profile.Id, inspector.TableName,
                        offset, TableDataPageSize, cursorValues, previous, async (result, cancellation) =>
                        {
                            ready.TrySetResult(result);
                            if (result.Blobs is not null)
                                await Task.Delay(Timeout.Infinite, cancellation);
                        }, token, filter);
                }
                catch (Exception error) { ready.TrySetException(error); }
            });
            var page = await ready.Task;
            measurement?.FinishDataRead();
            if (revision != inspector.Revision) return;

            DisplayTableDataPage(inspector, page);
            inspector.PendingPageLifetime = null;
            inspector.ReleasePage();
            inspector.PageLifetime = lifetime;
            inspector.Offset = offset;
            inspector.Page = page;
            inspector.Filter = filter;
            inspector.Export.IsEnabled = true;
            inspector.Previous.IsEnabled = page.HasPrevious;
            inspector.Next.IsEnabled = page.HasNext;
            var first = page.Rows.Count == 0 ? 0 : offset + 1;
            var last = offset + page.Rows.Count;
            inspector.PageStatus.Text = page.Rows.Count == 0 ? T("NoRowsOnPage") :
                T("PageRows", first, last, TableDataPageSize) +
                (page.HasStableOrder ? T("PrimaryKeySeek") : T("OffsetPaging")) +
                (page.HasNext ? T("MoreRowsAvailable") : T("EndOfRows"));
            if (filter.IsActive)
                inspector.PageStatus.Text = T("GridFilterActive") + " · " + inspector.PageStatus.Text;
            _statusText.Text = T("RowsLoaded", page.Rows.Count, inspector.TableName, offset);
            if (measurement is not null)
                await ReportPerformanceAsync(measurement,
                    T("PerformanceTableDataPage", offset, page.Rows.Count, page.Columns.Count));
        }
        catch (Exception exception)
        {
            if (revision != inspector.Revision) return;
            inspector.Previous.IsEnabled = inspector.Page?.HasPrevious == true;
            inspector.Next.IsEnabled = inspector.Page?.HasNext == true;
            inspector.PageStatus.Text = T("LoadFailed");
            ReportError(T("LoadingTableData", inspector.TableName), exception);
        }
        finally
        {
            if (ReferenceEquals(inspector.PendingPageLifetime, lifetime))
            {
                inspector.PendingPageLifetime = null;
                lifetime.Cancel();
                lifetime.Dispose();
            }
            if (revision == inspector.Revision)
            {
                inspector.ApplyFilter.IsEnabled = true;
                inspector.AdvancedFilter.IsEnabled = inspector.Page is { Columns.Count: > 0 };
                inspector.ClearFilter.IsEnabled = true;
                UpdateEditTableRow(inspector);
            }
        }
    }

    private int GetCategoryOrderIndex(string category)
    {
        for (var index = 0; index < _preferences.MetadataCategoryOrder.Count; index++)
        {
            if (string.Equals(_preferences.MetadataCategoryOrder[index], category, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return int.MaxValue;
    }

    private async Task SavePreferencesAsync(string successMessage)
    {
        try
        {
            await _preferencesStore.SaveAsync(_preferences);
            _statusText.Text = successMessage;
        }
        catch (Exception exception)
        {
            ReportError(T("SavingPreferences"), exception);
        }
    }

    private void ScheduleSqlEditorRecoverySave(bool showNotification = true)
    {
        _recoverySaveCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _recoverySaveCancellation = cancellation;
        _recoverySaveTask = SaveSqlEditorRecoveryAfterDelayAsync(cancellation, showNotification);
    }

    private async Task SaveSqlEditorRecoveryAfterDelayAsync(
        CancellationTokenSource cancellation,
        bool showNotification)
    {
        var cancellationToken = cancellation.Token;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(700), cancellationToken);
            await PersistSqlEditorRecoveryAsync(
                cancellationToken,
                showNotification ? T("EditorAutosaved") : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (IsVisible)
                ReportError(T("SavingEditorRecovery"), exception);
        }
        finally
        {
            if (ReferenceEquals(_recoverySaveCancellation, cancellation))
                _recoverySaveCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task<bool> SaveSqlEditorRecoveryNowAsync(string? confirmation)
    {
        var pendingSave = _recoverySaveTask;
        _recoverySaveCancellation?.Cancel();
        try
        {
            await pendingSave;
            await PersistSqlEditorRecoveryAsync(CancellationToken.None, confirmation);
            return true;
        }
        catch (Exception exception)
        {
            ReportError(T("SavingEditorRecovery"), exception);
            return false;
        }
    }

    private async Task PersistSqlEditorRecoveryAsync(CancellationToken cancellationToken, string? confirmation)
    {
        var activeIndex = _editorTabs.SelectedItem is TabItem selected
            ? _sqlEditors.FindIndex(item => ReferenceEquals(item.Tab, selected))
            : 0;
        var snapshot = new SqlEditorRecoverySnapshot(
            1,
            DateTimeOffset.UtcNow,
            _sqlEditors.Select(item => item.Tab.Header?.ToString() ?? T("SqlEditor")).ToArray(),
            _sqlEditors.Select(item => item.Editor.Text ?? string.Empty).ToArray(),
            Math.Max(0, activeIndex),
            _sqlEditors.Select(item => item.IsScript).ToArray(),
            _sqlEditors.Select(item => item.HistoryId).ToArray());
        await _sqlEditorRecoveryStore.SaveAsync(snapshot, cancellationToken);
        if (!string.IsNullOrWhiteSpace(confirmation))
            ShowFooterNotification(confirmation, "success");
    }

    private async Task RestoreSqlEditorRecoveryAsync()
    {
        var snapshot = await _sqlEditorRecoveryStore.LoadAsync();
        if (snapshot is null)
            return;

        if (snapshot.Version != 1 || snapshot.Queries.Length == 0 ||
            snapshot.Queries.Length > 50 || snapshot.Titles.Length != snapshot.Queries.Length)
        {
            ReportError(T("SqlEditorRecovery"), T("InvalidEditorRecovery"));
            return;
        }

        _isRestoringEditors = true;
        try
        {
            var usedHistoryIds = new HashSet<Guid>();
            for (var index = 0; index < snapshot.Queries.Length; index++)
            {
                SqlEditorState editorTab;
                if (index == 0)
                {
                    editorTab = _sqlEditors[0];
                }
                else
                {
                    CreateSqlEditorTab();
                    editorTab = _sqlEditors[^1];
                }

                editorTab.Tab.Header = string.IsNullOrWhiteSpace(snapshot.Titles[index])
                    ? T("NumberedEditor", index + 1)
                    : snapshot.Titles[index];
                editorTab.Editor.Text = snapshot.Queries[index] ?? string.Empty;
                if (snapshot.EditorIds is { } ids && index < ids.Length && ids[index] != Guid.Empty && usedHistoryIds.Add(ids[index]))
                    editorTab.HistoryId = ids[index];
                MarkScriptTab(editorTab, snapshot.ScriptTabs is { } scriptTabs && index < scriptTabs.Length && scriptTabs[index]);
            }

            var activeIndex = Math.Clamp(snapshot.ActiveEditorIndex, 0, _sqlEditors.Count - 1);
            _editorTabs.SelectedItem = _sqlEditors[activeIndex].Tab;
            RefreshQueryHistory();
        }
        finally
        {
            _isRestoringEditors = false;
        }

        ReportInformation(
            T("SavedSqlWorkspace"),
            T("WorkspaceRestored", snapshot.Queries.Length, snapshot.SavedAt.ToLocalTime()));
    }

    private void ReportError(string context, Exception exception, string? secretToRedact = null,
        SqlEditorState? editor = null, bool expandDetails = false, string detailsPrefix = "")
    {
        var details = exception.ToString();
        var diagnostic = FirebirdErrorDetails.FindDiagnostic(exception) ?? exception.GetBaseException().Message;
        if (!string.IsNullOrEmpty(secretToRedact))
        {
            details = details.Replace(secretToRedact, "[REDACTED]", StringComparison.Ordinal);
            diagnostic = diagnostic.Replace(secretToRedact, "[REDACTED]", StringComparison.Ordinal);
        }
        var start = diagnostic.Length == 0 ? -1 : details.IndexOf(diagnostic, StringComparison.Ordinal);
        ReportError(context, detailsPrefix + details, editor, expandDetails,
            start < 0 ? null : (detailsPrefix.Length + start, diagnostic.Length));
    }

    private void ReportError(string context, string details, SqlEditorState? editor = null, bool expandDetails = false,
        (int Start, int Length)? diagnosticRange = null)
    {
        editor ??= _displayedSqlEditor;
        var entry = AddMessage("Error", context, details, editor, diagnosticRange);
        var output = GetSqlOutput(editor);
        output.Messages.CurrentStatus.Text = T("OperationFailed", context);
        SelectSqlOutputTab(editor, showMessages: true);
        if (expandDetails)
            output.Messages.ShowEntry(entry);
        else
            output.Messages.ShowLatest();
        if (ReferenceEquals(_displayedSqlEditor, editor))
            ShowFooterNotification(T("OperationError", context), "error");
    }

    private void ReportInformation(string context, string details, SqlEditorState? editor = null)
    {
        editor ??= _displayedSqlEditor;
        AddMessage("Information", context, details, editor);
        var output = GetSqlOutput(editor);
        output.Messages.CurrentStatus.Text = details;
        SelectSqlOutputTab(editor, showMessages: true);
        output.Messages.ShowLatest();
        if (ReferenceEquals(_displayedSqlEditor, editor))
            ShowFooterNotification(details, "information");
    }

    private StudioMessageEntry AddMessage(string severity, string context, string details, SqlEditorState? editor = null,
        (int Start, int Length)? diagnosticRange = null)
    {
        const int maximumDetailsCharacters = 30_000;
        if (details.Length > maximumDetailsCharacters)
            details = details[..maximumDetailsCharacters] + Environment.NewLine + T("DetailsTruncated");
        var messages = GetSqlOutput(editor ?? _displayedSqlEditor).Entries;
        var entry = new StudioMessageEntry(DateTimeOffset.Now, severity, context, details, diagnosticRange);
        messages.Insert(0, entry);
        while (messages.Count > 500)
            messages.RemoveAt(messages.Count - 1);
        return entry;
    }

    private async Task ReportPerformanceAsync(PerformanceMeasurement measurement, string workload, SqlEditorState? editor = null)
    {
        editor ??= _displayedSqlEditor;
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
        AddMessage("Information", T("Performance"), measurement.Complete(workload), editor);
    }

    private void ShowFooterNotification(string message, string severity)
    {
        _footerNotificationCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _footerNotificationCancellation = cancellation;
        _footerNotificationText.Text = message;
        _footerNotificationText.Classes.Clear();
        _footerNotificationText.Classes.Add(severity);
        _footerNotificationText.IsVisible = true;
        _ = HideFooterNotificationAfterDelayAsync(cancellation);
    }

    private async Task HideFooterNotificationAfterDelayAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellation.Token);
            if (ReferenceEquals(_footerNotificationCancellation, cancellation))
                _footerNotificationText.IsVisible = false;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_footerNotificationCancellation, cancellation))
                _footerNotificationCancellation = null;
            cancellation.Dispose();
        }
    }

    private void UpdateConnectionState()
    {
        var connectedProfileIds = _sessionManager.GetActiveSessions().Select(session => session.ProfileId).ToHashSet();
        foreach (var row in _connectionItems)
            row.UpdateConnectionState(connectedProfileIds.Contains(row.Profile.Id));

        UpdatePendingRecordDeletionBanner();
        UpdateActionAvailability();
    }

    private async Task PrepareForUpdateShutdownAsync()
    {
        _sqlQueueClosed = true;
        StopAllQueries();
        _updateCheckLifetime.Cancel();
        _metadataSearchCancellation?.Cancel();
        _footerNotificationCancellation?.Cancel();

        try
        {
            await SaveSqlEditorRecoveryNowAsync(confirmation: null);
        }
        catch (Exception exception)
        {
            ReportError(T("SavingWorkspaceForUpdate"), exception);
        }

        _recoverySaveCancellation?.Cancel();

        try
        {
            await FinishSqlQueuesAsync();
            await ((IAsyncDisposable)_sessionManager).DisposeAsync();
        }
        catch (Exception exception)
        {
            ReportError(T("ClosingSessionsForUpdate"), exception);
        }

        _isPreparedForUpdateShutdown = true;
    }

    private async void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_isPreparedForUpdateShutdown)
            return;

        _sqlQueueClosed = true;
        StopAllQueries();
        _updateCheckLifetime.Cancel();
        _metadataSearchCancellation?.Cancel();
        _footerNotificationCancellation?.Cancel();
        try
        {
            // Persist the latest workspace before closing. Unlike a temporary crash marker,
            // this file is intentionally retained so editor tabs survive normal restarts.
            await SaveSqlEditorRecoveryNowAsync(confirmation: null);
        }
        catch (Exception exception)
        {
            ReportError(T("SavingWorkspaceForExit"), exception);
        }

        _recoverySaveCancellation?.Cancel();

        try
        {
            await FinishSqlQueuesAsync();
            await ((IAsyncDisposable)_sessionManager).DisposeAsync();
        }
        catch (Exception exception)
        {
            ReportError(T("ClosingSessions"), exception);
        }
    }

    private sealed record TableFieldDisplay(string Name, string? Domain, string Type, string Nullable, string Position);


    private sealed class SqlCompletionData(SqlCompletionSuggestion suggestion) : ICompletionData
    {
        public IImage? Image => null;
        public string Text => suggestion.Text;
        public object Content => suggestion.Text;
        public object Description => suggestion.Description;
        public double Priority => 0;

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            var (offset, length) = SqlCompletionCatalog.GetReplacementRange(textArea.Document.Text, textArea.Caret.Offset);
            textArea.Document.Replace(offset, length, suggestion.InsertText);
            textArea.Caret.Offset = offset + suggestion.InsertText.Length;
        }
    }


}
