using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Tests.Sql;

public sealed class GridFilterTests
{
    [Fact]
    public void CombinesQuickSearchWithTypedRulesAndDistinguishesNullFromText()
    {
        var page = new SqlExecutionResult(["NAME", "TOTAL"],
            [["Spring NULL", "2"], ["Spring", "10"], ["Summer", "20"], ["Spring", "NULL"]],
            -1, true, TimeSpan.Zero)
        {
            SortValues = [["Spring NULL", 2], ["Spring", 10], ["Summer", 20], ["Spring", null]]
        };
        var rules = new GridFilterRule[]
        {
            new(1, "TOTAL", GridFilterOperator.GreaterOrEqual, "10"),
            new(1, "TOTAL", GridFilterOperator.IsNull, "")
        };
        var matches = new GridFilter("spring", rules, MatchAny: true).ApplyToPage(page);

        Assert.Equal(new[] { "10", "NULL" }, matches.Rows.Select(row => row[1]));
        Assert.Equal(new IComparable?[] { 10, null }, matches.SortValues!.Select(row => row[1]));
        Assert.True(matches.HasMoreRows);
        Assert.Empty(new GridFilter("spring", rules).ApplyToPage(page).Rows);

        var literalNull = new SqlExecutionResult(["NAME"], [["NULL"], ["NULL"]], -1, false, TimeSpan.Zero)
        {
            SortValues = [["NULL"], [null]]
        };
        Assert.Equal("NULL", Assert.Single(Assert.Single(
            new GridFilter("", [new(0, "NAME", GridFilterOperator.Equal, "NULL")]).ApplyToPage(literalNull).SortValues!)));
    }
}
