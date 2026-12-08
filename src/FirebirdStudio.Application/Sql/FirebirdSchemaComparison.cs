using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Application.Sql;

public enum SchemaChange { Missing, Different, TargetOnly, KindConflict }
public enum SchemaObject { Table, View, Column, Constraint, Procedure, Trigger, Generator, Exception, Index, Domain, Function, ProcedureParameterComment }

public sealed record SchemaDifference(SchemaChange Change, SchemaObject Object, string Name,
    string? SourceDefinition, string? TargetDefinition, string? Sql = null, string? TableName = null)
{
    public IReadOnlyList<SchemaDependency> BlockingDependencies { get; init; } = [];
    public bool IsPsql { get; init; }
    public string? ScriptIssue { get; init; }
    internal string? PreparationSql { get; init; }
}

public sealed record SchemaDependency(SchemaObject Object, string Name, string? Column = null, int? Arguments = null,
    int? RequiredArguments = null, int? MaximumArguments = null);

public sealed record SchemaComparisonResult(IReadOnlyList<SchemaDifference> Differences, string MigrationSql);

public sealed class SchemaMigrationException(SqlScriptCommand command, Exception cause) : Exception(cause.Message, cause)
{
    public SqlScriptCommand Command { get; } = command;
}

public static class FirebirdSchemaComparison
{
    public static async Task<int> ApplyAsync(IFirebirdSessionManager sessions, ConnectionSessionInfo target,
        string migrationSql, CancellationToken cancellationToken)
    {
        var statements = FirebirdSqlScriptParser.Parse(migrationSql, nestedBlockComments: false);
        if (statements.Count == 0 || statements.Any(item => item.Control != SqlScriptTransactionControl.None))
            throw new ArgumentException("A migration must contain SQL without transaction commands.", nameof(migrationSql));

        var commands = statements.Select(item => new SqlScriptCommand(item.Sql, item.Line, null)).ToList();
        // An explicit final commit makes the script runner use one transaction for all DDL.
        commands.Add(new SqlScriptCommand(string.Empty, statements[^1].Line, null, SqlScriptTransactionControl.Commit));
        SqlScriptCommand? current = null;
        try
        {
            await sessions.ExecuteScriptAsync(target, commands, (index, result) =>
            {
                current = result is null ? commands[index] : null;
                return Task.CompletedTask;
            }, cancellationToken).ConfigureAwait(false);
            return statements.Count;
        }
        catch (Exception exception) when (current is { Control: SqlScriptTransactionControl.None } &&
            exception is not OperationCanceledException)
        {
            throw new SchemaMigrationException(current, exception);
        }
    }

