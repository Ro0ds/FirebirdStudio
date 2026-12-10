using System.Data.Common;
using FirebirdStudio.Application.Sql;
using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal sealed partial class FirebirdProviderConnectionFactory
{
    private sealed partial class FirebirdProviderConnection
    {
        private async Task<string> BuildTableFilterAsync(string tableName, GridFilter filter, DbTransaction? transaction,
            List<(string Name, object Value)> parameters, CancellationToken cancellationToken)
        {
            const string sql = """
                SELECT RF.RDB$FIELD_NAME, F.RDB$FIELD_TYPE, F.RDB$DIMENSIONS, F.RDB$CHARACTER_SET_ID
                FROM RDB$RELATION_FIELDS RF
                JOIN RDB$FIELDS F ON F.RDB$FIELD_NAME = RF.RDB$FIELD_SOURCE
                WHERE RF.RDB$RELATION_NAME = @relationName
                """;
            var columns = new Dictionary<string, (bool Text, bool Comparable)>(StringComparer.Ordinal);
            await using (var command = CreateCommand(sql, transaction))
            {
                AddParameter(command, "@relationName", tableName);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var type = reader.GetInt16(1);
                    var scalar = reader.IsDBNull(2) || reader.GetInt16(2) == 0;
                    var binary = !reader.IsDBNull(3) && reader.GetInt16(3) == 1;
                    columns.Add(reader.GetString(0).TrimEnd(),
                        (scalar && !binary && type is 14 or 37, scalar && !binary && type != 261));
                }
            }

            var groups = new List<string>(2);
            if (filter.Search.Length > 0)
            {
                parameters.Add(("@quickFilter", filter.Search));
                var expressions = columns.Where(column => column.Value.Text)
                    .Select(column => $"{QuoteIdentifier(column.Key)} CONTAINING @quickFilter").ToArray();
                groups.Add(expressions.Length == 0 ? "1 = 0" : "(" + string.Join(" OR ", expressions) + ")");
            }

            var rules = new List<string>(filter.Rules.Count);
            foreach (var rule in filter.Rules)
            {
                if (!columns.TryGetValue(rule.Column, out var column))
                    throw new InvalidOperationException($"Unknown filter column: {rule.Column}");
                var identifier = QuoteIdentifier(rule.Column);
                if (!rule.NeedsValue)
                {
                    rules.Add(identifier + (rule.Operator == GridFilterOperator.IsNull ? " IS NULL" : " IS NOT NULL"));
                    continue;
                }

                if (!column.Comparable)
                    throw new InvalidOperationException($"Only NULL checks are supported for filter column {rule.Column}.");

                var op = rule.Operator switch
                {
                    GridFilterOperator.Contains => "CONTAINING",
                    GridFilterOperator.StartsWith => "STARTING WITH",
                    GridFilterOperator.Equal => "=",
                    GridFilterOperator.NotEqual => "<>",
                    GridFilterOperator.Greater => ">",
                    GridFilterOperator.GreaterOrEqual => ">=",
                    GridFilterOperator.Less => "<",
                    GridFilterOperator.LessOrEqual => "<=",
                    _ => throw new ArgumentOutOfRangeException(nameof(filter))
                };
                if (!column.Text && rule.Operator is GridFilterOperator.Contains or GridFilterOperator.StartsWith)
                    identifier = $"CAST({identifier} AS VARCHAR(255))";
                var parameter = $"@filter{rules.Count}";
                if (rule.Operator == GridFilterOperator.StartsWith)
                {
                    identifier = $"UPPER({identifier})";
                    rules.Add($"{identifier} {op} UPPER(CAST({parameter} AS VARCHAR(512)))");
                }
                else
                    rules.Add($"{identifier} {op} {parameter}");
                parameters.Add((parameter, rule.Value));
            }

            if (rules.Count > 0)
                groups.Add("(" + string.Join(filter.MatchAny ? " OR " : " AND ", rules) + ")");
            return string.Join(" AND ", groups);
        }
    }
}
