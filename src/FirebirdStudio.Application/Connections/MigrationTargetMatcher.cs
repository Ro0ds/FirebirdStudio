using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Application.Connections;

public static class MigrationTargetMatcher
{
    public static bool Matches(ConnectionProfile target, ConnectionProfile candidate) =>
        target.Id == candidate.Id || MatchesDatabaseTarget(target, candidate);

    internal static bool MatchesDatabaseTarget(ConnectionProfile target, ConnectionProfile candidate)
    {
        var localTarget = IsLocal(target);
        var localCandidate = IsLocal(candidate);
        var comparison = OperatingSystem.IsWindows() && localTarget && localCandidate
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(target.Database.Replace('\\', '/'), candidate.Database.Replace('\\', '/'), comparison))
            return false;
        if (target.ServerType == ConnectionServerType.Embedded || candidate.ServerType == ConnectionServerType.Embedded)
            return localTarget && localCandidate;
        return target.Port == candidate.Port && (localTarget && localCandidate ||
            string.Equals(target.Host, candidate.Host, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLocal(ConnectionProfile profile) =>
        profile.ServerType == ConnectionServerType.Embedded ||
        profile.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        profile.Host is "127.0.0.1" or "::1";
}
