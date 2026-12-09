using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Tests.Sql;

public sealed class SchemaDefinitionDiffTests
{
    [Fact]
    public void FindsChangesAcrossInsertionsAndReplacements()
    {
        var changes = SchemaDefinitionDiff.Compare("a\nb\nc\nd\ne", "a\nadded\nb\nchanged\nd\ne");
        Assert.Equal(new SchemaDefinitionChange(2, 0, 2, 1), changes[0]);
        Assert.Equal(new SchemaDefinitionChange(3, 1, 4, 1), changes[1]);
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public void TreatsLineEndingsAsEquivalent()
    {
        Assert.Empty(SchemaDefinitionDiff.Compare("a\r\nb", "a\nb"));
    }

    [Fact]
    public void FindsRemovedLines()
    {
        var change = Assert.Single(SchemaDefinitionDiff.Compare("a\nremoved\nb", "a\nb"));
        Assert.Equal(new SchemaDefinitionChange(2, 1, 2, 0), change);
    }
}
