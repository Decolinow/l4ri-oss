using System.Globalization;
using Lari.AI.Providers.OpenRouter.Chat;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

/// <summary>OpenRouter prices are invariant-culture strings; a comma-decimal host culture must not change them.</summary>
public sealed class OpenRouterPriceParsingTests
{
    [Theory]
    [InlineData("0.000003", "0.000003")]
    [InlineData("1.5e-6", "0.0000015")]
    [InlineData("2", "2")]
    public void APrice_IsReadTheSameUnderPtBr(string raw, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
            Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), OpenRouterChatClient.ParsePrice(raw));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("free")]
    public void ABlankOrNonNumericPrice_IsNull(string? raw) => Assert.Null(OpenRouterChatClient.ParsePrice(raw));
}
