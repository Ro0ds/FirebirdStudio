using System.Data.Common;
using System.Globalization;
using FirebirdStudio.Application.Connections;
using FirebirdSql.Data.FirebirdClient;
using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal sealed partial class FirebirdProviderConnectionFactory
{
    private sealed partial class FirebirdProviderConnection
    {
        private sealed record RecordColumn(string Name, short Type, short Scale, bool Nullable, string DataType)
        {
            public bool IsTextBlob => Type == 261 && DataType == "BLOB SUB_TYPE TEXT";
            public bool IsBinaryBlob => Type == 261 && !IsTextBlob;
            public bool RequiresServerCast => Type is 24 or 25 or 26 or 28 or 29;
        }

        private async Task<(List<string> Columns, bool CanEdit)> ReadTableKeyAsync(
            string tableName, DbTransaction? transaction, CancellationToken token)
        {
            const string sql = """
                SELECT S.RDB$FIELD_NAME, COALESCE(R.RDB$RELATION_TYPE, 0), COALESCE(R.RDB$SYSTEM_FLAG, 0)
                FROM RDB$RELATION_CONSTRAINTS RC
                JOIN RDB$INDEX_SEGMENTS S ON S.RDB$INDEX_NAME = RC.RDB$INDEX_NAME
                JOIN RDB$RELATIONS R ON R.RDB$RELATION_NAME = RC.RDB$RELATION_NAME
                WHERE RC.RDB$RELATION_NAME = @relationName AND RC.RDB$CONSTRAINT_TYPE = 'PRIMARY KEY'
                ORDER BY S.RDB$FIELD_POSITION
                """;
            await using var command = CreateCommand(sql, transaction);
            AddParameter(command, "@relationName", tableName);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var columns = new List<string>();
            var canEdit = false;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                columns.Add(reader.GetString(0).TrimEnd());
                canEdit = reader.GetInt16(1) == 0 && reader.GetInt16(2) == 0;
            }
            return (columns, canEdit);
        }

        private async Task<List<RecordColumn>> ReadEditableColumnsAsync(
            string tableName, TableRecordKey key, DbTransaction transaction, CancellationToken token)
        {
            var (keyColumns, canEdit) = await ReadTableKeyAsync(tableName, transaction, token).ConfigureAwait(false);
            if (!canEdit || !keyColumns.SequenceEqual(key.Columns, StringComparer.Ordinal) ||
                key.Values.Count != keyColumns.Count || key.Values.Any(value => value is null or DBNull))
                throw new InvalidOperationException("This record cannot be edited because its primary key is unavailable or has changed.");

            const string identityCatalogSql = """
                SELECT FIRST 1 1 FROM RDB$RELATION_FIELDS
                WHERE RDB$RELATION_NAME = 'RDB$RELATION_FIELDS' AND RDB$FIELD_NAME = 'RDB$IDENTITY_TYPE'
                """;
            bool hasIdentity;
            await using (var identity = CreateCommand(identityCatalogSql, transaction))
                hasIdentity = await identity.ExecuteScalarAsync(token).ConfigureAwait(false) is not null;

            var sql = """
                SELECT RF.RDB$FIELD_NAME, F.RDB$FIELD_TYPE, COALESCE(F.RDB$FIELD_SCALE, 0),
                       CASE WHEN RF.RDB$NULL_FLAG = 1 OR F.RDB$NULL_FLAG = 1 THEN 1 ELSE 0 END,
                       COALESCE(F.RDB$FIELD_SUB_TYPE, 0), F.RDB$FIELD_PRECISION
                FROM RDB$RELATION_FIELDS RF
                JOIN RDB$FIELDS F ON F.RDB$FIELD_NAME = RF.RDB$FIELD_SOURCE
                WHERE RF.RDB$RELATION_NAME = @relationName
                  AND F.RDB$COMPUTED_BLR IS NULL AND COALESCE(F.RDB$DIMENSIONS, 0) = 0
                  AND COALESCE(F.RDB$CHARACTER_SET_ID, 0) <> 1
                  AND F.RDB$FIELD_TYPE IN (7, 8, 10, 12, 13, 14, 16, 23, 24, 25, 26, 27, 28, 29, 35, 37, 261)
                  AND (F.RDB$FIELD_TYPE <> 261 OR COALESCE(F.RDB$FIELD_SUB_TYPE, 0) IN (0, 1))
                """ + (hasIdentity ? " AND RF.RDB$IDENTITY_TYPE IS NULL" : "") + " ORDER BY RF.RDB$FIELD_POSITION";
            await using var command = CreateCommand(sql, transaction);
            AddParameter(command, "@relationName", tableName);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var columns = new List<RecordColumn>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var name = reader.GetString(0).TrimEnd();
                var type = reader.GetInt16(1);
                var scale = reader.GetInt16(2);
                var dataType = type switch
                {
                    7 or 8 or 16 when scale < 0 => $"DECIMAL (*, {-scale})",
                    7 => "SMALLINT",
                    8 => "INTEGER",
                    10 => "FLOAT",
                    12 => "DATE",
                    13 => "TIME",
                    14 => "CHAR",
                    16 => "BIGINT",
                    23 => "BOOLEAN",
                    24 => "DECFLOAT(16)",
                    25 => "DECFLOAT(34)",
                    26 when scale < 0 => $"NUMERIC({(reader.IsDBNull(5) ? 38 : reader.GetInt16(5))}, {-scale})",
                    26 => "INT128",
                    27 => "DOUBLE PRECISION",
                    28 => "TIME WITH TIME ZONE",
                    29 => "TIMESTAMP WITH TIME ZONE",
                    35 => "TIMESTAMP",
                    37 => "VARCHAR",
                    261 when reader.GetInt16(4) == 1 => "BLOB SUB_TYPE TEXT",
                    261 => "BLOB",
                    _ => throw new InvalidOperationException("Unsupported editable column type.")
                };
                columns.Add(new(name, type, scale, reader.GetInt16(3) == 0, dataType));
            }
            return columns;
        }

        public async Task<TableRecord?> ReadTableRecordAsync(string tableName, TableRecordKey key, CancellationToken token)
        {
            await using var transaction = connection.BeginTransaction();
            var columns = await ReadEditableColumnsAsync(tableName, key, transaction, token).ConfigureAwait(false);
            var values = await ReadRecordValuesAsync(tableName, key, columns, transaction, false, token).ConfigureAwait(false);
            if (values is null)
                return null;

            return new TableRecord(key, columns.Select((column, index) =>
                new TableRecordField(column.Name, column.DataType, column.Nullable, values[index])).ToArray());
        }

        public async Task<bool> UpdateTableRecordAsync(string tableName, TableRecord original,
            IReadOnlyDictionary<string, string?> changes, CancellationToken token)
        {
            if (changes.Count == 0)
                return true;

            await using var transaction = connection.BeginTransaction();
            var editable = await ReadEditableColumnsAsync(tableName, original.Key, transaction, token).ConfigureAwait(false);
            var fieldMap = original.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
            var columns = editable.Where(column => changes.ContainsKey(column.Name)).ToArray();
            if (columns.Length != changes.Count ||
                columns.Any(column => !fieldMap.TryGetValue(column.Name, out var field) || field.DataType != column.DataType))
                throw new InvalidOperationException("Some of the selected fields are no longer editable.");

            var parameters = columns.Select(column => ParseRecordValue(column, changes[column.Name])).ToArray();
            var current = await ReadRecordValuesAsync(tableName, original.Key, columns, transaction, true, token).ConfigureAwait(false);
            if (current is null || !current.SequenceEqual(columns.Select(column => fieldMap[column.Name].Value), StringComparer.Ordinal))
                return false;

            var assignments = columns.Select((column, index) =>
            {
                var parameter = $"@value{index}";
                return $"{QuoteIdentifier(column.Name)} = " +
                    (column.RequiresServerCast ? $"CAST({parameter} AS {column.DataType})" : parameter);
            });
            await using var command = CreateCommand(
                $"UPDATE {QuoteIdentifier(tableName)} SET {string.Join(", ", assignments)} WHERE {RecordKeyPredicate(original.Key)}",
                transaction);
            BindRecordKey(command, original.Key);
            for (var index = 0; index < parameters.Length; index++)
            {
                if (columns[index].Type == 261 && command.CreateParameter() is FbParameter blob)
                {
                    blob.ParameterName = $"@value{index}";
                    blob.FbDbType = columns[index].IsTextBlob ? FbDbType.Text : FbDbType.Binary;
                    blob.Value = parameters[index];
                    command.Parameters.Add(blob);
                }
                else
                    AddParameter(command, $"@value{index}", parameters[index]);
            }

            if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                return false;
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }

        private async Task<bool> StageTableRecordDeletionAsync(string tableName, TableRecord original,
            DbTransaction transaction, CancellationToken token)
        {
            var columns = await ReadEditableColumnsAsync(tableName, original.Key, transaction, token).ConfigureAwait(false);
            if (!columns.Select(column => (column.Name, column.DataType))
                .SequenceEqual(original.Fields.Select(field => (field.Name, field.DataType))))
                return false;

            var current = await ReadRecordValuesAsync(tableName, original.Key, columns, transaction, true, token).ConfigureAwait(false);
            if (current is null || !current.SequenceEqual(original.Fields.Select(field => field.Value), StringComparer.Ordinal))
                return false;

            await using var command = CreateCommand(
                $"DELETE FROM {QuoteIdentifier(tableName)} WHERE {RecordKeyPredicate(original.Key)}", transaction);
            BindRecordKey(command, original.Key);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
        }

        private async Task<string?[]?> ReadRecordValuesAsync(string tableName, TableRecordKey key,
            IReadOnlyList<RecordColumn> columns, DbTransaction transaction, bool lockRow, CancellationToken token)
        {
            var fields = columns.Count == 0 ? "1" : string.Join(", ", columns.Select(column =>
                column.RequiresServerCast ? $"CAST({QuoteIdentifier(column.Name)} AS VARCHAR(128))" : QuoteIdentifier(column.Name)));
            var sql = $"SELECT {fields} FROM {QuoteIdentifier(tableName)} WHERE {RecordKeyPredicate(key)}" +
                      (lockRow ? " WITH LOCK" : "");
            await using var command = CreateCommand(sql, transaction);
            BindRecordKey(command, key);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
                return null;
            return columns.Select((column, index) =>
                reader.IsDBNull(index) ? null : FormatRecordValue(reader.GetValue(index), column)).ToArray();
        }

        private static string RecordKeyPredicate(TableRecordKey key) =>
            string.Join(" AND ", key.Columns.Select((name, index) => $"{QuoteIdentifier(name)} = @key{index}"));

        private static void BindRecordKey(DbCommand command, TableRecordKey key)
        {
            for (var index = 0; index < key.Values.Count; index++)
                AddParameter(command, $"@key{index}", key.Values[index]!);
        }

        private static string FormatRecordValue(object value, RecordColumn column) => value switch
        {
            byte[] bytes => Convert.ToHexString(bytes),
            decimal number when column.Scale < 0 => number.ToString($"F{-column.Scale}", CultureInfo.InvariantCulture),
            DateTime date => date.ToString(column.Type == 12 ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.ffff", CultureInfo.InvariantCulture),
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly time => time.ToString("HH:mm:ss.ffff", CultureInfo.InvariantCulture),
            TimeSpan time => time.ToString(@"hh\:mm\:ss\.ffff", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()!
        };

        private static object ParseRecordValue(RecordColumn column, string? value)
        {
            if (value is null)
                return column.Nullable ? DBNull.Value : throw new InvalidOperationException($"{column.Name} does not allow NULL.");
            var culture = CultureInfo.InvariantCulture;
            const NumberStyles decimalStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
            try
            {
                return column.Type switch
                {
                    7 or 8 or 16 when column.Scale < 0 => ParseScaledDecimal(value, -column.Scale),
                    7 => short.Parse(value, NumberStyles.Integer, culture),
                    8 => int.Parse(value, NumberStyles.Integer, culture),
                    10 => float.Parse(value, NumberStyles.Float, culture),
                    12 => DateTime.ParseExact(value, "yyyy-MM-dd", culture),
                    13 => TimeOnly.ParseExact(value, ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFF"], culture).ToTimeSpan(),
                    14 or 37 => value,
                    16 => long.Parse(value, NumberStyles.Integer, culture),
                    23 => bool.Parse(value),
                    24 or 25 or 26 or 28 or 29 => value,
                    27 => double.Parse(value, NumberStyles.Float, culture),
                    261 when column.IsTextBlob => value,
                    261 => Convert.FromHexString(string.Concat(value.Where(character => !char.IsWhiteSpace(character)))),
                    35 => DateTime.ParseExact(value, ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFF"], culture),
                    _ => throw new FormatException()
                };
            }
            catch (Exception error) when (error is FormatException or OverflowException)
            {
                throw new InvalidOperationException($"Enter a valid {column.DataType} value for {column.Name}.", error);
            }

            static decimal ParseScaledDecimal(string input, int scale)
            {
                var number = decimal.Parse(input, decimalStyle, CultureInfo.InvariantCulture);
                if (decimal.Round(number, scale) != number)
                    throw new FormatException();
                return number;
            }
        }
    }
}
