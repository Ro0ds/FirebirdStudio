using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;
using static FirebirdStudio.Application.Connections.AdministrativeRecoveryPhase;

namespace FirebirdStudio.Infrastructure.Connections;

public sealed class JsonAdministrativeRecoveryJournal : IAdministrativeRecoveryJournal
{
    private const int CurrentVersion = 2;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string _path;
    private readonly SemaphoreSlim _gate;

    public JsonAdministrativeRecoveryJournal(string? filePath = null)
    {
        if (filePath is null)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(appData))
                throw new InvalidOperationException("The operating system did not provide an application data directory.");
            filePath = Path.Combine(appData, "FirebirdStudio", "administrative-recovery.json");
        }

        _path = Path.GetFullPath(filePath);
        _gate = Gates.GetOrAdd(_path, _ => new SemaphoreSlim(1, 1));
    }

    public async Task<AdministrativeJournalReadResult> LoadUnresolvedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (status, records) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return new(status, records.Where(record => record.Phase != Resolved).ToArray());
        }
        finally { _gate.Release(); }
    }

    public async Task<AdministrativeJournalStatus> SaveAsync(AdministrativeRecoveryRecord record,
        AdministrativeRecoveryRecord? expected, CancellationToken cancellationToken = default)
    {
        if (!IsValid(record))
            return AdministrativeJournalStatus.InvalidRecord;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // Keep the lock file in place so competing processes always open the same lock.
            using var writerLock = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var (status, records) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (status != AdministrativeJournalStatus.Success)
                return status;

            var current = records.Find(item => item.OperationId == record.OperationId);
            if (current != expected)
                return AdministrativeJournalStatus.Conflict;
            if (current == record)
                return AdministrativeJournalStatus.Success;
            if (!CanSave(current, record))
                return AdministrativeJournalStatus.InvalidRecord;

            if (current is null)
                records.Add(record);
            else
                records[records.IndexOf(current)] = record;
            await WriteAsync(records, cancellationToken).ConfigureAwait(false);
            return AdministrativeJournalStatus.Success;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return AdministrativeJournalStatus.StorageFailure;
        }
        finally { _gate.Release(); }
    }

    private async Task<(AdministrativeJournalStatus Status, List<AdministrativeRecoveryRecord> Records)> ReadAsync(CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 16 * 1024, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(nameof(JournalFile.Version), out var element) ||
                element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var version))
                return (AdministrativeJournalStatus.Corrupt, []);
            if (version is not (1 or CurrentVersion))
                return (AdministrativeJournalStatus.UnsupportedVersion, []);

            var journal = root.Deserialize<JournalFile>(Options);
            if (journal?.Records is not { } records || records.Any(record => !IsValid(record) ||
                    (version == 1 && record.Identity is not null)) ||
                records.Select(record => record.OperationId).Distinct().Count() != records.Count)
                return (AdministrativeJournalStatus.Corrupt, []);
            return (AdministrativeJournalStatus.Success, records);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (AdministrativeJournalStatus.Success, []);
        }
        catch (JsonException)
        {
            return (AdministrativeJournalStatus.Corrupt, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (AdministrativeJournalStatus.StorageFailure, []);
        }
    }

    private async Task WriteAsync(List<AdministrativeRecoveryRecord> records, CancellationToken token)
    {
        var temporary = _path + $".{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
            {
                created = true;
                await JsonSerializer.SerializeAsync(stream, new JournalFile(CurrentVersion, records), Options, token)
                    .ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { if (created) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsValid(AdministrativeRecoveryRecord? record) =>
        record is { Target: { } target } && record.OperationId != Guid.Empty &&
        (record.Identity is null || record.Identity.IsUsable()) &&
        !string.IsNullOrWhiteSpace(target.Database) &&
        (target.Transport switch
        {
            ConnectionServerType.Remote => !string.IsNullOrWhiteSpace(target.Host) && target.Port is >= 1 and <= 65535 &&
                target.EmbeddedEngineVersion is null && target.ClientLibraryPath is null,
            ConnectionServerType.Embedded => target.Host is null && target.Port is null &&
                (!string.IsNullOrWhiteSpace(target.EmbeddedEngineVersion) || !string.IsNullOrWhiteSpace(target.ClientLibraryPath)),
            _ => false
        }) &&
        Enum.IsDefined(record.OriginalMode) && Enum.IsDefined(record.RequestedMode) &&
        record.RequestedMode != DatabaseAvailabilityMode.Unknown &&
        record.CreatedAtUtc != default && record.CreatedAtUtc.Offset == TimeSpan.Zero &&
        record.UpdatedAtUtc.Offset == TimeSpan.Zero && record.UpdatedAtUtc >= record.CreatedAtUtc &&
        (record.Phase switch
        {
            Prepared => record.ObservedMode is null && record.Outcome is null,
            SubmissionPending => record.ObservedMode is null or DatabaseAvailabilityMode.Unknown &&
                record.Outcome is null or AdministrativeExecutionOutcome.Unknown,
            OutcomeVerified => IsKnown(record.ObservedMode) && record.Outcome is { } outcome && Enum.IsDefined(outcome),
            Resolved => !record.RestorationPending && (record.ObservedMode is null && record.Outcome is null ||
                IsKnown(record.ObservedMode) && record.Outcome is { } resolvedOutcome && Enum.IsDefined(resolvedOutcome)),
            _ => false
        });

    private static bool IsKnown(DatabaseAvailabilityMode? mode) =>
        mode is { } value && value != DatabaseAvailabilityMode.Unknown && Enum.IsDefined(value);

    private static bool CanSave(AdministrativeRecoveryRecord? current, AdministrativeRecoveryRecord next)
    {
        if (current is null)
            return next.Phase == Prepared;
        return current.Target == next.Target && current.Identity == next.Identity && current.OriginalMode == next.OriginalMode &&
            current.RequestedMode == next.RequestedMode && current.CreatedAtUtc == next.CreatedAtUtc &&
            current.UpdatedAtUtc < next.UpdatedAtUtc &&
            (!current.RestorationPending || next.RestorationPending || next.Phase == Resolved) &&
            ((current.Phase, next.Phase) switch
            {
                (Prepared, SubmissionPending) or (SubmissionPending, OutcomeVerified) => true,
                (SubmissionPending, SubmissionPending) => (current.ObservedMode is null || next.ObservedMode == current.ObservedMode) &&
                    (current.Outcome is null || next.Outcome == current.Outcome),
                (Prepared or OutcomeVerified, Resolved) => next.ObservedMode == current.ObservedMode && next.Outcome == current.Outcome,
                _ => false
            });
    }

    private sealed record JournalFile(int Version, List<AdministrativeRecoveryRecord> Records);
}
