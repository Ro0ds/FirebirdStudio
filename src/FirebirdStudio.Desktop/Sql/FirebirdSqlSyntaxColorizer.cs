using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace FirebirdStudio.Desktop.Sql;

/// <summary>
/// Lightweight Firebird SQL syntax coloring for reserved words and relation/column aliases.
/// It deliberately avoids adding another editor or grammar dependency.
/// </summary>
internal sealed class FirebirdSqlSyntaxColorizer(Func<bool> isDarkTheme) : DocumentColorizingTransformer
{
    private static readonly string[] ReservedWords =
    [
        "ACTIVE", "ADD", "AFTER", "ALL", "ALTER", "AND", "ANY", "AS", "ASC", "AT", "BEFORE", "BEGIN",
        "BETWEEN", "BIGINT", "BLOB", "BOOLEAN", "BY", "CASE", "CAST", "CHAR", "CHARACTER", "DECFLOAT",
        "CHECK", "CLOSE", "COLLATE", "COMMIT", "CONNECT", "CONSTRAINT", "CREATE",
        "CROSS", "CURRENT", "CURRENT_DATE", "CURRENT_ROLE", "CURRENT_TIME", "CURRENT_TIMESTAMP",
        "CURRENT_TRANSACTION", "CURRENT_USER", "CURSOR", "DATABASE", "DATE", "DAY", "DECIMAL",
        "DECLARE", "DEFAULT", "DELETE", "DESC", "DISTINCT", "DO", "DOUBLE", "DROP", "ELSE", "INT128",
        "END", "ENTRY_POINT", "ESCAPE", "EXECUTE", "EXISTS", "EXCEPTION", "EXTERNAL", "FETCH",
        "FILTER", "FIRST", "FLOAT", "FOR", "FOREIGN", "FROM", "FULL", "FUNCTION", "GENERATOR", "GRANT",
        "GROUP", "HAVING", "IF", "IN", "INDEX", "INNER", "INSERT", "INT", "INTEGER", "INTO", "IS",
        "JOIN", "KEY", "LAST", "LEAVE", "LEFT", "LIKE", "LONG", "LOOP", "MATCHED", "MERGE", "MINUTE",
        "MONTH", "NATIONAL", "NATURAL", "NCHAR", "NO", "NOT", "NULL", "NUMERIC", "OF", "ON",
        "ONLY", "OPEN", "OR", "ORDER", "OUTER", "OUTPUT_TYPE", "PLAN", "POST_EVENT",
        "PRECISION", "PRIMARY", "PROCEDURE", "RDB$DATABASE", "REAL", "RECORD_VERSION", "RECREATE",
        "REFERENCES", "RELEASE", "RETURN", "RETURNING", "RETURNS", "REVOKE", "RIGHT", "ROLLBACK",
        "RESTRICT", "ROLE", "ROW", "ROWS", "SAVEPOINT", "SECOND", "SELECT", "SEQUENCE", "SET", "SMALLINT", "SOME", "SQLCODE",
        "SQLSTATE", "START", "STARTING", "SUSPEND", "TABLE", "THEN", "TIME", "TIMESTAMP", "TO",
        "TRIGGER", "UNION", "UNIQUE", "UPDATE", "USER", "USING", "VALUE", "VALUES", "VARCHAR",
        "TYPE", "VARIABLE", "VIEW", "WHEN", "WHERE", "WHILE", "WITH", "YEAR"
    ];