    public static SchemaComparisonResult Compare(DatabaseSchemaSnapshot source, DatabaseSchemaSnapshot target)
    {
        var differences = new List<SchemaDifference>();
        var sourceByName = source.Relations.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var targetByName = target.Relations.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var availableRelations = new HashSet<string>(targetByName.Keys, StringComparer.Ordinal);
        var availableColumns = target.Relations.SelectMany(item => item.Columns.Select(column => (item.Name, column.Name)))
            .ToHashSet();
        var availableKeys = target.Relations.ToDictionary(item => item.Name,
            item => item.Constraints.Where(IsReferenceKey).ToList(), StringComparer.Ordinal);
        var occupiedConstraintNames = target.Relations.SelectMany(item => item.Constraints)
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var pendingViews = new List<(SchemaRelation View, SchemaRelation? Target)>();
        var deferredKeys = new List<(SchemaRelation Table, SchemaConstraint Key)>();
        var changedForeignKeys = new List<(SchemaRelation Table, SchemaConstraint Key, SchemaConstraint Existing)>();
        var occupiedIndexes = target.Relations.SelectMany(table => table.Constraints)
            .Select(key => key.IndexName).OfType<string>()
            .Concat(target.OtherObjects.Where(item => item.Kind == SchemaObject.Index).Select(item => item.Name))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var relation in source.Relations.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            targetByName.TryGetValue(relation.Name, out var existing);
            var kind = relation.IsView ? SchemaObject.View : SchemaObject.Table;
            if (existing is not null && existing.IsView != relation.IsView)
            {
                differences.Add(new(SchemaChange.KindConflict, kind, relation.Name, Describe(relation), Describe(existing)));
                availableRelations.Remove(relation.Name);
                continue;
            }

            if (relation.IsView)
            {
                if (existing is null || ViewDefinition(relation) != ViewDefinition(existing))
                    pendingViews.Add((relation, existing));
            }
            else if (existing is null)
            {
                var name = QuoteIdentifier(relation.Name);
                string? create = null;
                var tableKeys = relation.Constraints.Where(key => key.Type is "PRIMARY KEY" or "UNIQUE").ToArray();
                var keys = tableKeys.Select(GenerateKey).ToArray();
                if (relation.RelationType == 0 && relation.Columns.Count > 0 &&
                    relation.Columns.All(column => column.CanGenerate) && keys.All(key => key is not null) &&
                    tableKeys.All(HasAvailableConstraintName))
                {
                    var definitions = relation.Columns.Select(column => $"{QuoteIdentifier(column.Name)} {column.Definition}")
                        .Concat(keys.Select(key => key!));
                    create = $"CREATE TABLE {name} (\n    {string.Join(",\n    ", definitions)}\n);";
                    availableRelations.Add(relation.Name);
                    availableColumns.UnionWith(relation.Columns.Select(column => (relation.Name, column.Name)));
                    availableKeys[relation.Name] = tableKeys.ToList();
                    occupiedConstraintNames.UnionWith(tableKeys.Where(key => !HasGeneratedName(key)).Select(key => key.Name));
                    deferredKeys.AddRange(relation.Constraints.Where(key => key.Type is not ("PRIMARY KEY" or "UNIQUE"))
                        .Select(key => (relation, key)));
                }
                differences.Add(new(SchemaChange.Missing, kind, relation.Name, Describe(relation), null, create));
            }
            else
            {
                if (relation.RelationType != existing.RelationType)
                    differences.Add(new(SchemaChange.Different, kind, relation.Name, Describe(relation), Describe(existing)));
                CompareColumns(relation, existing, target.SupportsColumnNullabilityDdl, differences, availableColumns);
                CompareConstraints(relation, existing, differences, deferredKeys, changedForeignKeys);
            }
        }

        foreach (var (table, key) in deferredKeys.OrderBy(item => item.Key.Type == "FOREIGN KEY"))
        {
            var hasColumns = key.Columns.All(column => availableColumns.Contains((table.Name, column)));
            var hasPrimaryKey = availableKeys.TryGetValue(table.Name, out var keys) && keys.Any(item => item.Type == "PRIMARY KEY");
            string? clause = !availableRelations.Contains(table.Name) || !hasColumns ? null : key.Type switch
            {
                "PRIMARY KEY" when !hasPrimaryKey && key.Columns.Count > 0 => DescribeKey(key),
                "UNIQUE" when key.Columns.Count > 0 => DescribeKey(key),
                "FOREIGN KEY" when HasReferenceKey(key) => DescribeKey(key),
                "CHECK" when key.CheckSource?.StartsWith("CHECK ", StringComparison.OrdinalIgnoreCase) == true ||
                             key.CheckSource?.StartsWith("CHECK(", StringComparison.OrdinalIgnoreCase) == true => key.CheckSource,
                _ => null
            };
            var index = ExplicitForeignIndex(key);
            var sql = clause is null || !HasAvailableConstraintName(key) || (index is not null && occupiedIndexes.Contains(index)) ? null :
                $"ALTER TABLE {QuoteIdentifier(table.Name)} ADD {ConstraintPrefix(key)}{clause};";
            if (sql is not null && !HasGeneratedName(key))
                occupiedConstraintNames.Add(key.Name);
            if (sql is not null && IsReferenceKey(key))
                availableKeys[table.Name].Add(key);
            differences.Add(new(SchemaChange.Missing, SchemaObject.Constraint,
                $"{QuoteIdentifier(table.Name)}.{QuoteIdentifier(key.Name)}", DescribeKey(key), null, sql, table.Name));
        }

