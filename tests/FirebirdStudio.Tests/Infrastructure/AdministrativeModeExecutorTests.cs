using System.Diagnostics;
using System.Text;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Infrastructure.Connections;
using static FirebirdStudio.Application.Connections.AdministrativeRecoveryPhase;
using static FirebirdStudio.Application.Connections.DatabaseAvailabilityMode;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class AdministrativeModeExecutorTests : IAsyncDisposable
{
    public static bool HasWindowsPowerShell => OperatingSystem.IsWindows() && File.Exists(PowerShellPath);
    private static string PowerShellPath => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"admin-executor-{Guid.NewGuid():N}");
    private readonly ConnectionProfile _profile = new() { Host = "localhost", Database = @"C:\fixture.fdb" };
    private readonly FirebirdSessionManager _sessions = new();
    private readonly FakeProvider _provider = new();
    private CancellationToken Token => TestContext.Current.CancellationToken;
    private string LockDirectory => Path.Combine(_directory, "locks");
    private JsonAdministrativeRecoveryJournal Journal => new(Path.Combine(_directory, "journal.json"));

    [Theory]
    [InlineData(Prepared, false)]
    [InlineData(SubmissionPending, false)]
    [InlineData(OutcomeVerified, true)]
    public async Task PersistenceFailuresRespectDispatchBoundary(AdministrativeRecoveryPhase failure, bool dispatched)
    {
        var journal = new FailingJournal(Journal, failure);
        var executor = new FirebirdAdministrativeModeExecutor(_sessions, journal, _provider, LockDirectory);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);

        var result = await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: Token);

        Assert.Equal(dispatched ? AdministrativeModeExecutionStatus.RecoveryRequired : AdministrativeModeExecutionStatus.Refused, result.Status);
        Assert.Equal(dispatched ? 1 : 0, _provider.Submissions);
        if (dispatched)
            Assert.Equal(SubmissionPending, Assert.Single((await Journal.LoadUnresolvedAsync(Token)).Unresolved).Phase);
    }

    [Fact]
    public async Task PendingIntentBlocksAfterRestartButIndependentTargetCanProceed()
    {
        var executor = CreateExecutor(_sessions);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);
        _provider.Dispatch = () => throw new IOException("Interrupted communication");
        var uncertain = await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: Token);
        Assert.Equal(AdministrativeModeExecutionStatus.RecoveryRequired, uncertain.Status);
        Assert.Null(_sessions.Administration.TryBeginWork(_profile, DatabaseWorkKind.RunningSql));

        await using var restarted = new FirebirdSessionManager();
        var reopened = CreateExecutor(restarted);
        _provider.Dispatch = null;
        var equivalent = _profile with { Id = Guid.NewGuid(), Database = "c:/FIXTURE.fdb", Host = "127.0.0.1", Port = 3049 };
        var (blocked, blockedApproval) = await ConfirmAsync(reopened, restarted, equivalent);
        Assert.Equal(AdministrativeModeExecutionStatus.Refused,
            (await reopened.ExecuteAsync(blocked, blockedApproval, "secret", cancellationToken: Token)).Status);
        Assert.Equal(1, _provider.Submissions);

        var independent = _profile with { Database = @"C:\independent.fdb" };
        var (other, otherApproval) = await ConfirmAsync(reopened, restarted, independent);
        Assert.Equal(AdministrativeModeExecutionStatus.Completed,
            (await reopened.ExecuteAsync(other, otherApproval, "secret", cancellationToken: Token)).Status);
        Assert.Equal(2, _provider.Submissions);
    }

    [Fact]
    public async Task CancellationAtFinalVerificationClearsUnsubmittedIntent()
    {
        var executor = CreateExecutor(_sessions);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _provider.BeforeObservation = async () =>
        {
            var records = await Journal.LoadUnresolvedAsync(Token);
            if (records.Unresolved.Any(record => record.Phase == SubmissionPending))
                await cancellation.CancelAsync();
        };
        var result = await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: cancellation.Token);

        Assert.Equal(AdministrativeModeExecutionStatus.Cancelled, result.Status);
        Assert.Equal(0, _provider.Submissions);
        Assert.Empty((await Journal.LoadUnresolvedAsync(Token)).Unresolved);
        using var admitted = _sessions.Administration.TryBeginWork(_profile, DatabaseWorkKind.RunningSql);
        Assert.NotNull(admitted);
    }

    [Fact]
    public async Task CancellationAfterDispatchKeepsOwnershipUntilVerification()
    {
        var executor = CreateExecutor(_sessions);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.Dispatch = () =>
        {
            dispatched.SetResult();
            return settle.Task;
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var execution = executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: cancellation.Token);
        try
        {
            await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await cancellation.CancelAsync();
            Assert.Equal(AdministrativeCancellationResult.RequestedDuringExecution, _sessions.Administration.Cancel(request));
            Assert.Null(_sessions.Administration.TryBeginWork(_profile, DatabaseWorkKind.QueuedSql));
            using var independent = _sessions.Administration.TryBeginWork(_profile with { Database = @"C:\other.fdb" }, DatabaseWorkKind.QueuedSql);
            Assert.NotNull(independent);
            Assert.False(execution.IsCompleted);
            Assert.Equal(SubmissionPending, Assert.Single((await Journal.LoadUnresolvedAsync(Token)).Unresolved).Phase);
        }
        finally { settle.SetResult(); }

        Assert.Equal(AdministrativeModeExecutionStatus.Completed, (await execution).Status);
        var verified = Assert.Single((await Journal.LoadUnresolvedAsync(Token)).Unresolved);
        Assert.Equal(OutcomeVerified, verified.Phase);
        Assert.True(verified.RestorationPending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityMismatchOrMissingEvidenceStopsDispatch(bool missing)
    {
        var executor = CreateExecutor(_sessions);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);
        _provider.EvidenceMissing = missing;
        _provider.CreationDate = _provider.CreationDate.AddSeconds(1);
        var result = await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: Token);
        Assert.Equal(AdministrativeModeExecutionStatus.Refused, result.Status);
        Assert.Equal(0, _provider.Submissions);
    }

    [Fact]
    public async Task IdentityMismatchAfterDispatchPreservesIntentDespiteRequestedModeBeingObserved()
    {
        var executor = CreateExecutor(_sessions);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);
        _provider.Dispatch = () =>
        {
            _provider.CreationDate = _provider.CreationDate.AddSeconds(1);
            return Task.CompletedTask;
        };

        var result = await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: Token);

        Assert.Equal(AdministrativeModeExecutionStatus.RecoveryRequired, result.Status);
        Assert.Equal(1, _provider.Submissions);
        Assert.Equal(SubmissionPending, Assert.Single((await Journal.LoadUnresolvedAsync(Token)).Unresolved).Phase);
        Assert.Null(_sessions.Administration.TryBeginWork(_profile, DatabaseWorkKind.RunningSql));
    }

    [Fact]
    public async Task ApprovalInvalidatedDuringPreflightStopsDispatch()
    {
        var executor = CreateExecutor(_sessions);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);
        _provider.BeforeObservation = () =>
        {
            _sessions.Administration.RecordAvailability(_profile, new(MultiUser, DatabaseAvailabilitySource.Services, DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        };
        var result = await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: Token);
        Assert.Equal(AdministrativeModeExecutionStatus.Refused, result.Status);
        Assert.Equal(0, _provider.Submissions);
        Assert.Empty((await Journal.LoadUnresolvedAsync(Token)).Unresolved);
    }

    [Fact]
    public async Task ExpiredPreviewRefusesDispatchAndReleasesTheReservation()
    {
        var executor = CreateExecutor(_sessions);
        var preview = Assert.IsType<AdministrativeModePreview>(await executor.PreviewAsync(_profile, "secret", Token));
        var coordinator = _sessions.Administration;
        var request = coordinator.Enqueue(_profile, SingleUser, preview with { ObservedAtUtc = preview.ObservedAtUtc.AddMinutes(-6) });
        var confirmation = Assert.IsType<DatabaseOperationCoordinator.Confirmation>(coordinator.Inspect(request).Confirmation);
        Assert.True(coordinator.TryApprove(request, confirmation));
        Assert.True(coordinator.TryReserve(request, confirmation));

        Assert.Equal(AdministrativeModeExecutionStatus.Refused,
            (await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: Token)).Status);
        Assert.Equal(0, _provider.Submissions);
        using var admitted = coordinator.TryBeginWork(_profile, DatabaseWorkKind.QueuedSql);
        Assert.NotNull(admitted);
    }

    [Fact]
    public async Task CorruptJournalPreventsDispatch()
    {
        var executor = CreateExecutor(_sessions);
        var (request, confirmation) = await ConfirmAsync(executor, _sessions, _profile);
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, "journal.json"), "{", Token);
        var result = await executor.ExecuteAsync(request, confirmation, "secret", cancellationToken: Token);
        Assert.Equal(AdministrativeJournalStatus.Corrupt, result.JournalStatus);
        Assert.Equal(0, _provider.Submissions);
    }

    [Fact]
    public void TargetLockNormalizesLocalTargetsAndIsIndependentOfOtherTargets()
    {
        var equivalent = _profile with { Host = "::1", Database = "c:/Fixture.fdb", Port = 3049 };
        var first = AdministrativeTargetLock.Keys(AdministrativeTargetLocator.Capture(_profile), null);
        var same = AdministrativeTargetLock.Keys(AdministrativeTargetLocator.Capture(equivalent), null);
        var other = AdministrativeTargetLock.Keys(AdministrativeTargetLocator.Capture(_profile with { Database = "C:/other.fdb" }), null);
        using var held = AdministrativeTargetLock.TryAcquire(LockDirectory, first);
        Assert.NotNull(held);
        Assert.Null(AdministrativeTargetLock.TryAcquire(LockDirectory, same));
        using var unrelated = AdministrativeTargetLock.TryAcquire(LockDirectory, other);
        Assert.NotNull(unrelated);
    }

    [Fact(Skip = "The child lock probe uses Windows PowerShell.", SkipUnless = nameof(HasWindowsPowerShell))]
    public async Task TargetLockExcludesAnotherProcessUntilLeaseIsDisposed()
    {
        var keys = AdministrativeTargetLock.Keys(AdministrativeTargetLocator.Capture(_profile), null);
        string file;
        using (var lease = AdministrativeTargetLock.TryAcquire(LockDirectory, keys))
        {
            Assert.NotNull(lease);
            file = Assert.Single(Directory.GetFiles(LockDirectory, "*.lock"));
            Assert.Equal(10, await ProbeAsync(file));
        }
        Assert.Equal(0, await ProbeAsync(file));

        async Task<int> ProbeAsync(string path)
        {
            const string command = """
                try {
                    $lock = [IO.File]::Open($env:STUDIO_TEST_ADMIN_LOCK, 'Open', 'ReadWrite', 'None')
                    $lock.Dispose()
                    exit 0
                } catch [IO.IOException] { exit 10 } catch { exit 20 }
                """;
            var start = new ProcessStartInfo(PowerShellPath) { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["STUDIO_TEST_ADMIN_LOCK"] = path;
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
            using var child = Process.Start(start)!;
            await child.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
            return child.ExitCode;
        }
    }

    private FirebirdAdministrativeModeExecutor CreateExecutor(FirebirdSessionManager sessions) =>
        new(sessions, Journal, _provider, LockDirectory);

    private async Task<(DatabaseOperationCoordinator.Request, DatabaseOperationCoordinator.Confirmation)> ConfirmAsync(
        FirebirdAdministrativeModeExecutor executor, FirebirdSessionManager sessions, ConnectionProfile profile)
    {
        var preview = Assert.IsType<AdministrativeModePreview>(await executor.PreviewAsync(profile, "secret", Token));
        var request = executor.Enqueue(profile, SingleUser, preview);
        var confirmation = Assert.IsType<DatabaseOperationCoordinator.Confirmation>(sessions.Administration.Inspect(request).Confirmation);
        Assert.True(sessions.Administration.TryApprove(request, confirmation));
        Assert.True(sessions.Administration.TryReserve(request, confirmation));
        return (request, confirmation);
    }

    public async ValueTask DisposeAsync()
    {
        await _sessions.DisposeAsync();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private sealed class FakeProvider : IFirebirdAdministrativeProvider
    {
        private DatabaseAvailabilityMode _mode = Normal;
        internal Func<Task>? Dispatch { get; set; }
        internal Func<Task>? BeforeObservation { get; set; }
        internal int Submissions { get; private set; }
        internal DateTime CreationDate { get; set; } = new(2026, 1, 1);
        internal bool EvidenceMissing { get; set; }

        public async Task<AdministrativeModePreview?> ObserveAsync(ConnectionProfile profile, string password, CancellationToken token)
        {
            if (BeforeObservation is not null)
                await BeforeObservation();
            token.ThrowIfCancellationRequested();
            return EvidenceMissing ? null : new(AdministrativeTargetLocator.Capture(profile),
                new(profile.Database, new(12, 0), CreationDate, null), _mode, DateTimeOffset.UtcNow);
        }

        public async Task<bool> ChangeModeAsync(ConnectionProfile profile, string password, DatabaseAvailabilityMode original,
            DatabaseAvailabilityMode requested, int drainSeconds)
        {
            Submissions++;
            if (Dispatch is not null)
                await Dispatch();
            _mode = requested;
            return true;
        }
    }

    private sealed class FailingJournal(IAdministrativeRecoveryJournal inner, AdministrativeRecoveryPhase failure)
        : IAdministrativeRecoveryJournal
    {
        public Task<AdministrativeJournalReadResult> LoadUnresolvedAsync(CancellationToken token = default) =>
            inner.LoadUnresolvedAsync(token);

        public Task<AdministrativeJournalStatus> SaveAsync(AdministrativeRecoveryRecord record, AdministrativeRecoveryRecord? expected,
            CancellationToken token = default) => record.Phase == failure
            ? Task.FromResult(AdministrativeJournalStatus.StorageFailure)
            : inner.SaveAsync(record, expected, token);
    }
}
