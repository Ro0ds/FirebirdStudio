using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Application.Connections;

public enum DatabaseWorkKind { QueuedSql, RunningSql, ManualTransaction, StagedDestruction, Auxiliary, Attachment, AdministrativeReservation }

public enum AdministrativeRequestState { Waiting, AwaitingConfirmation, Approved, Reserved, Executing, Cancelled, Completed, Failed, Unknown }

public enum AdministrativeExecutionOutcome { Completed, Failed, Unknown }

public enum AdministrativeCancellationResult { CancelledBeforeExecution, RequestedDuringExecution, AlreadyFinished }

public sealed record AdministrativeRequestSnapshot(AdministrativeRequestState State,
    IReadOnlyList<DatabaseWorkKind> Blockers, DatabaseOperationCoordinator.Confirmation? Confirmation,
    bool CancellationRequested, AdministrativeExecutionOutcome? Outcome);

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
        internal ExecutionOwnership? Execution { get; set; }
        internal bool CancellationRequested { get; set; }
        internal bool PreflightInvalidated { get; set; }
        internal bool DispatchAuthorized { get; set; }
        internal ConnectionProfile? ResolvedTarget { get; set; }
        internal AdministrativeModePreview? Preflight { get; init; }
        internal AdministrativeExecutionOutcome? Outcome { get; set; }
        internal AdministrativeRequestState State { get; set; }
        public ConnectionProfile Target { get; }
        public DatabaseAvailabilityMode RequestedMode { get; }
    }

    public sealed class Confirmation
    {
        internal Confirmation() { }
    }

    public sealed class ExecutionOwnership
    {
        internal ExecutionOwnership() { }
    }

    public sealed class Work : IDisposable
    {
        private readonly DatabaseOperationCoordinator _owner;
        internal ConnectionProfile Target { get; }
        internal DatabaseWorkKind Kind { get; set; }
        internal Request? AdministrativeOwner { get; }

        internal Work(DatabaseOperationCoordinator owner, ConnectionProfile target, DatabaseWorkKind kind,
            Request? administrativeOwner = null)
        {
            _owner = owner;
            Target = target;
            Kind = kind;
            AdministrativeOwner = administrativeOwner;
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
            if (HasAdministrativeExclusion(target))
                return null;
            var work = new Work(this, target, kind);
            _work.Add(work);
            Invalidate(target);
            return work;
        }
    }

    public Request Enqueue(ConnectionProfile target, DatabaseAvailabilityMode requestedMode) =>
        Enqueue(target, requestedMode, null);

    internal Request Enqueue(ConnectionProfile target, DatabaseAvailabilityMode requestedMode, AdministrativeModePreview? preflight)
    {
        if (!Enum.IsDefined(requestedMode) || requestedMode == DatabaseAvailabilityMode.Unknown)
            throw new ArgumentOutOfRangeException(nameof(requestedMode));
        lock (_sync)
        {
            var request = new Request(this, target, requestedMode) { Preflight = preflight };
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
                ? request.Challenge : null, request.CancellationRequested, request.Outcome);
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

    public ExecutionOwnership? TryBeginExecution(Request request, Confirmation confirmation)
    {
        lock (_sync)
        {
            ValidateOwner(request);
            if (request.State != AdministrativeRequestState.Reserved || !ReferenceEquals(request.Challenge, confirmation))
                return null;
            request.State = AdministrativeRequestState.Executing;
            request.Challenge = null;
            return request.Execution = new ExecutionOwnership();
        }
    }

    /// <summary>Admits one attachment-preparation step for the executing owner on a matching target.</summary>
    internal Work? TryBeginAdministrativePreparation(Request request, ExecutionOwnership ownership, ConnectionProfile target)
    {
        lock (_sync)
        {
            if (!OwnsExecution(request, ownership) || !Matches(request.Target, target) ||
                HasAdministrativeExclusion(target, except: request) ||
                _work.Any(work => work.AdministrativeOwner == request || Matches(work.Target, target)))
                return null;
            var work = new Work(this, target, DatabaseWorkKind.Attachment, request);
            _work.Add(work);
            Invalidate(target);
            return work;
        }
    }

    internal bool TryBindResolvedTarget(Request request, ExecutionOwnership ownership, ConnectionProfile target)
    {
        lock (_sync)
        {
            if (!OwnsExecution(request, ownership) || request.DispatchAuthorized || request.ResolvedTarget is not null ||
                target != (request.Target with { Database = target.Database }) ||
                !_work.Any(work => work.AdministrativeOwner == request) || !IsTargetClear(request, target))
                return false;
            request.ResolvedTarget = target;
            Invalidate(target, except: request);
            return true;
        }
    }

    internal bool TryAuthorizeDispatch(Request request, ExecutionOwnership ownership, CancellationToken token)
    {
        lock (_sync)
        {
            if (!OwnsExecution(request, ownership) || token.IsCancellationRequested || request.CancellationRequested ||
                request.PreflightInvalidated || request.DispatchAuthorized || request.ResolvedTarget is not { } target ||
                !_work.Any(work => work.AdministrativeOwner == request) ||
                !IsTargetClear(request, request.Target) || !IsTargetClear(request, target))
                return false;
            request.DispatchAuthorized = true;
            return true;
        }
    }

    private bool IsTargetClear(Request request, ConnectionProfile target) =>
        !HasAdministrativeExclusion(target, except: request) &&
        !_work.Any(work => work.AdministrativeOwner != request && Matches(work.Target, target));

    public bool TryRecordExecutionOutcome(Request request, ExecutionOwnership ownership, AdministrativeExecutionOutcome outcome)
    {
        if (!Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        lock (_sync)
        {
            if (!OwnsExecution(request, ownership))
                return false;
            request.Outcome = outcome;
            return true;
        }
    }

    /// <summary>Releases ownership after the caller has verified the operation can no longer affect the target.</summary>
    public bool TryReleaseExecutionAfterVerification(Request request, ExecutionOwnership ownership)
    {
        lock (_sync)
        {
            if (!OwnsExecution(request, ownership) || request.Outcome is not { } outcome ||
                _work.Any(work => work.AdministrativeOwner == request))
                return false;

            request.State = outcome switch
            {
                AdministrativeExecutionOutcome.Completed => AdministrativeRequestState.Completed,
                AdministrativeExecutionOutcome.Failed => AdministrativeRequestState.Failed,
                _ => AdministrativeRequestState.Unknown
            };
            request.Execution = null;
            _requests.Remove(request);
            return true;
        }
    }

    public AdministrativeCancellationResult Cancel(Request request)
    {
        lock (_sync)
        {
            ValidateOwner(request);
            if (request.State == AdministrativeRequestState.Executing)
            {
                request.CancellationRequested = true;
                return AdministrativeCancellationResult.RequestedDuringExecution;
            }
            if (!_requests.Remove(request))
                return AdministrativeCancellationResult.AlreadyFinished;
            request.State = AdministrativeRequestState.Cancelled;
            request.Challenge = null;
            return AdministrativeCancellationResult.CancelledBeforeExecution;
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
            {
                foreach (var request in _requests)
                    if (request.State == AdministrativeRequestState.Executing && !request.DispatchAuthorized &&
                        MatchesRequest(request, target))
                        request.PreflightInvalidated = true;
                Invalidate(target);
            }
        }
    }

    private DatabaseWorkKind[] Refresh(Request request)
    {
        if (request.State is not (AdministrativeRequestState.Waiting or AdministrativeRequestState.AwaitingConfirmation or AdministrativeRequestState.Approved))
            return [];

        var blockers = _work.Where(work => Matches(work.Target, request.Target)).Select(work => work.Kind).ToHashSet();
        if (HasAdministrativeExclusion(request.Target))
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
            if (request != except && request.State != AdministrativeRequestState.Executing && Matches(request.Target, target))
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

    private bool OwnsExecution(Request request, ExecutionOwnership ownership) =>
        request.Owner == this && request.State == AdministrativeRequestState.Executing &&
        ReferenceEquals(request.Execution, ownership);

    private bool HasAdministrativeExclusion(ConnectionProfile target, Request? except = null) =>
        _requests.Any(request => request != except &&
            (request.State is AdministrativeRequestState.Reserved or AdministrativeRequestState.Executing) &&
            MatchesRequest(request, target)) ||
        _work.Any(work => work.AdministrativeOwner is not null && work.AdministrativeOwner != except && Matches(work.Target, target));

    private static bool Matches(ConnectionProfile first, ConnectionProfile second) => MigrationTargetMatcher.MatchesDatabaseTarget(first, second);

    private static bool MatchesRequest(Request request, ConnectionProfile target) =>
        Matches(request.Target, target) || request.ResolvedTarget is { } resolved && Matches(resolved, target);
}