        var replaceable = changedForeignKeys.Where(item => HasReferenceKey(item.Key) &&
            item.Key.Columns.All(column => availableColumns.Contains((item.Table.Name, column)))).ToHashSet();
        // A replacement may reuse an index released by another replacement in the same migration.
        while (true)
        {
            var releasedIndexes = replaceable.Select(item => item.Existing.IndexName).OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            if (replaceable.RemoveWhere(item => ExplicitForeignIndex(item.Key) is { } index &&
                occupiedIndexes.Contains(index) && !releasedIndexes.Contains(index)) == 0)
                break;
        }
        foreach (var item in changedForeignKeys)
        {
            var (table, key, existing) = item;
            var quotedTable = QuoteIdentifier(table.Name);
            var canReplace = replaceable.Contains(item);
            differences.Add(new(SchemaChange.Different, SchemaObject.Constraint,
                $"{quotedTable}.{QuoteIdentifier(key.Name)}", DescribeKey(key), DescribeKey(existing),
                canReplace ? $"ALTER TABLE {quotedTable} ADD {ConstraintPrefix(key)}{DescribeKey(key)};" : null, table.Name)
            {
                PreparationSql = canReplace
                    ? $"ALTER TABLE {quotedTable} DROP CONSTRAINT {QuoteIdentifier(existing.Name)};"
                    : null
            });
        }

