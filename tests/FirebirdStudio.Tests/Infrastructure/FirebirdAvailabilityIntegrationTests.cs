using System.Globalization;
using FirebirdSql.Data.FirebirdClient;
using FirebirdSql.Data.Services;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Infrastructure.Connections;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class FirebirdAvailabilityIntegrationTests
{
    public static bool HasTcpFixture => Environment.GetEnvironmentVariable("FIREBIRD_TEST_VERSION") is not null;
    public static bool HasEmbeddedFixture => File.Exists(Environment.GetEnvironmentVariable("FIREBIRD_TEST_CLIENT_LIBRARY"));

    [Fact(Skip = "Set FIREBIRD_TEST_VERSION to use a disposable TCP server.", SkipUnless = nameof(HasTcpFixture))]
    [Trait("Category", "FirebirdIntegration")]
    public Task ReadsModesOverTcp() => VerifyAsync(embedded: false);

    [Fact(Skip = "Set FIREBIRD_TEST_CLIENT_LIBRARY to use a disposable embedded database.", SkipUnless = nameof(HasEmbeddedFixture))]
    [Trait("Category", "FirebirdIntegration")]
    public Task ReadsModesOverEmbedded() => VerifyAsync(embedded: true);

    private static async Task VerifyAsync(bool embedded)
    {
        var token = TestContext.Current.CancellationToken;
        var databaseName = $"studio-availability-{Guid.NewGuid():N}.fdb";
        var directory = embedded ? Path.GetTempPath() : Environment.GetEnvironmentVariable("FIREBIRD_TEST_DIRECTORY")!;
        var separator = directory.StartsWith('/') ? "/" : "\\";
        var profile = new ConnectionProfile
        {
            Name = "Disposable availability test",
            Database = directory.TrimEnd('/', '\\') + separator + databaseName,
            ServerType = embedded ? ConnectionServerType.Embedded : ConnectionServerType.Remote,
            ClientLibraryPath = embedded ? Environment.GetEnvironmentVariable("FIREBIRD_TEST_CLIENT_LIBRARY") : null,
            Host = embedded ? string.Empty : Environment.GetEnvironmentVariable("FIREBIRD_TEST_HOST") ?? "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("FIREBIRD_TEST_PORT") ?? "3050", CultureInfo.InvariantCulture),
            UserName = Environment.GetEnvironmentVariable("FIREBIRD_TEST_USER") ?? "SYSDBA",
            Pooling = false
        };
        var password = embedded ? "masterkey" : Environment.GetEnvironmentVariable("FIREBIRD_TEST_PASSWORD")!;
        await FirebirdDatabaseCreator.CreateAsync(profile, password, token);
        var connectionString = FirebirdConnectionStringFactory.Build(profile, password);
        var configuration = new FbConfiguration(connectionString);
        var inMaintenance = false;
        try
        {
            await using var manager = new FirebirdSessionManager();
            await Verify(DatabaseAvailabilityMode.Normal, sqlSupported: true);
            await Change(FbShutdownOnlineMode.Multi, DatabaseAvailabilityMode.MultiUser);
            await Change(FbShutdownOnlineMode.Single, DatabaseAvailabilityMode.SingleUser);
            await Change(FbShutdownOnlineMode.Full, DatabaseAvailabilityMode.FullShutdown, sqlSupported: false);
            await configuration.DatabaseOnline2Async(FbShutdownOnlineMode.Normal, token);
            inMaintenance = false;
            await Verify(DatabaseAvailabilityMode.Normal, sqlSupported: true);

            async Task Change(FbShutdownOnlineMode mode, DatabaseAvailabilityMode expected, bool sqlSupported = true)
            {
                await configuration.DatabaseShutdown2Async(mode, FbShutdownType.AttachmentsShutdown, 0, token);
                inMaintenance = true;
                await Verify(expected, sqlSupported);
            }

            async Task Verify(DatabaseAvailabilityMode expected, bool sqlSupported)
            {
                var observed = await manager.ObserveAvailabilityAsync(profile, password, token);
                Assert.Equal(DatabaseAvailabilitySource.Services, observed.Source);
                Assert.Equal(expected, observed.Mode);
                Assert.Empty(manager.GetActiveSessions());
                var login = await manager.ConnectAsync(profile, password, token);
                if (!sqlSupported)
                {
                    Assert.False(login.Succeeded);
                    return;
                }
                Assert.True(login.Succeeded, login.Message);
                var sql = await manager.ObserveAvailabilityAsync(Assert.IsType<ConnectionSessionInfo>(login.Session), token);
                Assert.Equal((expected, DatabaseAvailabilitySource.Sql), (sql.Mode, sql.Source));
                await manager.DisconnectAsync(profile.Id, token);
            }
        }
        finally
        {
            // Restore only this disposable fixture if a test assertion interrupts the mode sequence.
            if (inMaintenance)
                await configuration.DatabaseOnline2Async(FbShutdownOnlineMode.Normal, CancellationToken.None);
            if (embedded)
                File.Delete(profile.Database);
            else
                FbConnection.DropDatabase(connectionString);
        }
    }
}
