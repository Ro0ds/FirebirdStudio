using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Infrastructure.Connections;
using static FirebirdStudio.Application.Connections.AdministrativeJournalStatus;
using static FirebirdStudio.Application.Connections.AdministrativeRecoveryPhase;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class AdministrativeRecoveryJournalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"studio-admin-journal-{Guid.NewGuid():N}");
    private string JournalPath => Path.Combine(_directory, "administrative-recovery.json");
    private CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LoadsUncertainAndVerifiedMaintenanceOperationsAfterRestart()
    {
        var journal = new JsonAdministrativeRecoveryJournal(JournalPath);
        var prepared = Record("maintenance.fdb");
        var pending = Next(prepared, SubmissionPending) with { RestorationPending = true };
        var uncertain = Next(pending, SubmissionPending) with
        {
            Outcome = AdministrativeExecutionOutcome.Unknown, ObservedMode = DatabaseAvailabilityMode.Unknown
        };
        Assert.Equal(Success, await journal.SaveAsync(prepared, null, Token));
        Assert.Equal(Success, await journal.SaveAsync(pending, prepared, Token));
        Assert.Equal(Success, await journal.SaveAsync(uncertain, pending, Token));

        var another = Record("other.fdb");
        Assert.Equal(Success, await journal.SaveAsync(another, null, Token));
        var reopened = new JsonAdministrativeRecoveryJournal(JournalPath);
        var recovered = await reopened.LoadUnresolvedAsync(Token);
        Assert.Equal(Success, recovered.Status);
        Assert.Equal(new[] { uncertain, another }, recovered.Unresolved);

        var verified = Next(uncertain, OutcomeVerified) with
        {
            Outcome = AdministrativeExecutionOutcome.Completed, ObservedMode = DatabaseAvailabilityMode.SingleUser
        };
        Assert.Equal(Success, await reopened.SaveAsync(verified, uncertain, Token));
        Assert.Contains(verified, (await new JsonAdministrativeRecoveryJournal(JournalPath).LoadUnresolvedAsync(Token)).Unresolved);
        var resolved = Next(verified, Resolved) with { RestorationPending = false };
        Assert.Equal(Success, await reopened.SaveAsync(resolved, verified, Token));
        Assert.Equal(another, Assert.Single((await journal.LoadUnresolvedAsync(Token)).Unresolved));
    }

    [Fact]
    public async Task ConcurrentInstancesPreserveRecordsAndRejectStaleUpdates()
    {
        var prepared = Enumerable.Range(0, 12).Select(index => Record($"{index}.fdb")).ToArray();
        var statuses = await Task.WhenAll(prepared.Select(record =>
            new JsonAdministrativeRecoveryJournal(JournalPath).SaveAsync(record, null, Token)));
        Assert.All(statuses, status => Assert.Equal(Success, status));
        var pending = prepared.Select(record => Next(record, SubmissionPending)).ToArray();
        statuses = await Task.WhenAll(pending.Zip(prepared, (next, old) =>
            new JsonAdministrativeRecoveryJournal(JournalPath).SaveAsync(next, old, Token)));
        Assert.All(statuses, status => Assert.Equal(Success, status));
        var journal = new JsonAdministrativeRecoveryJournal(JournalPath);
        var result = await journal.LoadUnresolvedAsync(Token);
        Assert.Equal(Success, result.Status);
        Assert.True(pending.ToHashSet().SetEquals(result.Unresolved));
        Assert.Equal(Conflict, await journal.SaveAsync(Next(prepared[0], Resolved), prepared[0], Token));
    }

    [Fact]
    public async Task InterruptedTemporaryWriteAndBusyWriterLeaveCommittedRecordIntact()
    {
        var journal = new JsonAdministrativeRecoveryJournal(JournalPath);
        var prepared = Record("database.fdb");
        Assert.Equal(Success, await journal.SaveAsync(prepared, null, Token));
        var before = await File.ReadAllTextAsync(JournalPath, Token);
        await File.WriteAllTextAsync(JournalPath + ".interrupted.tmp", "{\"Version\":", Token);
        using (var writer = new FileStream(JournalPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(StorageFailure, await journal.SaveAsync(Next(prepared, SubmissionPending), prepared, Token));
        }
        Assert.Equal(before, await File.ReadAllTextAsync(JournalPath, Token));
        Assert.Equal(prepared, Assert.Single((await new JsonAdministrativeRecoveryJournal(JournalPath).LoadUnresolvedAsync(Token)).Unresolved));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Uses Windows file sharing to block the final rename.", SkipUnless = nameof(IsWindows))]
    public async Task FailedReplacementPreservesTheCommittedJournalAndCanBeRetried()
    {
        var journal = new JsonAdministrativeRecoveryJournal(JournalPath);
        var prepared = Record("database.fdb");
        var pending = Next(prepared, SubmissionPending);
        Assert.Equal(Success, await journal.SaveAsync(prepared, null, Token));
        using (var reader = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(StorageFailure, await journal.SaveAsync(pending, prepared, Token));

        var reopened = new JsonAdministrativeRecoveryJournal(JournalPath);
        Assert.Equal(prepared, Assert.Single((await reopened.LoadUnresolvedAsync(Token)).Unresolved));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
        Assert.Equal(Success, await reopened.SaveAsync(pending, prepared, Token));
    }

    [Theory]
    [InlineData("{", Corrupt)]
    [InlineData("{\"Records\":[]}", Corrupt)]
    [InlineData("{\"Version\":1,\"Version\":1,\"Records\":[]}", Corrupt)]
    [InlineData("{\"Version\":1,\"Records\":[null]}", Corrupt)]
    [InlineData("{\"Version\":1,\"Records\":[],\"Password\":\"unexpected\"}", Corrupt)]
    [InlineData("{\"Version\":3,\"FutureRecords\":[]}", UnsupportedVersion)]
    public async Task InvalidJournalIsRejectedAndRetained(string contents, AdministrativeJournalStatus expected)
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(JournalPath, contents, Token);
        var journal = new JsonAdministrativeRecoveryJournal(JournalPath);
        Assert.Equal(expected, (await journal.LoadUnresolvedAsync(Token)).Status);
        Assert.Equal(expected, await journal.SaveAsync(Record("database.fdb"), null, Token));
        Assert.Equal(contents, await File.ReadAllTextAsync(JournalPath, Token));
    }

    [Fact]
    public async Task LocatorSurvivesProfileEditAndDeletionWithoutCredentialsOrTokens()
    {
        var profiles = new JsonConnectionProfileRepository(Path.Combine(_directory, "connections.json"));
        var profile = new ConnectionProfile { Name = "Profile", Host = "db.example", Database = "old.fdb", UserName = "private-user", Role = "private-role" };
        await profiles.SaveAsync(profile, Token);
        var record = Record("old.fdb") with { Target = AdministrativeTargetLocator.Capture(profile) };
        var journal = new JsonAdministrativeRecoveryJournal(JournalPath);
        Assert.Equal(Success, await journal.SaveAsync(record, null, Token));
        var changed = profile with { Host = "different.example", Database = "new.fdb" };
        await profiles.SaveAsync(changed, Token);
        await profiles.DeleteAsync(profile.Id, Token);
        var rerouted = Next(record, SubmissionPending) with { Target = AdministrativeTargetLocator.Capture(changed) };
        Assert.Equal(InvalidRecord, await journal.SaveAsync(rerouted, record, Token));
        Assert.Equal(record, Assert.Single((await journal.LoadUnresolvedAsync(Token)).Unresolved));
        var json = await File.ReadAllTextAsync(JournalPath, Token);
        foreach (var forbidden in new[] { "private-user", "private-role", "Password", "ConnectionString", "Confirmation", "Ownership", "Token" })
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefusesSubmissionWithoutPreparationAndResolutionWithoutVerification()
    {
        var journal = new JsonAdministrativeRecoveryJournal(JournalPath);
        var prepared = Record("database.fdb");
        var pending = Next(prepared, SubmissionPending);
        Assert.Equal(InvalidRecord, await journal.SaveAsync(pending, null, Token));
        Assert.Equal(Success, await journal.SaveAsync(prepared, null, Token));
        Assert.Equal(Success, await journal.SaveAsync(pending, prepared, Token));
        Assert.Equal(InvalidRecord, await journal.SaveAsync(Next(pending, Resolved), pending, Token));
    }

    private static AdministrativeRecoveryRecord Record(string database)
    {
        var now = DateTimeOffset.UtcNow;
        return new(Guid.NewGuid(), new(ConnectionServerType.Remote, database, "localhost", 3050, null, null),
            DatabaseAvailabilityMode.Normal, DatabaseAvailabilityMode.SingleUser,
            Prepared, null, null, false, now, now);
    }

    private static AdministrativeRecoveryRecord Next(AdministrativeRecoveryRecord record, AdministrativeRecoveryPhase phase) =>
        record with { Phase = phase, UpdatedAtUtc = record.UpdatedAtUtc.AddSeconds(1) };

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
