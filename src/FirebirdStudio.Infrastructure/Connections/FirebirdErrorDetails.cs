using System.Data.Common;
using FirebirdSql.Data.FirebirdClient;

namespace FirebirdStudio.Infrastructure.Connections;

public static class FirebirdErrorDetails
{
    private const int MetadataUpdateFailed = 335544351;

    public static string? FindDiagnostic(Exception exception)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is not DbException || cause.GetType().FullName != typeof(FbException).FullName)
                continue;

            // Embedded Firebird loads its provider in an isolated assembly context.
            var code = cause is FbException serverError ? serverError.ErrorCode :
                (int?)cause.GetType().GetProperty(nameof(FbException.ErrorCode))?.GetValue(cause);
            var message = cause.Message.TrimEnd();
            if (code != MetadataUpdateFailed)
                return message;

            // A metadata error starts with operation context and ends with the reason Firebird rejected it.
            // Keep PSQL locations with that reason.
            var end = message.Length;
            while (end > 0)
            {
                var start = message.LastIndexOf('\n', end - 1) + 1;
                var line = message.AsSpan(start, end - start).Trim();
                if (!line.StartsWith("At ", StringComparison.OrdinalIgnoreCase) || start == 0)
                    return message[start..];

                end = start - 1;
            }
            return message;
        }
        return null;
    }
}
