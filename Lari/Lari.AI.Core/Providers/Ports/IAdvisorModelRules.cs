namespace Lari.AI.Core.Providers.Ports;

/// <summary>What a provider knows about which models may advise which (see <c>ChatRequestOptions.AdvisorModel</c>).</summary>
public interface IAdvisorModelRules
{
    /// <summary>
    /// Whether <paramref name="advisorModel"/> may advise <paramref name="executorModel"/>; with a <c>null</c> executor, whether it
    /// may advise any model at all.
    /// </summary>
    bool CanAdvise(string advisorModel, string? executorModel);
}
