using Lari.AI.Channels.WhatsApp.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class InMemoryHumanHandoffServiceTests
{
    private static readonly Guid ConversationId = Guid.NewGuid();

    private readonly InMemoryHumanHandoffService _service = new();

    [Fact]
    public async Task IsAutomationEnabled_ReturnsTrueByDefault()
    {
        Assert.True(
            await _service.IsAutomationEnabledAsync(ConversationId, CancellationToken.None));
    }

    [Fact]
    public async Task RequestHandoff_DisablesAutomationAndRecordsReason()
    {
        await _service.RequestHandoffAsync(ConversationId, "user-requested", CancellationToken.None);

        Assert.False(
            await _service.IsAutomationEnabledAsync(ConversationId, CancellationToken.None));

        var handoff = Assert.Single(_service.Active);
        Assert.Equal(ConversationId, handoff.ConversationId);
        Assert.Equal("user-requested", handoff.Reason);
    }

    [Fact]
    public async Task ResumeAutomation_ReenablesAutomationAndClearsHandoff()
    {
        await _service.RequestHandoffAsync(ConversationId, "user-requested", CancellationToken.None);
        await _service.ResumeAutomationAsync(ConversationId, CancellationToken.None);

        Assert.True(
            await _service.IsAutomationEnabledAsync(ConversationId, CancellationToken.None));
        Assert.Empty(_service.Active);
    }

    [Fact]
    public async Task Handoff_IsPerConversation()
    {
        var other = Guid.NewGuid();
        await _service.RequestHandoffAsync(ConversationId, "user-requested", CancellationToken.None);

        Assert.False(
            await _service.IsAutomationEnabledAsync(ConversationId, CancellationToken.None));
        Assert.True(
            await _service.IsAutomationEnabledAsync(other, CancellationToken.None));
    }
}
