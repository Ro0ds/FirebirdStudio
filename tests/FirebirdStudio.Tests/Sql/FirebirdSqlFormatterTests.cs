using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Tests.Sql;

public sealed class FirebirdSqlFormatterTests
{
    [Fact]
    public void FormatsMinifiedSelectIntoClausesAndLines()
    {
        const string sql = "select c.name,c.email,o.total from customers c inner join orders o on o.customer_id=c.id where c.active=1 order by c.name;";
        var formatted = FormatAndNormalize(sql);

        Assert.Contains("SELECT c.name,\n    c.email,\n    o.total", formatted);
        Assert.Contains("\nFROM customers c", formatted);
        Assert.Contains("\nINNER JOIN orders o", formatted);
        Assert.Contains("\nWHERE c.active = 1", formatted);
        Assert.Contains("\nORDER BY c.name;", formatted);
    }

    [Fact]
    public void AppliesCustomClauseLayoutWithTheConfiguredIndent()
    {
        var options = new SqlFormatterOptions
        {
            UseCustomLayout = true,
            Layout = "SELECT\n  {columns}\nFROM\n  {tables}\nWHERE {conditions}\nORDER BY\n  {ordering}",
            IndentSpaces = 2,
            FinalSemicolon = SqlFinalSemicolon.Add
        };
        const string query = "select c.id, c.name from customer c where c.status is distinct from 1 order by c.name";
        const string expected = "SELECT\n  c.id,\n  c.name\nFROM\n  customer c\nWHERE c.status IS DISTINCT FROM 1\nORDER BY\n  c.name;\n";

        Assert.Equal(expected, FirebirdSqlFormatter.Format(query, options).ReplaceLineEndings("\n"));
        Assert.Equal(expected, FirebirdSqlFormatter.Format(expected, options).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void AppliesTheCustomLayoutAtEveryQueryLevelAndRestoresTheOuterClause()
    {
        var options = new SqlFormatterOptions
        {
            UseCustomLayout = true,
            Layout = "SELECT\n{columns}\nFROM\n{tables}\nWHERE\n{conditions}",
            IndentSpaces = 2
        };
        const string query = """
            select (select (select max(i.total) from invoice i where i.order_id = o.id)
                from orders o where o.customer_id = c.id), c.id
            from customer c where exists (select 1 from orders o where o.customer_id = c.id)
                and c.active = 1;
            """;
        const string expected = """
            SELECT
              (
                SELECT
                  (
                    SELECT
                      max(i.total)
                    FROM
                      invoice i
                    WHERE
                      i.order_id = o.id
                  )
                FROM
                  orders o
                WHERE
                  o.customer_id = c.id
              ),
              c.id
            FROM
              customer c
            WHERE
              EXISTS (
                SELECT
                  1
                FROM
                  orders o
                WHERE
                  o.customer_id = c.id
              )
              AND c.active = 1;
            """;

        var formatted = FirebirdSqlFormatter.Format(query, options);
        Assert.Equal(expected.ReplaceLineEndings("\n") + "\n", formatted.ReplaceLineEndings("\n"));
        Assert.Equal(formatted, FirebirdSqlFormatter.Format(formatted, options));
    }

    [Theory]
    [InlineData("SELECT {columns} FROM {tables}")]
    [InlineData("SELECT {columns}\nSELECT {columns}")]
    [InlineData("SELECT {tables}")]
    [InlineData("SELECT {columns}\nDROP TABLE example")]
    public void RejectsInvalidLayouts(string layout)
    {
        Assert.False(SqlFormatterOptions.IsValidLayout(layout));
        const string query = "select id from customer";
        Assert.Equal(FirebirdSqlFormatter.Format(query),
            FirebirdSqlFormatter.Format(query, new() { UseCustomLayout = true, Layout = layout }));
    }

    [Fact]
    public void WrapsAtTokenBoundariesAndPreservesFirebirdLiterals()
    {
        const string sql = "select 'a long value with spaces and ''quotes''', q'[isn't; this still text?]', x'ABCD' from customer where status = 1 and name = 'Henry';";
        var formatted = FirebirdSqlFormatter.Format(sql, new() { WrapColumn = 40, FinalSemicolon = SqlFinalSemicolon.Remove })
            .ReplaceLineEndings("\n");

        Assert.Contains("SELECT\n    'a long value with spaces and ''quotes'''", formatted);
        Assert.Contains("q'[isn't; this still text?]'", formatted);
        Assert.Contains("x'ABCD'", formatted);
        Assert.EndsWith("name = 'Henry'\n", formatted);
        Assert.Single(FirebirdSqlScriptParser.Parse(formatted));
    }

    [Fact]
    public void PreservesScriptSeparatorsAndAddsFinalSemicolonBeforeTrailingComment()
    {
        var remove = new SqlFormatterOptions { FinalSemicolon = SqlFinalSemicolon.Remove };
        const string script = "select 1 from rdb$database; select 2 from rdb$database;";
        Assert.Equal(FirebirdSqlFormatter.Format(script), FirebirdSqlFormatter.Format(script, remove));

        var add = remove with { FinalSemicolon = SqlFinalSemicolon.Add };
        const string query = "select 1 from rdb$database -- final comment";
        Assert.EndsWith("rdb$database;\n-- final comment\n",
            FirebirdSqlFormatter.Format(query, add).ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("select e.* from empresa e", "SELECT e.*\nFROM empresa e")]
    [InlineData("select e.name from empresa e", "SELECT e.name\nFROM empresa e")]
    public void KeepsQualifiedColumnsAndWildcardsTogether(string sql, string expected)
    {
        var formatted = FormatAndNormalize(sql);

        Assert.Contains(expected, formatted);
        Assert.DoesNotContain("e. *", formatted);
        Assert.DoesNotContain("e. name", formatted);
    }

    [Fact]
    public void FormatsCreateTableColumnAndConstraintDefinitionsOnSeparateLines()
    {
        const string sql = "create table customer(id integer not null,name varchar(100),created_at timestamp,constraint pk_customer primary key(id));";
        var formatted = FormatAndNormalize(sql);

        Assert.Contains("CREATE TABLE customer (\n    id INTEGER NOT NULL,\n    name VARCHAR(100),\n    created_at TIMESTAMP,\n    CONSTRAINT pk_customer PRIMARY KEY (id)\n);", formatted);
    }

    [Theory]
    [InlineData("select cast(1 as numeric) from rdb$database;", "CAST(1 AS NUMERIC)")]
    [InlineData("select cast(base as numeric(14,2)) from rdb$database;", "CAST(base AS NUMERIC(14, 2))")]
    [InlineData("select cast((base + base_1) as numeric(14,2)) from rdb$database;", "CAST((base + base_1) AS NUMERIC(14, 2))")]
    public void DoesNotInsertSpacesAfterOpeningParentheses(string sql, string expected)
    {
        var formatted = FormatAndNormalize(sql);

        Assert.Contains(expected, formatted);
        Assert.DoesNotContain("( ", formatted);
    }

    [Fact]
    public void KeepsAllCreateTableColumnsAtTheSameIndentationWithCharacterSets()
    {
        const string sql = "CREATE TABLE \"EMPRESA\" (\"COD_EMP\" INTEGER NOT NULL,\"NOME\" VARCHAR(200) CHARACTER SET \"NONE\" NOT NULL,\"ENDERECO\" VARCHAR(60) CHARACTER SET \"NONE\",\"COD_CIDADE\" INTEGER,\"DDD_FONE\" NUMERIC(2,0),CONSTRAINT \"PK_EMPRESA\" PRIMARY KEY (\"COD_EMP\"));";
        var formatted = FormatAndNormalize(sql);
        var lines = formatted.Split('\n');

        Assert.Contains("    \"COD_EMP\" INTEGER NOT NULL,", lines);
        Assert.Contains("    \"NOME\" VARCHAR(200) CHARACTER SET \"NONE\" NOT NULL,", lines);
        Assert.Contains("    \"ENDERECO\" VARCHAR(60) CHARACTER SET \"NONE\",", lines);
        Assert.Contains("    \"COD_CIDADE\" INTEGER,", lines);
        Assert.Contains("    \"DDD_FONE\" NUMERIC(2, 0),", lines);
        Assert.Contains("    CONSTRAINT \"PK_EMPRESA\" PRIMARY KEY (\"COD_EMP\")", lines);
        Assert.DoesNotContain(lines, line => line.StartsWith("        ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("create index ix_customer_name on customer(name);", "CREATE INDEX ix_customer_name\nON customer(name);")]
    [InlineData("create view active_customer as select id,name from customer where active=1;", "CREATE VIEW active_customer\nAS\nSELECT id,\n    name\nFROM customer\nWHERE active = 1;")]
    [InlineData("alter table customer add column email varchar(120), drop column old_name;", "ALTER TABLE customer\nADD COLUMN email VARCHAR(120),\nDROP COLUMN old_name;")]
    public void FormatsCommonDdlStatementClauses(string sql, string expected)
    {
        var formatted = FormatAndNormalize(sql);

        Assert.Contains(expected, formatted);
    }

    [Fact]
    public void FormatsAlterTableDropAndAlterActionsAsSeparateClauses()
    {
        var formatted = FormatAndNormalize("alter table customer add column email varchar(120), drop column old_name, alter column name type varchar(80);");

        Assert.Contains("ALTER TABLE customer\nADD COLUMN email VARCHAR(120),\nDROP COLUMN old_name,\nALTER COLUMN name TYPE VARCHAR(80);", formatted);
    }

    [Theory]
    [InlineData("create domain d_customer_name as varchar(80) default 'unknown' not null check (value <> '');", "CREATE DOMAIN d_customer_name AS VARCHAR(80)\nDEFAULT 'unknown' NOT NULL\nCHECK (value <> '');")]
    [InlineData("create procedure p_test(a integer) returns(b integer) as begin b=a; suspend; end", "CREATE PROCEDURE p_test(a INTEGER)\nRETURNS (b INTEGER)\nAS\nBEGIN")]
    public void FormatsDomainAndProcedureDdl(string sql, string expected)
    {
        var formatted = FormatAndNormalize(sql);

        Assert.Contains(expected, formatted);
    }

    [Fact]
    public void FormatsCreateOrAlterTriggerClauses()
    {
        var formatted = FormatAndNormalize("create or alter trigger trg_customer for customer active before insert position 0 as begin new.created_at = current_timestamp; end");

        Assert.Contains("CREATE OR ALTER TRIGGER trg_customer FOR customer ACTIVE\nBEFORE INSERT\nPOSITION 0\nAS\nBEGIN", formatted);
    }

    [Fact]
    public void DoesNotTreatDomainCharacterSetAsAnUpdateSetClause()
    {
        var formatted = FormatAndNormalize("create domain d_name as varchar(80) character set \"NONE\" default 'unknown' not null;");

        Assert.Contains("VARCHAR(80) CHARACTER SET \"NONE\"\nDEFAULT 'unknown' NOT NULL;", formatted);
    }

    [Fact]
    public void KeepsMultiwordJoinModifiersTogether()
    {
        var formatted = FormatAndNormalize("select c.id from customer c left outer join orders o on o.customer_id=c.id;");

        Assert.Contains("LEFT OUTER JOIN orders o", formatted);
    }

    [Fact]
    public void FormatsExistingMultilineSelectListsConsistently()
    {
        const string sql = "SELECT\n    ID,\n    NAME\nFROM CUSTOMER\nWHERE ACTIVE = 1;";
        var formatted = FormatAndNormalize(sql);

        Assert.Contains("SELECT ID,\n    NAME\nFROM CUSTOMER\nWHERE ACTIVE = 1;", formatted);
    }

    [Fact]
    public void DoesNotRewriteStringLiteralsOrQuotedIdentifiers()
    {
        const string sql = "select \"select\", 'from  where  x', 'it''s ok' from customer where name='a  b';";
        var formatted = FormatAndNormalize(sql);

        Assert.Contains("\"select\"", formatted);
        Assert.Contains("'from  where  x'", formatted);
        Assert.Contains("'it''s ok'", formatted);
        Assert.Contains("'a  b'", formatted);
    }

    [Fact]
    public void KeepsCommentsAsCommentsAndOnTheirOwnLine()
    {
        const string sql = "select id from customer -- keep this\nwhere id=1 /* and this */;";
        var formatted = FormatAndNormalize(sql);

        Assert.Contains("-- keep this", formatted);
        Assert.Contains("/* and this */", formatted);
        Assert.Contains("\nWHERE id = 1", formatted);
    }

    [Fact]
    public void FormatsUpdateAssignmentsOnSeparateLines()
    {
        var formatted = FormatAndNormalize("update customer set name='A',active=1 where id=2;");

        Assert.Contains("UPDATE customer\nSET name = 'A',\n    active = 1\nWHERE id = 2;", formatted);
    }

    [Fact]
    public void HandlesProceduralBeginEndWithoutChangingLiterals()
    {
        const string sql = "execute block as begin if (1=1) then begin insert into log_table(message) values('begin end'); end end";
        var formatted = FormatAndNormalize(sql);

        Assert.Contains("BEGIN\n", formatted);
        Assert.Contains("'begin end'", formatted);
        Assert.Contains("END", formatted);
    }

    [Fact]
    public void PreservesNamedParameterTokens()
    {
        var formatted = FormatAndNormalize("select * from customer where id=:CUSTOMER_ID;");

        Assert.Contains("id = :CUSTOMER_ID", formatted);
    }

    [Fact]
    public void EmptyInputRemainsEmpty()
    {
        Assert.Equal(string.Empty, FormatAndNormalize("  \r\n "));
    }
    private static string FormatAndNormalize(string? sql) =>
        FirebirdSqlFormatter.Format(sql)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

}
