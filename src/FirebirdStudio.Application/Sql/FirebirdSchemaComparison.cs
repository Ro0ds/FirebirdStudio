using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Application.Sql;

public enum SchemaChange { Missing, Different, TargetOnly, KindConflict }
public enum SchemaObject { Table, View, Column, Constraint, Procedure, Trigger, Generator, Exception, Index }

public sealed record SchemaDifference(SchemaChange Change, SchemaObject Object, string Name,
    string? SourceDefinition, string? TargetDefinition, string? Sql = null, string? TableName = null)
{
    public IReadOnlyList<SchemaDependency> BlockingDependencies { get; init; } = [];
}

public sealed record SchemaDependency(SchemaObject Object, string Name);

public sealed record SchemaComparisonResult(IReadOnlyList<SchemaDifference> Differences, string MigrationSql);

public sealed class SchemaMigrationException(SqlScriptCommand command, Exception cause) : Exception(cause.Message, cause)
{
    public SqlScriptCommand Command { get; } = command;
}

public static class FirebirdSchemaComparison
{
    public static async Task ApplyAsync(IFirebirdSessionManager sessions, ConnectionSessionInfo target,
        string migrationSql, CancellationToken cancellationToken)
    {
        var statements = FirebirdSqlScriptParser.Parse(migrationSql);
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
        var occupiedConstraintNames = target.Relations.SelectMany(item => item.Constraints)
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var pendingViews = new List<(SchemaRelation View, SchemaRelation? Target)>();
        var deferredKeys = new List<(SchemaRelation Table, SchemaConstraint Key)>();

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
                CompareColumns(relation, existing, target.SupportsColumnNullabilityDdl, differences);
                CompareConstraints(relation, existing, differences);
            }
        }

        foreach (var (table, key) in deferredKeys)
        {
            string? clause = key.Type switch
            {
                "FOREIGN KEY" when HasReferenceKey(key) => DescribeKey(key),
                "CHECK" when key.CheckSource?.StartsWith("CHECK ", StringComparison.OrdinalIgnoreCase) == true ||
                             key.CheckSource?.StartsWith("CHECK(", StringComparison.OrdinalIgnoreCase) == true => key.CheckSource,
                _ => null
            };
            var sql = clause is null || !HasAvailableConstraintName(key) ? null :
                $"ALTER TABLE {QuoteIdentifier(table.Name)} ADD {ConstraintPrefix(key)}{clause};";
            if (sql is not null && !HasGeneratedName(key))
                occupiedConstraintNames.Add(key.Name);
            differences.Add(new(SchemaChange.Missing, SchemaObject.Constraint,
                $"{QuoteIdentifier(table.Name)}.{QuoteIdentifier(key.Name)}", DescribeKey(key), null, sql, table.Name));
        }

        // Procedures must already be present. Relation dependencies may be generated in this migration.
        var targetProcedures = target.OtherObjects.Where(item => item.Kind == SchemaObject.Procedure)
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var missingProcedures = source.OtherObjects.Where(item => item.Kind == SchemaObject.Procedure && !targetProcedures.Contains(item.Name))
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        // On some databases, a selectable procedure in a view subquery is missing from the catalog dependencies.
        var viewProcedureBlockers = pendingViews.ToDictionary(item => item.View.Name, item =>
            item.View.RequiredProcedures.Where(name => !targetProcedures.Contains(name))
                .Concat(item.View.ViewSource is { } sql && missingProcedures.Count > 0
                    ? FirebirdViewDependencies.FindProcedureCalls(sql, missingProcedures)
                    : [])
                .Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
        var pendingNames = pendingViews.Select(item => item.View.Name).ToHashSet(StringComparer.Ordinal);
        while (pendingViews.Count > 0)
        {
            var index = pendingViews.FindIndex(item => viewProcedureBlockers[item.View.Name].Length == 0 &&
                item.View.Dependencies.All(IsAvailableRelation));
            if (index < 0)
                break;

            var (view, existing) = pendingViews[index];
            var definition = ViewDefinition(view);
            var sql = definition is null ? null : $"CREATE OR ALTER {definition};";
            differences.Add(new(existing is null ? SchemaChange.Missing : SchemaChange.Different, SchemaObject.View,
                view.Name, definition, existing is null ? null : ViewDefinition(existing), sql));
            pendingNames.Remove(view.Name);
            pendingViews.RemoveAt(index);
            if (sql is not null)
                availableRelations.Add(view.Name);
            else
                availableRelations.Remove(view.Name);
        }
        foreach (var (view, existing) in pendingViews)
            differences.Add(new(existing is null ? SchemaChange.Missing : SchemaChange.Different, SchemaObject.View,
                view.Name, ViewDefinition(view), existing is null ? null : ViewDefinition(existing))
            {
                BlockingDependencies = viewProcedureBlockers[view.Name]
                    .Select(name => new SchemaDependency(SchemaObject.Procedure, name))
                    .Concat(view.Dependencies.Where(name => !IsAvailableRelation(name))
                        .Select(name => new SchemaDependency(sourceByName.GetValueOrDefault(name)?.IsView == true
                            ? SchemaObject.View : SchemaObject.Table, name)))
                    .ToArray()
            });

        foreach (var extra in target.Relations.Where(item => !sourceByName.ContainsKey(item.Name))
                     .OrderBy(item => item.Name, StringComparer.Ordinal))
            differences.Add(new(SchemaChange.TargetOnly, extra.IsView ? SchemaObject.View : SchemaObject.Table,
                extra.Name, null, Describe(extra)));

        CompareCatalogObjects(source.OtherObjects, target.OtherObjects, differences);
        return new SchemaComparisonResult(differences, string.Join("\n\n", differences.Select(item => item.Sql).OfType<string>()));

        bool IsAvailableRelation(string name) => availableRelations.Contains(name) && !pendingNames.Contains(name);

        bool HasAvailableConstraintName(SchemaConstraint key) => HasGeneratedName(key) ||
            !occupiedConstraintNames.Contains(key.Name);

        bool HasReferenceKey(SchemaConstraint key)
        {
            if (key.ReferenceTable is not { } name || !availableRelations.Contains(name) ||
                key.Columns.Count == 0 || key.Columns.Count != key.ReferenceColumns.Count)
                return false;

            var reference = targetByName.GetValueOrDefault(name) ?? sourceByName[name];
            return reference.Constraints.Any(candidate => candidate.Type is "PRIMARY KEY" or "UNIQUE" &&
                candidate.Columns.SequenceEqual(key.ReferenceColumns));
        }
    }

    private static void CompareCatalogObjects(IReadOnlyList<SchemaCatalogObject> source,
        IReadOnlyList<SchemaCatalogObject> target, List<SchemaDifference> differences)
    {
        var remaining = target.ToDictionary(item => (item.Kind, item.Name));
        foreach (var item in source)
        {
            if (!remaining.Remove((item.Kind, item.Name), out var existing))
                differences.Add(new(SchemaChange.Missing, item.Kind, item.Name, item.Definition, null));
            else if (item.Definition != existing.Definition)
                differences.Add(new(SchemaChange.Different, item.Kind, item.Name, item.Definition, existing.Definition));
        }
        foreach (var item in remaining.Values)
            differences.Add(new(SchemaChange.TargetOnly, item.Kind, item.Name, null, item.Definition));
    }

    private static void CompareColumns(SchemaRelation source, SchemaRelation target, bool supportsNullabilityDdl,
        List<SchemaDifference> differences)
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

    private static void CompareConstraints(SchemaRelation source, SchemaRelation target, List<SchemaDifference> differences)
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
                differences.Add(new(SchemaChange.Missing, SchemaObject.Constraint, name, DescribeKey(key), null, TableName: source.Name));
            else if (DescribeKey(key) != DescribeKey(existing))
                differences.Add(new(SchemaChange.Different, SchemaObject.Constraint, name, DescribeKey(key), DescribeKey(existing), TableName: source.Name));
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

    private static string DescribeKey(SchemaConstraint key) =>
        $"{key.Type} ({string.Join(", ", key.Columns.Select(QuoteIdentifier))})" +
        (key.ReferenceTable is { } table
            ? $" REFERENCES {QuoteIdentifier(table)} ({string.Join(", ", key.ReferenceColumns.Select(QuoteIdentifier))})" +
                Rule("UPDATE", key.UpdateRule) + Rule("DELETE", key.DeleteRule) : string.Empty) +
        (key.CheckSource is { } check ? $" {check}" : string.Empty);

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
        var source = relation.ViewSource.Trim().TrimEnd(';');
        return $"VIEW {QuoteIdentifier(relation.Name)} ({string.Join(", ", relation.Columns.Select(column => QuoteIdentifier(column.Name)))}) AS\n{source}";
    }
}
