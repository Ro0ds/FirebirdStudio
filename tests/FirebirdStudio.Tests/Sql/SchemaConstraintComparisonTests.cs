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