    private static readonly HashSet<string> ReservedSet = new(ReservedWords, StringComparer.OrdinalIgnoreCase);
    private static readonly Regex KeywordRegex = new(
        @"\b(?:" + string.Join("|", ReservedWords.OrderByDescending(word => word.Length).Select(Regex.Escape)) + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MaskRegex = new(
        @"/\*.*?\*/|--[^\r\n]*|'(?:''|[^'])*'",
        RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex QuotedIdentifierRegex = new(
        @"""(?:""""|[^""])*""",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly IBrush DarkKeywordBrush = new ImmutableSolidColorBrush(Color.Parse("#569CD6"));
    private static readonly IBrush LightKeywordBrush = new ImmutableSolidColorBrush(Color.Parse("#000080"));
    private static readonly IBrush DarkAliasBrush = new ImmutableSolidColorBrush(Color.Parse("#4EC9B0"));
    private static readonly IBrush LightAliasBrush = new ImmutableSolidColorBrush(Color.Parse("#006B55"));
    private static readonly IBrush DarkObjectBrush = new ImmutableSolidColorBrush(Color.Parse("#D7BA7D"));
    private static readonly IBrush LightObjectBrush = new ImmutableSolidColorBrush(Color.Parse("#795E26"));
    private static readonly Regex AliasAfterAsRegex = new(
        """\bAS\s+(?<alias>"(?:[^"]|"")*"|[A-Za-z_][\w$]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RelationRegex = new(
        """\b(?:FROM|JOIN|UPDATE|INTO)\s+(?<table>"(?:""|[^"])*"|[A-Za-z_][\w$]*)(?:\s+(?:AS\s+)?(?<alias>"(?:""|[^"])*"|[A-Za-z_][\w$]*))?""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AliasUsageRegex = new(
        """(?<alias>"(?:""|[^"])*"|[A-Za-z_][\w$]*)\s*\.""",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex QualifiedFieldRegex = new(
        """\.\s*(?<field>"(?:""|[^"])*"|[A-Za-z_][\w$]*)""",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ClauseFieldRegex = new(
        """\b(?:SELECT|WHERE|AND|OR|BY|SET|ON|HAVING|RETURNING)\s+(?<field>"(?:""|[^"])*"|[A-Za-z_][\w$]*)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal sealed record Highlighting(string KeywordText, (int Start, int Length)[] Objects,
        (int Start, int Length)[] Aliases);

    private TextDocument? _cachedDocument;
    private ITextSourceVersion? _cachedVersion;
    private Highlighting? _highlighting;

    internal void UsePreparedHighlighting(TextDocument document, Highlighting? highlighting)
    {
        _cachedDocument = document;
        _cachedVersion = document.Version;
        _highlighting = highlighting;
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        var document = CurrentContext.Document;
        if (_highlighting is null || !ReferenceEquals(document, _cachedDocument) ||
            !ReferenceEquals(document.Version, _cachedVersion))
            UsePreparedHighlighting(document, Prepare(document.Text));

        var highlighting = _highlighting!;
        var lineText = highlighting.KeywordText.Substring(line.Offset, line.Length);
        var keywordBrush = isDarkTheme() ? DarkKeywordBrush : LightKeywordBrush;
        var aliasBrush = isDarkTheme() ? DarkAliasBrush : LightAliasBrush;
        var objectBrush = isDarkTheme() ? DarkObjectBrush : LightObjectBrush;

        foreach (Match match in KeywordRegex.Matches(lineText))
        {
            var start = line.Offset + match.Index;
            var end = start + match.Length;
            ChangeLinePart(start, end, element =>
            {
                element.TextRunProperties.SetForegroundBrush(keywordBrush);
                var typeface = element.TextRunProperties.Typeface;
                element.TextRunProperties.SetTypeface(new Typeface(
                    typeface.FontFamily, typeface.Style, FontWeight.Bold, typeface.Stretch));
            });
        }

        PaintRanges(highlighting.Objects, objectBrush);
        PaintRanges(highlighting.Aliases, aliasBrush);

        void PaintRanges((int Start, int Length)[] ranges, IBrush brush)
        {
            var lineEnd = line.EndOffset;
            for (var index = FirstRangeAtOrAfter(ranges, line.Offset);
                 index < ranges.Length && ranges[index].Start < lineEnd; index++)
            {
                var (start, length) = ranges[index];
                if (start + length <= lineEnd)
                    ChangeLinePart(start, start + length, element => element.TextRunProperties.SetForegroundBrush(brush));
            }
        }
    }

    private static int FirstRangeAtOrAfter((int Start, int Length)[] ranges, int offset)
    {
        var left = 0;
        var right = ranges.Length;
        while (left < right)
        {
            var middle = left + (right - left) / 2;
            if (ranges[middle].Start < offset)
                left = middle + 1;
            else
                right = middle;
        }
        return left;
    }

    internal static Highlighting Prepare(string documentText, CancellationToken cancellationToken = default)
    {
        var maskedText = MaskRegex.Replace(documentText, match => new string(' ', match.Length));
        var keywordText = QuotedIdentifierRegex.Replace(maskedText, match => new string(' ', match.Length));
        var aliases = new HashSet<(int Start, int Length)>();
        var aliasNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objects = new HashSet<(int Start, int Length)>();
        var declarations = AliasAfterAsRegex.Matches(maskedText).Select(match => match.Groups["alias"]).ToList();
        foreach (Match relation in RelationRegex.Matches(maskedText))
        {
            AddObjectRange(relation.Groups["table"]);
            if (relation.Groups["alias"] is { Success: true } alias)
                declarations.Add(alias);
        }

        // Walk parenthesis scopes once, including for scripts with many AS clauses.
        var scopes = new Stack<bool>();
        var activeCasts = 0;
        var scanned = 0;
        foreach (var declaration in declarations.OrderBy(group => group.Index))
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (scanned < declaration.Index)
            {
                if (keywordText[scanned] == '(')
                {
                    var cast = FollowsCastKeyword(keywordText.AsSpan(0, scanned));
                    scopes.Push(cast);
                    if (cast)
                        activeCasts++;
                }
                else if (keywordText[scanned] == ')' && scopes.TryPop(out var cast) && cast)
                    activeCasts--;
                scanned++;
            }
            var name = UnquoteIdentifier(declaration.Value);
            if (activeCasts != 0 || ReservedSet.Contains(name))
                continue;
            aliasNames.Add(name);
            aliases.Add((declaration.Index, declaration.Length));
        }

        cancellationToken.ThrowIfCancellationRequested();
        foreach (Match usage in AliasUsageRegex.Matches(maskedText))
        {
            var alias = usage.Groups["alias"];
            if (aliasNames.Contains(UnquoteIdentifier(alias.Value)))
                aliases.Add((alias.Index, alias.Length));
        }

        foreach (Match field in QualifiedFieldRegex.Matches(maskedText))
            AddObjectRange(field.Groups["field"]);
        foreach (Match field in ClauseFieldRegex.Matches(maskedText))
            AddObjectRange(field.Groups["field"]);

        return new Highlighting(keywordText, objects.OrderBy(range => range.Start).ToArray(),
            aliases.OrderBy(range => range.Start).ToArray());

        void AddObjectRange(Group group)
        {
            if (group.Success && !ReservedSet.Contains(UnquoteIdentifier(group.Value)))
                objects.Add((group.Index, group.Length));
        }
    }

    private static bool FollowsCastKeyword(ReadOnlySpan<char> text)
    {
        text = text.TrimEnd();
        return text.EndsWith("CAST", StringComparison.OrdinalIgnoreCase) &&
            (text.Length == 4 || !(char.IsLetterOrDigit(text[^5]) || text[^5] is '_' or '$'));
    }

    private static string UnquoteIdentifier(string identifier) =>
        identifier.Length >= 2 && identifier[0] == '"' && identifier[^1] == '"'
            ? identifier[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : identifier;
}
