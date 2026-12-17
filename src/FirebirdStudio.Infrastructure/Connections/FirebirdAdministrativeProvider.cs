using System.Globalization;
using System.Reflection;
using FirebirdSql.Data.FirebirdClient;
using FirebirdSql.Data.Services;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Infrastructure.Connections;

internal interface IFirebirdAdministrativeProvider
{
    Task<AdministrativeModePreview?> ObserveAsync(ConnectionProfile profile, string password, CancellationToken token);
    Task<bool> ChangeModeAsync(ConnectionProfile profile, string password, DatabaseAvailabilityMode original,
        DatabaseAvailabilityMode requested, int drainSeconds);
}

internal sealed class FirebirdAdministrativeProvider : IFirebirdAdministrativeProvider
{
    public async Task<AdministrativeModePreview?> ObserveAsync(ConnectionProfile profile, string password, CancellationToken token)
    {
        var output = await FirebirdAvailability.ReadHeaderAsync(profile, password, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return ParseHeader(profile, output);
    }

    internal static AdministrativeModePreview? ParseHeader(ConnectionProfile profile, IReadOnlyList<string> output)
    {
        var mode = FirebirdAvailability.FromHeader(output);
        if (mode == DatabaseAvailabilityMode.Unknown)
            return null;

        var lines = output.SelectMany(line => line.Split('\n')).Select(line => line.Trim()).ToArray();
        var paths = lines.Where(line => line.StartsWith("Database \"", StringComparison.Ordinal) && line.EndsWith('"')).ToArray();
        var dates = Values("Creation date");
        var versions = Values("ODS version");
        var guids = Values("Database GUID:");
        if (paths.Length != 1 || dates.Length != 1 || versions.Length != 1 || guids.Length > 1 ||
            !Version.TryParse(versions[0], out var ods) ||
            !DateTime.TryParseExact(dates[0], "MMM d, yyyy H:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out var created))
            return null;

        Guid? guid = null;
        if (guids.Length == 1)
        {
            if (!Guid.TryParse(guids[0], out var value))
                return null;
            guid = value;
        }

        var identity = new AdministrativeDatabaseIdentity(paths[0]["Database \"".Length..^1], ods, created, guid);
        return identity.IsUsable() && AdministrativeTargetLock.IsAbsoluteDatabasePath(identity.DatabasePath)
            ? new(AdministrativeTargetLocator.Capture(profile), identity, mode, DateTimeOffset.UtcNow)
            : null;

        string[] Values(string label) => lines.Where(line => line.StartsWith(label, StringComparison.Ordinal) &&
            line.Length > label.Length && char.IsWhiteSpace(line[label.Length]))
            .Select(line => line[label.Length..].Trim()).ToArray();
    }

    public async Task<bool> ChangeModeAsync(ConnectionProfile profile, string password, DatabaseAvailabilityMode original,
        DatabaseAvailabilityMode requested, int drainSeconds)
    {
        var connectionString = FirebirdConnectionStringFactory.Build(profile, password, poolingOverride: false);
        var mode = requested switch
        {
            DatabaseAvailabilityMode.Normal => FbShutdownOnlineMode.Normal,
            DatabaseAvailabilityMode.MultiUser => FbShutdownOnlineMode.Multi,
            DatabaseAvailabilityMode.SingleUser => FbShutdownOnlineMode.Single,
            DatabaseAvailabilityMode.FullShutdown => FbShutdownOnlineMode.Full,
            _ => throw new ArgumentOutOfRangeException(nameof(requested))
        };
        var online = requested < original;
        try
        {
            if (profile.ServerType == ConnectionServerType.Embedded)
                await ChangeEmbeddedAsync(profile, connectionString, mode, online, drainSeconds).ConfigureAwait(false);
            else
            {
                var configuration = new FbConfiguration(connectionString);
                await (online ? configuration.DatabaseOnline2Async(mode, CancellationToken.None) :
                    configuration.DatabaseShutdown2Async(mode, FbShutdownType.AttachmentsShutdown, drainSeconds, CancellationToken.None))
                    .ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception error) when (!online && IsShutdownRejected(error))
        {
            return false;
        }
    }

    private static async Task ChangeEmbeddedAsync(ConnectionProfile profile, string connectionString, FbShutdownOnlineMode mode,
        bool online, int drainSeconds)
    {
        var assembly = FirebirdDbConnectionFactory.GetEmbeddedProviderAssembly(profile.ClientLibraryPath!);
        var type = assembly.GetType(typeof(FbConfiguration).FullName!, throwOnError: true)!;
        var modeType = assembly.GetType(typeof(FbShutdownOnlineMode).FullName!, throwOnError: true)!;
        var shutdownType = assembly.GetType(typeof(FbShutdownType).FullName!, throwOnError: true)!;
        var embeddedMode = Enum.ToObject(modeType, (int)mode);
        var method = online
            ? type.GetMethod(nameof(FbConfiguration.DatabaseOnline2Async), [modeType, typeof(CancellationToken)])!
            : type.GetMethod(nameof(FbConfiguration.DatabaseShutdown2Async), [modeType, shutdownType, typeof(int), typeof(CancellationToken)])!;
        object[] arguments = online
            ? [embeddedMode, CancellationToken.None]
            : [embeddedMode, Enum.ToObject(shutdownType, (int)FbShutdownType.AttachmentsShutdown), drainSeconds, CancellationToken.None];
        await ((Task)method.Invoke(Activator.CreateInstance(type, connectionString), BindingFlags.DoNotWrapExceptions,
            null, arguments, null)!).ConfigureAwait(false);
    }

    private static bool IsShutdownRejected(Exception error)
    {
        // isc_shutfail is reported after Firebird abandons its non-forced shutdown.
        const int shutdownFailed = 335544557;
        return error.GetType().FullName == typeof(FbException).FullName &&
            error.GetType().GetProperty(nameof(FbException.ErrorCode))?.GetValue(error) is shutdownFailed;
    }
}
