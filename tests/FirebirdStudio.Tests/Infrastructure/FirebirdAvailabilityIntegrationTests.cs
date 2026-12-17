using System.Globalization;
using FirebirdSql.Data.FirebirdClient;
using FirebirdSql.Data.Services;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Infrastructure.Connections;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class FirebirdAvailabilityIntegrationTests
{
    public static bool HasTcpFixture => Environment.GetEnvironmentVariable("FIREBIRD_TEST_VERSION") is not null;
    public static bool HasEmbeddedFixture => File.Exists(Environment.GetEnvironmentVariable("FIREBIRD_TEST_CLIENT_LIBRARY"));

    [Fact(Skip = "Set FIREBIRD_TEST_VERSION to use a disposable TCP server.", SkipUnless = nameof(HasTcpFixture))]
    [Trait("Category", "FirebirdIntegration")]
    public Task ReadsModesOverTcp() => VerifyAsync(embedded: false);

    [Fact(Skip = "Set FIREBIRD_TEST_CLIENT_LIBRARY to use a disposable embedded database.", SkipUnless = nameof(HasEmbeddedFixture))]
    [Trait("Category", "FirebirdIntegration")]
    public Task ReadsModesOverEmbedded() => VerifyAsync(embedded: true);

    [Fact(Skip = "Set FIREBIRD_TEST_VERSION to use a disposable TCP server.", SkipUnless = nameof(HasTcpFixture))]
    [Trait("Category", "FirebirdIntegration")]
    public Task ExecutesModesOverTcp() => VerifyAsync(embedded: false, execute: true);

    [Fact(Skip = "Set FIREBIRD_TEST_CLIENT_LIBRARY to use a disposable embedded database.", SkipUnless = nameof(HasEmbeddedFixture))]
    [Trait("Category", "FirebirdIntegration")]
    public Task ExecutesModesOverEmbedded() => VerifyAsync(embedded: true, execute: true);

    private static async Task VerifyAsync(bool embedded, bool execute = false)
    {
        var token = TestContext.Current.CancellationToken;
        var databaseName = $"studio-availability-{Guid.NewGuid():N}.fdb";
        var directory = Environment.GetEnvironmentVariable("FIREBIRD_TEST_DIRECTORY") ??
            (embedded ? Path.GetTempPath() : throw new InvalidOperationException("The TCP fixture needs a disposable data directory."));
        var separator = directory.StartsWith('/') ? "/" : "\\";
        var profile = new ConnectionProfile
        {
            Name = "Disposable availability test",
            Database = directory.TrimEnd('/', '\\') + separator + databaseName,
            ServerType = embedded ? ConnectionServerType.Embedded : ConnectionServerType.Remote,
            ClientLibraryPath = embedded ? Environment.GetEnvironmentVariable("FIREBIRD_TEST_CLIENT_LIBRARY") : null,
            Host = embedded ? string.Empty : Environment.GetEnvironmentVariable("FIREBIRD_TEST_HOST") ?? "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("FIREBIRD_TEST_PORT") ?? "3050", CultureInfo.InvariantCulture),
            UserName = Environment.GetEnvironmentVariable("FIREBIRD_TEST_USER") ?? "SYSDBA",
            Pooling = false
        };
        var password = embedded ? "masterkey" : Environment.GetEnvironmentVariable("FIREBIRD_TEST_PASSWORD")!;
        await FirebirdDatabaseCreator.CreateAsync(profile, password, token);
        var connectionString = FirebirdConnectionStringFactory.Build(profile, password);
        var configuration = new FbConfiguration(connectionString);
        var inMaintenance = false;
        try
        {
            await using var manager = new FirebirdSessionManager();
            if (execute)
            {
                inMaintenance = true;
                await VerifyExecutorAsync(manager, profile, password, connectionString, token);
                inMaintenance = false;
                return;
            }

            await Verify(DatabaseAvailabilityMode.Normal, sqlSupported: true);
            await Change(FbShutdownOnlineMode.Multi, DatabaseAvailabilityMode.MultiUser);
            await Change(FbShutdownOnlineMode.Single, DatabaseAvailabilityMode.SingleUser);
            await Change(FbShutdownOnlineMode.Full, DatabaseAvailabilityMode.FullShutdown, sqlSupported: false);
            await configuration.DatabaseOnline2Async(FbShutdownOnlineMode.Normal, token);
            inMaintenance = false;
            await Verify(DatabaseAvailabilityMode.Normal, sqlSupported: true);

            async Task Change(FbShutdownOnlineMode mode, DatabaseAvailabilityMode expected, bool sqlSupported = true)
            {
                await configuration.DatabaseShutdown2Async(mode, FbShutdownType.AttachmentsShutdown, 0, token);
                inMaintenance = true;
                await Verify(expected, sqlSupported);
            }

            async Task Verify(DatabaseAvailabilityMode expected, bool sqlSupported)
            {
                var observed = await manager.ObserveAvailabilityAsync(profile, password, token);
                Assert.Equal(DatabaseAvailabilitySource.Services, observed.Source);
                Assert.Equal(expected, observed.Mode);
                Assert.Empty(manager.GetActiveSessions());
                var login = await manager.ConnectAsync(profile, password, token);
                if (!sqlSupported)
                {
                    Assert.False(login.Succeeded);
                    return;
                }
                Assert.True(login.Succeeded, login.Message);
                var sql = await manager.ObserveAvailabilityAsync(Assert.IsType<ConnectionSessionInfo>(login.Session), token);
                Assert.Equal((expected, DatabaseAvailabilitySource.Sql), (sql.Mode, sql.Source));
                await manager.DisconnectAsync(profile.Id, token);
            }
        }
        finally
        {
            // Restore only this disposable fixture if a test assertion interrupts the mode sequence.
            if (inMaintenance && (!execute || FirebirdAvailability.FromHeader(
                    await FirebirdAvailability.ReadHeaderAsync(profile, password, CancellationToken.None)) is
                    DatabaseAvailabilityMode.MultiUser or DatabaseAvailabilityMode.SingleUser or DatabaseAvailabilityMode.FullShutdown))
                await configuration.DatabaseOnline2Async(FbShutdownOnlineMode.Normal, CancellationToken.None);
            if (embedded)
                File.Delete(profile.Database);
            else
                FbConnection.DropDatabase(connectionString);
        }
    }

    private static async Task VerifyExecutorAsync(FirebirdSessionManager manager, ConnectionProfile profile, string password,
        string connectionString, CancellationToken token)
    {
        var temporary = Path.Combine(Path.GetTempPath(), $"studio-admin-integration-{Guid.NewGuid():N}");
        var journal = new JsonAdministrativeRecoveryJournal(Path.Combine(temporary, "recovery.json"));
        var provider = new DispatchObservedProvider();
        var coordinator = manager.Administration;
        var executor = new FirebirdAdministrativeModeExecutor(manager, journal, provider, Path.Combine(temporary, "locks"));
        try
        {
            var login = await manager.ConnectAsync(profile, password, token);
            Assert.True(login.Succeeded, login.Message);
            await using (var transaction = await manager.OpenEditorTransactionAsync(login.Session!, token))
            {
                var preview = await PreviewAsync();
                var blocked = executor.Enqueue(profile, DatabaseAvailabilityMode.MultiUser, preview);
                Assert.Contains(DatabaseWorkKind.ManualTransaction, coordinator.Inspect(blocked).Blockers);
                Assert.True(transaction.IsOpen);
                coordinator.Cancel(blocked);
                await transaction.FinishAsync(commit: false);
            }
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                wait.CancelAfter(TimeSpan.FromSeconds(5));
                var probe = coordinator.Enqueue(profile, DatabaseAvailabilityMode.MultiUser);
                while (coordinator.Inspect(probe).Blockers.Contains(DatabaseWorkKind.ManualTransaction))
                    await Task.Delay(10, wait.Token);
                coordinator.Cancel(probe);
            }
            var (attached, attachedApproval) = await ApproveAsync(DatabaseAvailabilityMode.MultiUser);
            Assert.Equal(AdministrativeModeExecutionStatus.Refused,
                (await executor.ExecuteAsync(attached, attachedApproval, password, cancellationToken: token)).Status);
            Assert.Single(manager.GetActiveSessions());
            await manager.DisconnectAsync(profile.Id, token);

            if (profile.ServerType == ConnectionServerType.Remote && Environment.GetEnvironmentVariable("FIREBIRD_TEST_VERSION") == "5.0")
            {
                await using var external = new FbConnection(connectionString);
                await external.OpenAsync(token);
                await using var transaction = await external.BeginTransactionAsync(token);
                var (request, approval) = await ApproveAsync(DatabaseAvailabilityMode.MultiUser);
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                provider.DispatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var attempt = executor.ExecuteAsync(request, approval, password, drainSeconds: 6, cancellation.Token);
                try
                {
                    await provider.DispatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                    await cancellation.CancelAsync();
                    Assert.Equal(AdministrativeCancellationResult.RequestedDuringExecution, coordinator.Cancel(request));
                    Assert.False(attempt.IsCompleted);
                    // Only the fixture owner ends this independently opened transaction and attachment.
                    await transaction.RollbackAsync(token);
                    await external.CloseAsync();
                }
                finally { await external.CloseAsync(); }
                await VerifyResultAsync(await attempt, DatabaseAvailabilityMode.MultiUser);
            }
            else
            {
                await ChangeAsync(DatabaseAvailabilityMode.MultiUser);
            }

            await ChangeAsync(DatabaseAvailabilityMode.SingleUser);
            await ChangeAsync(DatabaseAvailabilityMode.FullShutdown);
            await ChangeAsync(DatabaseAvailabilityMode.SingleUser);
            await ChangeAsync(DatabaseAvailabilityMode.MultiUser);
            await ChangeAsync(DatabaseAvailabilityMode.Normal);
            Assert.Empty((await journal.LoadUnresolvedAsync(token)).Unresolved);

            if (profile.ServerType == ConnectionServerType.Remote && Environment.GetEnvironmentVariable("FIREBIRD_TEST_VERSION") == "5.0")
            {
                var pooledString = FirebirdConnectionStringFactory.Build(profile, password, poolingOverride: true);
                await using (var pooled = new FbConnection(pooledString))
                    await pooled.OpenAsync(token);
                try
                {
                    var (request, approval) = await ApproveAsync(DatabaseAvailabilityMode.FullShutdown);
                    var result = await executor.ExecuteAsync(request, approval, password, cancellationToken: token);
                    Assert.Equal(AdministrativeModeExecutionStatus.Failed, result.Status);
                    Assert.Equal(DatabaseAvailabilityMode.Normal,
                        FirebirdAvailability.FromHeader(await FirebirdAvailability.ReadHeaderAsync(profile, password, token)));
                    Assert.Empty((await journal.LoadUnresolvedAsync(token)).Unresolved);
                }
                finally { FbConnection.ClearPool(pooledString); }
            }
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }

        async Task<AdministrativeModePreview> PreviewAsync() =>
            Assert.IsType<AdministrativeModePreview>(await executor.PreviewAsync(profile, password, token));

        async Task<(DatabaseOperationCoordinator.Request, DatabaseOperationCoordinator.Confirmation)> ApproveAsync(DatabaseAvailabilityMode mode)
        {
            var request = executor.Enqueue(profile, mode, await PreviewAsync());
            var approval = Assert.IsType<DatabaseOperationCoordinator.Confirmation>(coordinator.Inspect(request).Confirmation);
            Assert.True(coordinator.TryApprove(request, approval));
            Assert.True(coordinator.TryReserve(request, approval));
            return (request, approval);
        }

        async Task ChangeAsync(DatabaseAvailabilityMode mode)
        {
            var (request, approval) = await ApproveAsync(mode);
            await VerifyResultAsync(await executor.ExecuteAsync(request, approval, password, cancellationToken: token), mode);
        }

        async Task VerifyResultAsync(AdministrativeModeExecutionResult result, DatabaseAvailabilityMode expected)
        {
            Assert.True(result.Status == AdministrativeModeExecutionStatus.Completed, result.Message);
            Assert.Equal(expected, result.ObservedMode);
            Assert.Equal(expected, (await PreviewAsync()).Mode);
            if (expected == DatabaseAvailabilityMode.Normal)
                return;
            var record = Assert.Single((await journal.LoadUnresolvedAsync(token)).Unresolved);
            Assert.Equal(expected, record.ObservedMode);
            Assert.NotNull(record.Identity);
            // Explicitly settle this fixture's restoration decision before authorizing the next test request.
            var resolved = record with
            {
                Phase = AdministrativeRecoveryPhase.Resolved,
                RestorationPending = false,
                UpdatedAtUtc = record.UpdatedAtUtc.AddTicks(1)
            };
            Assert.Equal(AdministrativeJournalStatus.Success, await journal.SaveAsync(resolved, record, token));
        }
    }

    private sealed class DispatchObservedProvider : IFirebirdAdministrativeProvider
    {
        private readonly FirebirdAdministrativeProvider _inner = new();
        internal TaskCompletionSource? DispatchStarted { get; set; }

        public Task<AdministrativeModePreview?> ObserveAsync(ConnectionProfile profile, string password, CancellationToken token) =>
            _inner.ObserveAsync(profile, password, token);

        public Task<bool> ChangeModeAsync(ConnectionProfile profile, string password, DatabaseAvailabilityMode original,
            DatabaseAvailabilityMode requested, int drainSeconds)
        {
            var submitted = _inner.ChangeModeAsync(profile, password, original, requested, drainSeconds);
            DispatchStarted?.TrySetResult();
            return submitted;
        }
    }
}
