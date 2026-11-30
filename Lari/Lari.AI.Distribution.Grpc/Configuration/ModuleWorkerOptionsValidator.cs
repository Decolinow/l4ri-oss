using Microsoft.Extensions.Options;

namespace Lari.AI.Distribution.Grpc.Configuration;

/// <summary>
/// Startup validation of the worker identity (<c>distribution-control-plane</c>
/// module parameters): the control-plane endpoint, capability, target name and a
/// service token of at least
/// <see cref="DistributionTransportOptions.MinServiceTokenLength"/> characters.
/// Failures name the configuration key, never the token value.
/// </summary>
internal sealed class ModuleWorkerOptionsValidator(IOptions<DistributionTransportOptions> transport)
    : IValidateOptions<ModuleWorkerOptions>
{
    private const string Prefix = "Modules:distribution-control-plane:";

    public ValidateOptionsResult Validate(string? name, ModuleWorkerOptions options)
    {
        var failures = new List<string>();

        if (options.ControlPlaneEndpoint is null
            || (options.ControlPlaneEndpoint.Scheme != Uri.UriSchemeHttp && options.ControlPlaneEndpoint.Scheme != Uri.UriSchemeHttps))
        {
            failures.Add($"{Prefix}Endpoint is required and must be an absolute http or https URL.");
        }

        if (string.IsNullOrWhiteSpace(options.Capability))
            failures.Add($"{Prefix}Capability is required.");

        if (string.IsNullOrWhiteSpace(options.TargetName))
            failures.Add($"{Prefix}TargetName is required.");

        if (ServiceTokenPolicy.Check(options.ServiceToken, transport.Value.MinServiceTokenLength) is { } problem)
            failures.Add($"{Prefix}ServiceToken {problem}.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
