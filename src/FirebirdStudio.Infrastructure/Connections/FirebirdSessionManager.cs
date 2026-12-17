using System.Collections.Concurrent;
using FirebirdSql.Data.FirebirdClient;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Core.Database;
using FirebirdStudio.Infrastructure.Connections.Provider;

namespace FirebirdStudio.Infrastructure.Connections;

/// <summary>
/// Owns primary sessions and opens separate browsing connections when the primary connection is busy.
/// </summary>
public sealed class FirebirdSessionManager : IFirebirdSessionManager, IAsyncDisposable
{
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly SemaphoreSlim _browseGate = new(1, 1);
    private readonly object _parallelSync = new();
    private readonly ConcurrentDictionary<Guid, ActiveSession> _sessions = new();
    private readonly IFirebirdProviderConnectionFactory _connectionFactory;
    private readonly DatabaseOperationCoordinator _administration;
    private bool _disposed;

    public FirebirdSessionManager()
        : this(new FirebirdProviderConnectionFactory())
    {
    }

    public FirebirdSessionManager(DatabaseOperationCoordinator administration)
        : this(new FirebirdProviderConnectionFactory(), administration)
    {
    }

    internal FirebirdSessionManager(IFirebirdProviderConnectionFactory connectionFactory,
        DatabaseOperationCoordinator? administration = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _administration = administration ?? new DatabaseOperationCoordinator();
    }

    public async Task<ConnectionSessionResult> ConnectAsync(
        ConnectionProfile profile,
        string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(password);

        var validationErrors = ConnectionProfileValidator.Validate(profile);
        if (validationErrors.Count > 0)
        {
            var validationMessage = string.Join(Environment.NewLine, validationErrors);
            return new ConnectionSessionResult(false, null, validationMessage,
                $"[Profile validation] Failed{Environment.NewLine}{validationMessage}");
        }

        using var work = _administration.TryBeginWork(profile, DatabaseWorkKind.Attachment);
        if (work is null)
            return new ConnectionSessionResult(false, null, "An administrative request has reserved this database.");
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_sessions.ContainsKey(profile.Id))
            {
                var message = $"A session for '{profile.Name}' is already active. Disconnect it before reconnecting.";
                return new ConnectionSessionResult(false, null, message, message);
            }

            IFirebirdProviderConnection? connection = null;
            try
            {
                var connectionString = FirebirdConnectionStringFactory.Build(profile, password);
                connection = _connectionFactory.Create(connectionString);
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

                var info = new ConnectionSessionInfo(
                    profile.Id,
                    profile.Name,
                    connection.ServerVersion,
                    DateTimeOffset.UtcNow);

                var browseConnectionString = FirebirdConnectionStringFactory.Build(profile, password, poolingOverride: false);
                if (!_sessions.TryAdd(profile.Id, new ActiveSession(connection, info, browseConnectionString, profile)))
                    throw new InvalidOperationException("A session for this connection profile was opened concurrently.");

                // Ownership transfers to the active-session dictionary after a successful add.
                connection = null;
                return new ConnectionSessionResult(true, info, "Connection established.");
            }
            catch (OperationCanceledException cancellationException)
            {
                if (connection is not null)
                {
                    try
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception disposalException)
                    {
                        throw new AggregateException(
                            "The connection attempt was cancelled, but the partially opened connection could not be disposed.",
                            cancellationException,
                            disposalException);
                    }
                }

