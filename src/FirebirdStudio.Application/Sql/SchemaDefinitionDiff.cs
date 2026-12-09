namespace FirebirdStudio.Application.Sql;

public sealed record SchemaDefinitionChange(int SourceStart, int SourceCount, int TargetStart, int TargetCount);

public static class SchemaDefinitionDiff
{
    public static IReadOnlyList<SchemaDefinitionChange> Compare(string source, string target)
    {
        var left = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var right = target.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var prefix = 0;
        while (prefix < left.Length && prefix < right.Length && left[prefix] == right[prefix])
            prefix++;
        var leftEnd = left.Length;
        var rightEnd = right.Length;
        while (leftEnd > prefix && rightEnd > prefix && left[leftEnd - 1] == right[rightEnd - 1])
        {
            leftEnd--;
            rightEnd--;
        }
        var n = leftEnd - prefix;
        var m = rightEnd - prefix;
        if (n == 0 && m == 0) return [];
        if ((long)n * m > 4_000_000)
            return [new(prefix + 1, n, prefix + 1, m)];

        var lengths = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lengths[i, j] = left[prefix + i] == right[prefix + j]
                    ? lengths[i + 1, j + 1] + 1
                    : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        var changes = new List<SchemaDefinitionChange>();
        var x = 0;
        var y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && left[prefix + x] == right[prefix + y])
            {
                x++;
                y++;
                continue;
            }
            var startX = x;
            var startY = y;
            while (x < n || y < m)
            {
                if (x < n && y < m && left[prefix + x] == right[prefix + y])
                    break;
                if (y == m || (x < n && lengths[x + 1, y] >= lengths[x, y + 1]))
                    x++;
                else
                    y++;
            }
            changes.Add(new(prefix + startX + 1, x - startX, prefix + startY + 1, y - startY));
        }
        return changes;
    }
}
