using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace FirebirdStudio.Desktop.Sql;

internal static partial class FirebirdPlanText
{
    [GeneratedRegex(@"""(?:""""|[^""])*""|[\p{L}\p{N}_$]+|\s+|.", RegexOptions.Singleline)]
    private static partial Regex Tokens();

    internal static string Format(string plan)
    {
        var formatted = new StringBuilder();
        var line = new StringBuilder();
        var groups = new Stack<bool>();
        var depth = 0;
        var previous = string.Empty;

        foreach (Match match in Tokens().Matches(plan))
        {
            var token = match.Value;
            switch (token)
            {
                case "(":
                    // Keep the index names on the same line as their access path.
                    var multiline = !previous.Equals("INDEX", StringComparison.OrdinalIgnoreCase);
                    groups.Push(multiline);
                    line.Append(token);
                    if (multiline)
                    {
                        FlushLine();
                        depth++;
                    }
                    break;
                case ")" when groups.TryPop(out var closingMultiline):
                    if (closingMultiline)
                    {
                        FlushLine();
                        depth--;
                    }
                    line.Append(token);
                    break;
                case "," when groups.TryPeek(out var separateRows) && separateRows:
                    line.Append(token);
                    FlushLine();
                    break;
                default:
                    if (char.IsWhiteSpace(token[0]) && token.AsSpan().IndexOfAny('\r', '\n') >= 0)
                        FlushLine();
                    else
                        line.Append(token);
                    break;
            }

            if (!char.IsWhiteSpace(token[0]))
                previous = token;
        }

        FlushLine();
        return formatted.ToString();

        void FlushLine()
        {
            var content = line.ToString().Trim();
            line.Clear();
            if (content.Length == 0)
                return;
            if (formatted.Length > 0)
                formatted.AppendLine();
            formatted.Append(' ', depth * 2).Append(content);
        }
    }

    internal sealed class Colorizer(Func<bool> isDarkTheme) : DocumentColorizingTransformer
    {
        private static readonly IBrush DarkOperator = new SolidColorBrush(Color.Parse("#569CD6"));
        private static readonly IBrush LightOperator = new SolidColorBrush(Color.Parse("#000080"));
        private static readonly IBrush DarkAccess = new SolidColorBrush(Color.Parse("#4EC9B0"));
        private static readonly IBrush LightAccess = new SolidColorBrush(Color.Parse("#006B55"));
        private static readonly IBrush DarkIdentifier = new SolidColorBrush(Color.Parse("#D7BA7D"));
        private static readonly IBrush LightIdentifier = new SolidColorBrush(Color.Parse("#795E26"));

        protected override void ColorizeLine(DocumentLine line)
        {
            var dark = isDarkTheme();
            foreach (Match token in Tokens().Matches(CurrentContext.Document.GetText(line)))
            {
                var text = token.Value;
                var brush = text.ToUpperInvariant() switch
                {
                    "PLAN" or "JOIN" or "HASH" or "MERGE" or "SORT" => dark ? DarkOperator : LightOperator,
                    "INDEX" or "NATURAL" or "ORDER" => dark ? DarkAccess : LightAccess,
                    _ when char.IsLetterOrDigit(text[0]) || text[0] is '"' or '_' or '$' =>
                        dark ? DarkIdentifier : LightIdentifier,
                    _ => null
                };
                if (brush is not null)
                    ChangeLinePart(line.Offset + token.Index, line.Offset + token.Index + token.Length,
                        element => element.TextRunProperties.SetForegroundBrush(brush));
            }
        }
    }
}
