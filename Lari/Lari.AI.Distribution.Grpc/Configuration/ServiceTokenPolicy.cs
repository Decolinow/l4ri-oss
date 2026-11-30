using Microsoft.Extensions.Configuration;

namespace Lari.AI.Distribution.Grpc.Configuration;

/// <summary>
/// Startup rule for the shared <c>ServiceToken</c>: present and at least
/// <see cref="DistributionTransportOptions.MinServiceTokenLength"/> characters.
/// Messages name the configuration key and the rule, never the token value.
/// </summary>
internal static class ServiceTokenPolicy
{
    internal const string FloorKey = "Modules:distribution-grpc:MinServiceTokenLength";

    internal static int ReadFloor(IConfiguration configuration) =>
        int.TryParse(configuration[FloorKey], out var value) && value > 0
            ? value
            : DistributionTransportOptions.DefaultMinServiceTokenLength;

    /// <summary>Returns the problem, or <c>null</c> when the token is acceptable.</summary>
    internal static string? Check(string? token, int minLength)
    {
        if (string.IsNullOrWhiteSpace(token))
            return "is required";

        return token.Length < minLength
            ? $"must be at least {minLength} characters"
            : null;
    }
}
