using System.Globalization;
using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Core.Connections;
using FirebirdStudio.Core.Database;
using FirebirdStudio.Infrastructure.Connections;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class FirebirdTcpIntegrationTests
{
    private const int FirebirdOperationCancelled = 335544794;

    public static bool IsEnabled =>
        Environment.GetEnvironmentVariable("FIREBIRD_TEST_VERSION") is not null;

    [Fact(Skip = "Set FIREBIRD_TEST_VERSION to run against a dedicated TCP/IP server.",
        SkipUnless = nameof(IsEnabled))]
    [Trait("Category", "FirebirdIntegration")]
    public async Task ExercisesRealServerOverTcp()
    {
        var version = GetRequiredSetting("FIREBIRD_TEST_VERSION");
        Assert.Contains(version, new[] { "5.0", "4.0", "3.0", "2.5" });
        var directory = GetRequiredSetting("FIREBIRD_TEST_DIRECTORY");
        // Interpret the directory using the server's conventions, including when
        // the test runner and Firebird server are on different operating systems.
        var absoluteWindowsPath = directory.StartsWith(@"\\", StringComparison.Ordinal) ||
            (directory.Length >= 3 && char.IsAsciiLetter(directory[0]) &&
                directory[1] == ':' && directory[2] is '\\' or '/');
        Assert.True(directory.StartsWith('/') || absoluteWindowsPath,
            "FIREBIRD_TEST_DIRECTORY must be an absolute path on the Firebird server.");
        var separator = directory.Contains('/') ? '/' : '\\';
        var profile = new ConnectionProfile
        {
            Name = "Firebird Studio TCP integration",
            ServerType = ConnectionServerType.Remote,
            Host = Environment.GetEnvironmentVariable("FIREBIRD_TEST_HOST") ?? "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("FIREBIRD_TEST_PORT") ?? "3050",
                CultureInfo.InvariantCulture),
            UserName = Environment.GetEnvironmentVariable("FIREBIRD_TEST_USER") ?? "SYSDBA",
            Database = $"{directory.TrimEnd('/', '\\')}{separator}studio-it-{Guid.NewGuid():N}.fdb",
            Pooling = false
        };
        var password = GetRequiredSetting("FIREBIRD_TEST_PASSWORD");
        var connectionString = FirebirdConnectionStringFactory.Build(profile, password);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;

        await FirebirdDatabaseCreator.CreateAsync(profile, password, ct);
        try
        {
            await using var sessions = new FirebirdSessionManager();
            var session = await sessions.ConnectAsync(profile, password, ct);
            Assert.True(session.Succeeded, session.Message);
            Assert.NotNull(session.Session);
            Assert.Matches($@"\bV{Regex.Escape(version)}\.", session.Session.ServerVersion);
            TestContext.Current.TestOutputHelper?.WriteLine(session.Session.ServerVersion);
            Assert.Equal(profile.Id, Assert.Single(sessions.GetActiveSessions()).ProfileId);

            Task<SqlExecutionResult> Execute(string sql, IReadOnlyDictionary<string, object?>? parameters = null) =>
                sessions.ExecuteSqlAsync(profile.Id, sql, ct, parameters);

            await Execute("CREATE TABLE STUDIO_IT (ID INTEGER NOT NULL PRIMARY KEY, LABEL VARCHAR(40))");
            await Execute("CREATE EXCEPTION STUDIO_IT_FAILURE 'forced integration rollback'");

            var categories = await sessions.GetMetadataAsync(profile.Id, ct);
            Assert.Equal(1L, Assert.Single(categories, item => item.Name == "Tables").TotalObjectCount);
            Assert.Equal(0L, Assert.Single(categories, item => item.Name == "Views").TotalObjectCount);
            var systemCategory = Assert.Single(categories, item => item.Name == DatabaseMetadataObject.SystemTablesKind);
            Assert.True(systemCategory.TotalObjectCount > 1);
            Assert.NotNull(systemCategory.Children);
            Assert.Empty(systemCategory.Children);
            var firstSystemPage = await sessions.GetMetadataPageAsync(profile.Id, systemCategory.Name, 0, 1, ct);
            Assert.Single(firstSystemPage, item => item.Kind == DatabaseMetadataObject.SystemTablesKind);
            Assert.Contains(firstSystemPage, item => item.Kind == "__LoadMore");

            await Execute("CREATE VIEW STUDIO_IT_VIEW AS SELECT ID FROM STUDIO_IT");
            categories = await sessions.GetMetadataAsync(profile.Id, ct);
            Assert.Equal(1L, Assert.Single(categories, item => item.Name == "Views").TotalObjectCount);
            foreach (var category in categories)
            {
                var completePage = await sessions.GetMetadataPageAsync(profile.Id, category.Name, 0, 200, ct);
                Assert.DoesNotContain(completePage, item => item.Kind == "__LoadMore");
                Assert.Equal((long)completePage.Count, category.TotalObjectCount);
            }

            var tables = await sessions.GetMetadataPageAsync(profile.Id, "Tables", 0, 20, ct);
            Assert.Contains(tables, item => item.Name == "STUDIO_IT");
            var search = await sessions.SearchMetadataAsync(profile.Id, "studio_it", ct, "Tables");
            Assert.Equal("STUDIO_IT", Assert.Single(search).Name);
            var systemTables = await sessions.SearchMetadataAsync(profile.Id, "rdb$relations", ct,
                DatabaseMetadataObject.SystemTablesKind);
            Assert.Contains(systemTables, item => item.Name == "RDB$RELATIONS");
            var details = await sessions.GetMetadataObjectDetailsAsync(profile.Id, "Tables", "STUDIO_IT", ct);
            var columns = details.Where(item => item.Kind == "Column").ToArray();
            Assert.Equal(new[] { "ID", "LABEL" }, columns.Select(item => item.Name));
            var constraints = Assert.Single(details, item => item.Kind == "Constraint group").Children;
            Assert.NotNull(constraints);
            var ddl = FirebirdDdlPreview.BuildTableDdl("STUDIO_IT", columns, constraints);
            Assert.Contains("CREATE TABLE", ddl);
            Assert.Contains("PRIMARY KEY", ddl);

            await Execute("INSERT INTO STUDIO_IT (ID, LABEL) VALUES (@id, @label)",
                new Dictionary<string, object?> { ["id"] = 7, ["label"] = "ação" });

            await using var observer = new FbConnection(connectionString);
            await observer.OpenAsync(ct);
            Assert.Equal("ação", await ReadLabelAsync(observer, 7, ct));

            var error = await Assert.ThrowsAsync<FbException>(() => Execute(
                """
                EXECUTE BLOCK AS
                BEGIN
                    INSERT INTO STUDIO_IT (ID, LABEL) VALUES (8, 'rolled back');
                    EXCEPTION STUDIO_IT_FAILURE;
                END
                """));
            Assert.Contains("forced integration rollback", error.Message);
            Assert.Null(await ReadLabelAsync(observer, 8, ct));

            await VerifyRunningCancellationAsync(sessions, profile.Id, observer, ct);
            var result = await Execute("SELECT LABEL FROM STUDIO_IT WHERE ID = @id",
                new Dictionary<string, object?> { ["id"] = 7 });
            Assert.Equal("ação", Assert.Single(Assert.Single(result.Rows)));
            await VerifySqlResultPagesAsync(sessions, session.Session, ct);
            await VerifyLegacyTableTextAsync(sessions, session.Session, ct);
            await VerifyRoutineMetadataAsync(sessions, session.Session, ct);
            await VerifySqlScriptAsync(sessions, session.Session, ct);
            await VerifyManualTransactionsAsync(sessions, session.Session, ct);
            await sessions.DisconnectAsync(profile.Id, ct);
            Assert.Empty(sessions.GetActiveSessions());
        }
        finally
        {
            FbConnection.DropDatabase(connectionString);
        }
    }

    public static bool HasEmbeddedClient =>
        File.Exists(Environment.GetEnvironmentVariable("FIREBIRD_TEST_CLIENT_LIBRARY"));

    [Fact(Skip = "Set FIREBIRD_TEST_CLIENT_LIBRARY to run against an embedded engine.",
        SkipUnless = nameof(HasEmbeddedClient))]
    [Trait("Category", "FirebirdIntegration")]
    public async Task ReadsSqlResultPagesOverEmbeddedFirebird()
    {
        var ct = TestContext.Current.CancellationToken;
        var profile = new ConnectionProfile
        {
            Name = "Embedded SQL pagination",
            Database = Path.Combine(Path.GetTempPath(), $"studio-pages-{Guid.NewGuid():N}.fdb"),
            ServerType = ConnectionServerType.Embedded,
            ClientLibraryPath = GetRequiredSetting("FIREBIRD_TEST_CLIENT_LIBRARY"),
            Pooling = false
        };
        const string password = "masterkey";
        await FirebirdDatabaseCreator.CreateAsync(profile, password, ct);
        try
        {
            await using var sessions = new FirebirdSessionManager();
            var connected = await sessions.ConnectAsync(profile, password, ct);
            Assert.True(connected.Succeeded, connected.Message);
            Assert.NotNull(connected.Session);
            await VerifySqlResultPagesAsync(sessions, connected.Session, ct);
            await VerifyBlobPreviewsAsync(sessions, connected.Session, ct);
            await VerifyRoutineMetadataAsync(sessions, connected.Session, ct);
            await VerifySqlScriptAsync(sessions, connected.Session, ct);
            await VerifyTableFiltersAsync(sessions, connected.Session, ct);
            await VerifyLegacyTableTextAsync(sessions, connected.Session, ct);
            await VerifyTableRecordsAsync(sessions, connected.Session, ct);
            await VerifyManualTransactionsAsync(sessions, connected.Session, ct);

            using var closeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await using var pending = await sessions.OpenEditorTransactionAsync(connected.Session, closeTimeout.Token);
            await pending.ExecuteAsync("INSERT INTO STUDIO_TX_TEST (ID) VALUES (4)", null, closeTimeout.Token);
            var firstPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reading = sessions.ReadSqlPagesAsync(connected.Session,
                "SELECT RDB$RELATION_NAME FROM RDB$RELATIONS", null, 1, async (_, token) =>
                {
                    firstPage.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    return true;
                }, closeTimeout.Token);
            await firstPage.Task.WaitAsync(closeTimeout.Token);
            await sessions.DisconnectAsync(profile.Id, closeTimeout.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            Assert.Empty(sessions.GetActiveSessions());
            Assert.False(pending.IsOpen);
            Assert.True((await sessions.ConnectAsync(profile, password, closeTimeout.Token)).Succeeded);
            var rows = await sessions.ExecuteSqlAsync(profile.Id, "SELECT ID FROM STUDIO_TX_TEST ORDER BY ID", closeTimeout.Token);
            Assert.Equal(new[] { "1", "2" }, rows.Rows.Select(row => Assert.Single(row)));
        }
        finally
        {
            FbConnection.DropDatabase(FirebirdConnectionStringFactory.Build(profile, password));
        }
    }

    [Fact(Skip = "Set FIREBIRD_TEST_CLIENT_LIBRARY to an embedded client library.",
        SkipUnless = nameof(HasEmbeddedClient))]
    [Trait("Category", "FirebirdIntegration")]
    public async Task GeneratesAndAppliesSchemaMigrationOverEmbeddedFirebird()
    {
        const string password = "masterkey";
        var token = TestContext.Current.CancellationToken;
        var client = GetRequiredSetting("FIREBIRD_TEST_CLIENT_LIBRARY");
        ConnectionProfile Profile(string name) => new()
        {
            Name = name,
            Database = Path.Combine(Path.GetTempPath(), $"studio-schema-{Guid.NewGuid():N}.fdb"),
            ServerType = ConnectionServerType.Embedded,
            ClientLibraryPath = client,
            Pooling = false
        };
        var source = Profile("Schema source");
        var target = Profile("Schema target");
        var created = new List<ConnectionProfile>();
        try
        {
            foreach (var profile in new[] { source, target })
            {
                await FirebirdDatabaseCreator.CreateAsync(profile, password, token);
                created.Add(profile);
            }

            await using var sessions = new FirebirdSessionManager();
            async Task<ConnectionSessionInfo> Connect(ConnectionProfile profile)
            {
                var result = await sessions.ConnectAsync(profile, password, token);
                Assert.True(result.Succeeded, result.Message);
                return Assert.IsType<ConnectionSessionInfo>(result.Session);
            }
            var from = await Connect(source);
            var to = await Connect(target);
            Task Execute(ConnectionSessionInfo session, string sql) =>
                sessions.ExecuteSqlAsync(session.ProfileId, sql, token);

            await Execute(from, "CREATE TABLE PARENT (ID INTEGER NOT NULL CONSTRAINT PK_PARENT PRIMARY KEY)");
            await Execute(from, """
                CREATE TABLE CHILD (ID INTEGER, PARENT_ID INTEGER, LABEL VARCHAR(20) CHARACTER SET UTF8 DEFAULT 'ok',
                  CONSTRAINT FK_PARENT FOREIGN KEY (PARENT_ID) REFERENCES PARENT (ID),
                  CONSTRAINT CK_CHILD CHECK (ID >= 0))
                """);
            await Execute(from, "CREATE TABLE EXISTING (ID INTEGER, \"An extra\" INTEGER)");
            await Execute(to, "CREATE TABLE EXISTING (ID INTEGER, KEEP_ME INTEGER)");
            await Execute(from, "CREATE TABLE EMPRESA (COD_EMP INTEGER NOT NULL)");
            await Execute(to, "CREATE TABLE EMPRESA (COD_EMP INTEGER)");
            await Execute(to, "INSERT INTO EMPRESA (COD_EMP) VALUES (1)");
            await Execute(from, "CREATE TABLE PARENT_EXISTING (ID INTEGER NOT NULL CONSTRAINT PK_EXISTING PRIMARY KEY)");
            await Execute(to, "CREATE TABLE PARENT_EXISTING (ID INTEGER NOT NULL)");
            await Execute(from, """
                CREATE TABLE CHILD_EXISTING (ID INTEGER,
                  CONSTRAINT FK_EXISTING FOREIGN KEY (ID) REFERENCES PARENT_EXISTING (ID))
                """);
            await Execute(to, "CREATE TABLE CHILD_EXISTING (ID INTEGER)");
            await Execute(from, "CREATE UNIQUE INDEX IX_UNIQUE_EXISTING ON CHILD_EXISTING (ID)");
            await Execute(from, "CREATE INDEX IX_EXPRESSION_EXISTING ON CHILD_EXISTING COMPUTED BY (COALESCE(ID, 0))");
            await Execute(from, "CREATE VIEW Z_BASE AS SELECT ID FROM CHILD");
            await Execute(from, "CREATE VIEW A_DEPENDENT AS SELECT ID FROM Z_BASE");
            await Execute(from, "CREATE EXCEPTION EX_NEW _NONE x'4AE120657869737465'");
            const string createProcedure = "CREATE PROCEDURE P_SCHEMA (P INTEGER) RETURNS (R INTEGER) AS BEGIN /* literal marker /* */ IF (P < 0) THEN EXCEPTION EX_NEW; R = P; SUSPEND; END";
            await Execute(from, createProcedure);
            await Execute(from, "COMMENT ON PARAMETER P_SCHEMA.P IS 'Input parameter'");
            await Execute(from, "CREATE VIEW TRIBUTOSPAGOS AS SELECT (SELECT R FROM /* dependency */ P_SCHEMA(1)) AS R FROM RDB$DATABASE");
            await Execute(from, "CREATE VIEW Z_TRIBUTOS_REPORT AS SELECT R FROM TRIBUTOSPAGOS");
            await Execute(from, "CREATE TRIGGER TR_SCHEMA FOR CHILD ACTIVE BEFORE INSERT POSITION 0 AS BEGIN NEW.ID = COALESCE(NEW.ID, 0); END");
            await Execute(from, "CREATE GENERATOR GEN_SCHEMA");
            await Execute(from, "CREATE EXCEPTION EX_SCHEMA 'source message'");
            await Execute(to, "CREATE EXCEPTION EX_SCHEMA 'target message'");
            await Execute(from, "CREATE DESCENDING INDEX IX_SCHEMA ON CHILD (LABEL, ID)");
            await Execute(from, "CREATE GENERATOR GEN_SHARED");
            await Execute(to, "CREATE GENERATOR GEN_SHARED");
            await Execute(to, "SET GENERATOR GEN_SHARED TO 42");
            var generatorInfo = Assert.Single(await sessions.GetMetadataObjectDetailsAsync(
                to.ProfileId, "Generators", "GEN_SHARED", token));
            Assert.Equal(("Generator value", "GEN_SHARED", "42"),
                (generatorInfo.Kind, generatorInfo.ParentName, generatorInfo.Details));
            Assert.Equal("42", Assert.Single(await sessions.GetMetadataObjectDetailsAsync(
                to.ProfileId, "Generators", "GEN_SHARED", token)).Details);
            const string optionalProcedure = """
                CREATE PROCEDURE P_OPTIONAL (A INTEGER = NULL, B INTEGER = NULL, C INTEGER = NULL,
                  D INTEGER = NULL, E INTEGER = NULL, F INTEGER = NULL, G INTEGER = 0)
                AS BEGIN EXIT; END
                """;
            await Execute(from, optionalProcedure);
            await Execute(to, optionalProcedure);

            var sourceSchema = await sessions.GetSchemaSnapshotAsync(from, token);
            var targetSchema = await sessions.GetSchemaSnapshotAsync(to, token);
            Assert.Contains(sourceSchema.OtherObjects, item =>
                item.Kind == SchemaObject.ProcedureParameterComment &&
                item.Name == "\"P_SCHEMA\".\"P\"" && item.Definition == "Input parameter");
            var optional = Assert.Single(targetSchema.OtherObjects, item => item.Name == "\"P_OPTIONAL\"");
            Assert.Equal(7, optional.InputCount);
            Assert.Equal(0, optional.RequiredInputCount);
            var optionalCaller = new SchemaCatalogObject(SchemaObject.Procedure, "\"P_OPTIONAL_CALL\"", "Optional call")
            {
                CreateSql = "CREATE PROCEDURE P_OPTIONAL_CALL AS BEGIN EXECUTE PROCEDURE P_OPTIONAL (1, 2, 3, 4, 5, 6); END"
            };
            var optionalComparison = FirebirdSchemaComparison.Compare(sourceSchema with
                { OtherObjects = [.. sourceSchema.OtherObjects, optionalCaller] }, targetSchema);
            Assert.NotNull(Assert.Single(optionalComparison.Differences, item => item.Name == optionalCaller.Name).Sql);
            await Execute(to, optionalCaller.CreateSql!);
            await Execute(to, "DROP PROCEDURE P_OPTIONAL_CALL");
            var incompatibleCall = new SchemaCatalogObject(SchemaObject.Procedure, "\"P_INVALID_CALL\"", "Mismatched call")
            {
                CreateSql = "CREATE PROCEDURE P_INVALID_CALL AS BEGIN EXECUTE PROCEDURE P_SCHEMA (1, 2); END"
            };
            var withIncompatibleCall = sourceSchema with { OtherObjects = [.. sourceSchema.OtherObjects, incompatibleCall] };
            var blockedCall = Assert.Single(FirebirdSchemaComparison.Compare(withIncompatibleCall, targetSchema).Differences,
                item => item.Name == incompatibleCall.Name);
            Assert.Null(blockedCall.Sql);
            Assert.Equal(new SchemaDependency(SchemaObject.Procedure, "\"P_SCHEMA\"", Arguments: 2,
                    RequiredArguments: 1, MaximumArguments: 1),
                Assert.Single(blockedCall.BlockingDependencies));
            var generatorCategory = Assert.Single(await sessions.GetMetadataAsync(from.ProfileId, token),
                item => item.Name == "Generators");
            Assert.Equal(2L, generatorCategory.TotalObjectCount);
            Assert.Contains(await sessions.GetMetadataPageAsync(from.ProfileId, "Generators", 0, 200, token),
                item => item.Name == "GEN_SCHEMA");
            Assert.Single(await sessions.SearchMetadataAsync(from.ProfileId, "GEN_SCHEMA", token, "Generators"));
            var sourceWithoutProcedureDdl = sourceSchema with
            {
                OtherObjects = sourceSchema.OtherObjects.Select(item => item.Kind == SchemaObject.Procedure
                    ? item with { CreateSql = null } : item).ToArray()
            };
            var comparison = FirebirdSchemaComparison.Compare(sourceWithoutProcedureDdl, targetSchema);
            var view = Assert.Single(comparison.Differences, item => item.Name == "TRIBUTOSPAGOS");
            Assert.Equal(new SchemaDependency(SchemaObject.Procedure, "\"P_SCHEMA\""), Assert.Single(view.BlockingDependencies));
            var dependentView = Assert.Single(comparison.Differences, item => item.Name == "Z_TRIBUTOS_REPORT");
            Assert.Equal(new SchemaDependency(SchemaObject.View, "TRIBUTOSPAGOS"), Assert.Single(dependentView.BlockingDependencies));
            Assert.DoesNotContain("TRIBUTOSPAGOS", comparison.MigrationSql);
            Assert.DoesNotContain("Z_TRIBUTOS_REPORT", comparison.MigrationSql);
            // Match databases whose dependency catalog omits the procedure used inside a scalar subquery.
            var withoutCatalogEntry = sourceWithoutProcedureDdl with
            {
                Relations = sourceSchema.Relations.Select(item => item.Name == "TRIBUTOSPAGOS"
                    ? item with { RequiredProcedures = [] }
                    : item).ToArray()
            };
            var fallback = FirebirdSchemaComparison.Compare(withoutCatalogEntry, targetSchema);
            var fallbackView = Assert.Single(fallback.Differences, item => item.Name == "TRIBUTOSPAGOS");
            Assert.Equal(view.BlockingDependencies, fallbackView.BlockingDependencies);
            Assert.DoesNotContain("TRIBUTOSPAGOS", fallback.MigrationSql);
            Assert.Contains("ADD \"An extra\"", comparison.MigrationSql);
            Assert.Contains("ADD CONSTRAINT \"FK_PARENT\"", comparison.MigrationSql);
            Assert.Contains("ADD CONSTRAINT \"CK_CHILD\"", comparison.MigrationSql);
            var primary = comparison.MigrationSql.IndexOf("ADD CONSTRAINT \"PK_EXISTING\"", StringComparison.Ordinal);
            var foreign = comparison.MigrationSql.IndexOf("ADD CONSTRAINT \"FK_EXISTING\"", StringComparison.Ordinal);
            Assert.True(primary >= 0 && foreign > primary);
            Assert.Contains("CREATE UNIQUE INDEX \"IX_UNIQUE_EXISTING\"", comparison.MigrationSql);
            Assert.Contains("INDEX \"IX_EXPRESSION_EXISTING\"", comparison.MigrationSql);
            Assert.Contains("DEFAULT 'ok'", comparison.MigrationSql);
            Assert.Contains("CREATE TRIGGER \"TR_SCHEMA\"", comparison.MigrationSql);
            Assert.Contains(targetSchema.SupportsSequenceOptionsDdl
                ? "CREATE SEQUENCE \"GEN_SCHEMA\"" : "CREATE GENERATOR \"GEN_SCHEMA\"", comparison.MigrationSql);
            Assert.Contains("CREATE EXCEPTION \"EX_NEW\" _NONE x'4AE120657869737465'", comparison.MigrationSql);
            Assert.DoesNotContain("COMMENT ON PARAMETER", comparison.MigrationSql);
            Assert.DoesNotContain("DROP", comparison.MigrationSql);
            const string nullabilityDdl = "ALTER TABLE \"EMPRESA\" ALTER COLUMN \"COD_EMP\" SET NOT NULL";
            if (targetSchema.SupportsColumnNullabilityDdl)
            {
                Assert.Contains(nullabilityDdl, comparison.MigrationSql);
                Assert.True(comparison.MigrationSql.IndexOf(nullabilityDdl, StringComparison.Ordinal) <
                    comparison.MigrationSql.IndexOf("CREATE OR ALTER VIEW", StringComparison.Ordinal));
            }
            else
                Assert.DoesNotContain(nullabilityDdl, comparison.MigrationSql);
            var failure = await Assert.ThrowsAsync<SchemaMigrationException>(() => FirebirdSchemaComparison.ApplyAsync(sessions, to,
                "CREATE TABLE ROLLBACK_TEST (ID INTEGER);\nALTER TABLE NO_SUCH_TABLE ADD ID INTEGER;", token));
            Assert.Equal(2, failure.Command.Line);
            Assert.Contains("NO_SUCH_TABLE", failure.Command.Sql);
            Assert.DoesNotContain((await sessions.GetSchemaSnapshotAsync(to, token)).Relations,
                relation => relation.Name == "ROLLBACK_TEST");
            var progress = new List<SchemaMigrationProgress>();
            var appliedCount = await FirebirdSchemaComparison.ApplyAsync(sessions, to, comparison.MigrationSql, token, progress.Add);
            Assert.Equal(0, progress[0].Completed);
            Assert.Equal(appliedCount, progress[0].Total);
            Assert.NotNull(progress[0].CurrentSql);
            Assert.True(progress[^1].Committing);
            Assert.Equal(appliedCount, progress[^1].Completed);

            var migrated = await sessions.GetSchemaSnapshotAsync(to, token);
            Assert.Contains(migrated.OtherObjects, item => item.Kind == SchemaObject.Exception &&
                item.Name == "EX_NEW" && item.CatalogSignature == "4AE120657869737465");
            var remaining = FirebirdSchemaComparison.Compare(sourceSchema, migrated).Differences;
            var extra = Assert.Single(remaining, item => item.Object == SchemaObject.Column && item.TableName == "EXISTING");
            Assert.Equal(SchemaChange.TargetOnly, extra.Change);
            Assert.Contains("KEEP_ME", extra.Name);
            Assert.Equal("EXISTING", extra.TableName);
            Assert.Contains("IN \"P\" INTEGER", Assert.Single(remaining, item => item.Object == SchemaObject.Procedure).SourceDefinition);
            Assert.Contains(migrated.OtherObjects, item => item.Kind == SchemaObject.Trigger && item.Name == "TR_SCHEMA");
            Assert.Contains(migrated.OtherObjects, item => item.Kind == SchemaObject.Generator && item.Name == "GEN_SCHEMA");
            var exception = Assert.Single(remaining, item => item.Object == SchemaObject.Exception);
            Assert.Equal(SchemaChange.Different, exception.Change);
            Assert.Equal("target message", exception.TargetDefinition);
            Assert.Contains("(\"LABEL\", \"ID\")", Assert.Single(migrated.OtherObjects,
                item => item.Kind == SchemaObject.Index && item.Name == "IX_SCHEMA").Definition);
            Assert.Equal(targetSchema.SupportsColumnNullabilityDdl ? 6 : 7, remaining.Count);
            var unblocked = FirebirdSchemaComparison.Compare(sourceSchema, migrated);
            Assert.Contains("CREATE PROCEDURE \"P_SCHEMA\"", unblocked.MigrationSql);
            Assert.Contains("CREATE OR ALTER VIEW \"TRIBUTOSPAGOS\"", unblocked.MigrationSql);
            Assert.Contains("CREATE OR ALTER VIEW \"Z_TRIBUTOS_REPORT\"", unblocked.MigrationSql);
            var procedurePosition = unblocked.MigrationSql.IndexOf("CREATE PROCEDURE", StringComparison.Ordinal);
            var commentPosition = unblocked.MigrationSql.IndexOf("COMMENT ON PARAMETER", StringComparison.Ordinal);
            Assert.True(procedurePosition >= 0 && commentPosition > procedurePosition);
            Assert.Equal(4, await FirebirdSchemaComparison.ApplyAsync(sessions, to, unblocked.MigrationSql, token));
            Assert.Contains((await sessions.GetSchemaSnapshotAsync(to, token)).OtherObjects, item =>
                item.Kind == SchemaObject.ProcedureParameterComment && item.Definition == "Input parameter");
            Assert.DoesNotContain(FirebirdSchemaComparison.Compare(sourceSchema, await sessions.GetSchemaSnapshotAsync(to, token))
                .Differences, item => item.Object == SchemaObject.View);
        }
        finally
        {
            foreach (var profile in created)
                FbConnection.DropDatabase(FirebirdConnectionStringFactory.Build(profile, password));
        }
    }

    private static async Task VerifyBlobPreviewsAsync(FirebirdSessionManager sessions,
        ConnectionSessionInfo session, CancellationToken token)
    {
        await sessions.ExecuteSqlAsync(session.ProfileId,
            "CREATE TABLE STUDIO_BLOBS (ID INTEGER PRIMARY KEY, NOTE BLOB SUB_TYPE TEXT CHARACTER SET ISO8859_1, DATA BLOB)", token);
        await sessions.ExecuteSqlAsync(session.ProfileId,
            "INSERT INTO STUDIO_BLOBS (ID, NOTE, DATA) VALUES (1, 'Café', x'0102FF')", token);
        await sessions.ExecuteSqlAsync(session.ProfileId,
            "INSERT INTO STUDIO_BLOBS (ID) VALUES (2)", token);

        await sessions.BrowseTablePageAsync(session.ProfileId, "STUDIO_BLOBS", 0, 10,
            null, false, async (page, ct) =>
            {
                Assert.Equal("NULL", page.Rows[1][1]);
                Assert.NotNull(page.Blobs);
                Assert.Equal("Café", (await page.Blobs[(0, 1)].ReadAsync(ct)).Content);
                Assert.Equal("0102FF", (await page.Blobs[(0, 2)].ReadAsync(ct)).Content);
                using var output = new MemoryStream();
                await SqlResultExport.WriteAsync(output, SqlResultExportFormat.Csv, page.Columns,
                    page.Rows, [1, 0], page.Blobs, ct);
                output.Position = 0;
                using var csv = new StreamReader(output);
                Assert.Equal("ID,NOTE,DATA\r\n2,NULL,NULL\r\n1,Café,AQL/\r\n", await csv.ReadToEndAsync(ct));
            }, token);

        BlobCell? prior = null;
        await sessions.ReadSqlPagesAsync(session, "SELECT NOTE FROM STUDIO_BLOBS ORDER BY ID", null, 1,
            async (page, ct) =>
            {
                if (page.HasMoreRows)
                {
                    prior = page.Blobs![(0, 0)];
                    return true;
                }
                Assert.NotNull(prior);
                Assert.Equal("Café", (await prior.ReadAsync(ct)).Content);
                return false;
            }, token);

        await sessions.ReadSqlPagesAsync(session,
            """
            SELECT REPLACE(CAST(RPAD('', 100, 'a') AS BLOB SUB_TYPE TEXT), 'a', RPAD('', 1024, 'b'))
            FROM RDB$DATABASE
            """, null, 10, async (page, ct) =>
            {
                var blob = page.Blobs![(0, 0)];
                var preview = await blob.ReadAsync(ct);
                Assert.True(preview.IsTruncated);
                Assert.Equal(65536, preview.Content.Length);
                Assert.Equal(new string('b', 102400), await blob.ReadForExportAsync(ct));
                return false;
            }, token);
    }

    private static async Task VerifyManualTransactionsAsync(
        FirebirdSessionManager sessions, ConnectionSessionInfo session, CancellationToken ct)
    {
        await sessions.ExecuteSqlAsync(session.ProfileId,
            "CREATE TABLE STUDIO_TX_TEST (ID INTEGER NOT NULL PRIMARY KEY)", ct);
        const string query = "SELECT ID FROM STUDIO_TX_TEST ORDER BY ID";
        await using (var transaction = await sessions.OpenEditorTransactionAsync(session, ct))
        {
            await transaction.ExecuteAsync("INSERT INTO STUDIO_TX_TEST (ID) VALUES (1)", null, ct);
            var script = new[]
            {
                new SqlScriptCommand("INSERT INTO STUDIO_TX_TEST (ID) VALUES (2)", 1, null),
                new SqlScriptCommand(query, 2, null)
            };
            var inside = await sessions.ExecuteScriptAsync(session, script, (_, _) => Task.CompletedTask, ct, transaction);
            Assert.Equal(new[] { "1", "2" }, inside.Rows.Select(row => Assert.Single(row)));
            Assert.Empty((await sessions.ExecuteSqlAsync(session.ProfileId, query, ct)).Rows);
            var preview = await transaction.ReadPagesAsync(query, null, 1, (_, _) => Task.FromResult(false), ct);
            Assert.True(preview.HasMoreRows);
            Assert.Equal("STUDIO_TX_TEST", preview.RecordTable);
            var selectedKey = Assert.Single(preview.RecordKeys!);
            await transaction.FinishAsync(commit: true);
            Assert.False(transaction.IsOpen);
            var committedRecord = await sessions.ReadTableRecordAsync(session, preview.RecordTable!, selectedKey, ct);
            Assert.Equal("1", Assert.Single(Assert.IsType<TableRecord>(committedRecord).Fields).Value);
        }
        await using (var transaction = await sessions.OpenEditorTransactionAsync(session, ct))
        {
            await transaction.ExecuteAsync("INSERT INTO STUDIO_TX_TEST (ID) VALUES (3)", null, ct);
            var second = await sessions.OpenEditorTransactionAsync(session, ct);
            await using (second)
            {
                var isolated = await second.ExecuteAsync(query, null, ct);
                Assert.Equal(new[] { "1", "2" }, isolated.Rows.Select(row => Assert.Single(row)));
            }
            await transaction.FinishAsync(commit: false);
        }
        var committed = await sessions.ExecuteSqlAsync(session.ProfileId, query, ct);
        Assert.Equal(new[] { "1", "2" }, committed.Rows.Select(row => Assert.Single(row)));
    }

    private static async Task VerifyRoutineMetadataAsync(
        FirebirdSessionManager sessions, ConnectionSessionInfo session, CancellationToken ct)
    {
        Task<SqlExecutionResult> Execute(string sql) => sessions.ExecuteSqlAsync(session.ProfileId, sql, ct);
        Task<IReadOnlyList<DatabaseMetadataObject>> Details(string kind, string name) =>
            sessions.GetMetadataObjectDetailsAsync(session.ProfileId, kind, name, ct);
        var legacy = session.ServerVersion.Contains("V2.5", StringComparison.OrdinalIgnoreCase);
        var category = legacy ? "Udfs" : "Functions";
        const string name = "STUDIO_TEST_FUNCTION";
        await Execute(legacy
            ? $"DECLARE EXTERNAL FUNCTION {name} INTEGER RETURNS INTEGER BY VALUE ENTRY_POINT 'abs' MODULE_NAME 'ib_udf'"
            : $"CREATE FUNCTION {name} (N INTEGER) RETURNS INTEGER AS BEGIN RETURN N + 1; END");
        var counts = await sessions.GetMetadataAsync(session.ProfileId, ct);
        Assert.True(Assert.Single(counts, item => item.Name == category).TotalObjectCount > 0);
        Assert.Contains(await sessions.GetMetadataPageAsync(session.ProfileId, category, 0, 200, ct),
            item => item.Name == name);
        Assert.Contains(await sessions.GetMetadataPageAsync(session.ProfileId, "NativeFunctions", 0, 1, ct),
            item => item.Kind == "__LoadMore");
        var found = await sessions.SearchMetadataAsync(session.ProfileId, name, ct, category);
        Assert.Equal(name, Assert.Single(found).Name);
        var routine = await Details(category, name);
        Assert.Contains(routine, item => legacy ? item.Name == "Module" && item.Details == "ib_udf" :
            item.Kind == "Function source" && item.Details.Contains("RETURN N + 1"));
        Assert.Contains(routine, item => item.Name == "Signature" && item.Details.Contains("RETURNS INTEGER"));
        if (!legacy)
            Assert.Contains(routine, item => item.Name == "DDL preview" && item.Details.Contains("CREATE FUNCTION") &&
                item.Details.Contains("RETURN N + 1"));
        if (legacy)
        {
            await Execute("DECLARE EXTERNAL FUNCTION SUBSTR CSTRING(80), SMALLINT, SMALLINT " +
                "RETURNS CSTRING(80) FREE_IT ENTRY_POINT 'IB_UDF_substr' MODULE_NAME 'ib_udf'");
            var substr = await Details("Udfs", "SUBSTR");
            Assert.Contains(substr, item => item.Name == "Purpose" && item.Details.Contains("end position"));
            Assert.Contains(substr, item => item.Name == "DDL preview" && item.Details.Contains("DECLARE EXTERNAL FUNCTION") &&
                item.Details.Contains("CSTRING(80)") && item.Details.Contains("FREE_IT"));
        }
        var substring = await Details("NativeFunctions", "SUBSTRING");
        Assert.Contains(substring, item => item.Name == "Syntax" && item.Details.Contains("FOR length"));
        Assert.Contains(substring, item => item.Name == "Purpose" && item.Details.Contains("one-based"));
        var acos = await Details("NativeFunctions", "ACOS");
        Assert.Contains(acos, item => item.Name == "Purpose" && item.Details.Contains("radians"));
        Assert.Contains(acos, item => item.Name == "Syntax" && item.Details.Contains("DOUBLE PRECISION"));
        Assert.Contains(acos, item => item.Name == "Example" && item.Details.Contains("ACOS(0)"));
        Assert.Contains(await sessions.SearchMetadataAsync(session.ProfileId, "ABS", ct, "NativeFunctions"),
            item => item.Name == "ABS");
        var modernNative = await sessions.SearchMetadataAsync(session.ProfileId, "BASE64_ENCODE", ct, "NativeFunctions");
        if (session.ServerVersion.Contains("V4.", StringComparison.OrdinalIgnoreCase) ||
            session.ServerVersion.Contains("V5.", StringComparison.OrdinalIgnoreCase))
            Assert.Single(modernNative);
        else
            Assert.Empty(modernNative);

        await Execute("CREATE TABLE STUDIO_META_T (ID INTEGER, CONSTRAINT STUDIO_META_CHECK CHECK (ID > 0))");
        await Execute("CREATE INDEX STUDIO_META_INDEX ON STUDIO_META_T COMPUTED BY (ID + 1)");
        await Execute("CREATE VIEW STUDIO_META_VIEW AS SELECT ID FROM STUDIO_META_T");
        await Execute("CREATE TRIGGER STUDIO_META_TRIGGER FOR STUDIO_META_T ACTIVE BEFORE INSERT AS BEGIN NEW.ID = NEW.ID; END");
        var table = await Details("Tables", "STUDIO_META_T");
        var check = Assert.Single(Assert.Single(table, detail => detail.Kind == "Constraint group").Children!,
            item => item.Name == "STUDIO_META_CHECK");
        Assert.Contains(check.Children!, item => item.Kind == "Check source" && item.Details.Contains("ID > 0"));
        Assert.Contains(await Details("Indexes", "STUDIO_META_INDEX"),
            item => item.Kind == "Index expression" && item.Details.Contains("ID + 1"));
        Assert.Contains(await Details("Views", "STUDIO_META_VIEW"), item => item.Kind == "View relation" && item.Name == "STUDIO_META_T");
        Assert.Contains(await Details("Triggers", "STUDIO_META_TRIGGER"),
            item => item.Kind == "Trigger properties" && item.Details.Contains("STUDIO_META_T"));
    }

    private static async Task VerifySqlScriptAsync(
        FirebirdSessionManager sessions, ConnectionSessionInfo session, CancellationToken ct)
    {
        static SqlScriptCommand[] Parse(string sql) =>
            FirebirdSqlScriptParser.Parse(sql).Select(statement => new SqlScriptCommand(statement.Sql, statement.Line, null, statement.Control)).ToArray();

        var script = Parse("""
            CREATE TABLE STUDIO_SCRIPT_TEST (ID INTEGER NOT NULL CONSTRAINT PK_STUDIO_SCRIPT_TEST PRIMARY KEY);
            INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (1);
            SET TERM ^ ;
            CREATE PROCEDURE STUDIO_SCRIPT_PROC RETURNS (N INTEGER) AS
            BEGIN
                SELECT COUNT(*) FROM STUDIO_SCRIPT_TEST INTO :N;
                SUSPEND;
            END^
            SET TERM ; ^
            SELECT N FROM STUDIO_SCRIPT_PROC;
            """);
        var progress = new List<(int Index, bool Completed)>();
        var result = await sessions.ExecuteScriptAsync(session, script, (index, commandResult) =>
        {
            progress.Add((index, commandResult is not null));
            return Task.CompletedTask;
        }, ct);
        Assert.Equal("1", Assert.Single(Assert.Single(result.Rows)));
        Assert.Equal(Enumerable.Range(0, 4).SelectMany(index => new[] { (index, false), (index, true) }), progress);

        var resultSets = new List<(int Statement, SqlExecutionResult Result)>();
        var mixed = await sessions.ExecuteScriptAsync(session, Parse("""
            SELECT ID FROM STUDIO_SCRIPT_TEST;
            SELECT ID AS EMPTY_ID FROM STUDIO_SCRIPT_TEST WHERE ID < 0;
            SELECT N AS TOTAL FROM STUDIO_SCRIPT_PROC;
            UPDATE STUDIO_SCRIPT_TEST SET ID = ID WHERE ID < 0;
            """), (index, commandResult) =>
        {
            if (commandResult is { Columns.Count: > 0 })
                resultSets.Add((index + 1, commandResult));
            return Task.CompletedTask;
        }, ct);
        Assert.Equal(new[] { 1, 2, 3 }, resultSets.Select(item => item.Statement));
        Assert.Equal("ID", Assert.Single(resultSets[0].Result.Columns));
        Assert.Equal("1", Assert.Single(Assert.Single(resultSets[0].Result.Rows)));
        Assert.Equal("EMPTY_ID", Assert.Single(resultSets[1].Result.Columns));
        Assert.Empty(resultSets[1].Result.Rows);
        Assert.Equal("TOTAL", Assert.Single(resultSets[2].Result.Columns));
        Assert.Equal("1", Assert.Single(Assert.Single(resultSets[2].Result.Rows)));
        Assert.Empty(mixed.Columns);
        Assert.Equal(0, mixed.RowsAffected);

        var started = new List<int>();
        var failure = await Record.ExceptionAsync(() => sessions.ExecuteScriptAsync(session,
            Parse("""
                INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (2);
                INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (1);
                INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (3);
                """), (index, commandResult) =>
            {
                if (commandResult is null) started.Add(index);
                return Task.CompletedTask;
            }, ct));
        Assert.NotNull(failure);
        Assert.Contains("PK_STUDIO_SCRIPT_TEST", failure.Message);
        Assert.Equal([0, 1], started);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sessions.ExecuteScriptAsync(session,
            Parse("""
                INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (4);
                INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (5);
                """),
            (index, commandResult) => index == 0 && commandResult is not null ? cancellation.CancelAsync() : Task.CompletedTask,
            cancellation.Token));
        var remaining = await sessions.ExecuteSqlAsync(session.ProfileId, "SELECT ID FROM STUDIO_SCRIPT_TEST ORDER BY ID", ct);
        Assert.Equal(new[] { "1", "2", "4" }, remaining.Rows.Select(row => Assert.Single(row)));

        var bounded = await sessions.ExecuteScriptAsync(session, Parse("""
            INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (10);
            COMMIT WORK;
            INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (11);
            ROLLBACK;
            SELECT ID FROM STUDIO_SCRIPT_TEST WHERE ID >= 10 ORDER BY ID;
            COMMIT;
            """), (_, _) => Task.CompletedTask, ct);
        Assert.Equal("10", Assert.Single(Assert.Single(bounded.Rows)));

        var failedSegment = await Record.ExceptionAsync(() => sessions.ExecuteScriptAsync(session, Parse("""
            INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (12);
            COMMIT;
            INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (13);
            INSERT INTO STUDIO_SCRIPT_TEST (ID) VALUES (1);
            COMMIT;
            """), (_, _) => Task.CompletedTask, ct));
        Assert.NotNull(failedSegment);
        Assert.Contains("PK_STUDIO_SCRIPT_TEST", failedSegment.Message);
        var persisted = await sessions.ExecuteSqlAsync(session.ProfileId,
            "SELECT ID FROM STUDIO_SCRIPT_TEST WHERE ID >= 10 ORDER BY ID", ct);
        Assert.Equal(new[] { "10", "12" }, persisted.Rows.Select(row => Assert.Single(row)));
    }

    private static async Task VerifyTableRecordsAsync(FirebirdSessionManager sessions, ConnectionSessionInfo session, CancellationToken token)
    {
        Task<SqlExecutionResult> Execute(string sql) => sessions.ExecuteSqlAsync(session.ProfileId, sql, token);
        await Execute("""
            CREATE TABLE STUDIO_EDIT (
              COMPANY_ID INTEGER NOT NULL, RECORD_ID INTEGER NOT NULL,
              LABEL VARCHAR(100), AMOUNT DECIMAL(9,2) NOT NULL, APPOINTMENT TIME, DUE DATE,
              NOTES BLOB SUB_TYPE TEXT, PAYLOAD BLOB, COMPUTED_AMOUNT COMPUTED BY (AMOUNT * 2),
              PRIMARY KEY (COMPANY_ID, RECORD_ID))
            """);
        await Execute("INSERT INTO STUDIO_EDIT (COMPANY_ID, RECORD_ID, LABEL, AMOUNT) VALUES (1, 1, 'first', 10.00)");
        await Execute("INSERT INTO STUDIO_EDIT (COMPANY_ID, RECORD_ID, LABEL, AMOUNT) VALUES (2, 1, 'second', 20.00)");

        var page = await sessions.GetTableDataPageAsync(session.ProfileId, "STUDIO_EDIT", 0, 10, cancellationToken: token);
        var key = Assert.IsType<TableRecordKey>(page.RowKeys![1]);
        var snapshot = Assert.IsType<TableRecord>(await sessions.ReadTableRecordAsync(session, "STUDIO_EDIT", key, token));
        Assert.Equal(new[] { "COMPANY_ID", "RECORD_ID", "LABEL", "AMOUNT", "APPOINTMENT", "DUE", "NOTES", "PAYLOAD" },
            snapshot.Fields.Select(field => field.Name));
        Assert.Null(snapshot.Fields.Single(field => field.Name == "DUE").Value);

        // A concurrent change to an untouched field is preserved.
        await Execute("UPDATE STUDIO_EDIT SET DUE = '2026-12-11' WHERE COMPANY_ID = 2 AND RECORD_ID = 1");
        Assert.True(await sessions.UpdateTableRecordAsync(session, "STUDIO_EDIT", snapshot,
            new Dictionary<string, string?>
            {
                ["LABEL"] = "O'Reilly", ["AMOUNT"] = "27.50", ["APPOINTMENT"] = "14:30:12.0010",
                ["NOTES"] = "First line\nSecond line", ["PAYLOAD"] = "00 FF 1A"
            }, token));
        var updated = Assert.IsType<TableRecord>(await sessions.ReadTableRecordAsync(session, "STUDIO_EDIT", key, token));
        Assert.Equal(new[] { "2", "1", "O'Reilly", "27.50", "14:30:12.0010", "2026-12-11", "First line\nSecond line", "00FF1A" },
            updated.Fields.Select(field => field.Value));

        var select = await Execute("SELECT T.COMPANY_ID AS COMPANY, T.RECORD_ID AS ID, LABEL, AMOUNT * 2 AS EXPRESSION FROM STUDIO_EDIT T ORDER BY COMPANY");
        Assert.Equal("STUDIO_EDIT", select.RecordTable);
        Assert.Equal(new[] { "COMPANY_ID", "LABEL", "RECORD_ID" }, select.RecordColumns!.OrderBy(name => name));
        Assert.Equal(key.Values, select.RecordKeys![1].Values);
        var filtered = new GridFilter("O'Reilly", []).ApplyToPage(select);
        Assert.Equal(key.Values, Assert.Single(filtered.RecordKeys!).Values);
        Assert.Null((await Execute("SELECT LABEL FROM STUDIO_EDIT")).RecordKeys);
        Assert.Null((await Execute("SELECT A.COMPANY_ID, A.RECORD_ID FROM STUDIO_EDIT A JOIN STUDIO_EDIT B ON A.RECORD_ID = B.RECORD_ID")).RecordKeys);


        // A stale same-field edit must fail and only the row with the matching composite key may change.
        Assert.False(await sessions.UpdateTableRecordAsync(session, "STUDIO_EDIT", snapshot,
            new Dictionary<string, string?> { ["LABEL"] = "stale" }, token));
        Assert.True(await sessions.UpdateTableRecordAsync(session, "STUDIO_EDIT", updated,
            new Dictionary<string, string?> { ["LABEL"] = null }, token));
        var check = await Execute("SELECT LABEL FROM STUDIO_EDIT ORDER BY COMPANY_ID");
        Assert.Equal(new[] { "first", "NULL" }, check.Rows.Select(row => row[0]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sessions.UpdateTableRecordAsync(session, "STUDIO_EDIT", updated,
            new Dictionary<string, string?> { ["COMPUTED_AMOUNT"] = "unsupported" }, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sessions.UpdateTableRecordAsync(session, "STUDIO_EDIT", updated,
            new Dictionary<string, string?> { ["AMOUNT"] = "27.501" }, token));

        var afterNull = Assert.IsType<TableRecord>(await sessions.ReadTableRecordAsync(session, "STUDIO_EDIT", key, token));
        Assert.True(await sessions.UpdateTableRecordAsync(session, "STUDIO_EDIT", afterNull,
            new Dictionary<string, string?> { ["RECORD_ID"] = "9" }, token));
        Assert.Null(await sessions.ReadTableRecordAsync(session, "STUDIO_EDIT", key, token));
        var deleteResults = await Execute("""
            SELECT COMPANY_ID AS COMPANY, RECORD_ID AS ROW_ID FROM STUDIO_EDIT ORDER BY COMPANY
            """);
        var selected = new GridFilter("", [new(1, "ROW_ID", GridFilterOperator.Equal, "9")]).ApplyToPage(deleteResults);
        var moved = Assert.Single(selected.RecordKeys!);
        var resultTable = Assert.IsType<string>(selected.RecordTable);
        var deleteSnapshot = Assert.IsType<TableRecord>(
            await sessions.ReadTableRecordAsync(session, resultTable, moved, token));
        await Execute("UPDATE STUDIO_EDIT SET AMOUNT = 99 WHERE COMPANY_ID = 2 AND RECORD_ID = 9");
        await using (var staleDelete = await sessions.OpenEditorTransactionAsync(session, token))
            Assert.False(await staleDelete.StageTableRecordDeletionAsync(resultTable, deleteSnapshot, token));

        var changed = Assert.IsType<TableRecord>(await sessions.ReadTableRecordAsync(session, resultTable, moved, token));
        await using (var cancelledDelete = await sessions.OpenEditorTransactionAsync(session, token))
        {
            Assert.True(await cancelledDelete.StageTableRecordDeletionAsync(resultTable, changed, token));
            var pending = await cancelledDelete.ExecuteAsync(
                "SELECT RECORD_ID FROM STUDIO_EDIT WHERE COMPANY_ID = 2", null, token);
            Assert.Empty(pending.Rows);
            Assert.NotNull(await sessions.ReadTableRecordAsync(session, resultTable, moved, token));
        }

        Assert.NotNull(await sessions.ReadTableRecordAsync(session, resultTable, moved, token));
        await using (var rolledBackDelete = await sessions.OpenEditorTransactionAsync(session, token))
        {
            Assert.True(await rolledBackDelete.StageTableRecordDeletionAsync(resultTable, changed, token));
            await rolledBackDelete.FinishAsync(commit: false);
        }
        Assert.NotNull(await sessions.ReadTableRecordAsync(session, resultTable, moved, token));

        await using (var committedDelete = await sessions.OpenEditorTransactionAsync(session, token))
        {
            Assert.True(await committedDelete.StageTableRecordDeletionAsync(resultTable, changed, token));
            await committedDelete.FinishAsync(commit: true);
        }

        await using (var missingDelete = await sessions.OpenEditorTransactionAsync(session, token))
            Assert.False(await missingDelete.StageTableRecordDeletionAsync(resultTable, changed, token));
        Assert.Null(await sessions.ReadTableRecordAsync(session, "STUDIO_EDIT", moved, token));
        Assert.Equal("first", Assert.Single(Assert.Single((await Execute("SELECT LABEL FROM STUDIO_EDIT")).Rows)));
        Assert.False(await sessions.UpdateTableRecordAsync(session, "STUDIO_EDIT", updated,
            new Dictionary<string, string?> { ["LABEL"] = "gone" }, token));

        await Execute("""
            CREATE TABLE STUDIO_EDIT_CHILD (
              COMPANY_ID INTEGER, RECORD_ID INTEGER,
              FOREIGN KEY (COMPANY_ID, RECORD_ID) REFERENCES STUDIO_EDIT (COMPANY_ID, RECORD_ID))
            """);
        await Execute("INSERT INTO STUDIO_EDIT_CHILD (COMPANY_ID, RECORD_ID) VALUES (1, 1)");
        var firstKey = Assert.Single((await Execute("SELECT COMPANY_ID, RECORD_ID FROM STUDIO_EDIT")).RecordKeys!);
        var firstRecord = Assert.IsType<TableRecord>(await sessions.ReadTableRecordAsync(session, "STUDIO_EDIT", firstKey, token));
        var failedDelete = await sessions.OpenEditorTransactionAsync(session, token);
        await using (failedDelete)
        {
            var error = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(
                () => failedDelete.StageTableRecordDeletionAsync("STUDIO_EDIT", firstRecord, token));
            Assert.Contains("STUDIO_EDIT_CHILD", error.Message);
        }
        Assert.False(failedDelete.IsOpen);
        Assert.NotNull(await sessions.ReadTableRecordAsync(session, "STUDIO_EDIT", firstKey, token));

        var keyDrop = await Assert.ThrowsAsync<SchemaMigrationException>(() => FirebirdSchemaComparison.ApplyAsync(
            sessions, session, "ALTER TABLE STUDIO_EDIT DROP COMPANY_ID;", token));
        var diagnostic = Assert.IsType<string>(FirebirdErrorDetails.FindDiagnostic(keyDrop));
        Assert.Contains("Cannot delete column being used in an Integrity Constraint", diagnostic);
        Assert.DoesNotContain("unsuccessful metadata update", diagnostic);

        const string failedDropSql = "ALTER TABLE STUDIO_EDIT DROP FIELD_THAT_DOES_NOT_EXIST";
        var failedDrop = await Assert.ThrowsAsync<SchemaMigrationException>(() => FirebirdSchemaComparison.ApplyAsync(
            sessions, session, "ALTER TABLE STUDIO_EDIT DROP NOTES;\n" + failedDropSql + ";", token));
        Assert.Equal(2, failedDrop.Command.Line);
        Assert.Equal(failedDropSql, failedDrop.Command.Sql);
        Assert.Contains("NOTES", (await Execute("SELECT * FROM STUDIO_EDIT")).Columns);

        const string stagedSchemaSql = "ALTER TABLE STUDIO_EDIT DROP NOTES; ALTER TABLE STUDIO_EDIT ADD EXTRA INTEGER;";
        Assert.Contains("NOTES", (await Execute("SELECT * FROM STUDIO_EDIT")).Columns);
        Assert.Equal(2, await FirebirdSchemaComparison.ApplyAsync(sessions, session, stagedSchemaSql, token));
        var altered = await Execute("SELECT * FROM STUDIO_EDIT");
        Assert.DoesNotContain("NOTES", altered.Columns);
        Assert.Contains("EXTRA", altered.Columns);
        Assert.Equal("first", Assert.Single((await Execute("SELECT LABEL FROM STUDIO_EDIT")).Rows)[0]);

        await Execute("CREATE TABLE STUDIO_NO_EDIT_KEY (ID INTEGER)");
        Assert.Null((await sessions.GetTableDataPageAsync(session.ProfileId, "STUDIO_NO_EDIT_KEY", 0, 10,
            cancellationToken: token)).RowKeys);
    }

    private static async Task VerifyLegacyTableTextAsync(FirebirdSessionManager sessions,
        ConnectionSessionInfo session, CancellationToken token)
    {
        await sessions.ExecuteSqlAsync(session.ProfileId, """
            CREATE TABLE STUDIO_TEXT (
                ID INTEGER NOT NULL PRIMARY KEY,
                LEGACY_NAME VARCHAR(40) CHARACTER SET NONE,
                MODERN_NAME VARCHAR(40) CHARACTER SET UTF8,
                DECLARED_NAME VARCHAR(40) CHARACTER SET WIN1252,
                BINARY_VALUE VARCHAR(10) CHARACTER SET OCTETS)
            """, token);
        await sessions.ExecuteSqlAsync(session.ProfileId, """
            INSERT INTO STUDIO_TEXT (ID, LEGACY_NAME, MODERN_NAME, DECLARED_NAME, BINARY_VALUE)
            VALUES (1, _NONE x'4A6FE36F', '東京 �', 'João', x'89FF');
            """, token);
        await sessions.ExecuteSqlAsync(session.ProfileId, """
            INSERT INTO STUDIO_TEXT (ID, LEGACY_NAME) VALUES (2, _NONE x'D09CD0B8D180');
            """, token);

        DatabaseTableDataPage? loadedPage = null;
        await sessions.BrowseTablePageAsync(session.ProfileId, "STUDIO_TEXT", 0, 10, null, false, (page, _) =>
        {
            loadedPage = page;
            return Task.CompletedTask;
        }, token);
        var page = Assert.IsType<DatabaseTableDataPage>(loadedPage);
        Assert.Equal(new[] { "ID", "LEGACY_NAME", "MODERN_NAME", "DECLARED_NAME", "BINARY_VALUE" }, page.Columns);
        Assert.Equal(new[] { "1", "João", "東京 �", "João", "0x89FF" }, page.Rows[0]);
        Assert.Equal(new[] { "2", "Мир", "NULL", "NULL", "NULL" }, page.Rows[1]);
        Assert.NotNull(page.RowKeys![0]);

        const string query = "SELECT /* wildcard test */ * FROM STUDIO_TEXT WHERE ID = @id";
        var result = await sessions.ReadSqlPagesAsync(session, query, new Dictionary<string, object?> { ["id"] = 1 },
            10, (_, _) => Task.FromResult(false), token);
        Assert.Equal(page.Columns, result.Columns);
        Assert.Equal(page.Rows[0], Assert.Single(result.Rows));
        Assert.Equal("STUDIO_TEXT", result.RecordTable);
        Assert.NotNull(Assert.Single(result.RecordKeys!));
        var aliased = await sessions.ExecuteSqlAsync(session.ProfileId,
            "SELECT \"Given\".* FROM STUDIO_TEXT AS \"Given\" ORDER BY 1 DESC", token);
        Assert.Equal(page.Columns, aliased.Columns);
        Assert.Equal(page.Rows[1], aliased.Rows[0]);

        await sessions.ExecuteSqlAsync(session.ProfileId, """
            CREATE TABLE STUDIO_TEXT_KEY (NAME VARCHAR(40) CHARACTER SET NONE NOT NULL PRIMARY KEY)
            """, token);
        await sessions.ExecuteSqlAsync(session.ProfileId, "INSERT INTO STUDIO_TEXT_KEY VALUES ('Anna')", token);
        await sessions.ExecuteSqlAsync(session.ProfileId, "INSERT INTO STUDIO_TEXT_KEY VALUES (_NONE x'4A6FE36F')", token);
        await sessions.ExecuteSqlAsync(session.ProfileId, "INSERT INTO STUDIO_TEXT_KEY VALUES ('Zoe')", token);

        Task<DatabaseTableDataPage> ReadKeyPage(int offset, IReadOnlyList<object?>? cursor = null, bool previous = false) =>
            sessions.GetTableDataPageAsync(session.ProfileId, "STUDIO_TEXT_KEY", offset, 1, cursor, previous, token);

        var first = await ReadKeyPage(0);
        var legacy = await ReadKeyPage(1, first.LastKeyValues);
        Assert.Equal("João", Assert.Single(Assert.Single(legacy.Rows)));
        Assert.False(legacy.HasStableOrder);
        Assert.Null(Assert.Single(legacy.RowKeys!));
        Assert.True(legacy.HasNext);
        Assert.True(legacy.HasPrevious);
        var last = await ReadKeyPage(2);
        Assert.Equal("Zoe", Assert.Single(Assert.Single(last.Rows)));
        Assert.Equal("Anna", Assert.Single(Assert.Single((await ReadKeyPage(0, previous: true)).Rows)));
        Assert.Equal("João", Assert.Single(Assert.Single((await ReadKeyPage(1, last.FirstKeyValues, previous: true)).Rows)));
        var sqlKeys = await sessions.ExecuteSqlAsync(session.ProfileId, "SELECT * FROM STUDIO_TEXT_KEY ORDER BY NAME", token);
        Assert.Equal("João", Assert.Single(sqlKeys.Rows[1]));
        Assert.Null(sqlKeys.RecordKeys![1]);
    }

    private static async Task VerifyTableFiltersAsync(FirebirdSessionManager sessions, ConnectionSessionInfo session, CancellationToken token)
    {
        async Task Execute(string sql) => await sessions.ExecuteSqlAsync(session.ProfileId, sql, token);
        await Execute("CREATE TABLE STUDIO_FILTER (ID INTEGER NOT NULL PRIMARY KEY, LABEL VARCHAR(80), AMOUNT DECIMAL(9,2), DUE_DATE DATE)");
        await Execute("INSERT INTO STUDIO_FILTER VALUES (1, 'other', 25.00, NULL)");
        await Execute("INSERT INTO STUDIO_FILTER VALUES (2, 'O''Reilly 50%', 10.60, '2026-12-10')");
        await Execute("INSERT INTO STUDIO_FILTER VALUES (3, 'o''reilly 50% again', 20.00, '2026-12-11')");
        await Execute("INSERT INTO STUDIO_FILTER VALUES (4, 'O''Reilly 50% too small', 2.00, NULL)");

        var filter = new GridFilter("o'Reilly 50%",
            [new(2, "AMOUNT", GridFilterOperator.Greater, "10.50"),
             new(3, "DUE_DATE", GridFilterOperator.GreaterOrEqual, "2026-12-10")]);
        var first = await Read(0, null, false, filter);
        Assert.Equal("2", Assert.Single(first.Rows)[0]);
        Assert.True(first.HasNext);
        var next = await Read(1, first.LastKeyValues, false, filter);
        Assert.Equal("3", Assert.Single(next.Rows)[0]);
        Assert.False(next.HasNext);
        Assert.Equal("2", Assert.Single((await Read(0, next.FirstKeyValues, true, filter)).Rows)[0]);

        var any = new GridFilter("", [new(1, "LABEL", GridFilterOperator.StartsWith, "O'REILLY"),
            new(3, "DUE_DATE", GridFilterOperator.IsNull, "")], MatchAny: true);
        Assert.Equal("1", Assert.Single((await Read(0, null, false, any)).Rows)[0]);

        async Task<DatabaseTableDataPage> Read(int offset, IReadOnlyList<object?>? cursor, bool previous, GridFilter request)
        {
            DatabaseTableDataPage? page = null;
            await sessions.BrowseTablePageAsync(session.ProfileId, "STUDIO_FILTER", offset, 1, cursor, previous,
                (result, _) => { page = result; return Task.CompletedTask; }, token, request);
            return Assert.IsType<DatabaseTableDataPage>(page);
        }
    }

    private static async Task VerifySqlResultPagesAsync(
        FirebirdSessionManager sessions, ConnectionSessionInfo session, CancellationToken ct)
    {
        const string sql = """
            SELECT 1 AS ID FROM RDB$DATABASE UNION ALL
            SELECT 2 FROM RDB$DATABASE UNION ALL
            SELECT 3 FROM RDB$DATABASE UNION ALL
            SELECT 4 FROM RDB$DATABASE UNION ALL
            SELECT 5 FROM RDB$DATABASE ORDER BY 1
            """;
        var seen = new List<string>();
        string? executionPlan = null;
        var last = await sessions.ReadSqlPagesAsync(session, sql, null, 2, async (page, token) =>
        {
            Assert.True(page.HasMoreRows);
            Assert.Equal(2, page.Rows.Count);
            Assert.Contains("RDB$DATABASE", page.ExecutionPlan);
            executionPlan ??= page.ExecutionPlan;
            Assert.Equal(executionPlan, page.ExecutionPlan);
            seen.AddRange(page.Rows.Select(row => Assert.Single(row)));
            var query = await sessions.ExecuteSqlAsync(session.ProfileId, "SELECT 9 FROM RDB$DATABASE", token);
            Assert.Equal("9", Assert.Single(Assert.Single(query.Rows)));
            Assert.Contains("RDB$DATABASE", query.ExecutionPlan);
            return true;
        }, ct);
        Assert.False(last.HasMoreRows);
        Assert.Equal(executionPlan, last.ExecutionPlan);
        seen.Add(Assert.Single(Assert.Single(last.Rows)));
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, seen);

        var stopped = await sessions.ReadSqlPagesAsync(session, sql, null, 2,
            (_, _) => Task.FromResult(false), ct);
        Assert.True(stopped.HasMoreRows);
        Assert.Equal(2, stopped.Rows.Count);
    }

    private static async Task VerifyRunningCancellationAsync(
        FirebirdSessionManager sessions, Guid profileId, FbConnection observer, CancellationToken ct)
    {
        var attachment = await sessions.ExecuteSqlAsync(profileId,
            "SELECT CURRENT_CONNECTION FROM RDB$DATABASE", ct);
        var attachmentId = long.Parse(Assert.Single(Assert.Single(attachment.Rows)), CultureInfo.InvariantCulture);

        await sessions.ExecuteSqlAsync(profileId, "CREATE TABLE STUDIO_IT_CANCEL (ID INTEGER NOT NULL)", ct);
        await sessions.ExecuteSqlAsync(profileId,
            """
            EXECUTE BLOCK AS
                DECLARE VARIABLE I INTEGER = 1;
            BEGIN
                WHILE (I <= 256) DO
                BEGIN
                    INSERT INTO STUDIO_IT_CANCEL (ID) VALUES (:I);
                    I = I + 1;
                END
            END
            """, ct);

        using var queryCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var query = Task.Run(() => sessions.ExecuteSqlAsync(profileId,
            """
            SELECT SUM(CAST(a.ID AS BIGINT) * b.ID * c.ID * d.ID)
            FROM STUDIO_IT_CANCEL a CROSS JOIN STUDIO_IT_CANCEL b
            CROSS JOIN STUDIO_IT_CANCEL c CROSS JOIN STUDIO_IT_CANCEL d
            """, queryCancellation.Token), ct);
        try
        {
            using var observationTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            observationTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await using var active = new FbCommand(
                "SELECT COUNT(*) FROM MON$STATEMENTS WHERE MON$ATTACHMENT_ID = @id AND MON$STATE = 1",
                observer);
            active.Parameters.AddWithValue("@id", attachmentId);
            while (Convert.ToInt32(await active.ExecuteScalarAsync(observationTimeout.Token),
                       CultureInfo.InvariantCulture) == 0)
            {
                Assert.False(query.IsCompleted, "The query ended before Firebird reported it as active.");
                await Task.Delay(50, observationTimeout.Token);
            }

            using var browseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            browseTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var details = await sessions.GetMetadataObjectDetailsAsync(profileId, "Tables", "STUDIO_IT", browseTimeout.Token);
            Assert.Contains(details, item => item.Kind == "Column" && item.Name == "LABEL");
            var data = await sessions.GetTableDataPageAsync(profileId, "STUDIO_IT", 0, 10,
                cancellationToken: browseTimeout.Token);
            Assert.Contains("ação", Assert.Single(data.Rows));
            Assert.False(query.IsCompleted, "The primary query must remain active while browsing completes.");

            var parallel = await sessions.ExecuteSqlAsync(profileId, "SELECT CURRENT_CONNECTION FROM RDB$DATABASE",
                browseTimeout.Token, allowParallel: true);
            var parallelAttachment = long.Parse(Assert.Single(Assert.Single(parallel.Rows)), CultureInfo.InvariantCulture);
            Assert.NotEqual(attachmentId, parallelAttachment);
            Assert.False(query.IsCompleted, "The second statement must complete while the primary query is active.");

            await queryCancellation.CancelAsync();
            var exception = await Record.ExceptionAsync(() => query.WaitAsync(TimeSpan.FromSeconds(15), ct));
            Assert.True(exception is OperationCanceledException ||
                exception is FbException { ErrorCode: FirebirdOperationCancelled },
                $"Expected Firebird cancellation, got {exception?.GetType().Name ?? "successful completion"}.");
        }
        finally
        {
            if (!query.IsCompleted)
            {
                // Unblock session disposal if the provider failed to cancel the statement.
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var stop = new FbCommand(
                    "DELETE FROM MON$STATEMENTS WHERE MON$ATTACHMENT_ID = @id", observer);
                stop.Parameters.AddWithValue("@id", attachmentId);
                await stop.ExecuteNonQueryAsync(cleanupTimeout.Token);
                await Record.ExceptionAsync(() => query.WaitAsync(cleanupTimeout.Token));
            }
        }
    }

    private static async Task<string?> ReadLabelAsync(FbConnection observer, int id, CancellationToken ct)
    {
        await using var command = new FbCommand("SELECT LABEL FROM STUDIO_IT WHERE ID = @id", observer);
        command.Parameters.AddWithValue("@id", id);
        return (string?)await command.ExecuteScalarAsync(ct);
    }

    private static string GetRequiredSetting(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Set {name} to run the Firebird TCP integration test.");
}
