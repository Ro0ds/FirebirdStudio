using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Tests.Application;

public sealed class DatabaseOperationCoordinatorTests
{
    [Theory]
    [InlineData(DatabaseWorkKind.QueuedSql)]
    [InlineData(DatabaseWorkKind.RunningSql)]
    [InlineData(DatabaseWorkKind.ManualTransaction)]
    [InlineData(DatabaseWorkKind.StagedDestruction)]
    [InlineData(DatabaseWorkKind.Auxiliary)]
    [InlineData(DatabaseWorkKind.Attachment)]
    public void WorkOnMatchingProfileRequiresNewConfirmation(DatabaseWorkKind kind)
    {
        var coordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var matching = target with { Id = Guid.NewGuid(), Host = "localhost" };
        var request = coordinator.Enqueue(target, DatabaseAvailabilityMode.SingleUser);
        var first = Confirmation(coordinator, request);

        using (var work = coordinator.TryBeginWork(matching, kind))
        {
            Assert.NotNull(work);
            var status = coordinator.Inspect(request);
            Assert.Equal(AdministrativeRequestState.Waiting, status.State);
            Assert.Equal(kind, Assert.Single(status.Blockers));
            Assert.False(coordinator.TryApprove(request, first));
            Assert.False(coordinator.TryReserve(request, first));
        }

        var fresh = Confirmation(coordinator, request);
        Assert.False(coordinator.TryApprove(request, first));
        Assert.True(coordinator.TryApprove(request, fresh));
        Assert.Equal(AdministrativeRequestState.Approved, coordinator.Inspect(request).State);
    }

