using System.Text.RegularExpressions;
using FirebirdStudio.Application.Sql;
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
        private bool _hasFunctionPackage;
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
            _hasFunctionPackage = fields.Contains("RDB$PACKAGE_NAME");
            var qualified = _hasFunctionPackage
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

        private static IReadOnlyList<DatabaseMetadataObject> ReadNativeFunctionDetails(string name)
        {
            var usage = name.ToUpperInvariant() switch
            {
                "SUBSTRING" => ("Extracts characters starting at a one-based position. FOR sets the length; without it, the result extends to the end.",
                    "SUBSTRING(text FROM start_position [FOR length])", "SELECT SUBSTRING('Firebird' FROM 2 FOR 3) FROM RDB$DATABASE; -- ire"),
                "ABS" => ("Returns the absolute value of a number.", "ABS(number)", "SELECT ABS(-5) FROM RDB$DATABASE; -- 5"),
                "ACOS" => ("Returns the angle in radians whose cosine is the input, which must be between -1 and 1.",
                    "ACOS(number) → DOUBLE PRECISION", "SELECT ACOS(0) FROM RDB$DATABASE; -- approximately 1.5708"),
                "ASIN" => ("Returns the angle in radians whose sine is the input, which must be between -1 and 1.",
                    "ASIN(number)", "SELECT ASIN(0) FROM RDB$DATABASE; -- 0"),
                "ATAN" => ("Returns the angle in radians whose tangent is the input.",
                    "ATAN(number)", "SELECT ATAN(1) FROM RDB$DATABASE; -- approximately 0.7854"),
                "ATAN2" => ("Returns the angle in radians for the point (x, y), using both signs to select the quadrant.",
                    "ATAN2(y, x)", "SELECT ATAN2(1, 0) FROM RDB$DATABASE; -- approximately 1.5708"),
                "COS" => ("Returns the cosine of an angle in radians.", "COS(radians)", "SELECT COS(0) FROM RDB$DATABASE; -- 1"),
                "SIN" => ("Returns the sine of an angle in radians.", "SIN(radians)", "SELECT SIN(0) FROM RDB$DATABASE; -- 0"),
                "TAN" => ("Returns the tangent of an angle in radians.", "TAN(radians)", "SELECT TAN(0) FROM RDB$DATABASE; -- 0"),
                "COT" => ("Returns the cotangent of an angle in radians.", "COT(radians)", "SELECT COT(PI() / 4) FROM RDB$DATABASE; -- approximately 1"),
                "COSH" => ("Returns the hyperbolic cosine.", "COSH(number)", "SELECT COSH(0) FROM RDB$DATABASE; -- 1"),
                "SINH" => ("Returns the hyperbolic sine.", "SINH(number)", "SELECT SINH(0) FROM RDB$DATABASE; -- 0"),
                "TANH" => ("Returns the hyperbolic tangent.", "TANH(number)", "SELECT TANH(0) FROM RDB$DATABASE; -- 0"),
                "CEIL" or "CEILING" => ("Rounds up to the nearest integer.", $"{name}(number)", $"SELECT {name}(-1.2) FROM RDB$DATABASE; -- -1"),
                "FLOOR" => ("Rounds down to the nearest integer.", "FLOOR(number)", "SELECT FLOOR(-1.2) FROM RDB$DATABASE; -- -2"),
                "ROUND" => ("Rounds to the nearest value at the requested decimal scale.", "ROUND(number [, scale])", "SELECT ROUND(1.234, 2) FROM RDB$DATABASE; -- 1.23"),
                "TRUNC" => ("Discards digits past the requested decimal scale, towards zero.", "TRUNC(number [, scale])", "SELECT TRUNC(-1.239, 2) FROM RDB$DATABASE; -- -1.23"),
                "EXP" => ("Raises Euler's number to the input power.", "EXP(exponent)", "SELECT EXP(0) FROM RDB$DATABASE; -- 1"),
                "LN" => ("Returns the natural logarithm of a positive number.", "LN(number)", "SELECT LN(1) FROM RDB$DATABASE; -- 0"),
                "LOG" => ("Returns the logarithm of a number using the supplied base.", "LOG(base, number)", "SELECT LOG(2, 8) FROM RDB$DATABASE; -- 3"),
                "LOG10" => ("Returns the base-10 logarithm of a positive number.", "LOG10(number)", "SELECT LOG10(100) FROM RDB$DATABASE; -- 2"),
                "MOD" => ("Returns the remainder after division.", "MOD(dividend, divisor)", "SELECT MOD(7, 3) FROM RDB$DATABASE; -- 1"),
                "PI" => ("Returns the constant pi.", "PI()", "SELECT PI() FROM RDB$DATABASE;"),
                "POWER" => ("Raises a number to a power.", "POWER(base, exponent)", "SELECT POWER(2, 3) FROM RDB$DATABASE; -- 8"),
                "RAND" => ("Returns a pseudo-random number between zero and one.", "RAND()", "SELECT RAND() FROM RDB$DATABASE;"),
                "SIGN" => ("Returns -1 for a negative number, 0 for zero, or 1 for a positive number.", "SIGN(number)", "SELECT SIGN(-25) FROM RDB$DATABASE; -- -1"),
                "SQRT" => ("Returns the square root of a non-negative number.", "SQRT(number)", "SELECT SQRT(9) FROM RDB$DATABASE; -- 3"),
                "LEFT" => ("Returns the requested number of characters from the start of a string.", "LEFT(text, length)", "SELECT LEFT('Firebird', 4) FROM RDB$DATABASE; -- Fire"),
                "RIGHT" => ("Returns the requested number of characters from the end of a string.", "RIGHT(text, length)", "SELECT RIGHT('Firebird', 4) FROM RDB$DATABASE; -- bird"),
                "CHAR_LENGTH" or "CHARACTER_LENGTH" => ("Counts the characters in a string.", $"{name}(text)", $"SELECT {name}('Firebird') FROM RDB$DATABASE; -- 8"),
                "OCTET_LENGTH" => ("Counts the bytes in a value.", "OCTET_LENGTH(value)", "SELECT OCTET_LENGTH('Firebird') FROM RDB$DATABASE; -- 8"),
                "UPPER" or "LOWER" => ($"Converts a string to {(name == "UPPER" ? "upper" : "lower")}case.", $"{name}(text)", $"SELECT {name}('Firebird') FROM RDB$DATABASE;"),
                "COALESCE" => ("Returns the first non-NULL argument.", "COALESCE(value, alternative [, ...])", "SELECT COALESCE(NULL, 'Firebird') FROM RDB$DATABASE;"),
                "COUNT" => ("Counts rows with *, or non-NULL values when passed an expression.", "COUNT(*) or COUNT([DISTINCT] expression)", "SELECT COUNT(*) FROM RDB$DATABASE;"),
                _ => default
            };
            var entries = new List<DatabaseMetadataObject>();
            if (usage.Item1 is not null)
            {
                entries.Add(new("Function property", "Purpose", name, usage.Item1));
                entries.Add(new("Function signature", "Syntax", name, usage.Item2));
                entries.Add(new("Function signature", "Example", name, usage.Item3));
            }
            entries.Add(new("Function documentation", "Firebird language reference", name, name.ToUpperInvariant() switch
            {
                "SUBSTRING" => "https://firebirdsql.org/refdocs/langrefupd25-intfunc-substring.html",
                "ACOS" => "https://www.firebirdsql.org/file/documentation/pdf/en/refdocs/fblangref25/firebird-25-language-reference.pdf#page=314",
                _ => "https://firebirdsql.org/en/reference-manuals/"
            }));
            return entries;
        }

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
            var package = _hasFunctionPackage ? "TRIM(RDB$PACKAGE_NAME)" : "CAST(NULL AS VARCHAR(63))";
            await using var command = CreateCommand($"SELECT RDB$MODULE_NAME, TRIM(RDB$ENTRYPOINT), {engine}, {source}, " +
                $"TRIM(RDB$FUNCTION_NAME), {package}, RDB$RETURN_ARGUMENT, RDB$DESCRIPTION " +
                $"{category.Source} AND ({category.Name}) = @objectName");
            AddParameter(command, "@objectName", name);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return [];

            var details = new List<DatabaseMetadataObject>();
            var module = reader.IsDBNull(0) ? null : reader.GetString(0).Trim();
            var entryPoint = reader.IsDBNull(1) ? null : reader.GetString(1).Trim();
            var functionName = reader.GetString(4);
            var packageName = reader.IsDBNull(5) ? null : reader.GetString(5);
            var returnPosition = reader.IsDBNull(6) ? 0 : reader.GetInt16(6);
            if (!reader.IsDBNull(7))
            {
                using var description = reader.GetTextReader(7);
                var value = await description.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(value))
                    details.Add(new("Function property", "Description", name, value));
            }
            if (entryPoint?.Equals("IB_UDF_substr", StringComparison.OrdinalIgnoreCase) == true && module is not null &&
                Path.GetFileNameWithoutExtension(module.Replace('\\', '/')).Equals("ib_udf", StringComparison.OrdinalIgnoreCase))
            {
                details.Add(new("Function property", "Purpose", name,
                    "Extracts the part of a string between a one-based start and end position, including both positions."));
                details.Add(new("Function signature", "Usage", name, $"{QuoteFunctionIdentifier(functionName)}(text, start_position, end_position)"));
                details.Add(new("Function documentation", "Firebird SUBSTR reference", name,
                    "https://firebirdsql.org/refdocs/langrefupd15-udf-substr.html"));
            }
            else if (details.Count == 0)
                details.Add(new("Function property", "Description", name, "No description is stored for this function."));
            for (var index = 0; index < 3; index++)
                if (!reader.IsDBNull(index))
                    details.Add(new DatabaseMetadataObject("Function property",
                        index switch { 0 => "Module", 1 => "Entry point", _ => "Engine" }, name, reader.GetString(index).Trim()));
            string? functionSource = null;
            if (!reader.IsDBNull(3))
            {
                using var text = reader.GetTextReader(3);
                functionSource = await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                details.Add(new DatabaseMetadataObject("Function source", "Source", name, functionSource));
            }
            await reader.DisposeAsync().ConfigureAwait(false);
            var legacy = kind.Equals("Udfs", StringComparison.OrdinalIgnoreCase);
            var arguments = await ReadFunctionArgumentsAsync(functionName, packageName, cancellationToken).ConfigureAwait(false);
            if (arguments.FirstOrDefault(argument => argument.Position == returnPosition) is { } returns)
            {
                var inputs = arguments.Where(argument => returnPosition != 0 || argument.Position != 0).ToArray();
                var signatureArguments = string.Join(", ", inputs.Select(argument =>
                    argument.Name is null ? argument.Type : $"{QuoteFunctionIdentifier(argument.Name)} {argument.Type}"));
                var signature = $"{name}({signatureArguments})\nRETURNS {returns.Type}";
                details.Insert(0, new("Function signature", "Signature", name, signature));
                if (legacy && module is not null && entryPoint is not null &&
                    arguments.All(argument => !argument.Type.StartsWith("TYPE ", StringComparison.Ordinal) &&
                        argument.Mechanism is -3 or -2 or -1 or 0 or 1 or 2 or 3 or 5))
                {
                    var inputSql = string.Join(", ", inputs.Select(argument => argument.Type + (argument.Mechanism switch
                    {
                        2 => " BY DESCRIPTOR",
                        5 => " NULL",
                        _ => ""
                    })));
                    var resultClause = returnPosition > 0 ? $"PARAMETER {returnPosition}" :
                        returns.Type + (Math.Abs(returns.Mechanism) switch
                        {
                            0 => " BY VALUE",
                            2 => " BY DESCRIPTOR",
                            _ => ""
                        }) + (returns.Mechanism < 0 ? " FREE_IT" : "");
                    var declaration = $"DECLARE EXTERNAL FUNCTION {QuoteFunctionIdentifier(functionName)}\n" +
                        (inputSql.Length == 0 ? "" : $"    {inputSql}\n") + $"RETURNS {resultClause}\n" +
                        $"ENTRY_POINT {QuoteFunctionLiteral(entryPoint)} MODULE_NAME {QuoteFunctionLiteral(module)};";
                    details.Add(new("Function signature", "DDL preview", name, declaration));
                }
                else if (!legacy && packageName is null && !string.IsNullOrWhiteSpace(functionSource) &&
                    inputs.All(argument => argument.Name is not null) &&
                    arguments.All(argument => !argument.Type.StartsWith("TYPE ", StringComparison.Ordinal)))
                {
                    var body = functionSource.Trim();
                    if (!Regex.IsMatch(body, @"^AS\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        body = $"AS\n{body}";
                    var declaration = $"CREATE FUNCTION {QuoteFunctionIdentifier(functionName)}({signatureArguments})\n" +
                        $"RETURNS {returns.Type}\n{body.TrimEnd(';')};";
                    details.Add(new("Function source", "DDL preview", name, declaration));
                }
            }
            return details;
        }

        private sealed record FunctionArgument(int Position, string? Name, string Type, int Mechanism);

        private async Task<List<FunctionArgument>> ReadFunctionArgumentsAsync(
            string name, string? package, CancellationToken cancellationToken)
        {
            string Field(string key) => _hasFunctionSource
                ? $"COALESCE(a.RDB${key}, f.RDB${key})" : $"a.RDB${key}";
            var argumentName = _hasFunctionSource ? "TRIM(a.RDB$ARGUMENT_NAME)" : "CAST(NULL AS VARCHAR(63))";
            var fieldsJoin = _hasFunctionSource ? "LEFT JOIN RDB$FIELDS f ON f.RDB$FIELD_NAME = a.RDB$FIELD_SOURCE " : "";
            var packageFilter = !_hasFunctionPackage ? "" : package is null
                ? "AND a.RDB$PACKAGE_NAME IS NULL " : "AND a.RDB$PACKAGE_NAME = @package ";
            await using var command = CreateCommand($"SELECT a.RDB$ARGUMENT_POSITION, {argumentName}, " +
                $"{Field("FIELD_TYPE")}, {Field("FIELD_SUB_TYPE")}, {Field("FIELD_LENGTH")}, " +
                $"{Field("FIELD_SCALE")}, {Field("FIELD_PRECISION")}, TRIM(cs.RDB$CHARACTER_SET_NAME), a.RDB$MECHANISM, " +
                $"COALESCE({Field("CHARACTER_LENGTH")}, {Field("FIELD_LENGTH")} / COALESCE(NULLIF(cs.RDB$BYTES_PER_CHARACTER, 0), 1)) " +
                $"FROM RDB$FUNCTION_ARGUMENTS a {fieldsJoin}" +
                $"LEFT JOIN RDB$CHARACTER_SETS cs ON cs.RDB$CHARACTER_SET_ID = {Field("CHARACTER_SET_ID")} " +
                $"WHERE a.RDB$FUNCTION_NAME = @name {packageFilter}ORDER BY a.RDB$ARGUMENT_POSITION");
            AddParameter(command, "@name", name);
            if (package is not null)
                AddParameter(command, "@package", package);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var arguments = new List<FunctionArgument>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var type = FirebirdDdlPreview.DescribeFieldType(
                    $"type code: {reader.GetValue(2)}; subtype: {reader.GetValue(3)}; length: {reader.GetValue(4)}; " +
                    $"scale: {reader.GetValue(5)}; precision: {reader.GetValue(6)}; character length: {reader.GetValue(9)}");
                if (!reader.IsDBNull(7) && reader.GetString(7) is { Length: > 0 } charset && charset != "NONE")
                    type += $" CHARACTER SET {QuoteFunctionIdentifier(charset)}";
                arguments.Add(new(reader.GetInt16(0), reader.IsDBNull(1) ? null : reader.GetString(1), type,
                    reader.IsDBNull(8) ? 1 : reader.GetInt16(8)));
            }
            return arguments;
        }

        private static string QuoteFunctionIdentifier(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        private static string QuoteFunctionLiteral(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }
}
