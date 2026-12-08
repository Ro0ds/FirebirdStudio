using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class MigrationTargetMatcherTests
{
    [Fact]
    public void MatchesSameProfileAndLocalEmbeddedDatabase()
    {
        var target = new ConnectionProfile
        {
            ServerType = ConnectionServerType.Embedded,
            Database = "C:/data/example.fdb"
        };
        var sameDatabase = new ConnectionProfile
        {
            ServerType = ConnectionServerType.Remote,
            Host = "localhost",
            Database = "C:/data/example.fdb"
        };
        Assert.True(MigrationTargetMatcher.Matches(target, target));
        Assert.True(MigrationTargetMatcher.Matches(target, sameDatabase));
        Assert.False(MigrationTargetMatcher.Matches(target, sameDatabase with { Host = "remote-host" }));
    }

    [Fact]
    public void DistinguishesDifferentRemoteServersAndPorts()
    {
        var target = new ConnectionProfile { Host = "server", Port = 3050, Database = "database_alias" };
        Assert.True(MigrationTargetMatcher.Matches(target, new ConnectionProfile
            { Host = "SERVER", Port = 3050, Database = "database_alias" }));
        Assert.False(MigrationTargetMatcher.Matches(target, new ConnectionProfile
            { Host = "server", Port = 3051, Database = "database_alias" }));
    }
}
