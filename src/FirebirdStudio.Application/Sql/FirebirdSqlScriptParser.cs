using System.Text.RegularExpressions;

namespace FirebirdStudio.Application.Sql;

public enum SqlScriptTransactionControl { None, Commit, Rollback }

public sealed record FirebirdSqlScriptStatement(string Sql, int Line, SqlScriptTransactionControl Control = SqlScriptTransactionControl.None);

public sealed class FirebirdSqlScriptParseException(int line, string reason) : FormatException(reason)
{
    public int Line { get; } = line;
}

public static partial class FirebirdSqlScriptParser
{
    public static IReadOnlyList<FirebirdSqlScriptStatement> Parse(string source, int firstLine = 1,
        bool nestedBlockComments = true)
    {
        var statements = new List<FirebirdSqlScriptStatement>();
        var terminator = ";";
        var start = -1;
        var statementLine = firstLine;
        var line = firstLine;
        var index = 0;

        void Advance()
        {
            if (source[index] == '\n' ||
                (source[index] == '\r' && (index + 1 == source.Length || source[index + 1] != '\n')))
                line++;
            index++;
        }

        bool Matches(string token) => source.AsSpan(index).StartsWith(token, StringComparison.Ordinal);

        void FinishStatement(bool terminated)
        {
            if (start < 0)
                return;
            var sql = source[start..index].TrimEnd();
            if (SetTermPrefix().IsMatch(sql))
            {
                var directive = SetTermDirective().Match(sql);
                if (!terminated || !directive.Success)
                    throw new FirebirdSqlScriptParseException(statementLine, "Invalid SET TERM directive.");
                var nextTerminator = directive.Groups[1].Value;
                if (nextTerminator.Contains('\'') || nextTerminator.Contains('"') ||
                    nextTerminator.StartsWith("--", StringComparison.Ordinal) ||
                    nextTerminator.StartsWith("/*", StringComparison.Ordinal))
                    throw new FirebirdSqlScriptParseException(statementLine, "Invalid SQL terminator.");
                terminator = nextTerminator;
            }
            else
            {
                if (!terminated && terminator != ";")
                    throw new FirebirdSqlScriptParseException(statementLine, $"Expected terminator '{terminator}'.");
                var commandText = SqlCompletionCatalog.RemoveCommentsAndStrings(sql).TrimEnd();
                var boundary = TransactionBoundary().Match(commandText);
                var unsupported = UnsupportedCommand().Match(commandText);
                if (!boundary.Success && unsupported.Success)
                    throw new FirebirdSqlScriptParseException(statementLine,
                        $"Unsupported script command: {unsupported.Value.Trim()}.");
                var control = !boundary.Success ? SqlScriptTransactionControl.None :
                    boundary.Groups[1].Value.Equals("COMMIT", StringComparison.OrdinalIgnoreCase)
                        ? SqlScriptTransactionControl.Commit : SqlScriptTransactionControl.Rollback;
                statements.Add(new FirebirdSqlScriptStatement(sql, statementLine, control));
            }
            start = -1;
        }

        while (index < source.Length)
        {
            if (Matches(terminator))
            {
                var length = terminator.Length;
                FinishStatement(terminated: true);
                index += length;
                continue;
            }
            if (Matches("--"))
            {
                while (index < source.Length && source[index] is not ('\r' or '\n'))
                    Advance();
                continue;
            }
            if (Matches("/*"))
            {
                var commentLine = line;
                var depth = 1;
                index += 2;
                while (index < source.Length && depth > 0)
                {
                    if (nestedBlockComments && Matches("/*")) { depth++; index += 2; }
                    else if (Matches("*/")) { depth--; index += 2; }
                    else Advance();
                }
                if (depth > 0)
                    throw new FirebirdSqlScriptParseException(commentLine, "Unclosed block comment.");
                continue;
            }
            if (char.IsWhiteSpace(source[index]) || source[index] == '\uFEFF')
            {
                Advance();
                continue;
            }
            if (start < 0)
            {
                start = index;
                statementLine = line;
            }

            var quoteLine = line;
            if (TryGetAlternativeQuote(source, index, out var closing))
            {
                index += 3;
                while (index + 1 < source.Length && (source[index] != closing || source[index + 1] != '\''))
                    Advance();
                if (index + 1 >= source.Length)
                    throw new FirebirdSqlScriptParseException(quoteLine, "Unclosed quoted value.");
                index += 2;
            }
            else if (source[index] is '\'' or '"')
            {
                var quote = source[index];
                index++;
                while (true)
                {
                    if (index >= source.Length)
                        throw new FirebirdSqlScriptParseException(quoteLine, "Unclosed quoted value or identifier.");
                    if (source[index] != quote)
                    {
                        Advance();
                        continue;
                    }
                    index++;
                    if (index >= source.Length || source[index] != quote)
                        break;
                    index++;
                }
            }
            else
                Advance();
        }

        FinishStatement(terminated: false);
        return statements;
    }

    public static bool TryGetAlternativeQuote(string sql, int index, out char closing)
    {
        closing = '\0';
        if (index + 2 >= sql.Length || sql[index] is not ('q' or 'Q') || sql[index + 1] != '\'' ||
            (index > 0 && (char.IsLetterOrDigit(sql[index - 1]) || sql[index - 1] is '_' or '$')))
            return false;
        closing = sql[index + 2] switch { '(' => ')', '[' => ']', '{' => '}', '<' => '>', var other => other };
        return true;
    }

    public static bool HasPsqlVariables(string sql) =>
        PsqlStatement().IsMatch(SqlCompletionCatalog.RemoveCommentsAndStrings(sql));

    public static bool IsTransactionCommand(string sql) =>
        TransactionCommand().IsMatch(SqlCompletionCatalog.RemoveCommentsAndStrings(sql).TrimStart());

    [GeneratedRegex(@"^(?:COMMIT|ROLLBACK|SET\s+TRANSACTION)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransactionCommand();

    [GeneratedRegex(@"^(COMMIT|ROLLBACK)(?:\s+WORK)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransactionBoundary();

    [GeneratedRegex(@"^SET\s+TERM(?:INATOR)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SetTermPrefix();

    [GeneratedRegex(@"^SET\s+TERM(?:INATOR)?\s+(\S+)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SetTermDirective();

    [GeneratedRegex(@"^(?:COMMIT|ROLLBACK|CONNECT|DISCONNECT|INPUT|OUTPUT|QUIT|EXIT|SET\s+(?:TRANSACTION|AUTODDL|SQL\s+DIALECT|NAMES))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsupportedCommand();

    [GeneratedRegex(@"^(?:(?:CREATE(?:\s+OR\s+ALTER)?|ALTER|RECREATE)\s+(?:PROCEDURE|FUNCTION|TRIGGER|PACKAGE)|EXECUTE\s+BLOCK)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PsqlStatement();
}
