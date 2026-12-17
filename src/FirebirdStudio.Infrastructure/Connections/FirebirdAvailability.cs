using System.Data.Common;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using FirebirdSql.Data.Services;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Infrastructure.Connections;

internal static class FirebirdAvailability
{
    internal static DatabaseAvailabilityMode FromSql(int? mode) => mode switch
    {
        0 => DatabaseAvailabilityMode.Normal,
        1 => DatabaseAvailabilityMode.MultiUser,
        2 => DatabaseAvailabilityMode.SingleUser,
        3 => DatabaseAvailabilityMode.FullShutdown,
        _ => DatabaseAvailabilityMode.Unknown
    };

    internal static async Task<DatabaseAvailabilityObservation> ObserveAsync(DatabaseAvailabilitySource source,
        Func<Task<DatabaseAvailabilityMode>> read, CancellationToken token)
    {
        DatabaseAvailabilityMode mode;
        try
        {
            token.ThrowIfCancellationRequested();
            mode = await read().ConfigureAwait(false);
        }
        catch (Exception error) when (error is DbException or IOException or SocketException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException or TypeLoadException
            or DllNotFoundException or BadImageFormatException or MissingMemberException)
        {
            mode = DatabaseAvailabilityMode.Unknown;
        }
        token.ThrowIfCancellationRequested();
        return new(mode, source, DateTimeOffset.UtcNow);
    }

    internal static async Task<DatabaseAvailabilityMode> ReadServicesAsync(ConnectionProfile profile, string password, CancellationToken token) =>
        FromHeader(await ReadHeaderAsync(profile, password, token).ConfigureAwait(false));

    internal static async Task<IReadOnlyList<string>> ReadHeaderAsync(ConnectionProfile profile, string password, CancellationToken token)
    {
        var connectionString = FirebirdConnectionStringFactory.Build(profile, password, poolingOverride: false);
        var output = new List<string>();
        if (profile.ServerType != ConnectionServerType.Embedded)
        {
            var statistics = new FbStatistical(connectionString) { Options = FbStatisticalFlags.HeaderPages };
            statistics.ServiceOutput += (_, args) => output.Add(args.Message);
            await statistics.ExecuteAsync(token).ConfigureAwait(false);
        }
        else
        {
            // Use the same provider assembly and native entry-point cache as this engine's SQL connections.
            var assembly = FirebirdDbConnectionFactory.GetEmbeddedProviderAssembly(profile.ClientLibraryPath!);
            var type = assembly.GetType(typeof(FbStatistical).FullName!, throwOnError: true)!;
            var statistics = Activator.CreateInstance(type, connectionString)!;
            var options = type.GetProperty(nameof(FbStatistical.Options))!;
            options.SetValue(statistics, Enum.ToObject(options.PropertyType, (int)FbStatisticalFlags.HeaderPages));
            var collector = new ServiceOutput(output);
            var serviceOutput = type.GetEvent(nameof(FbStatistical.ServiceOutput))!;
            var append = typeof(ServiceOutput).GetMethod(nameof(ServiceOutput.Append))!;
            serviceOutput.AddEventHandler(statistics,
                Delegate.CreateDelegate(serviceOutput.EventHandlerType!, collector, append));
            var execute = type.GetMethod(nameof(FbStatistical.ExecuteAsync), [typeof(CancellationToken)])!;
            await ((Task)execute.Invoke(statistics, BindingFlags.DoNotWrapExceptions, null, [token], null)!)
                .ConfigureAwait(false);
        }
        return output;
    }

    private sealed class ServiceOutput(List<string> lines)
    {
        public void Append(object? sender, EventArgs args)
        {
            if (args.GetType().GetProperty("Message")?.GetValue(args) is string line)
                lines.Add(line);
        }
    }

    internal static DatabaseAvailabilityMode FromHeader(IEnumerable<string> output)
    {
        var lines = output.SelectMany(line => line.Split('\n')).Select(line => line.Trim()).ToArray();
        var header = FindUnique("Database header page information:", label: false);
        var pageSize = FindUnique("Page size", label: true);
        var ods = FindUnique("ODS version", label: true);
        var attributes = FindUnique("Attributes", label: true);
        var variableData = FindUnique("Variable header data:", label: false);
        var end = FindUnique("*END*", label: false);
        if (header < 0 || pageSize <= header || ods <= pageSize || attributes <= ods || variableData <= attributes ||
            end <= variableData || !int.TryParse(lines[pageSize]["Page size".Length..], NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var size) || size <= 0 ||
            !Version.TryParse(lines[ods]["ODS version".Length..].Trim(), out var version) || version.Major < 11)
            return DatabaseAvailabilityMode.Unknown;

        var value = lines[attributes]["Attributes".Length..].Trim();
        var mode = DatabaseAvailabilityMode.Normal;
        if (value.Length == 0)
            return mode;
        foreach (var attribute in value.Split(',', StringSplitOptions.TrimEntries))
        {
            var parsed = attribute.ToLowerInvariant() switch
            {
                "multi-user maintenance" => DatabaseAvailabilityMode.MultiUser,
                "single-user maintenance" => DatabaseAvailabilityMode.SingleUser,
                "full shutdown" => DatabaseAvailabilityMode.FullShutdown,
                "force write" or "no reserve" or "read only" => DatabaseAvailabilityMode.Normal,
                _ => DatabaseAvailabilityMode.Unknown
            };
            if (parsed == DatabaseAvailabilityMode.Unknown ||
                (parsed != DatabaseAvailabilityMode.Normal && mode != DatabaseAvailabilityMode.Normal))
                return DatabaseAvailabilityMode.Unknown;
            if (parsed != DatabaseAvailabilityMode.Normal)
                mode = parsed;
        }
        return mode;

        int FindUnique(string text, bool label)
        {
            var found = -1;
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (line.Equals(text, StringComparison.OrdinalIgnoreCase) ||
                    (label && line.Length > text.Length && char.IsWhiteSpace(line[text.Length]) &&
                     line.StartsWith(text, StringComparison.OrdinalIgnoreCase)))
                {
                    if (found >= 0)
                        return -1;
                    found = index;
                }
            }
            return found;
        }
    }
}
