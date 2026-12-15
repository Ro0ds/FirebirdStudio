using System.Data;
using System.Data.Common;
using System.Globalization;
using FirebirdSql.Data.FirebirdClient;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal sealed partial class FirebirdProviderConnectionFactory
{
    private sealed partial class FirebirdProviderConnection
    {
        private const int GeneratorSyncMargin = 10;

        private sealed record GeneratorColumn(string Table, string Column, long Increment, bool Identity);

        private sealed record GeneratorCatalogRow(string Name, GeneratorColumn? Column, bool UnsupportedReference);

        public async Task<GeneratorSyncPreview> PreviewGeneratorSyncAsync(CancellationToken cancellationToken)
        {
            await using var transaction = await BeginGeneratorSyncAsync(cancellationToken).ConfigureAwait(false);
            var (singleUser, _) = await ReadGeneratorSyncModeAsync(transaction, cancellationToken).ConfigureAwait(false);
            var catalog = await ReadGeneratorCatalogAsync(transaction, null, cancellationToken).ConfigureAwait(false);
            var entries = new List<GeneratorSyncEntry>();
            foreach (var group in catalog.GroupBy(row => row.Name))
            {
                var column = ResolveGeneratorColumn(group);
                try
                {
                    entries.Add(await InspectGeneratorAsync(transaction, group.Key, column, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception exception) when (exception is DbException or OverflowException)
                {
                    entries.Add(new(group.Key, column?.Table, column?.Column, null, null, null, null,
                        GeneratorSyncStatus.ReadFailed, exception.Message));
                }
            }

            return new(singleUser, entries.OrderBy(entry => entry.Generator, StringComparer.Ordinal).ToArray());
        }

        public async Task<GeneratorSyncResult> ApplyGeneratorSyncAsync(GeneratorSyncEntry preview, CancellationToken cancellationToken)
        {
            if (preview.Status != GeneratorSyncStatus.Ready)
                return GeneratorSyncResult.PreviewChanged;

            await using (var transaction = await BeginGeneratorSyncAsync(cancellationToken).ConfigureAwait(false))
            {
                var (singleUser, odsMajor) = await ReadGeneratorSyncModeAsync(transaction, cancellationToken).ConfigureAwait(false);
                if (!singleUser)
                    return GeneratorSyncResult.RequiresSingleUser;

                var catalog = await ReadGeneratorCatalogAsync(transaction, preview.Generator, cancellationToken).ConfigureAwait(false);
                var column = ResolveGeneratorColumn(catalog);
                if (column is null)
                    return GeneratorSyncResult.PreviewChanged;

                var rechecked = await InspectGeneratorAsync(transaction, preview.Generator, column, cancellationToken).ConfigureAwait(false);
                if (rechecked != preview || rechecked.Proposed is not { } proposed)
                    return GeneratorSyncResult.PreviewChanged;

                // In ODS 13 (Firebird 4+) RESTART WITH specifies the next identity value.
                var sql = column.Identity
                    ? $"ALTER TABLE {QuoteIdentifier(column.Table)} ALTER {QuoteIdentifier(column.Column)} RESTART WITH " +
                      (odsMajor >= 13 ? rechecked.NextId!.Value : proposed).ToString(CultureInfo.InvariantCulture)
                    : $"SET GENERATOR {QuoteIdentifier(preview.Generator)} TO {proposed.ToString(CultureInfo.InvariantCulture)}";
                cancellationToken.ThrowIfCancellationRequested();
                await using var command = CreateCommand(sql, transaction);
                await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await using var verification = await BeginGeneratorSyncAsync(CancellationToken.None).ConfigureAwait(false);
            var actual = await ReadGeneratorValueAsync(verification, preview.Generator, CancellationToken.None).ConfigureAwait(false);
            return actual == preview.Proposed ? GeneratorSyncResult.Applied : GeneratorSyncResult.VerificationFailed;
        }

        private ValueTask<DbTransaction> BeginGeneratorSyncAsync(CancellationToken token)
        {
            if (new FbConnectionStringBuilder(connection.ConnectionString).Dialect != 3)
                throw new InvalidOperationException("Generator sync requires a SQL dialect 3 connection to read the full generator value.");
            return connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        }

        private async Task<(bool SingleUser, int OdsMajor)> ReadGeneratorSyncModeAsync(DbTransaction transaction, CancellationToken token)
        {
            await using var command = CreateCommand("SELECT MON$SHUTDOWN_MODE, MON$ODS_MAJOR FROM MON$DATABASE", transaction);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("Firebird did not report the database maintenance mode.");
            return (Number(reader, 0) == 2, Number(reader, 1).GetValueOrDefault());
        }

        private async Task<List<GeneratorCatalogRow>> ReadGeneratorCatalogAsync(
            DbTransaction transaction, string? generator, CancellationToken token)
        {
            const string shapeSql = """
                SELECT COUNT(*) FROM RDB$RELATION_FIELDS
                WHERE RDB$RELATION_NAME = 'RDB$RELATION_FIELDS' AND RDB$FIELD_NAME = 'RDB$GENERATOR_NAME'
                """;
            await using var shape = CreateCommand(shapeSql, transaction);
            var identitySupported = Convert.ToInt32(await shape.ExecuteScalarAsync(token).ConfigureAwait(false)) != 0;
            var identityFields = identitySupported ? "rf.RDB$RELATION_NAME, rf.RDB$FIELD_NAME" : "NULL, NULL";
            var identityJoin = identitySupported
                ? "LEFT JOIN RDB$RELATION_FIELDS rf ON rf.RDB$GENERATOR_NAME = g.RDB$GENERATOR_NAME AND rf.RDB$IDENTITY_TYPE IS NOT NULL"
                : "";
            var systemFilter = identitySupported ? "IN (0, 6)" : "= 0";
            var generatorFilter = generator is null ? "" : "AND g.RDB$GENERATOR_NAME = @generator";
            await using var command = CreateCommand($"""
                SELECT g.RDB$GENERATOR_NAME, {(identitySupported ? "COALESCE(g.RDB$GENERATOR_INCREMENT, 1)" : "1")},
                       {identityFields}, d.RDB$DEPENDENT_TYPE, d.RDB$DEPENDENT_NAME,
                       t.RDB$RELATION_NAME, t.RDB$TRIGGER_TYPE, COALESCE(t.RDB$TRIGGER_INACTIVE, 0), t.RDB$TRIGGER_SOURCE
                FROM RDB$GENERATORS g
                {identityJoin}
                LEFT JOIN RDB$DEPENDENCIES d ON d.RDB$DEPENDED_ON_NAME = g.RDB$GENERATOR_NAME AND d.RDB$DEPENDED_ON_TYPE = 14
                LEFT JOIN RDB$TRIGGERS t ON d.RDB$DEPENDENT_TYPE = 2 AND d.RDB$DEPENDENT_NAME = t.RDB$TRIGGER_NAME
                    AND COALESCE(t.RDB$SYSTEM_FLAG, 0) = 0
                WHERE COALESCE(g.RDB$SYSTEM_FLAG, 0) {systemFilter} {generatorFilter}
                """, transaction);
            if (generator is not null)
                AddParameter(command, "@generator", generator);

            var entries = new List<GeneratorCatalogRow>();
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var name = ReadName(reader, 0)!;
                var increment = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                var dependentType = Number(reader, 4);
                if (ReadName(reader, 2) is { } identityTable && ReadName(reader, 3) is { } identityColumn)
                {
                    var otherReference = dependentType is not null &&
                        !(dependentType is 0 or 9 && ReadName(reader, 5) == identityTable);
                    entries.Add(new(name, new(identityTable, identityColumn, increment, true), otherReference));
                }
                else if (dependentType is null)
                {
                    entries.Add(new(name, null, false));
                }
                else
                {
                    var table = ReadName(reader, 6);
                    var source = table is not null && Number(reader, 8) == 0 && Number(reader, 7) is 1 or 17 or 25 or 113
                        ? await ReadSchemaSourceAsync(reader, 9, token).ConfigureAwait(false) : null;
                    var assignment = source is null ? null : GeneratorTriggerAssignment.Find(source, name, increment);
                    entries.Add(assignment is { } match
                        ? new(name, new(table!, match.Column, match.Increment, false), false)
                        : new(name, null, true));
                }
            }

            return entries;
        }

        private static GeneratorColumn? ResolveGeneratorColumn(IEnumerable<GeneratorCatalogRow> rows)
        {
            GeneratorColumn? resolved = null;
            foreach (var row in rows)
            {
                if (row.UnsupportedReference)
                    return null;
                if (row.Column is not { } column)
                    continue;
                if (resolved is not null && resolved != column)
                    return null;
                resolved = column;
            }

            return resolved is { Increment: > 0 } ? resolved : null;
        }

        private async Task<GeneratorSyncEntry> InspectGeneratorAsync(
            DbTransaction transaction, string generator, GeneratorColumn? column, CancellationToken token)
        {
            if (column is null)
                return new(generator, null, null, null, null, null, null, GeneratorSyncStatus.Unresolved);

            const string columnSql = """
                SELECT f.RDB$FIELD_TYPE
                FROM RDB$RELATION_FIELDS rf
                JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = rf.RDB$FIELD_SOURCE
                JOIN RDB$RELATIONS r ON r.RDB$RELATION_NAME = rf.RDB$RELATION_NAME
                WHERE rf.RDB$RELATION_NAME = @tableName AND rf.RDB$FIELD_NAME = @columnName
                  AND COALESCE(r.RDB$SYSTEM_FLAG, 0) = 0 AND COALESCE(r.RDB$RELATION_TYPE, 0) = 0
                  AND COALESCE(f.RDB$FIELD_SCALE, 0) = 0 AND COALESCE(f.RDB$FIELD_SUB_TYPE, 0) = 0
                  AND f.RDB$COMPUTED_BLR IS NULL AND COALESCE(f.RDB$DIMENSIONS, 0) = 0
                """;
            await using var field = CreateCommand(columnSql, transaction);
            AddParameter(field, "@tableName", column.Table);
            AddParameter(field, "@columnName", column.Column);
            var maximumValue = Convert.ToInt32(await field.ExecuteScalarAsync(token).ConfigureAwait(false)) switch
            {
                7 => (long)short.MaxValue,
                8 => int.MaxValue,
                16 => long.MaxValue,
                _ => 0
            };
            if (maximumValue == 0)
                return new(generator, column.Table, column.Column, null, null, null, null, GeneratorSyncStatus.UnsupportedColumn);

            var current = await ReadGeneratorValueAsync(transaction, generator, token).ConfigureAwait(false);
            await using var max = CreateCommand(
                $"SELECT MAX({QuoteIdentifier(column.Column)}) FROM {QuoteIdentifier(column.Table)}", transaction);
            var value = await max.ExecuteScalarAsync(token).ConfigureAwait(false);
            long? highest = value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
            var result = new GeneratorSyncEntry(generator, column.Table, column.Column, current, highest,
                null, null, GeneratorSyncStatus.EmptyTable);
            if (highest is not { } id)
                return result;
            if (current >= id)
                return result with { Status = GeneratorSyncStatus.UpToDate };
            if (id > maximumValue - GeneratorSyncMargin ||
                column.Increment > maximumValue || id + GeneratorSyncMargin > maximumValue - column.Increment)
                return result with { Status = GeneratorSyncStatus.OutOfRange };

            var proposed = id + GeneratorSyncMargin;
            return result with { Proposed = proposed, NextId = proposed + column.Increment, Status = GeneratorSyncStatus.Ready };
        }

        private async Task<long> ReadGeneratorValueAsync(DbTransaction transaction, string generator, CancellationToken token)
        {
            await using var command = CreateCommand($"SELECT GEN_ID({QuoteIdentifier(generator)}, 0) FROM RDB$DATABASE", transaction);
            return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }
    }
}
