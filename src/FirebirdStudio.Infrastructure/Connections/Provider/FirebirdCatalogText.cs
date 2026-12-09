using System.Text;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal static class FirebirdCatalogText
{
    public static (string Text, bool CanGenerateSql) Decode(byte[] bytes, string providerText, string? databaseCharset)
    {
        if (!providerText.Contains('\uFFFD'))
            return (providerText, true);

        var utf8 = TryDecode(bytes, "utf-8");
        if (utf8 is not null)
            return (utf8, !utf8.Contains('\uFFFD'));

        var charset = databaseCharset?.ToUpperInvariant() ?? "NONE";
        var encodingName = charset switch
        {
            "UTF8" or "UNICODE_FSS" => "utf-8",
            "SJIS_0208" => "shift_jis",
            "EUCJ_0208" => "euc-jp",
            "BIG_5" => "big5",
            "GB_2312" => "gb2312",
            "KSC_5601" => "ks_c_5601-1987",
            "KOI8R" => "koi8-r",
            "KOI8U" => "koi8-u",
            "TIS620" => "tis-620",
            _ when charset.StartsWith("WIN") => "windows-" + charset[3..],
            _ when charset.StartsWith("ISO8859_") => "iso-8859-" + charset[8..],
            _ when charset.StartsWith("DOS") => "ibm" + charset[3..],
            _ => charset
        };
        // Untagged legacy metadata can mix UTF-8 and older client encodings.
        // An inferred decoding is suitable for display only.
        var display = TryDecode(bytes, encodingName) ?? TryDecode(bytes, "windows-1252");
        return (display ?? providerText, false);
    }

    private static string? TryDecode(byte[] bytes, string encodingName)
    {
        try
        {
            var encoding = Encoding.GetEncoding(encodingName, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return encoding.GetString(bytes);
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    static FirebirdCatalogText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
}
