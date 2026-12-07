using System.Data.Common;
using System.Text;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal sealed partial class FirebirdProviderConnectionFactory
{
    private sealed partial class FirebirdProviderConnection
    {
        private static async Task<IReadOnlyList<SchemaCatalogObject>> ReadOtherSchemaObjectsAsync(
            Func<string, Func<DbDataReader, Task>, Task> read,
            HashSet<(string Relation, string Field)> catalogFields, CancellationToken token)
        {
            var objects = new List<SchemaCatalogObject>();
            string Field(string relation, string alias, string column, string fallback = "NULL") =>
                catalogFields.Contains((relation, column)) ? $"{alias}.{column}" : fallback;
            static string RoutineName(string name, string? package) =>
                package is null ? QuoteIdentifier(name) : $"{QuoteIdentifier(package)}.{QuoteIdentifier(name)}";

            var parameters = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var parameterSql = $"""
                SELECT pp.RDB$PROCEDURE_NAME, {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$PACKAGE_NAME")},
                       pp.RDB$PARAMETER_NAME, pp.RDB$PARAMETER_TYPE, f.RDB$FIELD_NAME,
                       f.RDB$FIELD_TYPE, f.RDB$FIELD_SUB_TYPE, f.RDB$FIELD_LENGTH, f.RDB$FIELD_SCALE,
                       f.RDB$CHARACTER_LENGTH, f.RDB$FIELD_PRECISION, cs.RDB$CHARACTER_SET_NAME,
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$NULL_FLAG", "0")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$DEFAULT_SOURCE")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$RELATION_NAME")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$FIELD_NAME")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$PARAMETER_MECHANISM")}
                FROM RDB$PROCEDURE_PARAMETERS pp
                JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = pp.RDB$FIELD_SOURCE
                LEFT JOIN RDB$CHARACTER_SETS cs ON cs.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
                ORDER BY 1, 2, pp.RDB$PARAMETER_TYPE, pp.RDB$PARAMETER_NUMBER
                """;
            await read(parameterSql, async row =>
            {
                var name = RoutineName(ReadName(row, 0)!, ReadName(row, 1));
                if (!parameters.TryGetValue(name, out var prior))
                    parameters.Add(name, prior = []);
                var type = DescribeFieldType(
                    $"type code: {Number(row, 5)}; subtype: {Number(row, 6) ?? 0}; length: {Number(row, 7)}; " +
                    $"scale: {Number(row, 8)}; character length: {Number(row, 9) ?? Number(row, 7)}; precision: {Number(row, 10)}");
                var domain = ReadName(row, 4);
                var relation = ReadName(row, 14);
                var member = ReadName(row, 15);
                var declaration = new StringBuilder(Number(row, 3) == 0 ? "IN " : "OUT ");
                declaration.Append(QuoteIdentifier(ReadName(row, 2)!)).Append(' ');
                if (relation is not null && member is not null)
                    declaration.Append("TYPE OF COLUMN ").Append(QuoteIdentifier(relation)).Append('.').Append(QuoteIdentifier(member))
                        .Append(" (").Append(type).Append(')');
                else if (domain is not null && !domain.StartsWith("RDB$", StringComparison.Ordinal))
                {
                    if (Number(row, 16) == 1)
                        declaration.Append("TYPE OF ");
                    declaration.Append(QuoteIdentifier(domain)).Append(" (").Append(type).Append(')');
                }
                else
                    declaration.Append(type);
                if (ReadName(row, 11) is { } charset)
                    declaration.Append(" CHARACTER SET ").Append(QuoteIdentifier(charset));
                if (Number(row, 12) == 1)
                    declaration.Append(" NOT NULL");
                if (await ReadSchemaSourceAsync(row, 13, token).ConfigureAwait(false) is { } defaultSource)
                    declaration.Append(' ').Append(defaultSource);
                prior.Add(declaration.ToString());
            }).ConfigureAwait(false);

            var procedureSql = $"""
                SELECT p.RDB$PROCEDURE_NAME, {Field("RDB$PROCEDURES", "p", "RDB$PACKAGE_NAME")}, p.RDB$PROCEDURE_SOURCE,
                       {Field("RDB$PROCEDURES", "p", "RDB$ENGINE_NAME")}, {Field("RDB$PROCEDURES", "p", "RDB$ENTRYPOINT")}
                FROM RDB$PROCEDURES p WHERE COALESCE(p.RDB$SYSTEM_FLAG, 0) = 0
                ORDER BY 1, 2
                """;
            await read(procedureSql, async row =>
            {
                var name = RoutineName(ReadName(row, 0)!, ReadName(row, 1));
                var declaration = parameters.TryGetValue(name, out var args) ? string.Join("\n", args) + "\n\n" : string.Empty;
                var body = await ReadSchemaSourceAsync(row, 2, token).ConfigureAwait(false);
                var engine = ReadName(row, 3);
                objects.Add(new(SchemaObject.Procedure, name, declaration + (engine is null ? body :
                    $"ENGINE {QuoteIdentifier(engine)}\nENTRY POINT {ReadName(row, 4)}\n{body}")));
            }).ConfigureAwait(false);

            var triggerSql = $"""
                SELECT t.RDB$TRIGGER_NAME, t.RDB$RELATION_NAME, t.RDB$TRIGGER_TYPE, t.RDB$TRIGGER_SEQUENCE,
                       t.RDB$TRIGGER_INACTIVE, t.RDB$TRIGGER_SOURCE,
                       {Field("RDB$TRIGGERS", "t", "RDB$ENGINE_NAME")}, {Field("RDB$TRIGGERS", "t", "RDB$ENTRYPOINT")}
                FROM RDB$TRIGGERS t
                WHERE COALESCE(t.RDB$SYSTEM_FLAG, 0) = 0 AND NOT EXISTS
                    (SELECT 1 FROM RDB$CHECK_CONSTRAINTS c WHERE c.RDB$TRIGGER_NAME = t.RDB$TRIGGER_NAME)
                ORDER BY 1
                """;
            await read(triggerSql, async row =>
            {
                var relation = ReadName(row, 1);
                var body = await ReadSchemaSourceAsync(row, 5, token).ConfigureAwait(false);
                var engine = ReadName(row, 6);
                objects.Add(new(SchemaObject.Trigger, ReadName(row, 0)!,
                    $"{(Number(row, 4) == 1 ? "INACTIVE" : "ACTIVE")} · TYPE {row.GetValue(2)} · POSITION {Number(row, 3) ?? 0}" +
                    (relation is null ? string.Empty : $" · ON {QuoteIdentifier(relation)}") +
                    (engine is null ? string.Empty : $"\nENGINE {QuoteIdentifier(engine)}\nENTRY POINT {ReadName(row, 7)}") +
                    $"\n\n{body}"));
            }).ConfigureAwait(false);

            var generatorSql = $"""
                SELECT g.RDB$GENERATOR_NAME, {Field("RDB$GENERATORS", "g", "RDB$INITIAL_VALUE", "0")},
                       {Field("RDB$GENERATORS", "g", "RDB$GENERATOR_INCREMENT", "1")}
                FROM RDB$GENERATORS g WHERE COALESCE(g.RDB$SYSTEM_FLAG, 0) = 0
                ORDER BY 1
                """;
            await read(generatorSql, row =>
            {
                var start = row.IsDBNull(1) ? 0 : Convert.ToInt64(row.GetValue(1));
                var increment = Number(row, 2) ?? 1;
                objects.Add(new(SchemaObject.Generator, ReadName(row, 0)!, $"START WITH {start}\nINCREMENT BY {increment}"));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await read("""
                SELECT RDB$EXCEPTION_NAME, RDB$MESSAGE FROM RDB$EXCEPTIONS
                WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0 ORDER BY 1
                """, row =>
            {
                objects.Add(new(SchemaObject.Exception, ReadName(row, 0)!, row.IsDBNull(1) ? string.Empty : row.GetString(1)));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            var indexSql = $"""
                SELECT i.RDB$INDEX_NAME, i.RDB$RELATION_NAME, i.RDB$UNIQUE_FLAG, i.RDB$INDEX_TYPE,
                       i.RDB$INDEX_INACTIVE, i.RDB$EXPRESSION_SOURCE,
                       {Field("RDB$INDICES", "i", "RDB$CONDITION_SOURCE")}, s.RDB$FIELD_NAME
                FROM RDB$INDICES i
                LEFT JOIN RDB$INDEX_SEGMENTS s ON s.RDB$INDEX_NAME = i.RDB$INDEX_NAME
                WHERE COALESCE(i.RDB$SYSTEM_FLAG, 0) = 0 AND NOT EXISTS
                    (SELECT 1 FROM RDB$RELATION_CONSTRAINTS c WHERE c.RDB$INDEX_NAME = i.RDB$INDEX_NAME)
                ORDER BY 1, s.RDB$FIELD_POSITION
                """;
            var indexes = new Dictionary<string, (string Definition, List<string> Fields, string? Condition)>(StringComparer.Ordinal);
            await read(indexSql, async row =>
            {
                var name = ReadName(row, 0)!;
                if (!indexes.TryGetValue(name, out var index))
                {
                    var definition = $"{(Number(row, 2) == 1 ? "UNIQUE " : string.Empty)}" +
                        $"{(Number(row, 3) == 1 ? "DESCENDING" : "ASCENDING")} INDEX " +
                        $"ON {QuoteIdentifier(ReadName(row, 1)!)} · {(Number(row, 4) == 1 ? "INACTIVE" : "ACTIVE")}";
                    if (await ReadSchemaSourceAsync(row, 5, token).ConfigureAwait(false) is { } expression)
                        definition += $"\nCOMPUTED BY {expression}";
                    index = (definition, [], await ReadSchemaSourceAsync(row, 6, token).ConfigureAwait(false));
                    indexes.Add(name, index);
                }
                if (ReadName(row, 7) is { } field)
                    index.Fields.Add(QuoteIdentifier(field));
            }).ConfigureAwait(false);
            foreach (var (name, index) in indexes)
                objects.Add(new(SchemaObject.Index, name,
                    index.Definition + (index.Fields.Count == 0 ? string.Empty : $"\n({string.Join(", ", index.Fields)})") +
                    (index.Condition is null ? string.Empty : $"\nWHERE {index.Condition}")));

            return objects;
        }
    }
}
