using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Guardrails;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

/// <summary>What is asked of an image, video or voice provider is checked like a message, wherever the call comes from.</summary>
public sealed class GuardrailMediaPromptTests
{
    private static (IImageGenerationClient Client, Mock<IImageGenerationClient> Inner) Wrapped(GuardrailMode mode)
    {
        var inner = new Mock<IImageGenerationClient>();
        inner.Setup(client => client.GenerateAsync(It.IsAny<ImageGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImageGenerationResult([new GeneratedImage([1], "image/png")], "acme", "pic"));
        var policy = new GuardrailPolicy { Mode = mode, DenyTerms = ["project aurora"] };
        var evaluator = new DefaultGuardrailEvaluator(new Fixed(policy));
        var capture = new DefaultGenerationUsageCapture(Mock.Of<Lari.AI.Core.Billing.Ports.IGenerationUsageRecorder>())
        {
            Guardrails = () => evaluator,
        };
        return (GenerationCostRecording.Wrap(inner.Object, capture, "tenant-1"), inner);
    }

    [Fact]
    public async Task A_refused_prompt_never_reaches_the_provider()
    {
        var (client, inner) = Wrapped(GuardrailMode.Enforce);

        var refused = await Assert.ThrowsAsync<LariException>(() => client.GenerateAsync(
            new ImageGenerationRequest("A poster of Project Aurora", []), TestContext.Current.CancellationToken));

        Assert.Contains("deny.term", refused.Message, StringComparison.Ordinal);
        inner.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Personal_data_is_hidden_from_the_provider()
    {
        var (client, inner) = Wrapped(GuardrailMode.Enforce);

        await client.GenerateAsync(new ImageGenerationRequest("A card for ana@example.com", []), TestContext.Current.CancellationToken);

        inner.Verify(mock => mock.GenerateAsync(
            It.Is<ImageGenerationRequest>(request => !request.Prompt.Contains("ana@example.com", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Watching_only_changes_nothing()
    {
        var (client, inner) = Wrapped(GuardrailMode.Observe);

        await client.GenerateAsync(new ImageGenerationRequest("A poster of Project Aurora", []), TestContext.Current.CancellationToken);

        inner.Verify(mock => mock.GenerateAsync(
            It.Is<ImageGenerationRequest>(request => request.Prompt == "A poster of Project Aurora"), It.IsAny<CancellationToken>()));
    }

    private sealed class Fixed(GuardrailPolicy policy) : IGuardrailPolicyProvider
    {
        public ValueTask<GuardrailPolicy> GetPolicyAsync(string tenantId, string? agentId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(policy);
    }
}
