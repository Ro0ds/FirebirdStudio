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
            var ddlParameters = new Dictionary<string, List<(bool Input, string Sql, bool HasDefault)>>(StringComparer.Ordinal);
            var unsupportedProcedures = new HashSet<string>(StringComparer.Ordinal);
            var parameterSql = $"""
                SELECT pp.RDB$PROCEDURE_NAME, {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$PACKAGE_NAME")},
                       pp.RDB$PARAMETER_NAME, pp.RDB$PARAMETER_TYPE, f.RDB$FIELD_NAME,
                       f.RDB$FIELD_TYPE, f.RDB$FIELD_SUB_TYPE, f.RDB$FIELD_LENGTH, f.RDB$FIELD_SCALE,
                       f.RDB$CHARACTER_LENGTH, f.RDB$FIELD_PRECISION, cs.RDB$CHARACTER_SET_NAME,
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$NULL_FLAG", "0")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$DEFAULT_SOURCE")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$RELATION_NAME")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$FIELD_NAME")},
                       {Field("RDB$PROCEDURE_PARAMETERS", "pp", "RDB$PARAMETER_MECHANISM")},
                       f.RDB$DEFAULT_SOURCE, pp.RDB$DESCRIPTION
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
                if (!ddlParameters.TryGetValue(name, out var definitions))
                    ddlParameters.Add(name, definitions = []);
                var type = DescribeFieldType(
                    $"type code: {Number(row, 5)}; subtype: {Number(row, 6) ?? 0}; length: {Number(row, 7)}; " +
                    $"scale: {Number(row, 8)}; character length: {Number(row, 9) ?? Number(row, 7)}; precision: {Number(row, 10)}");
                var domain = ReadName(row, 4);
                var relation = ReadName(row, 14);
                var member = ReadName(row, 15);
                var parameterName = QuoteIdentifier(ReadName(row, 2)!);
                var input = Number(row, 3) == 0;
                var declaration = new StringBuilder(input ? "IN " : "OUT ");
                declaration.Append(parameterName).Append(' ');
                var ddlType = type;
                if (relation is not null && member is not null)
                {
                    ddlType = $"TYPE OF COLUMN {QuoteIdentifier(relation)}.{QuoteIdentifier(member)}";
                    declaration.Append("TYPE OF COLUMN ").Append(QuoteIdentifier(relation)).Append('.').Append(QuoteIdentifier(member))
                        .Append(" (").Append(type).Append(')');
                }
                else if (domain is not null && !domain.StartsWith("RDB$", StringComparison.Ordinal))
                {
                    ddlType = QuoteIdentifier(domain);
                    if (Number(row, 16) == 1)
                    {
                        declaration.Append("TYPE OF ");
                        ddlType = "TYPE OF " + ddlType;
                    }
                    declaration.Append(QuoteIdentifier(domain)).Append(" (").Append(type).Append(')');
                }
                else
                    declaration.Append(type);
                if (ReadName(row, 11) is { } charset)
                {
                    declaration.Append(" CHARACTER SET ").Append(QuoteIdentifier(charset));
                    if (ddlType == type)
                        ddlType += " CHARACTER SET " + QuoteIdentifier(charset);
                }
                if (Number(row, 12) == 1)
                {
                    declaration.Append(" NOT NULL");
                    ddlType += " NOT NULL";
                }
                var defaultSource = await ReadSchemaSourceAsync(row, 13, token).ConfigureAwait(false);
                if (defaultSource is null && input && relation is null &&
                    domain?.StartsWith("RDB$", StringComparison.Ordinal) == true)
                    defaultSource = await ReadSchemaSourceAsync(row, 17, token).ConfigureAwait(false);
                if (defaultSource is not null)
                {
                    declaration.Append(' ').Append(defaultSource);
                    ddlType += " " + defaultSource;
                }
                prior.Add(declaration.ToString());
                definitions.Add((input, $"{parameterName} {ddlType}", defaultSource is not null));
                if (ReadName(row, 1) is null &&
                    await ReadSchemaSourceAsync(row, 18, token).ConfigureAwait(false) is { Length: > 0 } description)
                    objects.Add(new(SchemaObject.ProcedureParameterComment, $"{name}.{parameterName}", description)
                    {
                        CreateSql = $"COMMENT ON PARAMETER {name}.{parameterName} IS '{description.Replace("'", "''", StringComparison.Ordinal)}'",
                        Dependencies = [new(SchemaObject.Procedure, name)]
                    });
                if (type.StartsWith("TYPE ", StringComparison.Ordinal) || Number(row, 5) is 11 or 26 or 40)
                    unsupportedProcedures.Add(name);
            }).ConfigureAwait(false);

            var procedureSql = $"""
                SELECT p.RDB$PROCEDURE_NAME, {Field("RDB$PROCEDURES", "p", "RDB$PACKAGE_NAME")}, p.RDB$PROCEDURE_SOURCE,
                       {Field("RDB$PROCEDURES", "p", "RDB$ENGINE_NAME")}, {Field("RDB$PROCEDURES", "p", "RDB$ENTRYPOINT")},
                       {Field("RDB$PROCEDURES", "p", "RDB$SQL_SECURITY")}
                FROM RDB$PROCEDURES p WHERE COALESCE(p.RDB$SYSTEM_FLAG, 0) = 0
                ORDER BY 1, 2
                """;
            await read(procedureSql, async row =>
            {
                var package = ReadName(row, 1);
                var name = RoutineName(ReadName(row, 0)!, package);
                var declaration = parameters.TryGetValue(name, out var args) ? string.Join("\n", args) + "\n\n" : string.Empty;
                var body = await ReadSchemaSourceAsync(row, 2, token).ConfigureAwait(false);
                var engine = ReadName(row, 3);
                var definitions = ddlParameters.GetValueOrDefault(name) ?? [];
                string? sql = null;
                if (package is null && engine is null && row.IsDBNull(5) && !string.IsNullOrWhiteSpace(body) &&
                    !unsupportedProcedures.Contains(name))
                {
                    var input = definitions.Where(parameter => parameter.Input).Select(parameter => parameter.Sql).ToArray();
                    var output = definitions.Where(parameter => !parameter.Input).Select(parameter => parameter.Sql).ToArray();
                    sql = $"CREATE PROCEDURE {name}" +
                        (input.Length == 0 ? string.Empty : $" ({string.Join(", ", input)})") +
                        (output.Length == 0 ? string.Empty : $"\nRETURNS ({string.Join(", ", output)})") + $"\n{WithPsqlIntroducer(body)}";
                }
                objects.Add(new(SchemaObject.Procedure, name, declaration + (engine is null ? body :
                    $"ENGINE {QuoteIdentifier(engine)}\nENTRY POINT {ReadName(row, 4)}\n{body}"))
                {
                    CreateSql = sql,
                    InputCount = definitions.Count(parameter => parameter.Input),
                    RequiredInputCount = definitions.Count(parameter => parameter.Input && !parameter.HasDefault)
                });
            }).ConfigureAwait(false);

            var triggerSql = $"""
                SELECT t.RDB$TRIGGER_NAME, t.RDB$RELATION_NAME, t.RDB$TRIGGER_TYPE, t.RDB$TRIGGER_SEQUENCE,
                       t.RDB$TRIGGER_INACTIVE, t.RDB$TRIGGER_SOURCE,
                       {Field("RDB$TRIGGERS", "t", "RDB$ENGINE_NAME")}, {Field("RDB$TRIGGERS", "t", "RDB$ENTRYPOINT")},
                       {Field("RDB$TRIGGERS", "t", "RDB$SQL_SECURITY")}
                FROM RDB$TRIGGERS t
                WHERE COALESCE(t.RDB$SYSTEM_FLAG, 0) = 0 AND NOT EXISTS
                    (SELECT 1 FROM RDB$CHECK_CONSTRAINTS c WHERE c.RDB$TRIGGER_NAME = t.RDB$TRIGGER_NAME)
                ORDER BY 1
                """;
            await read(triggerSql, async row =>
            {
                var relation = ReadName(row, 1);
                var name = ReadName(row, 0)!;
                var state = Number(row, 4) == 1 ? "INACTIVE" : "ACTIVE";
                var position = Number(row, 3) ?? 0;
                var triggerType = Convert.ToInt64(row.GetValue(2));
                var events = triggerType switch
                {
                    1 or 2 => "INSERT", 3 or 4 => "UPDATE", 5 or 6 => "DELETE",
                    17 or 18 => "INSERT OR UPDATE", 25 or 26 => "INSERT OR DELETE",
                    27 or 28 => "UPDATE OR DELETE", 113 or 114 => "INSERT OR UPDATE OR DELETE",
                    _ => null
                };
                var body = await ReadSchemaSourceAsync(row, 5, token).ConfigureAwait(false);
                var engine = ReadName(row, 6);
                objects.Add(new(SchemaObject.Trigger, name,
                    $"{state} · TYPE {triggerType} · POSITION {position}" +
                    (relation is null ? string.Empty : $" · ON {QuoteIdentifier(relation)}") +
                    (engine is null ? string.Empty : $"\nENGINE {QuoteIdentifier(engine)}\nENTRY POINT {ReadName(row, 7)}") +
                    $"\n\n{body}")
                {
                    CreateSql = relation is not null && events is not null && engine is null && row.IsDBNull(8) &&
                                !string.IsNullOrWhiteSpace(body)
                        ? $"CREATE TRIGGER {QuoteIdentifier(name)} FOR {QuoteIdentifier(relation)} {state} " +
                          $"{(triggerType % 2 == 1 ? "BEFORE" : "AFTER")} {events} POSITION {position}\n{WithPsqlIntroducer(body)}"
                        : null,
                    Dependencies = relation is null ? [] : [new SchemaDependency(SchemaObject.Table, relation)]
                });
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
                var name = ReadName(row, 0)!;
                objects.Add(new(SchemaObject.Generator, name, $"START WITH {start}\nINCREMENT BY {increment}")
                {
                    CreateSql = start == 0 && increment == 1 ? $"CREATE GENERATOR {QuoteIdentifier(name)}" : null,
                    GeneratorStart = start,
                    GeneratorIncrement = increment
                });
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            string? databaseCharset = null;
            await read("SELECT RDB$CHARACTER_SET_NAME FROM RDB$DATABASE", row =>
            {
                databaseCharset = ReadName(row, 0);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await read("""
                SELECT RDB$EXCEPTION_NAME, RDB$MESSAGE,
                       CAST(RDB$MESSAGE AS VARCHAR(1021) CHARACTER SET OCTETS) FROM RDB$EXCEPTIONS
                WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0 ORDER BY 1
                """, row =>
            {
                var name = ReadName(row, 0)!;
                var bytes = row.IsDBNull(2) ? [] : (byte[])row.GetValue(2);
                var message = FirebirdCatalogText.Decode(bytes,
                    row.IsDBNull(1) ? string.Empty : row.GetString(1), databaseCharset);
                objects.Add(new(SchemaObject.Exception, name, message)
                {
                    CatalogSignature = row.IsDBNull(2) ? null : Convert.ToHexString(bytes),
                    // Firebird stores exception messages as NONE. Preserve the original bytes
                    // through connections using different character sets.
                    CreateSql = $"CREATE EXCEPTION {QuoteIdentifier(name)} " +
                        (bytes.Any(value => value is < 32 or > 126)
                            ? $"_NONE x'{Convert.ToHexString(bytes)}'"
                            : $"'{message.Replace("'", "''", StringComparison.Ordinal)}'")
                });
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
            var indexes = new Dictionary<string, (string Definition, string Relation, List<string> Fields,
                string? Condition, bool Active, bool Unique, bool Descending, string? Expression)>(StringComparer.Ordinal);
            await read(indexSql, async row =>
            {
                var name = ReadName(row, 0)!;
                if (!indexes.TryGetValue(name, out var index))
                {
                    var relation = ReadName(row, 1)!;
                    var unique = Number(row, 2) == 1;
                    var descending = Number(row, 3) == 1;
                    var active = Number(row, 4) != 1;
                    var expression = await ReadSchemaSourceAsync(row, 5, token).ConfigureAwait(false);
                    if (expression is not null)
                        expression = NormalizeIndexExpression(expression);
                    var definition = $"{(unique ? "UNIQUE " : string.Empty)}" +
                        $"{(descending ? "DESCENDING" : "ASCENDING")} INDEX " +
                        $"ON {QuoteIdentifier(relation)} · {(active ? "ACTIVE" : "INACTIVE")}";
                    if (expression is not null)
                        definition += $"\nCOMPUTED BY {expression}";
                    index = (definition, relation, [], await ReadSchemaSourceAsync(row, 6, token).ConfigureAwait(false),
                        active, unique, descending, expression);
                    indexes.Add(name, index);
                }
                if (ReadName(row, 7) is { } field)
                    index.Fields.Add(field);
            }).ConfigureAwait(false);
            foreach (var (name, index) in indexes)
            {
                var columns = string.Join(", ", index.Fields.Select(QuoteIdentifier));
                objects.Add(new(SchemaObject.Index, name,
                    index.Definition + (index.Fields.Count == 0 ? string.Empty : $"\n({columns})") +
                    (index.Condition is null ? string.Empty : $"\nWHERE {index.Condition}"))
                {
                    CreateSql = index.Active && index.Condition is null && (index.Expression is not null || index.Fields.Count > 0)
                        ? $"CREATE {(index.Unique ? "UNIQUE " : string.Empty)}{(index.Descending ? "DESCENDING " : string.Empty)}" +
                          $"INDEX {QuoteIdentifier(name)} ON {QuoteIdentifier(index.Relation)} " +
                          (index.Expression is { } expression ? $"COMPUTED BY ({expression})" : $"({columns})")
                        : null,
                    Dependencies = index.Fields.Count == 0 ? [new(SchemaObject.Table, index.Relation)] :
                        index.Fields.Select(field => new SchemaDependency(SchemaObject.Table, index.Relation, field)).ToArray()
                });
            }

            return objects;
        }
    }
}
