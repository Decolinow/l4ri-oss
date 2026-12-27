using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ComfyUi.Concurrency;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.ComfyUi.Media;

/// <summary>
/// Builds the ComfyUI client from the tenant's module parameters. The factory is where the host rules are enforced: the
/// BaseUrl, from whatever source it came, must be on the host allowlist (a tenant can never aim the provider at another
/// address), and the template is checked against the host policy before a client exists.
/// </summary>
public sealed class ComfyUiImageGenerationClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<ComfyUiHostPolicy> hostPolicy,
    ComfyUiConcurrencyGate gate) : IImageGenerationClientFactory
{
    /// <inheritdoc />
    public string ModuleName => ComfyUiOptions.ModuleName;

    /// <summary>
    /// Builds a client for one tenant. The module parameters are read into options (a tenant value for a limit is capped by the
    /// host policy), the BaseUrl is checked against the host allowlist and the workflow templates are parsed against the host
    /// policy before the client is created.
    /// </summary>
    /// <param name="moduleName">The module name; not used, the factory always builds a ComfyUI client.</param>
    /// <param name="config">The module parameters of the tenant, by name.</param>
    /// <returns>A new client bound to the named <see cref="HttpClient"/> and the shared concurrency gate.</returns>
    /// <exception cref="LariException">Category <see cref="LariErrorCategory.InvalidRequest"/>: a required parameter (<c>BaseUrl</c>, <c>WorkflowTemplate</c>) is missing, the BaseUrl is not an acceptable ComfyUI address or it is not on the host allowlist.</exception>
    /// <exception cref="Exceptions.ComfyUiException">A workflow template breaks the host policy (category <see cref="Exceptions.ComfyUiErrorCategory.InvalidWorkflow"/>).</exception>
    public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var policy = hostPolicy.Value;
        var options = BuildOptions(config, policy);
        EnsureAllowed(options.BaseUrl, policy);
        var httpClient = httpClientFactory.CreateClient(ComfyUiServiceExtensions.HttpClientName);
        return new ComfyUiImageGenerationClient(
            options, policy, httpClient, gate, null, null, null, ComfyUiEventListener.Connector(httpClient, options.AuthToken));
    }

    /// <summary>
    /// Checks the server of a tenant configuration without queuing a job: it answers, a call without the token is refused,
    /// the reference extension is installed, the workflow node types exist and the checkpoint is listed. Meant for the moment
    /// the configuration is saved and for the module status screen.
    /// </summary>
    /// <param name="config">The module parameters of the tenant, by name.</param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    public Task<ComfyUiStartupReport> CheckServerAsync(IReadOnlyDictionary<string, string> config, CancellationToken cancellationToken = default)
    {
        var policy = hostPolicy.Value;
        var options = BuildOptions(config, policy);
        return ComfyUiStartupCheck.RunAsync(
            options, policy, httpClientFactory.CreateClient(ComfyUiServiceExtensions.HttpClientName), cancellationToken);
    }

    internal static void EnsureAllowed(string baseUrl, ComfyUiHostPolicy policy)
    {
        if (!ComfyUiBaseUrl.TryParse(baseUrl, out var requested, out var reason, policy.PrivateHostNames))
        {
            throw new LariException(LariErrorCategory.InvalidRequest, reason);
        }

        var allowed = policy.AllowedBaseUrls.Any(entry =>
            ComfyUiBaseUrl.TryParse(entry, out var candidate, out _, policy.PrivateHostNames) && ComfyUiBaseUrl.IsSameBase(requested!, candidate!));
        if (!allowed)
        {
            throw new LariException(
                LariErrorCategory.InvalidRequest,
                "The ComfyUI BaseUrl is not on the host allowlist; only the host operator can add a server.");
        }
    }

    /// <summary>
    /// The scope that owns the jobs of a client. The runtime supplies the tenant as <c>TenantId</c>; without it the scope
    /// is derived from the credentials and the template, so tenants with different credentials never share one.
    /// </summary>
    internal static string ResolveScope(IReadOnlyDictionary<string, string> config)
    {
        if (config.TryGetValue("TenantId", out var tenant) && !string.IsNullOrWhiteSpace(tenant))
        {
            return "tenant:" + tenant.Trim();
        }

        var material = string.Join(
            "\n",
            ModuleConfigReader.Value(config, "BaseUrl", string.Empty),
            ModuleConfigReader.Value(config, "AuthToken", string.Empty),
            ModuleConfigReader.Value(config, "WorkflowTemplate", string.Empty),
            ModuleConfigReader.Value(config, "ImageToImageWorkflowTemplate", string.Empty),
            ModuleConfigReader.Value(config, "ImageToImageDenoise", "0.45"));
        return "derived:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));
    }

    internal static ComfyUiOptions BuildOptions(IReadOnlyDictionary<string, string> config, ComfyUiHostPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var defaults = new ComfyUiOptions();
        return new ComfyUiOptions
        {
            Scope = ResolveScope(config),
            BaseUrl = ModuleConfigReader.Required(config, "BaseUrl"),
            AuthToken = ModuleConfigReader.Value(config, "AuthToken", string.Empty),
            WorkflowTemplate = ModuleConfigReader.Required(config, "WorkflowTemplate"),
            WorkflowTemplateId = ModuleConfigReader.Value(config, "WorkflowTemplateId", string.Empty),
            ImageToImageWorkflowTemplate = ModuleConfigReader.Value(config, "ImageToImageWorkflowTemplate", string.Empty),
            MultiReferenceWorkflowTemplate = ModuleConfigReader.Value(config, "MultiReferenceWorkflowTemplate", string.Empty),
            InpaintWorkflowTemplate = ModuleConfigReader.Value(config, "InpaintWorkflowTemplate", string.Empty),
            Profiles = ModuleConfigReader.Value(config, "Profiles", string.Empty),
            ImageToImageDenoise = ModuleConfigReader.Number(config, "ImageToImageDenoise", defaults.ImageToImageDenoise),
            Checkpoint = ModuleConfigReader.Value(config, "Checkpoint", string.Empty),
            Width = ModuleConfigReader.Positive(config, "Width", defaults.Width),
            Height = ModuleConfigReader.Positive(config, "Height", defaults.Height),
            Steps = ModuleConfigReader.Positive(config, "Steps", defaults.Steps),
            Cfg = ModuleConfigReader.Number(config, "Cfg", defaults.Cfg),
            Sampler = ModuleConfigReader.Value(config, "Sampler", defaults.Sampler),
            NegativePrompt = ModuleConfigReader.Value(config, "NegativePrompt", defaults.NegativePrompt),
            TimeoutSeconds = Math.Min(
                ModuleConfigReader.Positive(config, "TimeoutSeconds", defaults.TimeoutSeconds), policy.MaxTimeoutSeconds),
            PollIntervalSeconds = Math.Clamp(ModuleConfigReader.Number(config, "PollIntervalSeconds", defaults.PollIntervalSeconds), 1, 2),
            MaxQueueDepth = Math.Min(
                ModuleConfigReader.Positive(config, "MaxQueueDepth", defaults.MaxQueueDepth), policy.MaxQueueDepth),
            MaxDownloadBytes = Math.Min(
                ModuleConfigReader.PositiveLong(config, "MaxDownloadBytes", defaults.MaxDownloadBytes), policy.MaxDownloadBytes),
            MaxConcurrency = Math.Min(
                ModuleConfigReader.Positive(config, "MaxConcurrency", defaults.MaxConcurrency), policy.MaxConcurrency),
            AspectRatioSizes = config.TryGetValue("AspectRatioSizes", out var sizes)
                ? ComfyUiAspectRatios.Parse(sizes)
                : ComfyUiOptions.DefaultAspectRatioSizes
        };
    }
}
