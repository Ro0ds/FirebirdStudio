using System.Globalization;

namespace FirebirdStudio.Application.Sql;

public static class GeneratorTriggerAssignment
{
    public static (string Column, long Increment)? Find(string source, string generator, long sequenceIncrement)
    {
        var tokens = FirebirdSqlFormatter.Tokenize(source).Where(token => !token.IsComment).ToArray();
        (string Column, long Increment)? assignment = null;
        for (var index = 0; index < tokens.Length; index++)
        {
            if (Identifier(index) != generator)
                continue;

            var usesGenId = Is(index - 2, "GEN_ID") && Is(index - 1, "(");
            var usesNextValue = Is(index - 3, "NEXT") && Is(index - 2, "VALUE") && Is(index - 1, "FOR");
            if (!usesGenId && !usesNextValue)
                continue;

            var expressionStart = index - (usesGenId ? 2 : 3);
            if (assignment is not null || !Is(expressionStart - 4, "NEW") || !Is(expressionStart - 3, ".") ||
                Identifier(expressionStart - 2) is not { } column || !Is(expressionStart - 1, "="))
                return null;

            var increment = sequenceIncrement;
            if (usesGenId && (!Is(index + 1, ",") || index + 4 >= tokens.Length ||
                !long.TryParse(tokens[index + 2].Text, NumberStyles.None, CultureInfo.InvariantCulture, out increment) ||
                !Is(index + 3, ")")))
                return null;
            if (increment <= 0 || !Is(index + (usesGenId ? 4 : 1), ";"))
                return null;

            assignment = (column, increment);
        }

        return assignment;

        bool Is(int index, string value) => index >= 0 && index < tokens.Length &&
            tokens[index].Text.Equals(value, StringComparison.OrdinalIgnoreCase);

        string? Identifier(int index)
        {
            if (index < 0 || index >= tokens.Length)
                return null;
            var token = tokens[index];
            if (token.IsWord)
                return token.Text.ToUpperInvariant();
            return token.Text.StartsWith('"') && token.Text.EndsWith('"') && token.Text.Length > 1
                ? token.Text[1..^1].Replace("\"\"", "\"")
                : null;
        }
    }
}
