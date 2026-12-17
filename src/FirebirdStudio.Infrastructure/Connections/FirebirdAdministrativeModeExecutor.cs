using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;
using static FirebirdStudio.Application.Connections.AdministrativeRecoveryPhase;

namespace FirebirdStudio.Infrastructure.Connections;

public enum AdministrativeModeExecutionStatus { Refused, Cancelled, Completed, Failed, RecoveryRequired }

public sealed record AdministrativeModeExecutionResult(AdministrativeModeExecutionStatus Status, string Message,
    Guid? OperationId = null, DatabaseAvailabilityMode? ObservedMode = null, AdministrativeJournalStatus? JournalStatus = null);

/// <summary>Executes a confirmed availability change with an exclusive local lease and durable submission intent.</summary>
public sealed class FirebirdAdministrativeModeExecutor
{
    private readonly FirebirdSessionManager _sessions;
    private readonly DatabaseOperationCoordinator _coordinator;
    private readonly IAdministrativeRecoveryJournal _journal;
    private readonly IFirebirdAdministrativeProvider _provider;
    private readonly string _lockDirectory;

    public FirebirdAdministrativeModeExecutor(FirebirdSessionManager sessions)
        : this(sessions, new JsonAdministrativeRecoveryJournal(), new FirebirdAdministrativeProvider(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FirebirdStudio", "administrative-target-locks"))
    {
    }

    internal FirebirdAdministrativeModeExecutor(FirebirdSessionManager sessions, IAdministrativeRecoveryJournal journal,
        IFirebirdAdministrativeProvider provider, string lockDirectory)
    {
        _sessions = sessions;
        _coordinator = sessions.Administration;
        _journal = journal;
        _provider = provider;
        _lockDirectory = lockDirectory;
    }

    public async Task<AdministrativeModePreview?> PreviewAsync(ConnectionProfile profile, string password,
        CancellationToken cancellationToken = default)
    {
        using var work = _coordinator.TryBeginWork(profile, DatabaseWorkKind.Auxiliary);
        if (work is null)
            return null;
        var preview = await _provider.ObserveAsync(profile, password, cancellationToken).ConfigureAwait(false);
        if (preview is not null)
            RecordAvailability(profile, preview);
        return preview;
    }

    public DatabaseOperationCoordinator.Request Enqueue(ConnectionProfile profile, DatabaseAvailabilityMode requested,
        AdministrativeModePreview preview)
    {
        if (AdministrativeTargetLocator.Capture(profile) != preview.Target || !IsFresh(preview) || !IsUsable(preview))
            throw new ArgumentException("A fresh preview for this database is required.", nameof(preview));
        return _coordinator.Enqueue(profile, requested, preview);
    }

    public async Task<AdministrativeModeExecutionResult> ExecuteAsync(DatabaseOperationCoordinator.Request request,
        DatabaseOperationCoordinator.Confirmation confirmation, string password,
        int drainSeconds = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(drainSeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(drainSeconds, 60);
        var target = request.Target;
        var locator = AdministrativeTargetLocator.Capture(target);
        var ownership = _coordinator.TryBeginExecution(request, confirmation);
        if (ownership is null)
            return new(AdministrativeModeExecutionStatus.Refused, "The administrative reservation is no longer approved.");
        if (request.Preflight is not { } preview || locator != preview.Target || !IsFresh(preview) || !IsUsable(preview))
        {
            _coordinator.TryRecordExecutionOutcome(request, ownership, AdministrativeExecutionOutcome.Failed);
            _coordinator.TryReleaseExecutionAfterVerification(request, ownership);
            return new(AdministrativeModeExecutionStatus.Refused, "Refresh and confirm a preview for this database.");
        }

        var retainOwnership = false;
        var outcome = AdministrativeExecutionOutcome.Failed;
        AdministrativeRecoveryRecord? record = null;
        DatabaseOperationCoordinator.Work? preparation = null;
        IDisposable? exclusion = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            preparation = _coordinator.TryBeginAdministrativePreparation(request, ownership, target);
            if (preparation is null)
                return new(AdministrativeModeExecutionStatus.Refused, "Conflicting work prevents administrative preparation.");

            var keys = AdministrativeTargetLock.Keys(locator, preview.Identity);
            exclusion = AdministrativeTargetLock.TryAcquire(_lockDirectory, keys);
            if (exclusion is null)
                return new(AdministrativeModeExecutionStatus.Refused, "Exclusive access to the local administrative lock is unavailable.");

            var existing = await _journal.LoadUnresolvedAsync(cancellationToken).ConfigureAwait(false);
            if (existing.Status != AdministrativeJournalStatus.Success)
                return new(AdministrativeModeExecutionStatus.Refused, "The recovery journal could not be read.", JournalStatus: existing.Status);
            if (existing.Unresolved.Any(item => AdministrativeTargetLock.Conflicts(keys, locator, item)))
                return new(AdministrativeModeExecutionStatus.Refused, "An unresolved recovery record blocks this target.");

            var current = await _provider.ObserveAsync(target, password, cancellationToken).ConfigureAwait(false);
            if (!Matches(preview, current))
                return new(AdministrativeModeExecutionStatus.Refused, "The database identity or mode changed since confirmation.");

            // Dispatch using the observed path so alias reconfiguration cannot redirect the confirmed request.
            var resolved = target with { Database = current!.Identity.DatabasePath };
            if (!_coordinator.TryBindResolvedTarget(request, ownership, resolved) ||
                _sessions.HasAdministrativeAttachments(target) || _sessions.HasAdministrativeAttachments(resolved))
                return new(AdministrativeModeExecutionStatus.Refused, "Disconnect the database's idle Studio sessions explicitly before proceeding.");

            if (preview.Mode == request.RequestedMode)
            {
                outcome = AdministrativeExecutionOutcome.Completed;
                return new(AdministrativeModeExecutionStatus.Completed, "The database already has the requested mode.", ObservedMode: preview.Mode);
            }

            var now = DateTimeOffset.UtcNow;
            var prepared = new AdministrativeRecoveryRecord(Guid.NewGuid(), locator, preview.Mode, request.RequestedMode,
                Prepared, null, null, false, now, now, current.Identity);
            var status = await _journal.SaveAsync(prepared, null, cancellationToken).ConfigureAwait(false);
            if (status != AdministrativeJournalStatus.Success)
                return new(AdministrativeModeExecutionStatus.Refused, "The prepared operation could not be persisted.", prepared.OperationId, JournalStatus: status);
            record = prepared;

            var pending = Advance(prepared, SubmissionPending);
            status = await _journal.SaveAsync(pending, prepared, cancellationToken).ConfigureAwait(false);
            if (status != AdministrativeJournalStatus.Success)
                return await FinishBeforeDispatchAsync(cancelled: false, "The submission intent could not be persisted.", status).ConfigureAwait(false);
            record = pending;
            retainOwnership = true;

            var finalCheck = await _provider.ObserveAsync(resolved, password, cancellationToken).ConfigureAwait(false);
            if (!Matches(preview, finalCheck) || !IsFresh(preview) ||
                !_coordinator.TryAuthorizeDispatch(request, ownership, cancellationToken))
            {
                var cancelled = cancellationToken.IsCancellationRequested || _coordinator.Inspect(request).CancellationRequested;
                return await FinishBeforeDispatchAsync(cancelled).ConfigureAwait(false);
            }

            // After authorization, keep waiting for the original provider call independent of user cancellation.
            outcome = AdministrativeExecutionOutcome.Unknown;
            var accepted = await _provider.ChangeModeAsync(resolved, password, preview.Mode, request.RequestedMode, drainSeconds)
                .ConfigureAwait(false);
            var verified = await _provider.ObserveAsync(resolved, password, CancellationToken.None).ConfigureAwait(false);
            if (!IsUsable(verified) || !AdministrativeTargetLock.SameIdentity(preview.Identity, verified!.Identity))
                return new(AdministrativeModeExecutionStatus.RecoveryRequired, "The provider returned, but the target and mode could not be independently verified.", pending.OperationId);

            var succeeded = accepted && verified.Mode == request.RequestedMode;
            var verifiedOutcome = succeeded ? AdministrativeExecutionOutcome.Completed : AdministrativeExecutionOutcome.Failed;
            var recovery = Advance(pending, OutcomeVerified) with
            {
                Outcome = verifiedOutcome,
                ObservedMode = verified.Mode,
                RestorationPending = verified.Mode != preview.Mode && verified.Mode != DatabaseAvailabilityMode.Normal
            };
            status = await SaveVerifiedAsync(recovery, pending).ConfigureAwait(false);
            if (status != AdministrativeJournalStatus.Success)
                return new(AdministrativeModeExecutionStatus.RecoveryRequired, "The verified result could not be fully persisted.",
                    pending.OperationId, verified.Mode, status);

            RecordAvailability(resolved, verified);
            outcome = verifiedOutcome;
            retainOwnership = false;
            return new(succeeded ? AdministrativeModeExecutionStatus.Completed : AdministrativeModeExecutionStatus.Failed,
                succeeded ? "The requested mode was verified." : accepted
                    ? "The database reported a different mode after the provider returned."
                    : "Firebird declined the non-forced shutdown.",
                pending.OperationId, verified.Mode);
        }
        catch (OperationCanceledException) when (outcome != AdministrativeExecutionOutcome.Unknown && cancellationToken.IsCancellationRequested)
        {
            return await FinishBeforeDispatchAsync(cancelled: true).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var message = FirebirdConnectionTester.SanitizeMessage(error.Message, password);
            if (record is not null && outcome != AdministrativeExecutionOutcome.Unknown)
                return await FinishBeforeDispatchAsync(cancelled: false, message).ConfigureAwait(false);
            return new(retainOwnership ? AdministrativeModeExecutionStatus.RecoveryRequired : AdministrativeModeExecutionStatus.Refused,
                message, record?.OperationId);
        }
        finally
        {
            preparation?.Dispose();
            _coordinator.TryRecordExecutionOutcome(request, ownership, retainOwnership ? AdministrativeExecutionOutcome.Unknown : outcome);
            if (!retainOwnership)
                _coordinator.TryReleaseExecutionAfterVerification(request, ownership);
            exclusion?.Dispose();
        }

        async Task<AdministrativeModeExecutionResult> FinishBeforeDispatchAsync(bool cancelled, string? reason = null,
            AdministrativeJournalStatus? journalStatus = null)
        {
            if (record is { } unsubmitted)
            {
                AdministrativeJournalStatus status;
                try
                {
                    if (unsubmitted.Phase == Prepared)
                        status = await _journal.SaveAsync(Advance(unsubmitted, Resolved), unsubmitted, CancellationToken.None)
                            .ConfigureAwait(false);
                    else
                    {
                        // This is the last verified mode before intent was written. This execution never dispatched.
                        var verified = Advance(unsubmitted, OutcomeVerified) with
                        {
                            ObservedMode = preview.Mode,
                            Outcome = AdministrativeExecutionOutcome.Failed
                        };
                        status = await SaveVerifiedAsync(verified, unsubmitted).ConfigureAwait(false);
                    }
                }
                catch (Exception) { status = AdministrativeJournalStatus.StorageFailure; }
                if (status != AdministrativeJournalStatus.Success)
                    return new(AdministrativeModeExecutionStatus.RecoveryRequired, "The unsubmitted intent could not be cleared.",
                        unsubmitted.OperationId, JournalStatus: status);
                retainOwnership = false;
            }
            return new(cancelled ? AdministrativeModeExecutionStatus.Cancelled : AdministrativeModeExecutionStatus.Refused,
                reason ?? (cancelled ? "Cancelled before provider dispatch." : "Preflight or approval changed before provider dispatch."),
                record?.OperationId, JournalStatus: journalStatus);
        }
    }

    private async Task<AdministrativeJournalStatus> SaveVerifiedAsync(AdministrativeRecoveryRecord verified,
        AdministrativeRecoveryRecord pending)
    {
        var status = await _journal.SaveAsync(verified, pending, CancellationToken.None).ConfigureAwait(false);
        return status != AdministrativeJournalStatus.Success || verified.RestorationPending ? status :
            await _journal.SaveAsync(Advance(verified, Resolved), verified, CancellationToken.None).ConfigureAwait(false);
    }

    private void RecordAvailability(ConnectionProfile target, AdministrativeModePreview preview) =>
        _coordinator.RecordAvailability(target, new(preview.Mode, DatabaseAvailabilitySource.Services, preview.ObservedAtUtc));

    private static bool IsUsable(AdministrativeModePreview? preview) =>
        preview is { Mode: >= DatabaseAvailabilityMode.Normal and <= DatabaseAvailabilityMode.FullShutdown } &&
        preview.Identity.IsUsable() && AdministrativeTargetLock.IsAbsoluteDatabasePath(preview.Identity.DatabasePath);

    private static bool IsFresh(AdministrativeModePreview preview) =>
        preview.ObservedAtUtc <= DateTimeOffset.UtcNow && DateTimeOffset.UtcNow - preview.ObservedAtUtc < TimeSpan.FromMinutes(5);

    private static bool Matches(AdministrativeModePreview approved, AdministrativeModePreview? observed) =>
        IsUsable(observed) && approved.Mode == observed!.Mode &&
        AdministrativeTargetLock.SameIdentity(approved.Identity, observed.Identity);

    private static AdministrativeRecoveryRecord Advance(AdministrativeRecoveryRecord record, AdministrativeRecoveryPhase phase)
    {
        var now = DateTimeOffset.UtcNow;
        return record with { Phase = phase, UpdatedAtUtc = now > record.UpdatedAtUtc ? now : record.UpdatedAtUtc.AddTicks(1) };
    }
}
