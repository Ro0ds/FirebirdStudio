using System.Text;
using FirebirdStudio.Infrastructure.Connections.Provider;

namespace FirebirdStudio.Tests.Infrastructure;

public sealed class FirebirdCatalogTextTests
{
    [Fact]
    public void RecoversLegacyPortugueseWithoutUsingInferredTextForSql()
    {
        const string expected = "Impossivel ALTERAR registro na tabela FILHO porque não existe tabela PAI.";
        var decoded = FirebirdCatalogText.Decode(Encoding.Latin1.GetBytes(expected),
            expected.Replace('ã', '\uFFFD'), "NONE");

        Assert.Equal(expected, decoded.Text);
        Assert.False(decoded.CanGenerateSql);
    }

    [Fact]
    public void UsesTheDatabaseCharsetForLegacyCyrillic()
    {
        var decoded = FirebirdCatalogText.Decode([0xCF, 0xF0, 0xE8, 0xE2, 0xE5, 0xF2], "\uFFFD", "WIN1251");
        Assert.Equal("Привет", decoded.Text);
    }

    [Fact]
    public void RecoversUnicodeAndDoesNotReinterpretStoredReplacementCharacters()
    {
        Assert.Equal(("日本語", true), FirebirdCatalogText.Decode("日本語"u8.ToArray(), "\uFFFD", "NONE"));
        Assert.Equal(("\uFFFD", false), FirebirdCatalogText.Decode("\uFFFD"u8.ToArray(), "\uFFFD", "NONE"));
    }
}
