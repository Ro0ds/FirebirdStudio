using System.Text.RegularExpressions;
using FirebirdStudio.Core.Database;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal sealed partial class FirebirdProviderConnectionFactory
{
    private sealed partial class FirebirdProviderConnection
    {
        private sealed record FunctionCategory(string Kind, string Name, string Description, string Source)
        {
            public (string Kind, string Projection, string Source) Browse => (Kind, $"{Name}, {Description}", Source);
        }

        private FunctionCategory[]? _functionCategories;
        private bool _hasFunctionSource;
        private bool _hasFunctionEngine;
        private string[]? _nativeFunctionNames;

        private static bool IsCatalogFunction(string kind) =>
            kind.Equals("Functions", StringComparison.OrdinalIgnoreCase) || kind.Equals("Udfs", StringComparison.OrdinalIgnoreCase);

        private async Task<FunctionCategory[]> GetFunctionCategoriesAsync(CancellationToken cancellationToken)
        {
            if (_functionCategories is { } cached)
                return cached;

            const string sql = "SELECT TRIM(RDB$FIELD_NAME) FROM RDB$RELATION_FIELDS WHERE RDB$RELATION_NAME = 'RDB$FUNCTIONS'";
            var fields = new HashSet<string>(StringComparer.Ordinal);
            await using var command = CreateCommand(sql);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                fields.Add(reader.GetString(0));

            _hasFunctionSource = fields.Contains("RDB$FUNCTION_SOURCE");
            _hasFunctionEngine = fields.Contains("RDB$ENGINE_NAME");
            var qualified = fields.Contains("RDB$PACKAGE_NAME")
                ? "COALESCE(TRIM(RDB$PACKAGE_NAME) || '.', '') || TRIM(RDB$FUNCTION_NAME)"
                : "TRIM(RDB$FUNCTION_NAME)";
            var isLegacy = fields.Contains("RDB$LEGACY_FLAG") ? "COALESCE(RDB$LEGACY_FLAG, 0) = 1" :
                _hasFunctionSource ? "RDB$MODULE_NAME IS NOT NULL" : "1 = 1";
            return _functionCategories =
            [
                new("Functions", qualified, "'Stored or external function'", $"FROM RDB$FUNCTIONS WHERE NOT ({isLegacy})"),
                new("Udfs", qualified, "'Legacy external function (UDF)'", $"FROM RDB$FUNCTIONS WHERE {isLegacy}")
            ];
        }

        private string[] NativeFunctionNames()
        {
            if (_nativeFunctionNames is { } cached)
                return cached;
            var match = Regex.Match(ServerVersion, @"(?:^|[Vv])([0-9]+)\.[0-9]+", RegexOptions.CultureInvariant);
            var major = match.Success && int.TryParse(match.Groups[1].Value, out var version) ? version : 2;
            const string common = "ABS ACOS ASCII_CHAR ASCII_VAL ASIN ATAN ATAN2 AVG BIN_AND BIN_NOT BIN_OR BIN_SHL BIN_SHR BIN_XOR " +
                "BIT_LENGTH CAST CEIL CEILING CHAR_LENGTH CHARACTER_LENGTH COALESCE COS COSH COT COUNT DATEADD DATEDIFF DECODE " +
                "EXP EXTRACT FLOOR GEN_ID HASH IIF LEFT LIST LN LOG LOG10 LOWER LPAD MAX MAXVALUE MIN MINVALUE MOD NULLIF OCTET_LENGTH " +
                "OVERLAY PI POSITION POWER RAND RDB$GET_CONTEXT RDB$SET_CONTEXT REPLACE REVERSE RIGHT ROUND RPAD SIGN SIN SINH SQRT " +
                "SUBSTRING SUM TAN TANH TRIM TRUNC UPPER";
            var names = common.Split(' ').AsEnumerable();
            if (major >= 3)
                names = names.Concat("DENSE_RANK FIRST_VALUE LAG LAST_VALUE LEAD NTH_VALUE RANK ROW_NUMBER".Split(' '));
            if (major >= 4)
                names = names.Concat(("BASE64_DECODE BASE64_ENCODE CORR COVAR_POP COVAR_SAMP CUME_DIST FIRST_DAY HEX_DECODE HEX_ENCODE " +
                    "LAST_DAY NTILE PERCENT_RANK RDB$ERROR STDDEV_POP STDDEV_SAMP VAR_POP VAR_SAMP").Split(' '));
            if (major >= 5)
                names = names.Concat(["UNICODE_CHAR", "UNICODE_VAL"]);
            return _nativeFunctionNames = names.Order(StringComparer.Ordinal).ToArray();
        }

        private static DatabaseMetadataObject NativeFunction(string name) =>
            new("NativeFunctions", name, null, "Built-in Firebird function");

        private async Task<IReadOnlyList<DatabaseMetadataObject>> ReadMetadataSourcesAsync(
            string sql, string name, string kind, string label, CancellationToken cancellationToken)
        {
            var results = new List<DatabaseMetadataObject>();
            await using var command = CreateCommand(sql);
            AddParameter(command, "@objectName", name);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0))
                    continue;
                using var text = reader.GetTextReader(0);
                results.Add(new(kind, label, name, await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false)));
            }
            return results;
        }

        private async Task ReadViewRelationsAsync(string name, List<DatabaseMetadataObject> details, CancellationToken cancellationToken)
        {
            const string sql = "SELECT DISTINCT TRIM(RDB$RELATION_NAME) FROM RDB$VIEW_RELATIONS " +
                "WHERE RDB$VIEW_NAME = @objectName ORDER BY 1";
            await using var command = CreateCommand(sql);
            AddParameter(command, "@objectName", name);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                if (!reader.IsDBNull(0))
                    details.Add(new("View relation", reader.GetString(0), name, "Referenced relation") { ParentKind = "Views" });
        }

        private async Task<IReadOnlyList<DatabaseMetadataObject>> ReadFunctionDetailsAsync(
            string kind, string name, CancellationToken cancellationToken)
        {
            var definitions = await GetFunctionCategoriesAsync(cancellationToken).ConfigureAwait(false);
            var category = definitions.Single(item => item.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase));
            var source = _hasFunctionSource ? "RDB$FUNCTION_SOURCE" : "CAST(NULL AS BLOB SUB_TYPE TEXT)";
            var engine = _hasFunctionEngine ? "TRIM(RDB$ENGINE_NAME)" : "CAST(NULL AS VARCHAR(63))";
            await using var command = CreateCommand($"SELECT RDB$MODULE_NAME, TRIM(RDB$ENTRYPOINT), {engine}, {source} " +
                $"{category.Source} AND ({category.Name}) = @objectName");
            AddParameter(command, "@objectName", name);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return [];

            var details = new List<DatabaseMetadataObject>();
            for (var index = 0; index < 3; index++)
                if (!reader.IsDBNull(index))
                    details.Add(new DatabaseMetadataObject("Function property",
                        index switch { 0 => "Module", 1 => "Entry point", _ => "Engine" }, name, reader.GetString(index).Trim()));
            if (!reader.IsDBNull(3))
            {
                using var text = reader.GetTextReader(3);
                details.Add(new DatabaseMetadataObject("Function source", "Source", name,
                    await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false)));
            }
            return details;
        }
    }
}
