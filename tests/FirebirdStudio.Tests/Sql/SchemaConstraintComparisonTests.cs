using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Tests.Sql;

public sealed class SchemaConstraintComparisonTests
{
    [Fact]
    public void ReportsDifferentNamedForeignKeyIndexes()
    {
        var key = new SchemaConstraint("FK_TEST", "FOREIGN KEY", ["PARENT_ID"], "PARENT",
            ["ID"], null, null, null) { IndexName = "IX_SOURCE" };
        var source = Snapshot(key);
        var target = Snapshot(key with { IndexName = "IX_TARGET" });

        var difference = Assert.Single(FirebirdSchemaComparison.Compare(source, target).Differences);
        Assert.Equal(SchemaChange.Different, difference.Change);
        Assert.Contains("IX_SOURCE", difference.SourceDefinition);
        Assert.Contains("IX_TARGET", difference.TargetDefinition);
        Assert.Null(difference.Sql);
    }

    private static DatabaseSchemaSnapshot Snapshot(SchemaConstraint key) =>
        new([new SchemaRelation("CHILD", false, 0, null, [], [key], [])]);

    [Fact]
    public void DropsAllChangedForeignKeysBeforeReusingTheirIndexNames()
    {
        var first = new SchemaConstraint("FK_FIRST", "FOREIGN KEY", ["PARENT_ID"], "PARENT",
            ["ID"], null, null, null) { IndexName = "IX_FIRST" };
        var second = first with { Name = "FK_SECOND", IndexName = "IX_SECOND" };
        var parentKey = new SchemaConstraint("PK_PARENT", "PRIMARY KEY", ["ID"], null, [], null, null, null);
        var parent = new SchemaRelation("PARENT", false, 0, null, [], [parentKey], []);
        DatabaseSchemaSnapshot WithKeys(params SchemaConstraint[] keys) =>
            new([parent, new SchemaRelation("CHILD", false, 0, null, [], keys, [])]);

        var result = FirebirdSchemaComparison.Compare(WithKeys(first, second),
            WithKeys(first with { IndexName = "IX_SECOND" }, second with { IndexName = "IX_FIRST" }));

        Assert.Equal(2, result.Differences.Count);
        var commands = FirebirdSqlScriptParser.Parse(result.MigrationSql);
        Assert.Collection(commands,
            command => Assert.Contains("DROP CONSTRAINT", command.Sql),
            command => Assert.Contains("DROP CONSTRAINT", command.Sql),
            command => Assert.Contains("USING INDEX \"IX_FIRST\"", command.Sql),
            command => Assert.Contains("USING INDEX \"IX_SECOND\"", command.Sql));
    }

    [Fact]
    public void ReportsDifferentExceptionBytesWhenDecodedTextMatches()
    {
        var source = new SchemaCatalogObject(SchemaObject.Exception, "EX_TEST", "invalid �")
            { CatalogSignature = "E3" };
        var target = source with { CatalogSignature = "EFBFBD" };
        var result = FirebirdSchemaComparison.Compare(new([]) { OtherObjects = [source] },
            new([]) { OtherObjects = [target] });

        var difference = Assert.Single(result.Differences);
        Assert.Equal(SchemaChange.Different, difference.Change);
        Assert.Contains("E3", difference.SourceDefinition);
        Assert.Null(difference.Sql);
    }
}