        var availableObjects = target.OtherObjects.Select(item => new SchemaDependency(item.Kind, item.Name)).ToHashSet();
        availableObjects.UnionWith(target.ExternalPrerequisites);
        var sourceObjects = source.OtherObjects.Select(item => (item.Kind, item.Name)).ToHashSet();
        var targetObjects = target.OtherObjects.ToDictionary(item => (item.Kind, item.Name));
        var knownProcedures = source.OtherObjects.Where(item => item.Kind == SchemaObject.Procedure)
            .ToDictionary(item => item.Name, StringComparer.Ordinal);
        var knownProcedureNames = knownProcedures.Keys.ToHashSet(StringComparer.Ordinal);
        var procedureCallErrors = new Dictionary<(SchemaObject, string), SchemaDependency[]>();
        var invalidScripts = new Dictionary<(SchemaObject, string), string>();
        var pendingObjects = new List<SchemaCatalogObject>();
        var candidates = source.OtherObjects.Where(item =>
            item.Kind != SchemaObject.ProcedureParameterComment &&
            (!targetObjects.TryGetValue((item.Kind, item.Name), out var existing) ||
            (item.Kind is SchemaObject.Procedure or SchemaObject.Exception &&
             item.Definition != existing.Definition &&
             item.CreateSql?.StartsWith("CREATE ", StringComparison.Ordinal) == true))).ToArray();
        var changingProcedureInputs = candidates.Where(item => item.Kind == SchemaObject.Procedure &&
            targetObjects.TryGetValue((item.Kind, item.Name), out var existing) &&
            (item.InputCount != existing.InputCount || item.RequiredInputCount != existing.RequiredInputCount))
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var original in candidates)
        {
            var item = original;
            if (targetObjects.ContainsKey((item.Kind, item.Name)))
                item = item with { CreateSql = "ALTER " + item.CreateSql!["CREATE ".Length..] };
            if (item.Kind == SchemaObject.Generator && target.SupportsSequenceOptionsDdl &&
                item.GeneratorStart is { } start && item.GeneratorIncrement is { } increment)
                item = item with
                {
                    CreateSql = FormattableString.Invariant(
                        $"CREATE SEQUENCE {QuoteIdentifier(item.Name)} START WITH {start} INCREMENT BY {increment}")
                };
            if (!IsSerializableCreate(item, out var scriptIssue))
            {
                if (scriptIssue is not null)
                    invalidScripts[(item.Kind, item.Name)] = scriptIssue;
                continue;
            }
            if (item.Kind is not (SchemaObject.Procedure or SchemaObject.Trigger))
            {
                pendingObjects.Add(item);
                continue;
            }
            var calls = FirebirdViewDependencies.FindProcedureCalls(item.CreateSql!, knownProcedureNames).Distinct().ToArray();
            var errors = calls.Select(call => GetCallError(call.Name, call.Arguments)).OfType<SchemaDependency>().ToArray();
            if (errors.Length > 0)
            {
                procedureCallErrors[(item.Kind, item.Name)] = errors;
                continue;
            }
            pendingObjects.Add(item with
            {
                Dependencies = item.Dependencies.Concat(calls.Select(call => new SchemaDependency(SchemaObject.Procedure, call.Name)))
                    .Where(dependency => dependency.Object != item.Kind || dependency.Name != item.Name)
                    .Distinct().ToArray()
            });
        }
        var pendingDependencies = pendingObjects.ToDictionary(item => (item.Kind, item.Name), item => item.Dependencies);
        var scheduledObjects = new HashSet<(SchemaObject, string)>();
        var missingProcedures = source.OtherObjects.Where(item => item.Kind == SchemaObject.Procedure &&
                !availableObjects.Contains(new SchemaDependency(item.Kind, item.Name)))
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        // On some databases, a selectable procedure in a view subquery is missing from the catalog dependencies.
        var viewProcedureBlockers = pendingViews.ToDictionary(item => item.View.Name, item =>
            item.View.RequiredProcedures
                .Concat(item.View.ViewSource is { } sql && missingProcedures.Count > 0
                    ? FirebirdViewDependencies.FindProcedureCalls(sql, missingProcedures).Select(call => call.Name)
                    : [])
                .Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        var pendingNames = pendingViews.Select(item => item.View.Name).ToHashSet(StringComparer.Ordinal);
        while (pendingViews.Count > 0 || pendingObjects.Count > 0)
        {
            var before = pendingObjects.Count;
            for (var objectIndex = 0; objectIndex < pendingObjects.Count;)
            {
                var item = pendingObjects[objectIndex];
                if (!item.Dependencies.All(IsAvailable))
                {
                    objectIndex++;
                    continue;
                }
                targetObjects.TryGetValue((item.Kind, item.Name), out var existingObject);
                differences.Add(new(existingObject is null ? SchemaChange.Missing : SchemaChange.Different,
                    item.Kind, item.Name, item.Definition, existingObject?.Definition, item.CreateSql)
                {
                    IsPsql = item.Kind is SchemaObject.Procedure or SchemaObject.Trigger
                });
                scheduledObjects.Add((item.Kind, item.Name));
                availableObjects.Add(new(item.Kind, item.Name));
                pendingObjects.RemoveAt(objectIndex);
            }

            var index = pendingViews.FindIndex(item => viewProcedureBlockers[item.View.Name]
                .All(name => IsAvailable(new(SchemaObject.Procedure, name))) &&
                item.View.Dependencies.All(IsAvailableRelation));
            if (index < 0)
            {
                if (before == pendingObjects.Count)
                    break;
                continue;
            }

            var (view, existing) = pendingViews[index];
            var definition = ViewDefinition(view);
            var sql = definition is null ? null : $"CREATE OR ALTER {definition};";
            differences.Add(new(existing is null ? SchemaChange.Missing : SchemaChange.Different, SchemaObject.View,
                view.Name, definition, existing is null ? null : ViewDefinition(existing), sql));
            pendingNames.Remove(view.Name);
            pendingViews.RemoveAt(index);
            if (sql is not null)
            {
                availableRelations.Add(view.Name);
                availableColumns.RemoveWhere(column => column.Item1 == view.Name);
                availableColumns.UnionWith(view.Columns.Select(column => (view.Name, column.Name)));
            }
            else
                availableRelations.Remove(view.Name);
        }
        foreach (var (view, existing) in pendingViews)
            differences.Add(new(existing is null ? SchemaChange.Missing : SchemaChange.Different, SchemaObject.View,
                view.Name, ViewDefinition(view), existing is null ? null : ViewDefinition(existing))
            {
                BlockingDependencies = viewProcedureBlockers[view.Name]
                    .Select(name => new SchemaDependency(SchemaObject.Procedure, name))
                    .Where(dependency => !IsAvailable(dependency))
                    .Concat(view.Dependencies.Where(name => !IsAvailableRelation(name))
                        .Select(name => new SchemaDependency(sourceByName.GetValueOrDefault(name)?.IsView == true
                            ? SchemaObject.View : SchemaObject.Table, name)))
                    .ToArray()
            });

        foreach (var extra in target.Relations.Where(item => !sourceByName.ContainsKey(item.Name))
                     .OrderBy(item => item.Name, StringComparer.Ordinal))
            differences.Add(new(SchemaChange.TargetOnly, extra.IsView ? SchemaObject.View : SchemaObject.Table,
                extra.Name, null, Describe(extra)));

        foreach (var item in source.OtherObjects.Where(item => !scheduledObjects.Contains((item.Kind, item.Name))))
        {
            targetObjects.TryGetValue((item.Kind, item.Name), out var existing);
            if (existing is null || item.Definition != existing.Definition)
            {
                var commentSql = item.Kind == SchemaObject.ProcedureParameterComment && item.Dependencies.All(dependency =>
                    IsAvailable(dependency) &&
                    (!candidates.Any(candidate => candidate.Kind == dependency.Object && candidate.Name == dependency.Name) ||
                     scheduledObjects.Contains((dependency.Object, dependency.Name)))) ? item.CreateSql : null;
                differences.Add(new(existing is null ? SchemaChange.Missing : SchemaChange.Different,
                    item.Kind, item.Name, item.Definition, existing?.Definition, commentSql)
                {
                    BlockingDependencies = (pendingDependencies.GetValueOrDefault((item.Kind, item.Name)) ?? item.Dependencies)
                        .Where(dependency => !IsAvailable(dependency))
                        .Concat(procedureCallErrors.GetValueOrDefault((item.Kind, item.Name)) ?? []).ToArray(),
                    ScriptIssue = invalidScripts.GetValueOrDefault((item.Kind, item.Name))
                });
            }
        }
        foreach (var item in target.OtherObjects.Where(item => !sourceObjects.Contains((item.Kind, item.Name))))
            differences.Add(new(SchemaChange.TargetOnly, item.Kind, item.Name, null, item.Definition));
        return new SchemaComparisonResult(differences, BuildMigrationSql(differences));

        bool IsAvailableRelation(string name) => availableRelations.Contains(name) && !pendingNames.Contains(name);

        SchemaDependency? GetCallError(string name, int count)
        {
            var routine = changingProcedureInputs.Contains(name)
                ? knownProcedures[name]
                : targetObjects.GetValueOrDefault((SchemaObject.Procedure, name)) ?? knownProcedures[name];
            return routine.InputCount is { } maximum && routine.RequiredInputCount is { } minimum &&
                (count < minimum || count > maximum)
                ? new SchemaDependency(SchemaObject.Procedure, name, Arguments: count,
                    RequiredArguments: minimum, MaximumArguments: maximum)
                : null;
        }

        bool IsAvailable(SchemaDependency dependency) => dependency.Object is SchemaObject.Table or SchemaObject.View
            ? IsAvailableRelation(dependency.Name) &&
                (dependency.Column is null || availableColumns.Contains((dependency.Name, dependency.Column)))
            : availableObjects.Contains(dependency) &&
                (dependency.Object != SchemaObject.Procedure || !changingProcedureInputs.Contains(dependency.Name) ||
                 scheduledObjects.Contains((dependency.Object, dependency.Name)));

        bool HasAvailableConstraintName(SchemaConstraint key) => HasGeneratedName(key) ||
            !occupiedConstraintNames.Contains(key.Name);

        bool HasReferenceKey(SchemaConstraint key)
        {
            if (key.ReferenceTable is not { } name || !availableRelations.Contains(name) ||
                key.Columns.Count == 0 || key.Columns.Count != key.ReferenceColumns.Count)
                return false;

            return availableKeys.TryGetValue(name, out var keys) &&
                keys.Any(candidate => candidate.Columns.SequenceEqual(key.ReferenceColumns));
        }
    }

    private static bool IsReferenceKey(SchemaConstraint key) => key.Type is "PRIMARY KEY" or "UNIQUE";

    private static string BuildMigrationSql(IReadOnlyList<SchemaDifference> differences)
    {
        var changes = differences.Where(item => item.PreparationSql is not null)
            .Select(item => item with { Sql = item.PreparationSql })
            .Concat(differences.Where(item => item.Sql is not null)).ToArray();
        if (!changes.Any(item => item.IsPsql))
            return string.Join("\n\n", changes.Select(item => item.Sql!.TrimEnd().TrimEnd(';') + ";"));

        var terminator = "^";
        while (changes.Any(item => item.Sql!.Contains(terminator, StringComparison.Ordinal)))
            terminator += "^";
        var commands = changes.Select(item => item.Sql!.TrimEnd().TrimEnd(';') + "\n" + terminator);
        return $"SET TERM {terminator} ;\n\n" + string.Join("\n\n", commands) + $"\n\nSET TERM ; {terminator}";
    }

    private static bool IsSerializableCreate(SchemaCatalogObject item, out string? issue)
    {
        issue = null;
        if (item.CreateSql is not { } sql)
            return false;
        if (item.Kind is not (SchemaObject.Procedure or SchemaObject.Trigger))
            return true;

        var terminator = "^";
        while (sql.Contains(terminator, StringComparison.Ordinal))
            terminator += "^";
        try
        {
            return FirebirdSqlScriptParser.Parse($"SET TERM {terminator} ;\n{sql}\n{terminator}",
                nestedBlockComments: false).Count == 1;
        }
        catch (FirebirdSqlScriptParseException exception)
        {
            issue = exception.Message;
            return false;
        }
    }

    private static void CompareColumns(SchemaRelation source, SchemaRelation target, bool supportsNullabilityDdl,
        List<SchemaDifference> differences, HashSet<(string, string)> availableColumns)
    {
        var targetColumns = target.Columns.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var sourceColumns = source.Columns.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var orderedSource = source.Columns.Where(item => targetColumns.ContainsKey(item.Name)).Select(item => item.Name);
        var orderedTarget = target.Columns.Where(item => sourceColumns.Contains(item.Name)).Select(item => item.Name);
        if (!orderedSource.SequenceEqual(orderedTarget))
            differences.Add(new(SchemaChange.Different, SchemaObject.Table, source.Name,
                string.Join(", ", source.Columns.Select(item => QuoteIdentifier(item.Name))),
                string.Join(", ", target.Columns.Select(item => QuoteIdentifier(item.Name)))));

        foreach (var column in source.Columns)
        {
            var name = $"{QuoteIdentifier(source.Name)}.{QuoteIdentifier(column.Name)}";
            if (!targetColumns.TryGetValue(column.Name, out var existing))
            {
                var sql = source.RelationType == 0 && target.RelationType == 0 && column.CanGenerate && !column.RequiresValue
                    ? $"ALTER TABLE {QuoteIdentifier(source.Name)} ADD {QuoteIdentifier(column.Name)} {column.Definition};" : null;
                differences.Add(new(SchemaChange.Missing, SchemaObject.Column, name, ColumnDetails(column), null, sql, source.Name));
                if (sql is not null)
                    availableColumns.Add((source.Name, column.Name));
            }
            else if (column.CatalogSignature != existing.CatalogSignature || column.ColumnNotNull != existing.ColumnNotNull)
            {
                var sameDefinition = column.CatalogSignature == existing.CatalogSignature;
                var primaryKey = target.Constraints.Any(key => key.Type == "PRIMARY KEY" && key.Columns.Contains(column.Name));
                var sql = supportsNullabilityDdl && sameDefinition && source.RelationType == 0 && target.RelationType == 0 &&
                          column.CanGenerate && existing.CanGenerate && (column.ColumnNotNull || !primaryKey)
                    ? $"ALTER TABLE {QuoteIdentifier(source.Name)} ALTER COLUMN {QuoteIdentifier(column.Name)} " +
                      (column.ColumnNotNull ? "SET NOT NULL;" : "DROP NOT NULL;")
                    : null;
                differences.Add(new(SchemaChange.Different, SchemaObject.Column, name, ColumnDetails(column),
                    ColumnDetails(existing), sql, source.Name));
            }
        }
        foreach (var extra in target.Columns.Where(item => !sourceColumns.Contains(item.Name)))
            differences.Add(new(SchemaChange.TargetOnly, SchemaObject.Column,
                $"{QuoteIdentifier(target.Name)}.{QuoteIdentifier(extra.Name)}", null, ColumnDetails(extra), TableName: target.Name));
    }

    private static void CompareConstraints(SchemaRelation source, SchemaRelation target, List<SchemaDifference> differences,
        List<(SchemaRelation Table, SchemaConstraint Key)> deferredKeys,
        List<(SchemaRelation Table, SchemaConstraint Key, SchemaConstraint Existing)> changedForeignKeys)
    {
        var targetKeys = target.Constraints.ToDictionary(item => item.Name, StringComparer.Ordinal);
        foreach (var key in source.Constraints)
        {
            var name = $"{QuoteIdentifier(source.Name)}.{QuoteIdentifier(key.Name)}";
            if (HasGeneratedName(key))
            {
                var equivalent = targetKeys.Values.FirstOrDefault(candidate => HasGeneratedName(candidate) &&
                    DescribeKey(candidate) == DescribeKey(key));
                if (equivalent is not null)
                {
                    targetKeys.Remove(equivalent.Name);
                    continue;
                }
            }
            if (!targetKeys.Remove(key.Name, out var existing))
                deferredKeys.Add((source, key));
            else if (DescribeKey(key) != DescribeKey(existing))
            {
                if (key.Type == "FOREIGN KEY" && existing.Type == "FOREIGN KEY" && !HasGeneratedName(key))
                    changedForeignKeys.Add((source, key, existing));
                else
                    differences.Add(new(SchemaChange.Different, SchemaObject.Constraint, name, DescribeKey(key), DescribeKey(existing), TableName: source.Name));
            }
        }
        foreach (var extra in targetKeys.Values)
            differences.Add(new(SchemaChange.TargetOnly, SchemaObject.Constraint,
                $"{QuoteIdentifier(target.Name)}.{QuoteIdentifier(extra.Name)}", null, DescribeKey(extra), TableName: target.Name));
    }

    private static string? GenerateKey(SchemaConstraint key) =>
        key.Type is "PRIMARY KEY" or "UNIQUE" && key.Columns.Count > 0
            ? $"{ConstraintPrefix(key)}{key.Type} ({string.Join(", ", key.Columns.Select(QuoteIdentifier))})"
            : null;

    private static string ConstraintPrefix(SchemaConstraint key) =>
        HasGeneratedName(key) ? string.Empty : $"CONSTRAINT {QuoteIdentifier(key.Name)} ";

    private static bool HasGeneratedName(SchemaConstraint key) =>
        key.Name.StartsWith("INTEG_", StringComparison.Ordinal) && key.Name.Length > 6 &&
        key.Name.AsSpan(6).IndexOfAnyExceptInRange('0', '9') < 0;

    private static string Rule(string operation, string? rule) =>
        rule is "CASCADE" or "SET NULL" or "SET DEFAULT" ? $" ON {operation} {rule}" : string.Empty;

    private static string? ExplicitForeignIndex(SchemaConstraint key) =>
        key.Type == "FOREIGN KEY" && key.IndexName is { } name &&
        !(name.StartsWith("RDB$FOREIGN", StringComparison.Ordinal) &&
          name.AsSpan("RDB$FOREIGN".Length).IndexOfAnyExceptInRange('0', '9') < 0)
            ? name : null;

    private static string DescribeKey(SchemaConstraint key) =>
        $"{key.Type} ({string.Join(", ", key.Columns.Select(QuoteIdentifier))})" +
        (key.ReferenceTable is { } table
            ? $" REFERENCES {QuoteIdentifier(table)} ({string.Join(", ", key.ReferenceColumns.Select(QuoteIdentifier))})" +
                Rule("UPDATE", key.UpdateRule) + Rule("DELETE", key.DeleteRule) : string.Empty) +
        (key.CheckSource is { } check ? $" {check}" : string.Empty) +
        (ExplicitForeignIndex(key) is { } index
            ? $" USING {(key.IndexDescending ? "DESCENDING " : "")}INDEX {QuoteIdentifier(index)}"
            : string.Empty);

    private static string ColumnDetails(SchemaColumn column) =>
        column.CanGenerate ? column.Definition : column.Definition + "\n" + column.CatalogSignature;

    private static string Describe(SchemaRelation relation) => relation.IsView
        ? ViewDefinition(relation) ?? QuoteIdentifier(relation.Name)
        : $"{QuoteIdentifier(relation.Name)} ({relation.RelationType})\n" +
            string.Join("\n", relation.Columns.Select(column => $"{QuoteIdentifier(column.Name)} {ColumnDetails(column)}")
                .Concat(relation.Constraints.Select(key => $"{QuoteIdentifier(key.Name)} {DescribeKey(key)}")));

    private static string? ViewDefinition(SchemaRelation relation)
    {
        if (string.IsNullOrWhiteSpace(relation.ViewSource) || relation.Columns.Count == 0)
            return null;
        var source = relation.ViewSource.Trim().TrimEnd(';').TrimEnd();
        return $"VIEW {QuoteIdentifier(relation.Name)} ({string.Join(", ", relation.Columns.Select(column => QuoteIdentifier(column.Name)))}) AS\n{source}";
    }
}
