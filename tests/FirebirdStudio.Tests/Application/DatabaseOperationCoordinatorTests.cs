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
