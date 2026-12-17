using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Application.Connections;

public enum DatabaseWorkKind { QueuedSql, RunningSql, ManualTransaction, StagedDestruction, Auxiliary, Attachment, AdministrativeReservation }

public enum AdministrativeRequestState { Waiting, AwaitingConfirmation, Approved, Reserved, Cancelled }

public sealed record AdministrativeRequestSnapshot(AdministrativeRequestState State,
    IReadOnlyList<DatabaseWorkKind> Blockers, DatabaseOperationCoordinator.Confirmation? Confirmation);

/// <summary>Coordinates local work admission and administrative reservations for one app instance.</summary>
public sealed class DatabaseOperationCoordinator
{
    private readonly object _sync = new();
    private readonly HashSet<Work> _work = [];
    private readonly HashSet<Request> _requests = [];
    private readonly Dictionary<Guid, (ConnectionProfile Target, DatabaseAvailabilityObservation Observation)> _observations = [];

    public sealed class Request
    {
        internal Request(DatabaseOperationCoordinator owner, ConnectionProfile target, DatabaseAvailabilityMode requestedMode)
        {
            Owner = owner;
            Target = target;
            RequestedMode = requestedMode;
        }

        internal DatabaseOperationCoordinator Owner { get; }
        internal Confirmation? Challenge { get; set; }
        internal AdministrativeRequestState State { get; set; }
        public ConnectionProfile Target { get; }
        public DatabaseAvailabilityMode RequestedMode { get; }
    }

    public sealed class Confirmation
    {
        internal Confirmation() { }
    }

    public sealed class Work : IDisposable
    {
        private readonly DatabaseOperationCoordinator _owner;
        internal ConnectionProfile Target { get; }
        internal DatabaseWorkKind Kind { get; set; }

        internal Work(DatabaseOperationCoordinator owner, ConnectionProfile target, DatabaseWorkKind kind)
        {
            _owner = owner;
            Target = target;
            Kind = kind;
        }

        public void MarkSqlRunning()
        {
            lock (_owner._sync)
                if (_owner._work.Contains(this) && Kind == DatabaseWorkKind.QueuedSql)
                    Kind = DatabaseWorkKind.RunningSql;
        }

        public void Dispose()
        {
            lock (_owner._sync)
                _owner._work.Remove(this);
        }
    }

    public Work? TryBeginWork(ConnectionProfile target, DatabaseWorkKind kind)
    {
        lock (_sync)
        {
            if (_requests.Any(request => request.State == AdministrativeRequestState.Reserved && Matches(target, request.Target)))
                return null;
            var work = new Work(this, target, kind);
            _work.Add(work);
            Invalidate(target);
            return work;
        }
    }

    public Request Enqueue(ConnectionProfile target, DatabaseAvailabilityMode requestedMode)
    {
        if (!Enum.IsDefined(requestedMode) || requestedMode == DatabaseAvailabilityMode.Unknown)
            throw new ArgumentOutOfRangeException(nameof(requestedMode));
        lock (_sync)
        {
            var request = new Request(this, target, requestedMode);
            _requests.Add(request);
            return request;
        }
    }

    public AdministrativeRequestSnapshot Inspect(Request request)
    {
        lock (_sync)
        {
            ValidateOwner(request);
            var blockers = Refresh(request);
            return new(request.State, blockers, request.State == AdministrativeRequestState.AwaitingConfirmation
                ? request.Challenge : null);
        }
    }

    public bool TryApprove(Request request, Confirmation confirmation)
    {
        lock (_sync)
        {
            ValidateOwner(request);
            Refresh(request);
            if (request.State != AdministrativeRequestState.AwaitingConfirmation ||
                !ReferenceEquals(request.Challenge, confirmation))
                return false;
            request.State = AdministrativeRequestState.Approved;
            return true;
        }
    }

    public bool TryReserve(Request request, Confirmation confirmation)
    {
        lock (_sync)
        {
            ValidateOwner(request);
            Refresh(request);
            if (request.State != AdministrativeRequestState.Approved || !ReferenceEquals(request.Challenge, confirmation))
                return false;
            request.State = AdministrativeRequestState.Reserved;
            Invalidate(request.Target, except: request);
            return true;
        }
    }

    public bool IsReservationCurrent(Request request, Confirmation confirmation)
    {
        lock (_sync)
        {
            ValidateOwner(request);
            return request.State == AdministrativeRequestState.Reserved && ReferenceEquals(request.Challenge, confirmation);
        }
    }

    public void Cancel(Request request)
    {
        lock (_sync)
        {
            ValidateOwner(request);
            request.State = AdministrativeRequestState.Cancelled;
            request.Challenge = null;
            _requests.Remove(request);
        }
    }

    public void RecordAvailability(ConnectionProfile target, DatabaseAvailabilityObservation observation)
    {
        lock (_sync)
        {
            var previous = _observations.Values.Where(item => Matches(item.Target, target))
                .OrderByDescending(item => item.Observation.ObservedAt).FirstOrDefault().Observation;
            if (previous is not null && previous.ObservedAt > observation.ObservedAt)
                return;
            _observations[target.Id] = (target, observation);
            if (previous?.Mode != observation.Mode)
                Invalidate(target);
        }
    }

    private DatabaseWorkKind[] Refresh(Request request)
    {
        if (request.State is AdministrativeRequestState.Cancelled or AdministrativeRequestState.Reserved)
            return [];

        var blockers = _work.Where(work => Matches(work.Target, request.Target)).Select(work => work.Kind).ToHashSet();
        if (_requests.Any(other => other.State == AdministrativeRequestState.Reserved && Matches(other.Target, request.Target)))
            blockers.Add(DatabaseWorkKind.AdministrativeReservation);

        if (blockers.Count > 0)
            Reset(request);
        else if (request.State == AdministrativeRequestState.Waiting)
        {
            request.State = AdministrativeRequestState.AwaitingConfirmation;
            request.Challenge = new Confirmation();
        }
        return blockers.Order().ToArray();
    }

    private void Invalidate(ConnectionProfile target, Request? except = null)
    {
        foreach (var request in _requests)
            if (request != except && Matches(request.Target, target))
                Reset(request);
    }

    private static void Reset(Request request)
    {
        request.State = AdministrativeRequestState.Waiting;
        request.Challenge = null;
    }

    private void ValidateOwner(Request request)
    {
        if (request.Owner != this)
            throw new ArgumentException("The request belongs to another coordinator.", nameof(request));
    }

    private static bool Matches(ConnectionProfile first, ConnectionProfile second) => MigrationTargetMatcher.MatchesDatabaseTarget(first, second);
}