    [Fact]
    public void QueueHandoffMaintainsTheBlockerAndShortOperationsInvalidateApproval()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var request = coordinator.Enqueue(target, DatabaseAvailabilityMode.MultiUser);
        var approval = Confirmation(coordinator, request);
        Assert.True(coordinator.TryApprove(request, approval));
        using (var work = Assert.IsType<DatabaseOperationCoordinator.Work>(coordinator.TryBeginWork(target, DatabaseWorkKind.QueuedSql)))
        {
            work.MarkSqlRunning();
            Assert.Equal(DatabaseWorkKind.RunningSql, Assert.Single(coordinator.Inspect(request).Blockers));
        }
        Assert.False(coordinator.TryReserve(request, approval));
        var renewed = Confirmation(coordinator, request);
        Assert.True(coordinator.TryApprove(request, renewed));
        Assert.False(coordinator.TryReserve(request, approval));
        Assert.True(coordinator.TryReserve(request, renewed));
    }

    [Fact]
    public void ObservedModeChangeRevokesApprovalAndReservation()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var other = Profile("other.fdb");
        var at = DateTimeOffset.UtcNow;
        void Mode(ConnectionProfile profile, DatabaseAvailabilityMode mode, int seconds) =>
            coordinator.RecordAvailability(profile, new(mode, DatabaseAvailabilitySource.Sql, at.AddSeconds(seconds)));

        Mode(target, DatabaseAvailabilityMode.Normal, 0);
        var request = coordinator.Enqueue(target, DatabaseAvailabilityMode.FullShutdown);
        var first = Confirmation(coordinator, request);
        Assert.True(coordinator.TryApprove(request, first));
        Mode(other, DatabaseAvailabilityMode.Unknown, 1);
        Assert.Equal(AdministrativeRequestState.Approved, coordinator.Inspect(request).State);
        Mode(target, DatabaseAvailabilityMode.MultiUser, 2);
        Assert.False(coordinator.TryReserve(request, first));
        var second = Confirmation(coordinator, request);
        Assert.True(coordinator.TryApprove(request, second));
        Mode(target, DatabaseAvailabilityMode.Normal, 1);
        Assert.True(coordinator.TryReserve(request, second));
        Mode(target, DatabaseAvailabilityMode.Unknown, 3);
        Assert.False(coordinator.IsReservationCurrent(request, second));
        Assert.Equal(AdministrativeRequestState.AwaitingConfirmation, coordinator.Inspect(request).State);
    }

    [Fact]
    public async Task ConflictingReservationsAreExclusiveAndCancellationReleasesTheTarget()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var matching = target with { Id = Guid.NewGuid() };
        var first = coordinator.Enqueue(target, DatabaseAvailabilityMode.SingleUser);
        var second = coordinator.Enqueue(matching, DatabaseAvailabilityMode.FullShutdown);
        var firstToken = Confirmation(coordinator, first);
        var secondToken = Confirmation(coordinator, second);
        Assert.True(coordinator.TryApprove(first, firstToken));
        Assert.True(coordinator.TryApprove(second, secondToken));
        var results = await Task.WhenAll(Task.Run(() => coordinator.TryReserve(first, firstToken)),
            Task.Run(() => coordinator.TryReserve(second, secondToken)));
        Assert.Single(results, reserved => reserved);
        var winner = results[0] ? first : second;
        var waiting = results[0] ? second : first;
        Assert.Equal(AdministrativeRequestState.Reserved, coordinator.Inspect(winner).State);
        Assert.Equal(DatabaseWorkKind.AdministrativeReservation, Assert.Single(coordinator.Inspect(waiting).Blockers));
        Assert.Null(coordinator.TryBeginWork(target, DatabaseWorkKind.RunningSql));
        using var independent = coordinator.TryBeginWork(Profile("other.fdb"), DatabaseWorkKind.RunningSql);
        Assert.NotNull(independent);
        using var editedTarget = coordinator.TryBeginWork(target with { Database = "edited.fdb" }, DatabaseWorkKind.Attachment);
        Assert.NotNull(editedTarget);
        coordinator.Cancel(winner);
        Assert.Equal(AdministrativeRequestState.Cancelled, coordinator.Inspect(winner).State);
        Assert.False(coordinator.TryApprove(waiting, results[0] ? secondToken : firstToken));
        var fresh = Confirmation(coordinator, waiting);
        Assert.True(coordinator.TryApprove(waiting, fresh));
        Assert.True(coordinator.TryReserve(waiting, fresh));
        coordinator.Cancel(waiting);
        using var released = coordinator.TryBeginWork(target, DatabaseWorkKind.RunningSql);
        Assert.NotNull(released);
    }

    [Fact]
    public async Task WorkAdmissionAndReservationCannotBothWin()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var request = coordinator.Enqueue(target, DatabaseAvailabilityMode.SingleUser);
        var approval = Confirmation(coordinator, request);
        Assert.True(coordinator.TryApprove(request, approval));
        var reserve = Task.Run(() => coordinator.TryReserve(request, approval));
        var start = Task.Run(() => coordinator.TryBeginWork(target, DatabaseWorkKind.Auxiliary));
        await Task.WhenAll(reserve, start);
        using var admitted = await start;
        Assert.NotEqual(await reserve, admitted is not null);
    }

    [Fact]
    public async Task CancellationAndExecutionAcquisitionHaveOneOrdering()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var (request, confirmation) = Reserve(coordinator, target);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var begin = Task.Run(async () =>
        {
            await ready.Task;
            return coordinator.TryBeginExecution(request, confirmation);
        });
        var cancel = Task.Run(async () =>
        {
            await ready.Task;
            return coordinator.Cancel(request);
        });
        ready.SetResult();
        await Task.WhenAll(begin, cancel);

        var snapshot = coordinator.Inspect(request);
        if (await begin is { } ownership)
        {
            Assert.Equal(AdministrativeCancellationResult.RequestedDuringExecution, await cancel);
            Assert.Equal(AdministrativeRequestState.Executing, snapshot.State);
            Assert.True(snapshot.CancellationRequested);
            Assert.Null(coordinator.TryBeginWork(target, DatabaseWorkKind.RunningSql));
            Assert.True(coordinator.TryRecordExecutionOutcome(request, ownership, AdministrativeExecutionOutcome.Failed));
            Assert.True(coordinator.TryReleaseExecutionAfterVerification(request, ownership));
        }
        else
        {
            Assert.Equal(AdministrativeCancellationResult.CancelledBeforeExecution, await cancel);
            Assert.Equal(AdministrativeRequestState.Cancelled, snapshot.State);
            Assert.False(snapshot.CancellationRequested);
            using var admitted = coordinator.TryBeginWork(target, DatabaseWorkKind.RunningSql);
            Assert.NotNull(admitted);
        }
        Assert.Null(coordinator.TryBeginExecution(request, confirmation));
    }

    [Fact]
    public void CancellationBeforeExecutionInvalidatesTheReservation()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var (request, approval) = Reserve(coordinator, Profile("main.fdb"));
        Assert.Equal(AdministrativeCancellationResult.CancelledBeforeExecution, coordinator.Cancel(request));
        Assert.Null(coordinator.TryBeginExecution(request, approval));
        Assert.Equal(AdministrativeCancellationResult.AlreadyFinished, coordinator.Cancel(request));
    }

    [Fact]
    public async Task OnlyOneCallerCanStartExecutionFromTheSameReservation()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var (request, approval) = Reserve(coordinator, Profile("main.fdb"));
        var acquisitions = await Task.WhenAll(Task.Run(() => coordinator.TryBeginExecution(request, approval)),
            Task.Run(() => coordinator.TryBeginExecution(request, approval)));
        Assert.Single(acquisitions, owner => owner is not null);
        Assert.False(coordinator.IsReservationCurrent(request, approval));
        Assert.Equal(AdministrativeRequestState.Executing, coordinator.Inspect(request).State);
    }

    [Fact]
    public void ChangedAvailabilityAndCancellationKeepExecutionExclusive()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var alias = target with { Id = Guid.NewGuid(), Host = "localhost" };
        var (request, approval) = Reserve(coordinator, target);
        var owner = Assert.IsType<DatabaseOperationCoordinator.ExecutionOwnership>(coordinator.TryBeginExecution(request, approval));
        var competing = coordinator.Enqueue(alias, DatabaseAvailabilityMode.Normal);

        coordinator.RecordAvailability(alias, new(DatabaseAvailabilityMode.Unknown, DatabaseAvailabilitySource.Services, DateTimeOffset.UtcNow));
        Assert.Equal(AdministrativeCancellationResult.RequestedDuringExecution, coordinator.Cancel(request));
        Assert.Equal(AdministrativeRequestState.Executing, coordinator.Inspect(request).State);
        Assert.True(coordinator.Inspect(request).CancellationRequested);
        Assert.Null(coordinator.TryBeginExecution(request, approval));
        Assert.Null(coordinator.TryBeginWork(alias, DatabaseWorkKind.Attachment));
        Assert.Equal(DatabaseWorkKind.AdministrativeReservation, Assert.Single(coordinator.Inspect(competing).Blockers));
        Assert.False(coordinator.TryReserve(competing, approval));
        var (independent, independentApproval) = Reserve(coordinator, Profile("other.fdb"));
        Assert.NotNull(coordinator.TryBeginExecution(independent, independentApproval));

        Assert.False(coordinator.TryReleaseExecutionAfterVerification(request, owner));
        Assert.True(coordinator.TryRecordExecutionOutcome(request, owner, AdministrativeExecutionOutcome.Unknown));
        Assert.Equal(AdministrativeExecutionOutcome.Unknown, coordinator.Inspect(request).Outcome);
        Assert.Equal(AdministrativeRequestState.Executing, coordinator.Inspect(request).State);
        Assert.Null(coordinator.TryBeginWork(alias, DatabaseWorkKind.Auxiliary));
        Assert.Null(coordinator.Inspect(competing).Confirmation);

        Assert.True(coordinator.TryReleaseExecutionAfterVerification(request, owner));
        Assert.Equal(AdministrativeRequestState.Unknown, coordinator.Inspect(request).State);
        Assert.Equal(AdministrativeCancellationResult.AlreadyFinished, coordinator.Cancel(request));
        var fresh = Confirmation(coordinator, competing);
        Assert.True(coordinator.TryApprove(competing, fresh));
        Assert.True(coordinator.TryReserve(competing, fresh));
    }

    [Theory]
    [InlineData(AdministrativeExecutionOutcome.Completed, AdministrativeRequestState.Completed)]
    [InlineData(AdministrativeExecutionOutcome.Failed, AdministrativeRequestState.Failed)]
    [InlineData(AdministrativeExecutionOutcome.Unknown, AdministrativeRequestState.Unknown)]
    public void OnlyTheCurrentOwnerCanPrepareAndReleaseAfterItsWorkDrains(
        AdministrativeExecutionOutcome outcome, AdministrativeRequestState expected)
    {
        var coordinator = new DatabaseOperationCoordinator();
        var foreignCoordinator = new DatabaseOperationCoordinator();
        var target = Profile("main.fdb");
        var alias = target with { Id = Guid.NewGuid() };
        var unrelated = Profile("other.fdb");
        var (request, approval) = Reserve(coordinator, target);
        var (sibling, siblingApproval) = Reserve(coordinator, unrelated);
        var (foreign, foreignApproval) = Reserve(foreignCoordinator, target);
        var owner = Assert.IsType<DatabaseOperationCoordinator.ExecutionOwnership>(coordinator.TryBeginExecution(request, approval));
        var siblingOwner = Assert.IsType<DatabaseOperationCoordinator.ExecutionOwnership>(coordinator.TryBeginExecution(sibling, siblingApproval));
        var foreignOwner = Assert.IsType<DatabaseOperationCoordinator.ExecutionOwnership>(foreignCoordinator.TryBeginExecution(foreign, foreignApproval));
        var invalid = new DatabaseOperationCoordinator.ExecutionOwnership();
        foreach (var token in new[] { invalid, siblingOwner, foreignOwner })
        {
            Assert.Null(coordinator.TryBeginAdministrativePreparation(request, token, alias));
            Assert.False(coordinator.TryRecordExecutionOutcome(request, token, outcome));
            Assert.False(coordinator.TryReleaseExecutionAfterVerification(request, token));
        }
        Assert.Null(coordinator.TryBeginAdministrativePreparation(foreign, foreignOwner, target));
        Assert.Null(coordinator.TryBeginAdministrativePreparation(request, owner, unrelated));
        using (var preparation = coordinator.TryBeginAdministrativePreparation(request, owner, alias))
        {
            Assert.NotNull(preparation);
            Assert.Null(coordinator.TryBeginAdministrativePreparation(request, owner, alias));
            Assert.Null(coordinator.TryBeginWork(alias, DatabaseWorkKind.Attachment));
            Assert.True(coordinator.TryRecordExecutionOutcome(request, owner, outcome));
            Assert.False(coordinator.TryReleaseExecutionAfterVerification(request, owner));
        }
        Assert.True(coordinator.TryReleaseExecutionAfterVerification(request, owner));
        Assert.Equal(expected, coordinator.Inspect(request).State);
        using (var ordinary = coordinator.TryBeginWork(alias, DatabaseWorkKind.Attachment))
            Assert.NotNull(ordinary);
        var (replacement, replacementApproval) = Reserve(coordinator, alias);
        Assert.NotNull(coordinator.TryBeginExecution(replacement, replacementApproval));
        Assert.Null(coordinator.TryBeginAdministrativePreparation(request, owner, alias));
        Assert.Null(coordinator.TryBeginAdministrativePreparation(replacement, owner, alias));
        Assert.False(coordinator.TryRecordExecutionOutcome(request, owner, outcome));
        Assert.False(coordinator.TryReleaseExecutionAfterVerification(request, owner));
    }

    [Fact]
    public void PreparationBlocksAnyAdditionalTargetMatchedByItsLocator()
    {
        var coordinator = new DatabaseOperationCoordinator();
        var primary = Profile("main.fdb");
        var embedded = primary with { Id = Guid.NewGuid(), ServerType = ConnectionServerType.Embedded };
        var otherPort = primary with { Id = Guid.NewGuid(), Port = primary.Port + 1 };
        var (request, approval) = Reserve(coordinator, primary);
        var owner = Assert.IsType<DatabaseOperationCoordinator.ExecutionOwnership>(coordinator.TryBeginExecution(request, approval));

        using (var conflicting = coordinator.TryBeginWork(otherPort, DatabaseWorkKind.Attachment))
        {
            Assert.NotNull(conflicting);
            Assert.Null(coordinator.TryBeginAdministrativePreparation(request, owner, embedded));
        }
        using (var preparation = coordinator.TryBeginAdministrativePreparation(request, owner, embedded))
        {
            Assert.NotNull(preparation);
            Assert.Null(coordinator.TryBeginWork(otherPort, DatabaseWorkKind.Attachment));
            var competing = coordinator.Enqueue(otherPort, DatabaseAvailabilityMode.FullShutdown);
            Assert.Contains(DatabaseWorkKind.AdministrativeReservation, coordinator.Inspect(competing).Blockers);
        }
        using var reopened = coordinator.TryBeginWork(otherPort, DatabaseWorkKind.Attachment);
        Assert.NotNull(reopened);
        Assert.Null(coordinator.TryBeginWork(primary, DatabaseWorkKind.Attachment));
    }

    private static (DatabaseOperationCoordinator.Request Request, DatabaseOperationCoordinator.Confirmation Confirmation)
        Reserve(DatabaseOperationCoordinator coordinator, ConnectionProfile target)
    {
        var request = coordinator.Enqueue(target, DatabaseAvailabilityMode.SingleUser);
        var confirmation = Confirmation(coordinator, request);
        Assert.True(coordinator.TryApprove(request, confirmation));
        Assert.True(coordinator.TryReserve(request, confirmation));
        return (request, confirmation);
    }

    private static DatabaseOperationCoordinator.Confirmation Confirmation(DatabaseOperationCoordinator coordinator,
        DatabaseOperationCoordinator.Request request)
    {
        var status = coordinator.Inspect(request);
        Assert.Equal(AdministrativeRequestState.AwaitingConfirmation, status.State);
        return Assert.IsType<DatabaseOperationCoordinator.Confirmation>(status.Confirmation);
    }

    private static ConnectionProfile Profile(string database) => new()
    {
        Name = database, Database = database, Host = "127.0.0.1"
    };
}
