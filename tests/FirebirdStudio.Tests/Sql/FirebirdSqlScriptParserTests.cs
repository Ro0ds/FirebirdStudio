using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Tests.Sql;

public sealed class FirebirdSqlScriptParserTests
{
    [Fact]
    public void SplitsFirebirdScriptAndPreservesPsqlAndQuotedDelimiters()
    {
        const string sql = """
            -- ignored ;
            SELECT 'a'';b', "ID;", q'{x';y}' FROM RDB$DATABASE;
            /* one /* nested ; */ two */
            SET TERM !! ;
            CREATE PROCEDURE P AS
            BEGIN
                INSERT INTO T VALUES ('!!');
            END!!
            SET TERM ; !!
            SELECT 1 FROM RDB$DATABASE
            """;

        var commands = FirebirdSqlScriptParser.Parse(sql, firstLine: 10);

        Assert.Equal([11, 14, 19], commands.Select(command => command.Line));
        Assert.Contains("q'{x';y}'", commands[0].Sql);
        Assert.Contains("VALUES ('!!');", commands[1].Sql);
        Assert.EndsWith("END", commands[1].Sql);
        Assert.True(FirebirdSqlScriptParser.HasPsqlVariables(commands[1].Sql));
        Assert.Equal("SELECT 1 FROM RDB$DATABASE", commands[2].Sql);
    }

    [Theory]
    [InlineData("SET TERM ^")]
    [InlineData("SET TERM ^ ; SELECT 1 FROM RDB$DATABASE")]
    [InlineData("SELECT q'{unfinished' FROM RDB$DATABASE;")]
    [InlineData("SELECT 1; /* unfinished")]
    [InlineData("SELECT 'unfinished")]
    [InlineData("SELECT 1; ROLLBACK RETAIN;")]
    public void InvalidScriptsFailDuringPreflight(string sql)
    {
        Assert.Throws<FirebirdSqlScriptParseException>(() => FirebirdSqlScriptParser.Parse(sql));
    }

    [Fact]
    public void RecognizesTransactionBoundariesAndNamesUnsupportedCommands()
    {
        var statements = FirebirdSqlScriptParser.Parse("SELECT 1 FROM RDB$DATABASE; commit work; /* note */ ROLLBACK;");
        Assert.Equal(
            new[] { SqlScriptTransactionControl.None, SqlScriptTransactionControl.Commit, SqlScriptTransactionControl.Rollback },
            statements.Select(statement => statement.Control));
        var error = Assert.Throws<FirebirdSqlScriptParseException>(() => FirebirdSqlScriptParser.Parse("\nSET AUTODDL OFF;", 15));
        Assert.Equal(16, error.Line);
        Assert.Contains("SET AUTODDL", error.Message);
    }

    [Fact]
    public void HandlesCommentsBetweenPsqlKeywords()
    {
        Assert.True(FirebirdSqlScriptParser.HasPsqlVariables("CREATE /* note */ OR ALTER PROCEDURE P AS BEGIN END"));
        Assert.Empty(FirebirdSqlScriptParser.Parse("-- comment only\r\n/* more */;"));
    }
}
