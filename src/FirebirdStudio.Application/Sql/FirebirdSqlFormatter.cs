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

    internal readonly record struct Token(string Text, bool IsWord, bool IsComment = false, int Offset = 0);

    private readonly record struct QueryScope(int Depth, int Indent, int OuterIndent, int OuterCaseDepth,
        bool OuterWhere, bool OuterSelect, bool OuterSet, bool OuterJoinContinuation, bool OuterPendingByBreak);

    public static string Format(string? source) => Format(source, proceduralSource: false);

    public static string Format(string? source, SqlFormatterOptions options) =>
        Format(source, proceduralSource: false, options);

    public static string FormatProceduralSource(string? source) => Format(source, proceduralSource: true);

    private static string Format(string? source, bool proceduralSource, SqlFormatterOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;

        var tokens = Tokenize(source);
        if (options is { FinalSemicolon: SqlFinalSemicolon.Add or SqlFinalSemicolon.Remove })
            ApplyFinalSemicolon(tokens, options.FinalSemicolon);
        var indentSpaces = Math.Clamp(options?.IndentSpaces ?? 4, 1, 16);
        var wrapColumn = options is { WrapColumn: > 0 } ? Math.Clamp(options.WrapColumn, 40, 240) : 0;
        var layout = options is { UseCustomLayout: true } ? SqlFormatterOptions.ParseLayout(options.Layout) : null;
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
        var lineStart = 0;
        var pendingByBreak = false;
        var queries = new Stack<QueryScope>();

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
            lineStart = output.Length;
            lineHasContent = false;
            previous = string.Empty;
        }

        void Append(string value, bool space = true)
        {
            var needsSpace = lineHasContent && space && previous is not "(" and not "." and not ":" &&
                             output.Length > 0 && output[^1] != ' ' && output[^1] != '\n';
            var wrap = needsSpace && wrapColumn > 0 && output.Length - lineStart + 1 + value.Length > wrapColumn;
            if (wrap)
                NewLine();
            if (!lineHasContent)
            {
                var baseIndent = queries.TryPeek(out var scope) ? scope.Indent : blockDepth;
                var lineIndent = wrap ? Math.Max(indent, baseIndent + 1) : indent;
                output.Append(' ', Math.Max(0, lineIndent) * indentSpaces);
                lineHasContent = true;
            }
            else if (needsSpace)
                output.Append(' ');

            var lastNewline = value.LastIndexOf('\n');
            if (lastNewline >= 0)
                lineStart = output.Length + lastNewline + 1;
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

            var insideQuery = queries.TryPeek(out var query);
            var atQueryLevel = depth == (insideQuery ? query.Depth : 0);
            var queryIndent = insideQuery ? query.Indent : blockDepth;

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

                var distinctFrom = upper == "FROM" && i >= 2 &&
                    tokens[i - 1].Text.Equals("DISTINCT", StringComparison.OrdinalIgnoreCase) &&
                    (tokens[i - 2].Text.Equals("IS", StringComparison.OrdinalIgnoreCase) ||
                     i >= 3 && tokens[i - 2].Text.Equals("NOT", StringComparison.OrdinalIgnoreCase) &&
                     tokens[i - 3].Text.Equals("IS", StringComparison.OrdinalIgnoreCase));
                var clause = atQueryLevel && caseDepth == 0 &&
                    (upper is "SELECT" or "WHERE" or "HAVING" or "RETURNING" or "UNION" ||
                     upper == "FROM" && !distinctFrom ||
                     upper == "GROUP" && next == "BY" || upper == "ORDER" && next == "BY");
                var joinModifier = upper is "INNER" or "LEFT" or "RIGHT" or "FULL" or "CROSS";
                var join = atQueryLevel && caseDepth == 0 && (upper == "JOIN" && !joinContinuation ||
                    joinModifier && (next == "JOIN" || next == "OUTER"));
                if (upper == "JOIN" && joinContinuation)
                    joinContinuation = false;

                if (clause || join || depth == 0 && updateStatement && upper == "SET")
                {
                    if (lineHasContent && !(upper == "SELECT" && previous == "FOR"))
                        NewLine();

                    indent = queryIndent;
                    pendingByBreak = false;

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
                else if (atQueryLevel && caseDepth == 0 && whereClause && (upper is "AND" or "OR"))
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
                if (atQueryLevel && (insideQuery || tableDefinitionDepth == 0) &&
                    (upper == "SELECT" || upper == "SET" && updateStatement && depth == 0))
                    indent++;
                if (clause && layout?.Contains(upper) == true)
                {
                    if (upper is "GROUP" or "ORDER")
                        pendingByBreak = true;
                    else
                    {
                        indent = queryIndent + 1;
                        NewLine();
                    }
                }
                else if (atQueryLevel && pendingByBreak && upper == "BY")
                {
                    pendingByBreak = false;
                    indent = queryIndent + 1;
                    NewLine();
                }
                if (caseDepth == 0 && (upper is "THEN" or "DO" or "ELSE"))
                    NewLine();
                continue;
            }

            switch (raw)
            {
                case "(":
                    var startsQuery = StartsParenthesizedQuery(tokens, i + 1);
                    Append(raw, startsQuery || tableDefinitionPending || previous is "FROM" or "IN" or "INTO" or "VALUES" or "AS" or "EXISTS" or "IF" or "WHILE" or "FOR" or "KEY" or "CHECK" or "RETURNS");
                    depth++;
                    if (tableDefinitionPending)
                    {
                        tableDefinitionDepth = depth;
                        tableDefinitionPending = false;
                        indent++;
                        NewLine();
                    }
                    else if (startsQuery)
                    {
                        queries.Push(new QueryScope(depth, indent + 1, indent, caseDepth,
                            whereClause, selectClause, setClause, joinContinuation, pendingByBreak));
                        indent++;
                        caseDepth = 0;
                        whereClause = selectClause = setClause = joinContinuation = pendingByBreak = false;
                        NewLine();
                    }
                    break;
                case ")":
                    if (insideQuery && atQueryLevel)
                    {
                        queries.Pop();
                        NewLine();
                        indent = query.OuterIndent;
                        caseDepth = query.OuterCaseDepth;
                        whereClause = query.OuterWhere;
                        selectClause = query.OuterSelect;
                        setClause = query.OuterSet;
                        joinContinuation = query.OuterJoinContinuation;
                        pendingByBreak = query.OuterPendingByBreak;
                        Append(raw, false);
                    }
                    else if (tableDefinitionDepth == depth)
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
                    if (tableDefinitionDepth == depth || atQueryLevel && (setClause || selectClause))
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

    private static bool StartsParenthesizedQuery(List<Token> tokens, int index)
    {
        while (index < tokens.Count && tokens[index].IsComment)
            index++;
        return index < tokens.Count && tokens[index].IsWord &&
            (tokens[index].Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
             tokens[index].Text.Equals("WITH", StringComparison.OrdinalIgnoreCase));
    }

    private static void ApplyFinalSemicolon(List<Token> tokens, SqlFinalSemicolon mode)
    {
        // Script separators and PSQL terminators must survive unchanged.
        var first = tokens.Find(token => !token.IsComment).Text?.ToUpperInvariant();
        if (first is not ("SELECT" or "WITH" or "INSERT" or "UPDATE" or "DELETE" or "MERGE"))
            return;

        var last = tokens.FindLastIndex(token => !token.IsComment);
        var semicolon = tokens.FindIndex(token => token.Text == ";");
        if (semicolon >= 0 && semicolon != last)
            return;

        if (mode == SqlFinalSemicolon.Add && semicolon < 0)
            tokens.Insert(last + 1, new Token(";", false));
        else if (mode == SqlFinalSemicolon.Remove && semicolon >= 0)
            tokens.RemoveAt(semicolon);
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
                tokens.Add(new Token(source[start..i], false, true, start));
                continue;
            }

            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                var start = i;
                var depth = 1;
                i += 2;
                while (i + 1 < source.Length && depth > 0)
                {
                    if (source[i] == '/' && source[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (source[i] == '*' && source[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }
                if (depth > 0)
                    i = source.Length;
                tokens.Add(new Token(source[start..i], false, true, start));
                continue;
            }

            if (FirebirdSqlScriptParser.TryGetAlternativeQuote(source, i, out var closing))
            {
                var start = i;
                i += 3;
                while (i + 1 < source.Length && (source[i] != closing || source[i + 1] != '\''))
                    i++;
                i = Math.Min(i + 2, source.Length);
                tokens.Add(new Token(source[start..i], false, Offset: start));
                continue;
            }

            var hexLiteral = c is 'x' or 'X' && i + 1 < source.Length && source[i + 1] == '\'';
            if (hexLiteral || c is '\'' or '"')
            {
                var start = i;
                if (hexLiteral)
                    i++;
                var quote = source[i++];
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
                tokens.Add(new Token(source[start..i], false, Offset: start));
                continue;
            }

            if (char.IsLetterOrDigit(c) || c is '_' or '$' or '#')
            {
                var start = i++;
                while (i < source.Length &&
                       (char.IsLetterOrDigit(source[i]) || source[i] is '_' or '$' or '#'))
                    i++;
                tokens.Add(new Token(source[start..i], true, Offset: start));
                continue;
            }

            if (i + 1 < source.Length && source.Substring(i, 2) is "<=" or ">=" or "<>" or "!=" or "||" or "::" or "->")
            {
                tokens.Add(new Token(source.Substring(i, 2), false, Offset: i));
                i += 2;
                continue;
            }

            tokens.Add(new Token(c.ToString(), false, Offset: i));
            i++;
        }

        return tokens;
    }
}
