using System.Text;

namespace FirebirdStudio.Application.Sql;

public static class FirebirdSqlFormatter
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ALL", "ALTER", "AND", "AS", "ASC", "BEGIN", "BETWEEN", "BY", "CASE", "CAST", "COMMIT",
        "CONSTRAINT", "CREATE", "CROSS", "DELETE", "DESC", "DISTINCT", "DO", "DROP", "ELSE",
        "END", "EXCEPTION", "EXECUTE", "EXISTS", "FETCH", "FOR", "FOREIGN", "FROM", "FULL",
        "FUNCTION", "GROUP", "HAVING", "IF", "IN", "INDEX", "INNER", "INSERT", "INTO", "IS", "JOIN",
        "LEFT", "LIKE", "NOT", "NULL", "ON", "OR", "ORDER", "OUTER", "PRIMARY", "PROCEDURE",
        "RECREATE", "REFERENCES", "RETURNING", "RETURNS", "RIGHT", "ROLLBACK", "SELECT", "SET",
        "SUSPEND", "TABLE", "THEN", "TRANSACTION", "TRIGGER", "UNION", "UPDATE", "VALUES", "BEFORE", "AFTER", "POSITION", "DECLARE",
        "VIEW", "WHEN", "WHERE", "WHILE", "WITH", "KEY", "UNIQUE", "ADD", "COLUMN", "RENAME", "GENERATOR", "SEQUENCE", "DOMAIN", "EXCEPTION", "ROLE", "CHECK", "DEFAULT", "COLLATE", "COMPUTED", "USING", "BIGINT", "BLOB", "BOOLEAN", "CHAR", "CHARACTER",
        "DATE", "DECIMAL", "DOUBLE", "FLOAT", "INTEGER", "INT", "NUMERIC", "PRECISION", "SMALLINT",
        "TIME", "TIMESTAMP", "VARCHAR", "VARYING", "NCHAR", "NATIONAL", "VARBINARY"
    };

    internal readonly record struct Token(string Text, bool IsWord, bool IsComment = false);

    public static string Format(string? source) => Format(source, proceduralSource: false);

    public static string FormatProceduralSource(string? source) => Format(source, proceduralSource: true);

    private static string Format(string? source, bool proceduralSource)
    {
        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;

        var tokens = Tokenize(source);
        var output = new StringBuilder(source.Length + 64);
        var indent = 0;
        var depth = 0;
        var lineHasContent = false;
        var previous = string.Empty;
        var whereClause = false;
        var selectClause = false;
        var setClause = false;
        var updateStatement = false;
        var joinContinuation = false;
        var blockDepth = 0;
        var caseDepth = 0;
        var ddlHeader = false;
        var tableDefinitionPending = false;
        var tableDefinitionDepth = 0;
        var ddlVerb = string.Empty;
        var ddlObject = string.Empty;
        var sourcePreamble = proceduralSource;
        var viewBody = false;
        var triggerHeader = false;

        void TrimEndSpaces()
        {
            while (output.Length > 0 && output[^1] == ' ')
                output.Length--;
        }

        void NewLine()
        {
            TrimEndSpaces();
            if (lineHasContent)
                output.AppendLine();
            lineHasContent = false;
            previous = string.Empty;
        }

        void Append(string value, bool space = true)
        {
            if (!lineHasContent)
            {
                output.Append(' ', Math.Max(0, indent) * 4);
                lineHasContent = true;
            }
            else if (space && previous is not "(" and not "." and not ":" &&
                     output.Length > 0 && output[^1] != ' ' && output[^1] != '\n')
            {
                output.Append(' ');
            }

            output.Append(value);
            previous = value;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var raw = token.Text;
            var upper = token.IsWord ? raw.ToUpperInvariant() : raw;
            var next = i + 1 < tokens.Count ? tokens[i + 1].Text.ToUpperInvariant() : string.Empty;

            if (token.IsComment)
            {
                if (lineHasContent)
                    NewLine();
                Append(raw, false);
                NewLine();
                continue;
            }

            if (token.IsWord)
            {
                if (previous is ":" or ".")
                {
                    Append(raw);
                    continue;
                }

                if (upper == "UPDATE" && depth == 0 && (ddlObject != "TRIGGER" || blockDepth > 0))
                    updateStatement = true;

                if (string.IsNullOrEmpty(ddlObject) &&
                    (upper is "CREATE" or "RECREATE" or "ALTER" or "DROP"))
                {
                    ddlVerb = upper;
                    ddlHeader = true;
                }
                else if (ddlHeader && upper is "TABLE" or "VIEW" or "INDEX" or "PROCEDURE" or "TRIGGER" or "FUNCTION" or "DOMAIN" or "EXCEPTION" or "GENERATOR" or "SEQUENCE" or "ROLE")
                {
                    ddlObject = upper;
                    ddlHeader = false;
                    triggerHeader = upper == "TRIGGER";
                    if (upper == "TABLE" && (ddlVerb is "CREATE" or "RECREATE"))
                        tableDefinitionPending = true;
                }

                var ddlClause = depth == 0 && blockDepth == 0 && (
                    sourcePreamble && (upper is "AS" or "DECLARE") ||
                    ddlObject == "VIEW" && !viewBody && upper == "AS" ||
                    ddlObject == "INDEX" && upper == "ON" ||
                    ddlObject == "DOMAIN" && (upper is "CHECK" or "COLLATE" or "TYPE" or "ADD" or "DROP" || upper == "DEFAULT" && previous is not "SET" and not "DROP" || upper == "SET" && next == "DEFAULT") ||
                    (ddlObject is "PROCEDURE" or "FUNCTION" or "PACKAGE") && (upper is "RETURNS" or "AS" or "DECLARE") ||
                    ddlObject == "TRIGGER" && (upper is "BEFORE" or "AFTER" or "POSITION" or "AS" or "DECLARE") ||
                    ddlVerb == "ALTER" && ddlObject == "TABLE" && (upper is "ADD" or "DROP" or "ALTER" or "RENAME"));
                if (ddlObject == "VIEW" && depth == 0 && upper == "AS")
                    viewBody = true;

                if (ddlClause)
                {
                    indent = 0;
                    if (lineHasContent)
                        NewLine();
                }

                var clause = depth == 0 && caseDepth == 0 &&
                    (upper is "SELECT" or "FROM" or "WHERE" or "HAVING" or "RETURNING" or "UNION" ||
                     upper == "GROUP" && next == "BY" || upper == "ORDER" && next == "BY");
                var joinModifier = upper is "INNER" or "LEFT" or "RIGHT" or "FULL" or "CROSS";
                var join = depth == 0 && caseDepth == 0 && (upper == "JOIN" && !joinContinuation ||
                    joinModifier && (next == "JOIN" || next == "OUTER"));
                if (upper == "JOIN" && joinContinuation)
                    joinContinuation = false;

                if (clause || join || depth == 0 && updateStatement && upper == "SET")
                {
                    if (lineHasContent && !(upper == "SELECT" && previous == "FOR"))
                        NewLine();

                    indent = blockDepth;

                    if (joinModifier && (next == "JOIN" || next == "OUTER"))
                        joinContinuation = true;
                    else if (upper == "JOIN")
                        joinContinuation = false;

                    if (upper is "WHERE" or "HAVING")
                    {
                        whereClause = true;
                        selectClause = false;
                        setClause = false;
                    }
                    else if (upper == "SET")
                    {
                        setClause = true;
                        selectClause = false;
                        whereClause = false;
                    }
                    else
                    {
                        selectClause = upper == "SELECT";
                        whereClause = false;
                        setClause = false;
                    }
                }
                else if (depth == 0 && caseDepth == 0 && whereClause && (upper is "AND" or "OR"))
                {
                    NewLine();
                }

                if (upper == "BEGIN")
                {
                    sourcePreamble = false;
                    triggerHeader = false;
                    indent = blockDepth;
                    if (lineHasContent)
                        NewLine();
                    Append("BEGIN", false);
                    blockDepth++;
                    indent++;
                    NewLine();
                    continue;
                }

                if (upper == "CASE")
                {
                    Append("CASE");
                    caseDepth++;
                    indent++;
                    continue;
                }

                if (upper == "END")
                {
                    if (lineHasContent)
                        NewLine();
                    if (caseDepth > 0)
                    {
                        caseDepth--;
                        indent = Math.Max(blockDepth, indent - 1);
                    }
                    else
                    {
                        blockDepth = Math.Max(0, blockDepth - 1);
                        indent = blockDepth;
                    }
                    Append("END", false);
                    if (next is not ";" and not "," and not ")" and not "." and not "ELSE")
                        NewLine();
                    continue;
                }

                if (caseDepth > 0 && (upper is "WHEN" or "ELSE"))
                    NewLine();

                var isTriggerActiveKeyword = triggerHeader && upper == "ACTIVE" &&
                                             !previous.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase) &&
                                             !previous.Equals("FOR", StringComparison.OrdinalIgnoreCase);
                var isAlterColumnType = ddlVerb == "ALTER" && ddlObject == "TABLE" && depth == 0 &&
                                        upper == "TYPE" && i >= 2 &&
                                        tokens[i - 2].Text.Equals("COLUMN", StringComparison.OrdinalIgnoreCase);
                Append(Keywords.Contains(raw) || isTriggerActiveKeyword || isAlterColumnType ? upper : raw);
                if (triggerHeader && (upper is "BEFORE" or "AFTER"))
                    triggerHeader = false;
                if (depth == 0 && tableDefinitionDepth == 0 &&
                    (upper == "SELECT" || upper == "SET" && updateStatement))
                    indent++;
                if (caseDepth == 0 && (upper is "THEN" or "DO" or "ELSE"))
                    NewLine();
                continue;
            }

            switch (raw)
            {
                case "(":
                    Append(raw, tableDefinitionPending || previous is "FROM" or "IN" or "INTO" or "VALUES" or "AS" or "EXISTS" or "IF" or "WHILE" or "FOR" or "KEY" or "CHECK" or "RETURNS");
                    depth++;
                    if (tableDefinitionPending)
                    {
                        tableDefinitionDepth = depth;
                        tableDefinitionPending = false;
                        indent++;
                        NewLine();
                    }
                    break;
                case ")":
                    if (tableDefinitionDepth == depth)
                    {
                        if (lineHasContent)
                            NewLine();
                        indent = Math.Max(0, indent - 1);
                        tableDefinitionDepth = 0;
                        TrimEndSpaces();
                        Append(raw, false);
                    }
                    else
                    {
                        TrimEndSpaces();
                        Append(raw, false);
                    }
                    depth = Math.Max(0, depth - 1);
                    break;
                case ",":
                    TrimEndSpaces();
                    output.Append(',');
                    if (tableDefinitionDepth == depth || depth == 0 && (setClause || selectClause))
                        NewLine();
                    else
                        output.Append(' ');
                    previous = ",";
                    break;
                case ".":
                    TrimEndSpaces();
                    output.Append('.');
                    previous = ".";
                    break;
                case ":":
                    Append(":", true);
                    break;
                case ";":
                    TrimEndSpaces();
                    output.Append(';');
                    previous = ";";
                    if (depth == 0)
                    {
                        NewLine();
                        indent = blockDepth;
                        whereClause = false;
                        selectClause = false;
                        setClause = false;
                        updateStatement = false;
                        joinContinuation = false;
                        ddlHeader = false;
                        tableDefinitionPending = false;
                        ddlVerb = string.Empty;
                        ddlObject = string.Empty;
                        triggerHeader = false;
                        viewBody = false;
                    }
                    break;
                default:
                    Append(raw, raw is not "::" and not "->" && previous is not "(" and not ":" and not ".");
                    break;
            }
        }

        TrimEndSpaces();
        var result = output.ToString().TrimEnd();
        return result.Length == 0 ? result : result + Environment.NewLine;
    }

    internal static List<Token> Tokenize(string source)
    {
        var tokens = new List<Token>();
        for (var i = 0; i < source.Length;)
        {
            var c = source[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < source.Length && source[i + 1] == '-')
            {
                var start = i;
                i += 2;
                while (i < source.Length && source[i] is not '\r' and not '\n')
                    i++;
                tokens.Add(new Token(source[start..i], false, true));
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var start = i;
                i += 2;
                while (i < source.Length)
                {
                    if (source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')
                    {
                        i += 2;
                        break;
                    }
                    i++;
                }
                tokens.Add(new Token(source[start..i], false, true));
                continue;
            }

            if (c is '\'' or '"')
            {
                var quote = c;
                var start = i++;
                while (i < source.Length)
                {
                    if (source[i++] != quote)
                        continue;
                    if (i < source.Length && source[i] == quote)
                    {
                        i++;
                        continue;
                    }
                    break;
                }
                tokens.Add(new Token(source[start..i], false));
                continue;
            }

            if (char.IsLetterOrDigit(c) || c is '_' or '$' or '#')
            {
                var start = i++;
                while (i < source.Length &&
                       (char.IsLetterOrDigit(source[i]) || source[i] is '_' or '$' or '#'))
                    i++;
                tokens.Add(new Token(source[start..i], true));
                continue;
            }

            if (i + 1 < source.Length && source.Substring(i, 2) is "<=" or ">=" or "<>" or "!=" or "||" or "::" or "->")
            {
                tokens.Add(new Token(source.Substring(i, 2), false));
                i += 2;
                continue;
            }

            tokens.Add(new Token(c.ToString(), false));
            i++;
        }

        return tokens;
    }
}
