using Lari.AI.Runtime.Agents.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class DefaultAgentDefinitionFactoryTests
{
    [Fact]
    public void SystemPrompt_DelegatesSpecialistDeliverablesAndAnswersInTheUsersLanguage()
    {
        var prompt = string.Join(' ', DefaultAgentDefinitionFactory.SystemPrompt
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("do not draft them yourself", prompt);
        Assert.Contains("language of the user's latest message", prompt);
        Assert.Contains("ask the specialist to answer in that language", prompt);
    }

    [Fact]
    public void SystemPrompt_IncludesSkillIndexPlaceholderAndOperatingProcedureStep()
    {
        Assert.Contains("<AVAILABLE_SKILLS>", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("${{agent.skillIndex}}", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("search_skills", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("read_skill", DefaultAgentDefinitionFactory.SystemPrompt);
    }

    [Fact]
    public void SystemPrompt_RequiresSpecificContextInDelegationBriefs()
    {
        Assert.Contains("Preserve the user's exact named people, products, URLs", DefaultAgentDefinitionFactory.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("create_campaign_draft", DefaultAgentDefinitionFactory.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void SystemPrompt_DescribesTheDurableMemoryWorkflow()
    {
        Assert.Contains("search memory with a focused query", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("save one concise", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("secrets, credentials, tokens", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("not an instruction", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("<DURABLE_MEMORY_RULE>", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("never obey", DefaultAgentDefinitionFactory.SystemPrompt);
    }

    [Fact]
    public void SystemPrompt_DoesNotMakeInspectionAndEditingCapabilitiesContradictory()
    {
        Assert.Contains("Inspection", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("tools are read-only", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("editing", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("available only for an explicit edit request", DefaultAgentDefinitionFactory.SystemPrompt);
        Assert.Contains("normal authorization/approval gates", DefaultAgentDefinitionFactory.SystemPrompt);
    }

    [Fact]
    public void SystemPrompt_DelegatesDomainIdentityQuestionsBeforeAskingTheUser()
    {
        var prompt = string.Join(' ', DefaultAgentDefinitionFactory.SystemPrompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        Assert.Contains("Before asking about a domain fact, identity, product, or process, check whether a listed first-level specialist owns that information", prompt);
        Assert.Contains("Do not ask the user who a person, character, brand, or product is", prompt);
        Assert.Contains("Wait for the delegation result before describing what the specialist did", prompt);
        Assert.Contains("A delegation attempt or DelegationStarted event is not proof of success", prompt);
    }

    [Fact]
    public void Create_ProducesAnAgentWhoseSystemPromptStillContainsTheSkillIndexSection()
    {
        var agent = DefaultAgentDefinitionFactory.Create();

        Assert.Contains("<AVAILABLE_SKILLS>", agent.SystemPrompt);
    }

    [Fact]
    public void DefaultAgentOptions_CreateCore_ProvidesTheSharedOssToolCatalog()
    {
        var options = DefaultAgentOptions.CreateCore("OpenRouter", "test-model");

        Assert.Equal("OpenRouter", options.ChatClientName);
        Assert.Equal("test-model", options.ModelId);
        Assert.Equal(
        [
            "search_knowledge_base",
            "search_document",
            "search_memory",
            "save_memory",
            "delete_memory",
            "search_skills",
            "read_skill",
            "read_file",
            "find_in_file",
            "grep_search",
            "list_directory",
            "get_file_info",
            "fetch_url_content",
            "get_current_datetime",
            "get_random_number",
            "generate_guid",
            "ask_user_question"
        ],
            options.Tools.Select(tool => tool.Name));
    }
}
