using Lari.AI.Runtime.Security;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Tools.Application;

/// <summary>Registers the generic built-in tools owned by the community Runtime.</summary>
public static class CoreAgentToolRegistrationExtensions
{
    /// <summary>
    /// Adds the filesystem, system, network, memory, skills and user question tools to the host's
    /// in-memory tool registry. Call this after building the service provider and before
    /// registering edition-specific tools or running <see cref="ModuleToolRegistrar"/>.
    /// </summary>
    public static async Task RegisterLariCoreAgentToolsAsync(
        this IServiceProvider serviceProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var registry = serviceProvider.GetRequiredService<InMemoryToolRegistry>();
        var workspace = serviceProvider.GetRequiredService<IAgentWorkspaceDirectory>();

        await registry.RegisterAsync(
            new FileSystemTools(
                workspace.RootDirectory,
                workspace,
                serviceProvider.GetService<Microsoft.Extensions.Options.IOptions<FileSystemToolOptions>>()?.Value),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new SystemTools(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new NetworkTools(serviceProvider.GetService<OutboundHttpClients>() ?? new OutboundHttpClients()),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new MemoryTools(
                serviceProvider.GetRequiredService<IMemoryService>(),
                serviceProvider.GetRequiredService<IRunStore>(),
                serviceProvider.GetService<IMemoryConfigResolver>(),
                serviceProvider.GetService<Lari.AI.Core.Identity.Ports.IUserPreferencesStore>()),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await registry.RegisterAsync(
            new SkillTools(
                serviceProvider.GetRequiredService<ISkillCatalog>(),
                serviceProvider.GetRequiredService<ISkillActivationStore>(),
                serviceProvider.GetRequiredService<IRunStore>(),
                serviceProvider.GetRequiredService<IAgentRegistry>(),
                serviceProvider.GetService<IChatSessionStore>(),
                (serviceProvider.GetService<RuntimeLimits>() ?? RuntimeLimits.Default).MaxActiveSkillsPerConversation,
                serviceProvider.GetService<Lari.AI.Core.Providers.Ports.IEmbeddingGeneratorProvider>(),
                serviceProvider.GetService<Lari.AI.Core.Billing.Ports.IModelCallUsageRecorder>(),
                serviceProvider.GetService<Lari.AI.Core.Identity.Ports.ISystemSettingsStore>()),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await registry.RegisterAsync(
            new UserQuestionTools(),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // analyze_image and analyze_images: need the stored attachments and the analysis service, so a host without user media keeps every other tool.
        if (serviceProvider.GetService<Lari.AI.Core.UserMedia.Ports.IRunMediaReferences>() is { } mediaReferences
            && serviceProvider.GetService<Lari.AI.Core.UserMedia.Ports.IUserMediaContentReader>() is { } mediaContent
            && serviceProvider.GetService<Lari.AI.Core.UserMedia.Ports.IImageAnalysisService>() is { } imageAnalysis)
        {
            await registry.RegisterAsync(
                new ImageTools(
                    mediaReferences, mediaContent, serviceProvider.GetRequiredService<IRunStore>(), imageAnalysis,
                    serviceProvider.GetServices<Lari.AI.Core.UserMedia.Ports.IImageSourceResolver>(),
                    serviceProvider.GetService<ImageAnalysisToolOptions>()),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // report_problem: needs the store it writes to. Offered only to an agent with AllowProblemReports, in unattended runs.
        if (serviceProvider.GetService<IProblemReportStore>() is { } problemReports)
        {
            await registry.RegisterAsync(
                new ProblemReportTools(problemReports, serviceProvider.GetRequiredService<IRunStore>()),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // get_background_action / list_background_actions: offered to an agent only together with a background tool.
        if (serviceProvider.GetService<IBackgroundActionService>() is { } backgroundActions)
        {
            await registry.RegisterAsync(
                new BackgroundActionTools(backgroundActions, serviceProvider.GetRequiredService<IRunStore>()),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
