using Lari.AI.Core.Providers.Ports;

namespace Lari.AI.Providers.Anthropic.Models;

internal sealed class AnthropicAdvisorRules : IAdvisorModelRules
{
    public bool CanAdvise(string advisorModel, string? executorModel) => AnthropicModelRules.CanAdvise(advisorModel, executorModel);
}
