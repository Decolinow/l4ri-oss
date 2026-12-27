using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Runtime.Identity.Authorization;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity;

public sealed class SpokenToolAuthorizationTests
{
    [Fact]
    public async Task AToolReservedToARoleIsRefusedByVoice()
    {
        var tool = new ToolDescriptor("admin.users", "d", []) { RequiredRoles = ["Administrator"] };
        var context = new ToolInvocationContext("use", tool.Name, "{}", new(Guid.NewGuid()), "t1")
        {
            UserId = "ana",
            InputOrigin = InputOrigin.AlexaVoice
        };

        var decision = await new DefaultAuthorizationService().AuthorizeToolAsync(tool, context, TestContext.Current.CancellationToken);

        Assert.False(decision.IsAllowed);
        Assert.Contains("voice", decision.Reason, StringComparison.Ordinal);
    }
}
