using System.Net;
using System.Security.Cryptography;
using System.Text;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Infrastructure.Connections;

internal static class AdministrativeTargetLock
{
    internal static IDisposable? TryAcquire(string directory, IReadOnlySet<string> keys)
    {
        var handles = new List<FileStream>();
        try
        {
            Directory.CreateDirectory(directory);
            foreach (var key in keys.Order(StringComparer.Ordinal))
            {
                var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".lock";
                handles.Add(new FileStream(Path.Combine(directory, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            return new Lease(handles);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            foreach (var handle in handles)
                handle.Dispose();
            return null;
        }
    }

    internal static HashSet<string> Keys(AdministrativeTargetLocator target, AdministrativeDatabaseIdentity? identity)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { LocatorKey(target, target.Database) };
        if (identity is { } evidence)
        {
            keys.Add(LocatorKey(target, evidence.DatabasePath));
            if (evidence.DatabaseGuid is { } guid)
                keys.Add($"guid:{guid:N}");
        }
        return keys;
    }

    internal static bool Conflicts(IReadOnlySet<string> keys, AdministrativeTargetLocator target, AdministrativeRecoveryRecord record)
    {
        if (Keys(record.Target, record.Identity).Overlaps(keys))
            return true;

        // A v1 alias has no stored header path. Its entire known endpoint is uncertain.
        return record.Identity is null && !IsAbsoluteDatabasePath(record.Target.Database) &&
            Host(record.Target) == Host(target) && (Host(target) == "local" || record.Target.Port == target.Port);
    }

    internal static bool SameIdentity(AdministrativeDatabaseIdentity first, AdministrativeDatabaseIdentity second) =>
        NormalizeDatabase(first.DatabasePath) == NormalizeDatabase(second.DatabasePath) && first.Ods == second.Ods &&
        first.CreationDate == second.CreationDate && first.DatabaseGuid == second.DatabaseGuid;

    internal static bool IsAbsoluteDatabasePath(string value) =>
        value.StartsWith('/') || IsWindowsPath(value);

    private static bool IsWindowsPath(string value) =>
        value.StartsWith("\\\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal) ||
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '/' or '\\';

    private static string NormalizeDatabase(string value) => IsWindowsPath(value)
        ? value.Replace('\\', '/').ToUpperInvariant()
        : value;

    private static string LocatorKey(AdministrativeTargetLocator target, string database)
    {
        var host = Host(target);
        return host == "local" && IsAbsoluteDatabasePath(database)
            ? $"local-file:{NormalizeDatabase(database)}"
            : $"endpoint:{host}:{target.Port}:{NormalizeDatabase(database)}";
    }

    private static string Host(AdministrativeTargetLocator target)
    {
        var host = (target.Host ?? "").Trim().TrimEnd('.').Trim('[', ']');
        if (target.Transport == ConnectionServerType.Embedded || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return "local";
        if (IPAddress.TryParse(host, out var address))
        {
            address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            return IPAddress.IsLoopback(address) ? "local" : $"ip:{address}";
        }
        return $"dns:{host.ToLowerInvariant()}";
    }

    private sealed class Lease(List<FileStream> handles) : IDisposable
    {
        public void Dispose()
        {
            foreach (var handle in handles)
                handle.Dispose();
        }
    }
}
