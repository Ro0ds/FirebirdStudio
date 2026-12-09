using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Application.Sql;

internal static class FirebirdViewDependencies
{
    private enum QueryClause { OutsideQuery, Select, From }

    internal static IEnumerable<(string Name, int Arguments)> FindProcedureCalls(string source, IReadOnlySet<string> knownProcedures)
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
                case "WHERE" or "GROUP" or "HAVING" or "ORDER" or "PLAN" or "ROWS" or "UNION" or "INTO" or ";":
                    clause = QueryClause.OutsideQuery;
                    break;
                case "FROM" or "JOIN" or ",":
                case "PROCEDURE" when index > 0 && tokens[index - 1].Text.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase):
                    if (text == "FROM" && clause == QueryClause.Select)
                        clause = QueryClause.From;
                    if ((text != "PROCEDURE" && clause != QueryClause.From) || index + 2 >= tokens.Length)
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
                    if (tokens[afterName].Text == "(" && knownProcedures.Contains(name) &&
                        CountArguments(tokens, afterName) is { } arguments)
                        yield return (name, arguments);
                    break;
            }
        }
    }

    private static int? CountArguments(FirebirdSqlFormatter.Token[] tokens, int opening)
    {
        var depth = 0;
        var count = 0;
        var hasArgument = false;
        for (var index = opening + 1; index < tokens.Length; index++)
        {
            switch (tokens[index].Text)
            {
                case ")" when depth == 0:
                    return hasArgument ? count + 1 : count;
                case "," when depth == 0:
                    count++;
                    hasArgument = false;
                    break;
                case "(":
                    depth++;
                    hasArgument = true;
                    break;
                case ")":
                    depth--;
                    break;
                default:
                    hasArgument = true;
                    break;
            }
        }
        return null;
    }

    private static string? NormalizeIdentifier(FirebirdSqlFormatter.Token token) =>
        token.Text.StartsWith('"') ? token.Text : token.IsWord ? QuoteIdentifier(token.Text.ToUpperInvariant()) : null;
}
