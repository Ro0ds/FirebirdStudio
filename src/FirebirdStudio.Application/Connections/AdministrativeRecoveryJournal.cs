using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Application.Connections;

public sealed record AdministrativeTargetLocator(ConnectionServerType Transport, string Database, string? Host, int? Port,
    string? EmbeddedEngineVersion, string? ClientLibraryPath)
{
    public static AdministrativeTargetLocator Capture(ConnectionProfile profile) =>
        profile.ServerType == ConnectionServerType.Embedded
            ? new(profile.ServerType, profile.Database, null, null, profile.EmbeddedEngineVersion, profile.ClientLibraryPath)
            : new(profile.ServerType, profile.Database, profile.Host, profile.Port, null, null);
}

public enum AdministrativeRecoveryPhase { Prepared, SubmissionPending, OutcomeVerified, Resolved }

/// <summary>Database header evidence. Paths and GUIDs can be shared by aliases and physical copies.</summary>
public sealed record AdministrativeDatabaseIdentity(string DatabasePath, Version Ods, DateTime CreationDate, Guid? DatabaseGuid)
{
    public bool IsUsable() => !string.IsNullOrWhiteSpace(DatabasePath) && Ods is { Major: >= 11 } &&
        CreationDate != default && DatabaseGuid != Guid.Empty && (Ods.Major < 13 || DatabaseGuid.HasValue);
}

public sealed record AdministrativeModePreview(AdministrativeTargetLocator Target, AdministrativeDatabaseIdentity Identity,
    DatabaseAvailabilityMode Mode, DateTimeOffset ObservedAtUtc);

public sealed record AdministrativeRecoveryRecord(Guid OperationId, AdministrativeTargetLocator Target,
    DatabaseAvailabilityMode OriginalMode, DatabaseAvailabilityMode RequestedMode, AdministrativeRecoveryPhase Phase,
    AdministrativeExecutionOutcome? Outcome, DatabaseAvailabilityMode? ObservedMode, bool RestorationPending,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc, AdministrativeDatabaseIdentity? Identity = null);

public enum AdministrativeJournalStatus { Success, Conflict, InvalidRecord, Corrupt, UnsupportedVersion, StorageFailure }

public sealed record AdministrativeJournalReadResult(AdministrativeJournalStatus Status,
    IReadOnlyList<AdministrativeRecoveryRecord> Unresolved);

public interface IAdministrativeRecoveryJournal
{
    Task<AdministrativeJournalReadResult> LoadUnresolvedAsync(CancellationToken cancellationToken = default);

    /// <summary>Uses a null expected record for creation and an exact previous record for updates.</summary>
    Task<AdministrativeJournalStatus> SaveAsync(AdministrativeRecoveryRecord record, AdministrativeRecoveryRecord? expected,
        CancellationToken cancellationToken = default);
}
