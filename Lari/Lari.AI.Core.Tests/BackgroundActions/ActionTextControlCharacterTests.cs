using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.BackgroundActions;

/// <summary>
/// A NUL (or another control character) in a result or error would be rejected by a PostgreSQL JSONB column and lose the record, so
/// action text is cleaned before it is stored: by <see cref="SensitiveText"/> and by the domain transitions themselves.
/// </summary>
public sealed class ActionTextControlCharacterTests
{
    [Fact]
    public void RedactAndCap_DropsControlCharactersButKeepsTabsAndLineBreaks()
    {
        var (text, truncated) = SensitiveText.RedactAndCap("a\0b\u0001c\td\ne\r\nf\u001Fg", 100);

        Assert.Equal("abc\td\ne\r\nfg", text);
        Assert.False(truncated);
    }

    [Fact]
    public void RedactSecrets_ReplacesAnUnpairedSurrogateAndKeepsAPair()
    {
        Assert.Equal("x�y", SensitiveText.RedactSecrets("x\uD800y"));
        Assert.Equal("x�y", SensitiveText.RedactSecrets("x\uDC00y"));
        Assert.Equal("grin 😀", SensitiveText.RedactSecrets("grin 😀"));
    }

    [Fact]
    public void RedactAndCap_NeverCutsInTheMiddleOfASurrogatePair()
    {
        var (text, truncated) = SensitiveText.RedactAndCap("ab😀cd", 3);

        Assert.True(truncated);
        Assert.Equal("ab", text);
    }

    [Fact]
    public void ACleanTextIsReturnedUnchanged()
        => Assert.Same("plain text", SensitiveText.StripControlCharacters("plain text"));

    private static BackgroundAction Running()
    {
        var now = DateTimeOffset.UtcNow;
        var pending = new BackgroundAction(
            BackgroundActionId.New(), "t", "u", Guid.NewGuid(), Guid.NewGuid(), "call", "tool", ToolRisk.Write,
            BackgroundActionStatus.PendingApproval, now, now.AddDays(7), "key")
        {
            RequiresApproval = true
        };
        return pending.Approve("admin", "ok\0", now).Claim("exec", TimeSpan.FromMinutes(1), now);
    }

    [Fact]
    public void TheTransitionsStoreCleanText()
    {
        var now = DateTimeOffset.UtcNow;
        var running = Running();
        Assert.Equal("ok", running.DecisionReason);

        Assert.Equal("done", running.Succeed("do\0ne", false, null, now, TimeSpan.FromDays(1)).Result);
        var failed = running.Fail("bo\0om", "x", now, TimeSpan.FromDays(1), "par\0tial");
        Assert.Equal("boom", failed.Error);
        Assert.Equal("partial", failed.Result);
        Assert.Equal("retry", running.Requeue("re\0try", "x", now).Error);
    }
}
