using FirebirdStudio.Application.Connections;
using FirebirdStudio.Infrastructure.Connections;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class FirebirdAvailabilityTests
{
    [Theory]
    [InlineData(0, DatabaseAvailabilityMode.Normal)]
    [InlineData(1, DatabaseAvailabilityMode.MultiUser)]
    [InlineData(2, DatabaseAvailabilityMode.SingleUser)]
    [InlineData(3, DatabaseAvailabilityMode.FullShutdown)]
    [InlineData(4, DatabaseAvailabilityMode.Unknown)]
    [InlineData(-1, DatabaseAvailabilityMode.Unknown)]
    [InlineData(null, DatabaseAvailabilityMode.Unknown)]
    public void MapsSqlMode(int? value, DatabaseAvailabilityMode mode) => Assert.Equal(mode, FirebirdAvailability.FromSql(value));

    // Relevant lines from the DBM header probes, with database paths and timestamps omitted.
    [Theory]
    [InlineData("11.2", "", DatabaseAvailabilityMode.Normal)]
    [InlineData("12.0", "\t\tmulti-user maintenance", DatabaseAvailabilityMode.MultiUser)]
    [InlineData("13.0", "\t\tsingle-user maintenance", DatabaseAvailabilityMode.SingleUser)]
    [InlineData("13.1", "\t\tfull shutdown", DatabaseAvailabilityMode.FullShutdown)]
    [InlineData("13.1", "\t\tforce write, single-user maintenance, no reserve", DatabaseAvailabilityMode.SingleUser)]
    [InlineData("13.1", "\t\tforce write, read only", DatabaseAvailabilityMode.Normal)]
    [InlineData("13.1", "\t\tunrecognized attribute", DatabaseAvailabilityMode.Unknown)]
    [InlineData("13.1", "\t\tfull shutdown, single-user maintenance", DatabaseAvailabilityMode.Unknown)]
    [InlineData("13.1", "\t\tfull shutdown,", DatabaseAvailabilityMode.Unknown)]
    [InlineData("invalid", "", DatabaseAvailabilityMode.Unknown)]
    public void ParsesHeader(string ods, string attributes, DatabaseAvailabilityMode expected) =>
        Assert.Equal(expected, FirebirdAvailability.FromHeader(Header(ods, attributes)));

    [Fact]
    public void RejectsIncompleteOrDuplicateHeaders()
    {
        var header = Header("13.1", "");
        foreach (var line in header)
            Assert.Equal(DatabaseAvailabilityMode.Unknown, FirebirdAvailability.FromHeader(header.Where(value => value != line)));
        Assert.Equal(DatabaseAvailabilityMode.Unknown, FirebirdAvailability.FromHeader(header.Concat(header)));
    }

    [Fact]
    public async Task FailedObservationIsUnknownAndCancellationPropagates()
    {
        var observation = await FirebirdAvailability.ObserveAsync(DatabaseAvailabilitySource.Services,
            () => throw new IOException("Service failed"), TestContext.Current.CancellationToken);
        Assert.Equal(DatabaseAvailabilityMode.Unknown, observation.Mode);
        Assert.Equal(DatabaseAvailabilitySource.Services, observation.Source);
        Assert.NotEqual(default, observation.ObservedAt);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FirebirdAvailability.ObserveAsync(
            DatabaseAvailabilitySource.Services, () => throw new InvalidOperationException(), new CancellationToken(true)));
    }

    [Fact]
    public void DisconnectingMakesSqlObservationStaleWithoutChangingTheMode()
    {
        var now = DateTimeOffset.UtcNow;
        var sql = new DatabaseAvailabilityObservation(DatabaseAvailabilityMode.Normal, DatabaseAvailabilitySource.Sql, now);
        Assert.True(sql.IsStale(now, sqlSessionEnded: true));
        Assert.Equal(DatabaseAvailabilityMode.Normal, sql.Mode);
        var services = sql with { Source = DatabaseAvailabilitySource.Services };
        Assert.False(services.IsStale(now, sqlSessionEnded: true));
        Assert.True(services.IsStale(now.AddMinutes(5), sqlSessionEnded: false));
    }

    private static string[] Header(string ods, string attributes) =>
    [
        "Database header page information:",
        "\tPage size\t\t4096",
        $"\tODS version\t\t{ods}",
        $"\tAttributes{attributes}",
        "    Variable header data:",
        "\t*END*"
    ];
}