                throw;
            }
            catch (Exception exception)
            {
                var message = FirebirdConnectionTester.SanitizeMessage(exception.Message, password);
                var diagnostics = FirebirdConnectionTester.SanitizeMessage(exception.ToString(), password);
                if (connection is not null)
                {
                    try
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception disposalException)
                    {
                        var cleanupMessage = FirebirdConnectionTester.SanitizeMessage(disposalException.ToString(), password);
                        diagnostics += $"{Environment.NewLine}{Environment.NewLine}[Connection cleanup failure]{Environment.NewLine}{cleanupMessage}";
                        var cleanupSummary = FirebirdConnectionTester.SanitizeMessage(disposalException.Message, password);
                        message += $"{Environment.NewLine}Connection cleanup also failed: {cleanupSummary}";
                    }
                }

                return new ConnectionSessionResult(false, null, message, diagnostics);
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task DisconnectAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));

        using var work = _sessions.TryGetValue(profileId, out var existing)
            ? BeginWork(existing.Profile, DatabaseWorkKind.Attachment) : null;
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sessions.TryGetValue(profileId, out var session))
            {
                using var replacement = ReferenceEquals(existing, session)
                    ? null : BeginWork(session.Profile, DatabaseWorkKind.Attachment);
                Task parallelCompletion;
                lock (_parallelSync)
                {
                    session.IsClosing = true;
                    parallelCompletion = Task.WhenAll(session.ParallelQueries);
                }

                try
                {
                    await session.AuxiliaryExecutionCancellation.CancelAsync().ConfigureAwait(false);
                    await parallelCompletion.WaitAsync(cancellationToken).ConfigureAwait(false);
                    await _browseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await session.DisposeBrowserAsync().ConfigureAwait(false);
                        // Keep the session visible if closing either connection fails.
                        await session.Connection.DisposeAsync().ConfigureAwait(false);
                        _sessions.TryRemove(profileId, out _);
                    }
                    finally { _browseGate.Release(); }
                }
                finally
                {
                    lock (_parallelSync)
                    {
                        session.AuxiliaryExecutionCancellation.Dispose();
                        if (_sessions.ContainsKey(profileId))
                            session.AuxiliaryExecutionCancellation = new CancellationTokenSource();
                        session.IsClosing = false;
                    }
                }
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public IReadOnlyList<ConnectionSessionInfo> GetActiveSessions() =>
        _sessions.Values
            .Select(session => session.Info)
            .OrderBy(session => session.ProfileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    internal DatabaseOperationCoordinator Administration => _administration;

    internal bool HasAdministrativeAttachments(ConnectionProfile target) =>
        _sessions.Values.Any(session => MigrationTargetMatcher.MatchesDatabaseTarget(target, session.Profile));

    public DatabaseOperationCoordinator.Work? TryTrackSessionWork(ConnectionSessionInfo session, DatabaseWorkKind kind) =>
        _sessions.TryGetValue(session.ProfileId, out var current) && current.Info == session && !current.IsClosing
            ? _administration.TryBeginWork(current.Profile, kind) : null;

    public Task<DatabaseSchemaSnapshot> GetSchemaSnapshotAsync(ConnectionSessionInfo session, CancellationToken cancellationToken) =>
        UseAuxiliaryConnectionAsync(session.ProfileId, session,
            (connection, token) => connection.ReadSchemaSnapshotAsync(token), cancellationToken, cancelOnDisconnect: true);

    public async Task<DatabaseAvailabilityObservation> ObserveAvailabilityAsync(ConnectionSessionInfo session, CancellationToken cancellationToken = default)
    {
        var target = GetSqlSession(session.ProfileId, session).Profile;
        using var work = BeginWork(target, DatabaseWorkKind.Auxiliary);
        var observation = await FirebirdAvailability.ObserveAsync(DatabaseAvailabilitySource.Sql, async () =>
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await GetSqlSession(session.ProfileId, session).Connection.ReadAvailabilityModeAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            finally { _operationGate.Release(); }
        }, cancellationToken).ConfigureAwait(false);
        _administration.RecordAvailability(target, observation);
        return observation;
    }

    public async Task<DatabaseAvailabilityObservation> ObserveAvailabilityAsync(ConnectionProfile profile, string password,
        CancellationToken cancellationToken = default)
    {
        using var work = BeginWork(profile, DatabaseWorkKind.Auxiliary);
        var observation = await FirebirdAvailability.ObserveAsync(DatabaseAvailabilitySource.Services,
            () => FirebirdAvailability.ReadServicesAsync(profile, password, cancellationToken), cancellationToken).ConfigureAwait(false);
        _administration.RecordAvailability(profile, observation);
        return observation;
    }

    public Task<GeneratorSyncPreview> PreviewGeneratorSyncAsync(ConnectionSessionInfo session, CancellationToken cancellationToken) =>
        UseGeneratorSyncConnectionAsync(session, connection => connection.PreviewGeneratorSyncAsync(cancellationToken), cancellationToken);

    public Task<GeneratorSyncResult> ApplyGeneratorSyncAsync(
        ConnectionSessionInfo session, GeneratorSyncEntry preview, CancellationToken cancellationToken) =>
        UseGeneratorSyncConnectionAsync(session, connection => connection.ApplyGeneratorSyncAsync(preview, cancellationToken), cancellationToken);

    private async Task<TResult> UseGeneratorSyncConnectionAsync<TResult>(
        ConnectionSessionInfo session, Func<IFirebirdProviderConnection, Task<TResult>> operation, CancellationToken cancellationToken)
    {
        using var work = BeginWork(GetSqlSession(session.ProfileId, session).Profile, DatabaseWorkKind.Auxiliary);
        // Single-user maintenance only permits the primary attachment. Serialize with editor writes and disconnects.
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(GetSqlSession(session.ProfileId, session).Connection).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataAsync(
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));

        return await BrowseAsync(profileId, "Connect to this database before loading its metadata.",
            connection => connection.ReadMetadataAsync(cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataCategoryAsync(
        Guid profileId, string category, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(category))
            throw new ArgumentException("A metadata category is required.", nameof(category));
        return BrowseAsync(profileId, "Connect to this database before loading its metadata.",
            connection => connection.ReadMetadataCategoryAsync(category, cancellationToken), cancellationToken);
    }

    public async Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataPageAsync(
        Guid profileId,
        string category,
        int offset,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(category))
            throw new ArgumentException("A metadata category is required.", nameof(category));
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (pageSize is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be between 1 and 500.");

        return await BrowseAsync(profileId, "Connect to this database before loading its metadata.",
            connection => connection.ReadMetadataPageAsync(category, offset, pageSize, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DatabaseMetadataObject>> SearchMetadataAsync(
        Guid profileId,
        string searchTerm,
        CancellationToken cancellationToken = default,
        string? kindFilter = null)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(searchTerm))
            throw new ArgumentException("A metadata search term is required.", nameof(searchTerm));

        return await BrowseAsync(profileId, "Connect to this database before searching its metadata.",
            connection => connection.SearchMetadataAsync(searchTerm.Trim(), kindFilter, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataObjectDetailsAsync(
        Guid profileId, string kind, string name, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("An object kind is required.", nameof(kind));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("An object name is required.", nameof(name));
        return await BrowseAsync(profileId, "Connect to this database before loading object details.",
            connection => connection.ReadMetadataObjectDetailsAsync(kind, name, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DatabaseMetadataObject>> GetSqlCompletionMetadataAsync(
        Guid profileId, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        return await BrowseAsync(profileId, "Connect to this database before loading SQL completion metadata.",
            connection => connection.ReadSqlCompletionMetadataAsync(cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DatabaseMetadataObject>> GetSqlCompletionDomainsAsync(
        Guid profileId, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        return await BrowseAsync(profileId, "Connect to this database before loading SQL domain suggestions.",
            connection => connection.ReadSqlCompletionDomainsAsync(cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<DatabaseTableDataPage> GetTableDataPageAsync(
        Guid profileId, string tableName, int offset, int pageSize,
        IReadOnlyList<object?>? cursorValues = null, bool previous = false,
        CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(tableName)) throw new ArgumentException("A table name is required.", nameof(tableName));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (pageSize is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return await BrowseAsync(profileId, "Connect to this database before reading table data.",
            connection => connection.ReadTableDataPageAsync(tableName, offset, pageSize, cursorValues, previous, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public Task BrowseTablePageAsync(Guid profileId, string tableName, int offset, int pageSize,
        IReadOnlyList<object?>? cursorValues, bool previous,
        Func<DatabaseTableDataPage, CancellationToken, Task> showPage, CancellationToken cancellationToken, GridFilter? filter = null) =>
        UseAuxiliaryConnectionAsync(profileId, null,
            (connection, token) => connection.BrowseTablePageAsync(tableName, offset, pageSize, cursorValues, previous, showPage, token, filter),
            cancellationToken, cancelOnDisconnect: true);

    public Task<TableRecord?> ReadTableRecordAsync(ConnectionSessionInfo session, string tableName, TableRecordKey key,
        CancellationToken cancellationToken) =>
        UseAuxiliaryConnectionAsync(session.ProfileId, session,
            (connection, token) => connection.ReadTableRecordAsync(tableName, key, token),
            cancellationToken, cancelOnDisconnect: true);

    public Task<bool> UpdateTableRecordAsync(ConnectionSessionInfo session, string tableName, TableRecord original,
        IReadOnlyDictionary<string, string?> changes, CancellationToken cancellationToken) =>
        UseAuxiliaryConnectionAsync(session.ProfileId, session,
            (connection, token) => connection.UpdateTableRecordAsync(tableName, original, changes, token),
            cancellationToken, cancelOnDisconnect: true);

    private async Task<T> BrowseAsync<T>(Guid profileId, string offlineMessage,
        Func<IFirebirdProviderConnection, Task<T>> read, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(profileId, out var expected))
            throw new InvalidOperationException(offlineMessage);
        using var work = BeginWork(expected.Profile, DatabaseWorkKind.Auxiliary);
        await _browseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_sessions.TryGetValue(profileId, out var session) || !ReferenceEquals(expected, session))
                throw new InvalidOperationException(offlineMessage);

            // This attempt must not wait. Disconnect and disposal hold the primary gate before taking the browse gate.
            if (_operationGate.Wait(0, cancellationToken))
            {
                try { return await read(session.Connection).ConfigureAwait(false); }
                finally { _operationGate.Release(); }
            }

            session.Browser ??= await OpenAuxiliaryConnectionAsync(session.AuxiliaryConnectionString, cancellationToken).ConfigureAwait(false);
            return await read(session.Browser).ConfigureAwait(false);
        }
        finally { _browseGate.Release(); }
    }

    private async Task<IFirebirdProviderConnection> OpenAuxiliaryConnectionAsync(string connectionString, CancellationToken cancellationToken)
    {
        IFirebirdProviderConnection? connection = null;
        try
        {
            connection = _connectionFactory.Create(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch (Exception openError)
        {
            var password = new FbConnectionStringBuilder(connectionString).Password;
            if (connection is not null)
            {
                try { await connection.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("Could not open or clean up the auxiliary Firebird connection.",
                        new InvalidOperationException(FirebirdConnectionTester.SanitizeMessage(openError.Message, password)),
                        new InvalidOperationException(FirebirdConnectionTester.SanitizeMessage(cleanupError.Message, password)));
                }
            }

            if (openError is OperationCanceledException)
                throw;

            throw new InvalidOperationException(FirebirdConnectionTester.SanitizeMessage(openError.Message, password));
        }
    }

    public async Task<SqlExecutionResult> ExecuteSqlAsync(
        Guid profileId,
        string sql,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, object?>? parameters = null,
        ConnectionSessionInfo? expectedSession = null,
        bool allowParallel = false)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("A valid connection profile identifier is required.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException("SQL text cannot be empty.", nameof(sql));

        var admitted = GetSqlSession(profileId, expectedSession);
        using var work = BeginWork(admitted.Profile, DatabaseWorkKind.RunningSql);
        expectedSession = admitted.Info;
        if (allowParallel)
        {
            if (!_operationGate.Wait(0, cancellationToken))
                return await UseAuxiliaryConnectionAsync(profileId, expectedSession,
                        (connection, token) => connection.ExecuteSqlAsync(sql, parameters, token), cancellationToken)
                    .ConfigureAwait(false);
        }
        else
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var session = GetSqlSession(profileId, expectedSession);
            return await session.Connection.ExecuteSqlAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private ActiveSession GetSqlSession(Guid profileId, ConnectionSessionInfo? expectedSession)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(profileId, out var session) || session.IsClosing)
            throw new InvalidOperationException("Connect to this database before executing SQL.");
        if (expectedSession is not null && session.Info != expectedSession)
            throw new InvalidOperationException("The Firebird session changed after this statement was submitted.");
        return session;
    }

    private DatabaseOperationCoordinator.Work BeginWork(ConnectionProfile profile, DatabaseWorkKind kind) =>
        _administration.TryBeginWork(profile, kind) ??
        throw new InvalidOperationException("An administrative request has reserved this database.");

    private async Task<TResult> UseAuxiliaryConnectionAsync<TResult>(Guid profileId, ConnectionSessionInfo? expectedSession,
        Func<IFirebirdProviderConnection, CancellationToken, Task<TResult>> execute,
        CancellationToken cancellationToken, bool cancelOnDisconnect = false, DatabaseWorkKind kind = DatabaseWorkKind.Auxiliary)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ActiveSession session;
        CancellationTokenSource? sessionCancellation;
        DatabaseOperationCoordinator.Work work;
        lock (_parallelSync)
        {
            session = GetSqlSession(profileId, expectedSession);
            work = BeginWork(session.Profile, kind);
            sessionCancellation = !cancelOnDisconnect ? null :
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.AuxiliaryExecutionCancellation.Token);
            session.ParallelQueries.Add(completed.Task);
        }

        using var admission = work;
        using var executionLifetime = sessionCancellation;
        cancellationToken = executionLifetime?.Token ?? cancellationToken;
        try
        {
            await using var connection = await OpenAuxiliaryConnectionAsync(session.AuxiliaryConnectionString, cancellationToken)
                .ConfigureAwait(false);
            return await execute(connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_parallelSync)
            {
                session.ParallelQueries.Remove(completed.Task);
                completed.SetResult();
            }
        }
    }

    public Task<SqlExecutionResult> ReadSqlPagesAsync(
        ConnectionSessionInfo session, string sql, IReadOnlyDictionary<string, object?>? parameters,
        int pageSize, Func<SqlExecutionResult, CancellationToken, Task<bool>> continueAfterPage,
        CancellationToken cancellationToken)
    {
        if (pageSize is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return UseAuxiliaryConnectionAsync(session.ProfileId, session,
            (connection, token) => connection.ReadSqlPagesAsync(sql, parameters, pageSize, continueAfterPage, token),
            cancellationToken, cancelOnDisconnect: true);
    }

    public Task<SqlExecutionResult> ExecuteScriptAsync(
        ConnectionSessionInfo session, IReadOnlyList<SqlScriptCommand> commands,
        Func<int, SqlExecutionResult?, Task> reportProgress, CancellationToken cancellationToken,
        ISqlEditorTransaction? transaction = null)
    {
        if (commands.Count == 0) throw new ArgumentException("A script needs at least one command.", nameof(commands));
        var hasBoundaries = commands.Any(command => command.Control != SqlScriptTransactionControl.None);
        if (transaction is not null && hasBoundaries)
            throw new InvalidOperationException("Use the editor transaction buttons to finish a manual transaction.");
        return transaction is not null
            ? ExecuteCommandsAsync(transaction.ExecuteAsync, cancellationToken)
            : UseAuxiliaryConnectionAsync(session.ProfileId, session,
                (connection, token) => ExecuteCommandsAsync(connection.ExecuteSqlAsync, token,
                    hasBoundaries ? connection.BeginEditorTransaction : null),
                cancellationToken, cancelOnDisconnect: true, kind: DatabaseWorkKind.RunningSql);

        async Task<SqlExecutionResult> ExecuteCommandsAsync(
            Func<string, IReadOnlyDictionary<string, object?>?, CancellationToken, Task<SqlExecutionResult>> execute,
            CancellationToken token, Func<ISqlEditorTransaction>? beginSegment = null)
        {
            var empty = new SqlExecutionResult([], [], -1, false, TimeSpan.Zero);
            SqlExecutionResult? last = null;
            Exception? executionError = null;
            ISqlEditorTransaction? segment = null;
            try
            {
                for (var index = 0; index < commands.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    await reportProgress(index, null).ConfigureAwait(false);
                    var command = commands[index];
                    if (command.Control == SqlScriptTransactionControl.None)
                    {
                        segment ??= beginSegment?.Invoke();
                        last = segment is not null
                            ? await segment.ExecuteAsync(command.Sql, command.Parameters, token).ConfigureAwait(false)
                            : await execute(command.Sql, command.Parameters, token).ConfigureAwait(false);
                        await reportProgress(index, last).ConfigureAwait(false);
                    }
                    else
                    {
                        token.ThrowIfCancellationRequested();
                        if (segment is not null)
                        {
                            await segment.FinishAsync(command.Control == SqlScriptTransactionControl.Commit).ConfigureAwait(false);
                            await segment.DisposeAsync().ConfigureAwait(false);
                            segment = null;
                        }
                        await reportProgress(index, empty).ConfigureAwait(false);
                    }
                }
                if (segment is not null)
                {
                    token.ThrowIfCancellationRequested();
                    await segment.FinishAsync(commit: true).ConfigureAwait(false);
                }
                return last ?? empty;
            }
            catch (Exception error)
            {
                executionError = error;
                throw;
            }
            finally
            {
                if (segment is not null)
                {
                    try { await segment.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception rollbackError) when (executionError is not null)
                    {
                        throw new AggregateException("The SQL script failed and its rollback also reported an error.",
                            executionError, rollbackError);
                    }
                }
            }
        }
    }

    public Task<ISqlEditorTransaction> OpenEditorTransactionAsync(ConnectionSessionInfo session,
        CancellationToken cancellationToken)
    {
        var ready = new TaskCompletionSource<ISqlEditorTransaction>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = RunAsync();
        return ready.Task;

        async Task RunAsync()
        {
            try
            {
                await UseAuxiliaryConnectionAsync(session.ProfileId, session, async (connection, lifetime) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    lifetime.ThrowIfCancellationRequested();
                    var lease = new SqlEditorTransactionLease(connection.BeginEditorTransaction(), lifetime);
                    ready.SetResult(lease);
                    try { await lease.Completion.WaitAsync(lifetime).ConfigureAwait(false); }
                    finally { await lease.ShutdownAsync().ConfigureAwait(false); }
                    return true;
                }, CancellationToken.None, cancelOnDisconnect: true, kind: DatabaseWorkKind.ManualTransaction).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _browseGate.WaitAsync().ConfigureAwait(false);
            try
            {
                Task parallelCompletion;
                lock (_parallelSync)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    parallelCompletion = Task.WhenAll(_sessions.Values.SelectMany(session => session.ParallelQueries));
                }
                await Task.WhenAll(_sessions.Values.Select(session => session.AuxiliaryExecutionCancellation.CancelAsync()))
                    .ConfigureAwait(false);
                await parallelCompletion.ConfigureAwait(false);
                List<Exception>? errors = null;
                foreach (var pair in _sessions.ToArray())
                {
                    if (!_sessions.TryRemove(pair.Key, out var session))
                        continue;

                    session.AuxiliaryExecutionCancellation.Dispose();
                    try { await session.DisposeBrowserAsync().ConfigureAwait(false); }
                    catch (Exception exception) { (errors ??= []).Add(exception); }

                    try
                    {
                        await session.Connection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        (errors ??= []).Add(exception);
                    }
                }

                if (errors is { Count: > 0 })
                    throw new AggregateException("One or more Firebird sessions could not be disposed cleanly.", errors);
            }
            finally { _browseGate.Release(); }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private sealed class ActiveSession(IFirebirdProviderConnection connection, ConnectionSessionInfo info, string browseConnectionString,
        ConnectionProfile profile)
    {
        public IFirebirdProviderConnection Connection { get; } = connection;
        public ConnectionProfile Profile { get; } = profile;
        public ConnectionSessionInfo Info { get; } = info;
        public string AuxiliaryConnectionString { get; } = browseConnectionString;
        public HashSet<Task> ParallelQueries { get; } = [];
        public CancellationTokenSource AuxiliaryExecutionCancellation { get; set; } = new();
        public bool IsClosing { get; set; }
        public IFirebirdProviderConnection? Browser { get; set; }

        public async ValueTask DisposeBrowserAsync()
        {
            if (Browser is { } browser)
            {
                await browser.DisposeAsync().ConfigureAwait(false);
                Browser = null;
            }
        }
    }
}
