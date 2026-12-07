using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Application.Sql;

internal static class FirebirdViewDependencies
{
    private enum QueryClause { OutsideQuery, Select, From }

    internal static IEnumerable<string> FindProcedureCalls(string source, IReadOnlySet<string> knownProcedures)
    {
        var tokens = FirebirdSqlFormatter.Tokenize(source).Where(token => !token.IsComment).ToArray();
        var scopes = new Stack<QueryClause>();
        var clause = QueryClause.OutsideQuery;
        for (var index = 0; index < tokens.Length; index++)
        {
            var text = tokens[index].Text.ToUpperInvariant();
            switch (text)
            {
                case "(":
                    scopes.Push(clause);
                    clause = QueryClause.OutsideQuery;
                    break;
                case ")" when scopes.TryPop(out var outer):
                    clause = outer;
                    break;
                case "SELECT":
                    clause = QueryClause.Select;
                    break;
                case "WHERE" or "GROUP" or "HAVING" or "ORDER" or "PLAN" or "ROWS" or "UNION":
                    clause = QueryClause.OutsideQuery;
                    break;
                case "FROM" or "JOIN" or ",":
                    if (text == "FROM" && clause == QueryClause.Select)
                        clause = QueryClause.From;
                    if (clause != QueryClause.From || index + 2 >= tokens.Length)
                        break;

                    var start = index + 1;
                    var name = NormalizeIdentifier(tokens[start]);
                    if (name is null)
                        break;
                    var afterName = start + 1;
                    if (tokens[afterName].Text == "." && afterName + 2 < tokens.Length &&
                        NormalizeIdentifier(tokens[afterName + 1]) is { } member)
                    {
                        name += "." + member;
                        afterName += 2;
                    }
                    if (tokens[afterName].Text == "(" && knownProcedures.Contains(name))
                        yield return name;
                    break;
            }
        }
    }

    private static string? NormalizeIdentifier(FirebirdSqlFormatter.Token token) =>
        token.Text.StartsWith('"') ? token.Text : token.IsWord ? QuoteIdentifier(token.Text.ToUpperInvariant()) : null;
}
