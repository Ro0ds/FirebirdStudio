using System.Text.RegularExpressions;

namespace FirebirdStudio.Application.Sql;

public enum SqlFinalSemicolon { Preserve, Add, Remove }

public sealed partial record SqlFormatterOptions
{
    public const string DefaultLayout = """
        SELECT {columns}
        FROM {tables}
        WHERE {conditions}
        GROUP BY {groups}
        HAVING {conditions}
        ORDER BY {ordering}
        RETURNING {columns}
        """;

    public bool UseCustomLayout { get; init; }
    public string Layout { get; init; } = DefaultLayout;
    public int IndentSpaces { get; init; } = 4;
    public SqlFinalSemicolon FinalSemicolon { get; init; }
    public int WrapColumn { get; init; }

    public static bool IsValidLayout(string? layout) => ParseLayout(layout) is not null;

    internal static HashSet<string>? ParseLayout(string? layout)
    {
        if (string.IsNullOrWhiteSpace(layout) || layout.Length > 2048)
            return null;

        var rows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var breaks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var end = 0;
        foreach (Match match in LayoutRow().Matches(layout))
        {
            var keyword = match.Groups["keyword"].Value.Split(' ')[0].ToUpperInvariant();
            if (!layout.AsSpan(end, match.Index - end).Trim().IsEmpty ||
                (end > 0 && layout.AsSpan(end, match.Index - end).IndexOfAny('\r', '\n') < 0) ||
                !rows.Add(keyword))
                return null;

            if (match.Groups["gap"].Value.AsSpan().IndexOfAny('\r', '\n') >= 0)
                breaks.Add(keyword);
            end = match.Index + match.Length;
        }

        return rows.Count > 0 && layout.AsSpan(end).Trim().IsEmpty ? breaks : null;
    }

    [GeneratedRegex(
        @"(?<keyword>SELECT)(?<gap>\s+)\{columns\}|(?<keyword>FROM)(?<gap>\s+)\{tables\}|" +
        @"(?<keyword>WHERE|HAVING)(?<gap>\s+)\{conditions\}|(?<keyword>GROUP BY)(?<gap>\s+)\{groups\}|" +
        @"(?<keyword>ORDER BY)(?<gap>\s+)\{ordering\}|(?<keyword>RETURNING)(?<gap>\s+)\{columns\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LayoutRow();
}
