namespace FirebirdStudio.Application.Connections;

public enum GeneratorSyncStatus
{
    Ready,
    UpToDate,
    EmptyTable,
    Unresolved,
    UnsupportedColumn,
    OutOfRange,
    ReadFailed
}

public sealed record GeneratorSyncEntry(
    string Generator, string? Table, string? Column, long? Current, long? HighestId,
    long? Proposed, long? NextId, GeneratorSyncStatus Status, string? Details = null);

public sealed record GeneratorSyncPreview(bool IsSingleUser, IReadOnlyList<GeneratorSyncEntry> Entries);

public enum GeneratorSyncResult
{
    Applied,
    PreviewChanged,
    RequiresSingleUser,
    VerificationFailed
}
