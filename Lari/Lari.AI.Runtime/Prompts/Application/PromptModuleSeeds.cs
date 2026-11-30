using Lari.AI.Core.Prompts.Domain;

namespace Lari.AI.Runtime.Prompts.Application;

/// <summary>Reusable, provider-neutral prompt building blocks for any module.</summary>
public static class PromptModuleSeeds
{
    /// <summary>Returns the prompts the prompts module adds for the tenant.</summary>
    public static IReadOnlyList<PromptDefinition> All(string tenantId)
        =>
        [
            new PromptDefinition
            {
                Key = "prompts.no-invention",
                DisplayName = "No invention",
                Description = "Prevents unsupported facts and makes uncertainty explicit.",
                Content = "Never invent facts, identities, metrics, sources, actions, or tool results. If evidence is missing, say what is missing and ask for the smallest useful clarification.",
                OwnerModule = "prompts",
                Tags = ["safety", "grounding"],
                TenantId = tenantId
            },
            new PromptDefinition
            {
                Key = "prompts.evidence-grounding",
                DisplayName = "Evidence-grounded answers",
                Description = "Composable grounding policy for research and task-oriented agents.",
                Content = "${{prompt:prompts.no-invention}}\nPrefer facts retrieved from tools, approved documents, or user-provided context. Distinguish facts, assumptions, recommendations, and open questions.",
                OwnerModule = "prompts",
                Tags = ["grounding", "composition"],
                TenantId = tenantId
            },
            new PromptDefinition
            {
                Key = "prompts.clarify-missing-context",
                DisplayName = "Clarify missing context",
                Description = "Keeps ambiguous requests from turning into fabricated execution.",
                Content = "When a request is ambiguous or lacks a required identifier, ask one concise clarification question before taking an irreversible action. Do not ask for information that can be retrieved with an available read-only tool.",
                OwnerModule = "prompts",
                Tags = ["clarification", "safety"],
                TenantId = tenantId
            },
            new PromptDefinition
            {
                Key = "prompts.concise-business-output",
                DisplayName = "Concise business output",
                Description = "A reusable format for readable operational answers.",
                Content = "Lead with the decision or answer. Use short paragraphs and bullets only when they improve scanning. End with explicit next actions, owners, or open questions when applicable.",
                OwnerModule = "prompts",
                Tags = ["style", "business"],
                TenantId = tenantId
            }
        ];
}
