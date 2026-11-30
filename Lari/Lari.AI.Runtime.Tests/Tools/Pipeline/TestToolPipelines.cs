using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Moq;

namespace Lari.AI.Runtime.Tests.Tools.Pipeline;

/// <summary>Builds a real <see cref="DefaultToolCallPipeline"/> over test doubles for classes that take a pipeline.</summary>
internal static class TestToolPipelines
{
    public static IToolCallPipeline Create(
        IToolInvoker invoker,
        IToolRegistry? registry = null,
        ILariAuthorizationService? authorization = null,
        RuntimeLimits? limits = null)
    {
        if (authorization is null)
        {
            var allowAll = new Mock<ILariAuthorizationService>();
            allowAll
                .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ToolAuthorizationDecision.Allowed());
            authorization = allowAll.Object;
        }

        return new DefaultToolCallPipeline(
            invoker,
            registry,
            authorization,
            new InMemoryRunStepIdempotencyStore(),
            new DefaultToolOutputMaterializer(),
            limits ?? RuntimeLimits.Default);
    }
}
