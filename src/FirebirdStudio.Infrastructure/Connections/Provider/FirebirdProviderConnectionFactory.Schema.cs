using System.Data.Common;
using System.Text.Json;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal sealed partial class FirebirdProviderConnectionFactory
{
    private sealed partial class FirebirdProviderConnection
    {
        public async Task<DatabaseSchemaSnapshot> ReadSchemaSnapshotAsync(CancellationToken cancellationToken)
        {
            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken)
                .ConfigureAwait(false);
            const string userRelations = "COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0";
            var relations = new Dictionary<string, SchemaRelation>(StringComparer.Ordinal);
            const string relationSql = """
                SELECT r.RDB$RELATION_NAME, COALESCE(r.RDB$RELATION_TYPE, 0),
                       CASE WHEN r.RDB$VIEW_BLR IS NULL THEN 0 ELSE 1 END, r.RDB$VIEW_SOURCE
                FROM RDB$RELATIONS r WHERE
                """;
            await ReadAsync(relationSql + " " + userRelations, async row =>
            {
                var name = ReadName(row, 0)!;
                relations.Add(name, new SchemaRelation(name, row.GetInt32(2) == 1, row.GetInt32(1),
                    await ReadSchemaSourceAsync(row, 3, cancellationToken).ConfigureAwait(false),
                    new List<SchemaColumn>(), new List<SchemaConstraint>(), new List<string>()));
            }).ConfigureAwait(false);

            // Detection by catalog shape also works for databases restored from an older ODS.
            const string catalogShapeSql = """
                SELECT RDB$RELATION_NAME, RDB$FIELD_NAME FROM RDB$RELATION_FIELDS
                WHERE RDB$RELATION_NAME IN ('RDB$RELATION_FIELDS', 'RDB$PROCEDURES', 'RDB$PROCEDURE_PARAMETERS',
                    'RDB$GENERATORS', 'RDB$INDICES', 'RDB$TRIGGERS', 'RDB$FUNCTION_ARGUMENTS')
                """;
            var catalogFields = new HashSet<(string Relation, string Field)>();
            await ReadAsync(catalogShapeSql, row =>
            {
                catalogFields.Add((ReadName(row, 0)!, ReadName(row, 1)!));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            var hasIdentity = catalogFields.Contains(("RDB$RELATION_FIELDS", "RDB$IDENTITY_TYPE"));
            var identityFields = hasIdentity ? "rf.RDB$IDENTITY_TYPE, rf.RDB$GENERATOR_NAME" : "NULL, NULL";
            var columnSql = $"""
                SELECT r.RDB$RELATION_NAME, rf.RDB$FIELD_NAME, f.RDB$FIELD_NAME,
                       f.RDB$FIELD_TYPE, f.RDB$FIELD_SUB_TYPE, f.RDB$FIELD_LENGTH, f.RDB$FIELD_SCALE,
                       f.RDB$CHARACTER_LENGTH, f.RDB$FIELD_PRECISION, cs.RDB$CHARACTER_SET_NAME,
                       co.RDB$COLLATION_NAME, COALESCE(rf.RDB$NULL_FLAG, f.RDB$NULL_FLAG, 0),
                       rf.RDB$DEFAULT_SOURCE, f.RDB$DEFAULT_SOURCE, f.RDB$COMPUTED_SOURCE, f.RDB$DIMENSIONS,
                       {identityFields}, rf.RDB$NULL_FLAG, f.RDB$NULL_FLAG
                FROM RDB$RELATIONS r JOIN RDB$RELATION_FIELDS rf ON rf.RDB$RELATION_NAME = r.RDB$RELATION_NAME
                JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = rf.RDB$FIELD_SOURCE
                LEFT JOIN RDB$CHARACTER_SETS cs ON cs.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
                LEFT JOIN RDB$COLLATIONS co ON co.RDB$CHARACTER_SET_ID = f.RDB$CHARACTER_SET_ID
                  AND co.RDB$COLLATION_ID = COALESCE(rf.RDB$COLLATION_ID, f.RDB$COLLATION_ID, 0)
                WHERE {userRelations}
                ORDER BY rf.RDB$RELATION_NAME, rf.RDB$FIELD_POSITION
                """;
            await ReadAsync(columnSql, async row =>
            {
                var relation = relations[ReadName(row, 0)!];
                var domainName = ReadName(row, 2)!;
                var domain = domainName.StartsWith("RDB$", StringComparison.Ordinal) ? null : domainName;
                var typeCode = Number(row, 3);
                var subtype = Number(row, 4) ?? 0;
                var type = FirebirdDdlPreview.DescribeFieldType(
                    $"type code: {typeCode}; subtype: {subtype}; length: {Number(row, 5)}; scale: {Number(row, 6)}; " +
                    $"character length: {Number(row, 7) ?? Number(row, 5)}; precision: {Number(row, 8)}");
                if (typeCode == 26 && subtype is 1 or 2)
                    type = $"{(subtype == 1 ? "NUMERIC" : "DECIMAL")}({Number(row, 8) ?? 38}, {Math.Abs(Number(row, 6) ?? 0)})";
                var charset = ReadName(row, 9);
                var collation = ReadName(row, 10);
                var notNull = Number(row, 11) == 1;
                var columnNotNull = Number(row, 18) == 1;
                var domainNotNull = Number(row, 19) == 1;
                var defaultSource = await ReadSchemaSourceAsync(row, 12, cancellationToken).ConfigureAwait(false)
                    ?? await ReadSchemaSourceAsync(row, 13, cancellationToken).ConfigureAwait(false);
                var computed = await ReadSchemaSourceAsync(row, 14, cancellationToken).ConfigureAwait(false);
                var dimensions = Number(row, 15);
                var identity = Number(row, 16);
                var generator = ReadName(row, 17);
                var definition = domain is null ? type : FirebirdDdlPreview.QuoteIdentifier(domain);
                if (domain is null && charset is not null && (typeCode is 14 or 37 || typeCode == 261 && subtype == 1))
                    definition += " CHARACTER SET " + FirebirdDdlPreview.QuoteIdentifier(charset);
                if (!string.IsNullOrWhiteSpace(defaultSource))
                    definition += " " + defaultSource;
                if (notNull)
                    definition += " NOT NULL";
                if (collation is not null && typeCode is 14 or 37)
                    definition += " COLLATE " + FirebirdDdlPreview.QuoteIdentifier(collation);

                var supported = domain is null && dimensions.GetValueOrDefault() == 0 && computed is null &&
                    identity is null && generator is null && typeCode is not (11 or 40) &&
                    (typeCode != 261 || subtype is 0 or 1) && !type.StartsWith("TYPE ", StringComparison.Ordinal);
                var signature = JsonSerializer.Serialize(new
                {
                    Domain = domain, Type = type, Charset = charset, Collation = collation, DomainNotNull = domainNotNull,
                    Default = defaultSource, Computed = computed, Dimensions = dimensions, Identity = identity
                });
                ((List<SchemaColumn>)relation.Columns).Add(new SchemaColumn(ReadName(row, 1)!, definition,
                    signature, supported, notNull && defaultSource is null) { ColumnNotNull = columnNotNull });
            }).ConfigureAwait(false);

            const string constraintsSql = """
                SELECT rc.RDB$RELATION_NAME, rc.RDB$CONSTRAINT_NAME, rc.RDB$CONSTRAINT_TYPE, local_seg.RDB$FIELD_NAME,
                       parent_rc.RDB$RELATION_NAME, parent_seg.RDB$FIELD_NAME, refs.RDB$UPDATE_RULE,
                       refs.RDB$DELETE_RULE, tr.RDB$TRIGGER_SOURCE, rc.RDB$INDEX_NAME, idx.RDB$INDEX_TYPE
                FROM RDB$RELATION_CONSTRAINTS rc
                JOIN RDB$RELATIONS r ON r.RDB$RELATION_NAME = rc.RDB$RELATION_NAME
                LEFT JOIN RDB$INDICES idx ON idx.RDB$INDEX_NAME = rc.RDB$INDEX_NAME
                LEFT JOIN RDB$INDEX_SEGMENTS local_seg ON local_seg.RDB$INDEX_NAME = rc.RDB$INDEX_NAME
                LEFT JOIN RDB$REF_CONSTRAINTS refs ON refs.RDB$CONSTRAINT_NAME = rc.RDB$CONSTRAINT_NAME
                LEFT JOIN RDB$RELATION_CONSTRAINTS parent_rc ON parent_rc.RDB$CONSTRAINT_NAME = refs.RDB$CONST_NAME_UQ
                LEFT JOIN RDB$INDEX_SEGMENTS parent_seg ON parent_seg.RDB$INDEX_NAME = parent_rc.RDB$INDEX_NAME
                   AND parent_seg.RDB$FIELD_POSITION = local_seg.RDB$FIELD_POSITION
                LEFT JOIN RDB$CHECK_CONSTRAINTS chk ON chk.RDB$CONSTRAINT_NAME = rc.RDB$CONSTRAINT_NAME
                   AND rc.RDB$CONSTRAINT_TYPE = 'CHECK'
                LEFT JOIN RDB$TRIGGERS tr ON tr.RDB$TRIGGER_NAME = chk.RDB$TRIGGER_NAME
                WHERE COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0 AND rc.RDB$CONSTRAINT_TYPE IN ('PRIMARY KEY', 'UNIQUE', 'FOREIGN KEY', 'CHECK')
                ORDER BY rc.RDB$RELATION_NAME, rc.RDB$CONSTRAINT_NAME, local_seg.RDB$FIELD_POSITION, tr.RDB$TRIGGER_NAME
                """;
            SchemaConstraint? currentConstraint = null;
            await ReadAsync(constraintsSql, async row =>
            {
                var relation = relations[ReadName(row, 0)!];
                var name = ReadName(row, 1)!;
                if (currentConstraint is null || currentConstraint.Name != name ||
                    !ReferenceEquals(relation.Constraints.LastOrDefault(), currentConstraint))
                {
                    currentConstraint = new SchemaConstraint(name, ReadName(row, 2)!, new List<string>(),
                        ReadName(row, 4), new List<string>(), ReadName(row, 6), ReadName(row, 7),
                        await ReadSchemaSourceAsync(row, 8, cancellationToken).ConfigureAwait(false))
                    {
                        IndexName = ReadName(row, 9),
                        IndexDescending = Number(row, 10) == 1
                    };
                    ((List<SchemaConstraint>)relation.Constraints).Add(currentConstraint);
                }
                if (ReadName(row, 3) is { } local)
                    ((List<string>)currentConstraint.Columns).Add(local);
                if (ReadName(row, 5) is { } referenced)
                    ((List<string>)currentConstraint.ReferenceColumns).Add(referenced);
            }).ConfigureAwait(false);

            const string dependenciesSql = """
                SELECT DISTINCT d.RDB$DEPENDENT_NAME, d.RDB$DEPENDED_ON_NAME, d.RDB$DEPENDED_ON_TYPE
                FROM RDB$DEPENDENCIES d
                WHERE d.RDB$DEPENDENT_TYPE = 1 AND d.RDB$DEPENDED_ON_TYPE IN (0, 1, 5)
                ORDER BY 1, 2, 3
                """;
            var requiredProcedures = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            await ReadAsync(dependenciesSql, row =>
            {
                if (!relations.TryGetValue(ReadName(row, 0)!, out var view) || !view.IsView)
                    return Task.CompletedTask;
                var dependency = ReadName(row, 1)!;
                if (Number(row, 2) == 5)
                {
                    if (!requiredProcedures.TryGetValue(view.Name, out var procedures))
                        requiredProcedures.Add(view.Name, procedures = []);
                    procedures.Add(FirebirdDdlPreview.QuoteIdentifier(dependency));
                }
                else if (relations.ContainsKey(dependency))
                    ((List<string>)view.Dependencies).Add(dependency);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            var otherObjects = await ReadOtherSchemaObjectsAsync(ReadAsync, catalogFields, cancellationToken).ConfigureAwait(false);
            var otherDependencies = new Dictionary<(SchemaObject Kind, string Name), List<SchemaDependency>>();
            await ReadAsync("""
                SELECT DISTINCT d.RDB$DEPENDENT_TYPE, d.RDB$DEPENDENT_NAME, d.RDB$DEPENDED_ON_TYPE,
                       d.RDB$DEPENDED_ON_NAME, d.RDB$FIELD_NAME
                FROM RDB$DEPENDENCIES d WHERE d.RDB$DEPENDENT_TYPE IN (2, 5, 6)
                ORDER BY 1, 2, 3, 4, 5
                """, row =>
            {
                var kind = Number(row, 0) switch
                {
                    5 => SchemaObject.Procedure,
                    6 => SchemaObject.Index,
                    _ => SchemaObject.Trigger
                };
                var name = ReadName(row, 1)!;
                var dependency = ReadName(row, 3)!;
                var field = ReadName(row, 4);
                var reference = Number(row, 2) switch
                {
                    0 or 1 when relations.ContainsKey(dependency) => new SchemaDependency(SchemaObject.Table, dependency, field),
                    5 => new SchemaDependency(SchemaObject.Procedure, FirebirdDdlPreview.QuoteIdentifier(dependency)),
                    7 => new SchemaDependency(SchemaObject.Exception, dependency),
                    9 when !dependency.StartsWith("RDB$", StringComparison.Ordinal) => new SchemaDependency(SchemaObject.Domain, dependency),
                    14 => new SchemaDependency(SchemaObject.Generator, dependency),
                    15 => new SchemaDependency(SchemaObject.Function, dependency),
                    _ => null
                };
                if (reference is not null)
                {
                    var key = (kind, kind == SchemaObject.Procedure ? FirebirdDdlPreview.QuoteIdentifier(name) : name);
                    if (!otherDependencies.TryGetValue(key, out var dependencies))
                        otherDependencies.Add(key, dependencies = []);
                    dependencies.Add(reference);
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            var prerequisites = new HashSet<SchemaDependency>();
            await ReadAsync("""
                SELECT RDB$FIELD_NAME FROM RDB$FIELDS
                WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0 AND RDB$FIELD_NAME NOT STARTING WITH 'RDB$'
                """, row =>
            {
                prerequisites.Add(new(SchemaObject.Domain, ReadName(row, 0)!));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            await ReadAsync("""
                SELECT RDB$FUNCTION_NAME FROM RDB$FUNCTIONS
                WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0 AND RDB$MODULE_NAME IS NULL
                """, row =>
            {
                prerequisites.Add(new(SchemaObject.Function, ReadName(row, 0)!));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            var standaloneArgument = catalogFields.Contains(("RDB$FUNCTION_ARGUMENTS", "RDB$PACKAGE_NAME"))
                ? "AND a.RDB$PACKAGE_NAME IS NULL" : string.Empty;
            var externalFunctions = new List<(string Name, int ArgumentCount)>();
            await ReadAsync($"""
                SELECT f.RDB$FUNCTION_NAME, COUNT(a.RDB$ARGUMENT_POSITION)
                FROM RDB$FUNCTIONS f
                LEFT JOIN RDB$FUNCTION_ARGUMENTS a ON a.RDB$FUNCTION_NAME = f.RDB$FUNCTION_NAME
                    AND a.RDB$ARGUMENT_POSITION <> f.RDB$RETURN_ARGUMENT {standaloneArgument}
                WHERE COALESCE(f.RDB$SYSTEM_FLAG, 0) = 0 AND f.RDB$MODULE_NAME IS NOT NULL
                GROUP BY f.RDB$FUNCTION_NAME
                """, row =>
            {
                externalFunctions.Add((ReadName(row, 0)!, Number(row, 1) ?? 0));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            foreach (var (name, argumentCount) in externalFunctions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var arguments = string.Join(", ", Enumerable.Repeat("NULL", argumentCount));
                await using var command = CreateCommand(
                    $"SELECT {FirebirdDdlPreview.QuoteIdentifier(name)}({arguments}) FROM RDB$DATABASE", transaction);
                try
                {
                    // Preparing resolves the server's UDF module without invoking the function.
                    await command.PrepareAsync(cancellationToken).ConfigureAwait(false);
                    prerequisites.Add(new(SchemaObject.Function, name));
                }
                catch (DbException) when (!cancellationToken.IsCancellationRequested)
                {
                    // A declaration can exist in the catalog even when its module is unavailable.
                }
            }
            var snapshotRelations = relations.Values.OrderBy(item => item.Name, StringComparer.Ordinal)
                .Select(item => requiredProcedures.TryGetValue(item.Name, out var procedures)
                    ? item with { RequiredProcedures = procedures }
                    : item)
                .ToArray();
            return new DatabaseSchemaSnapshot(snapshotRelations)
            {
                OtherObjects = otherObjects.Select(item => otherDependencies.TryGetValue((item.Kind, item.Name), out var dependencies)
                    ? item with { Dependencies = item.Dependencies.Concat(dependencies).Distinct().ToArray() }
                    : item).ToArray(),
                SupportsColumnNullabilityDdl = hasIdentity,
                SupportsSequenceOptionsDdl = catalogFields.Contains(("RDB$GENERATORS", "RDB$GENERATOR_INCREMENT")),
                ExternalPrerequisites = prerequisites
            };

            async Task ReadAsync(string sql, Func<DbDataReader, Task> readRow)
            {
                await using var command = CreateCommand(sql, transaction);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    await readRow(reader).ConfigureAwait(false);
            }
        }

        private static int? Number(DbDataReader row, int index) =>
            row.IsDBNull(index) ? null : Convert.ToInt32(row.GetValue(index));

        private static string? ReadName(DbDataReader row, int index) =>
            row.IsDBNull(index) ? null : row.GetString(index).TrimEnd(' ');

        private static async Task<string?> ReadSchemaSourceAsync(DbDataReader row, int index, CancellationToken token)
        {
            if (row.IsDBNull(index))
                return null;
            using var reader = row.GetTextReader(index);
            return (await reader.ReadToEndAsync(token).ConfigureAwait(false)).Trim();
        }
    }
}
