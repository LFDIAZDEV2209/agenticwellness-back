using CoppAddresd.WhatsApp.Binding;

namespace CoppAddresd.WhatsApp.Tests;

public sealed class LinkCodeParsingTests
{
    [Theory]
    [InlineData("AW-ABCD-2345", "ABCD2345")]
    [InlineData("aw abcd 2345", "ABCD2345")]
    [InlineData("AWABCD2345", "ABCD2345")]
    [InlineData("VINCULAR AW-ABCD-2345", "ABCD2345")]
    [InlineData("link aw-abcd-2345", "ABCD2345")]
    public void Recognizes_AppCodes(string text, string expected)
    {
        Assert.True(WhatsAppLinkCodes.TryParse(text, out var code));
        Assert.Equal(expected, code);
    }

    [Theory]
    [InlineData("12345678")]          // documento
    [InlineData("1023456789")]        // documento largo
    [InlineData("ABCD2345")]          // sin prefijo
    [InlineData("AW-ABCD-234")]       // corto
    [InlineData("AW-ABCD-23456")]     // largo
    [InlineData("AW-ABCD-2340")]      // 0 no está en el alfabeto
    [InlineData("AW-ABCI-2345")]      // I no está en el alfabeto
    [InlineData("VINCULAR")]
    [InlineData("hola, ¿cómo estás?")]
    [InlineData("")]
    public void Rejects_TextThatIsNotAnAppCode(string text) =>
        Assert.False(WhatsAppLinkCodes.TryParse(text, out _));
}
