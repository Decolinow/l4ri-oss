using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Channels.Tests;

public sealed class ChannelApprovalRiskTests
{
    [Theory]
    [InlineData(ToolRisk.Write, null, false, ChannelApprovalRisk.High)]
    [InlineData(ToolRisk.Write, ChannelApprovalRisk.Low, false, ChannelApprovalRisk.Low)]
    [InlineData(ToolRisk.Write, ChannelApprovalRisk.Medium, false, ChannelApprovalRisk.Medium)]
    [InlineData(ToolRisk.Write, ChannelApprovalRisk.Low, true, ChannelApprovalRisk.High)]
    [InlineData(ToolRisk.Destructive, ChannelApprovalRisk.Low, false, ChannelApprovalRisk.High)]
    [InlineData(ToolRisk.Privileged, ChannelApprovalRisk.Low, false, ChannelApprovalRisk.High)]
    public void TheClass_DefaultsToHigh_AndHighIsNeverLowered(
        ToolRisk risk, ChannelApprovalRisk? configured, bool locked, ChannelApprovalRisk expected)
    {
        var options = new ChannelApprovalOptions { HighRiskTools = locked ? ["Publish"] : [] };
        if (configured is { } value) options.ToolRisks["Publish"] = value;

        Assert.Equal(expected, ChannelApprovalRiskPolicy.Classify(new ToolDescriptor("Publish", "Publishes", []) { Risk = risk }, options));
    }

    [Fact]
    public async Task ACode_IsAcceptedOnce_WithinTwoMinutes()
    {
        var harness = await Harness.CreateAsync();
        var first = Prompt();
        var second = Prompt();
        await harness.Verifier.BeginAsync(first, Token);
        await harness.Verifier.BeginAsync(second, Token);
        var code = harness.Code();

        Assert.Equal(ChannelStepUpResult.Accepted, await harness.VerifyAsync(first, code, "in-1"));
        Assert.Equal(ChannelStepUpResult.Wrong, await harness.VerifyAsync(second, code, "in-2"));
        Assert.Equal(ChannelStepUpResult.Duplicate, await harness.VerifyAsync(second, code, "in-2"));

        harness.Clock.Now += TimeSpan.FromMinutes(3);
        Assert.Equal(ChannelStepUpState.Expired, await harness.Verifier.GetStateAsync(second, Token));
        Assert.Equal(ChannelStepUpResult.Expired, await harness.VerifyAsync(second, harness.Code(), "in-3"));
    }

    [Fact]
    public async Task TheThirdWrongCode_EndsThePrompt()
    {
        var harness = await Harness.CreateAsync();
        var prompt = Prompt();
        await harness.Verifier.BeginAsync(prompt, Token);
        var wrong = harness.Code() == "000000" ? "111111" : "000000";

        Assert.Equal(ChannelStepUpResult.Wrong, await harness.VerifyAsync(prompt, wrong, "in-1"));
        Assert.Equal(ChannelStepUpResult.Wrong, await harness.VerifyAsync(prompt, wrong, "in-2"));
        Assert.Equal(ChannelStepUpResult.Exhausted, await harness.VerifyAsync(prompt, wrong, "in-3"));
    }

    [Fact]
    public async Task WithoutAnAuthenticator_NobodyStepsUp()
    {
        var harness = await Harness.CreateAsync(enrolled: false);

        Assert.False(await harness.Verifier.CanStepUpAsync(string.Empty, "user-1", Token));
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 123 456 ", "123456")]
    [InlineData("12345", null)]
    [InlineData("sim 123456", null)]
    public void OnlySixDigits_AreACode(string text, string? expected)
        => Assert.Equal(expected, ChannelStepUpVerifier.ReadCode(new InboundChannelMessage(
            string.Empty, "fake", "account", "conversation", "in-1", "5511999990000", null, ChannelMessageType.Text, text,
            DateTimeOffset.UtcNow, null, [], JsonDocument.Parse("{}"))));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ChannelApprovalPrompt Prompt() => new()
    {
        Id = Guid.CreateVersion7(), TenantId = string.Empty, Channel = "fake", ChannelAccountId = "account",
        ExternalConversationId = "conversation", SenderId = "5511999990000", ApproverUserId = "user-1", RootRunId = Guid.NewGuid(),
        TargetRunId = Guid.NewGuid(), ToolCallId = "call-1", ToolName = "SaveNote", ArgumentsHash = "a", PromptHash = "p",
        CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
    };

    private sealed class Harness
    {
        private readonly string _secret = Totp.GenerateSecret();

        public TestClock Clock { get; } = new();
        public ChannelStepUpVerifier Verifier { get; private set; } = null!;

        public static async Task<Harness> CreateAsync(bool enrolled = true)
        {
            var harness = new Harness();
            var users = new InMemoryUserAccessStore();
            var profile = new UserAccessProfile("user-1", string.Empty, "u@example.test", "U", [], [], true, harness.Clock.Now, harness.Clock.Now);
            await users.UpsertAsync(new UserAccessAccount(profile, "h", "s", 1)
            {
                MfaEnabled = enrolled,
                MfaSecret = enrolled ? new EncryptedValue(harness._secret, "iv") : null
            }, Token);
            harness.Verifier = new ChannelStepUpVerifier(users, new PlainEncryption(), new InMemoryLoginAttemptStore(harness.Clock), harness.Clock);
            return harness;
        }

        public string Code() => Totp.ComputeCode(_secret, Clock.Now);

        public ValueTask<ChannelStepUpResult> VerifyAsync(ChannelApprovalPrompt prompt, string code, string messageId)
            => Verifier.VerifyAsync(prompt, "user-1", code, messageId, Token);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class PlainEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (plainText, "iv");

        public string Decrypt(string encryptedValue, string iv) => encryptedValue;
    }
}
