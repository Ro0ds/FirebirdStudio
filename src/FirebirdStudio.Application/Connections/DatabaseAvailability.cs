namespace FirebirdStudio.Application.Connections;

public enum DatabaseAvailabilityMode { Unknown, Normal, MultiUser, SingleUser, FullShutdown }

public enum DatabaseAvailabilitySource { Sql, Services }

public sealed record DatabaseAvailabilityObservation(
    DatabaseAvailabilityMode Mode, DatabaseAvailabilitySource Source, DateTimeOffset ObservedAt)
{
    public bool IsStale(DateTimeOffset now, bool sqlSessionEnded) =>
        Mode != DatabaseAvailabilityMode.Unknown &&
        (now - ObservedAt >= TimeSpan.FromMinutes(5) || (Source == DatabaseAvailabilitySource.Sql && sqlSessionEnded));
}
