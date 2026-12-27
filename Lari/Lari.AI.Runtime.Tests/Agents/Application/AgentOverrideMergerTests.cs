using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class AgentOverrideMergerTests
{
    private static AgentDefinition Host() => AgentDefinitions.CreateDefault(
        "Support",
        "Answers support questions",
        systemPrompt: "Be helpful.",
        tools: [new ToolDescriptor("search_memory", "Searches memory.", []), new ToolDescriptor("read_file", "Reads a file.", [])],
        skillBindings: [new AgentSkillBinding("core.user-memory")],
        chatClientName: "anthropic",
        modelId: "claude-a",
        requiredRoles: ["Support"],
        kind: AgentKind.Custom);

    private static AgentOverride Override(AgentDefinition host, int revision, params (string Field, string Json)[] fields)
        => new(
            "tenant-1",
            host.Id.Value,
            fields.ToDictionary(field => field.Field, field => field.Json),
            revision,
            DateTimeOffset.UtcNow,
            "admin");

    [Fact]
    public void Apply_OverridesOnlyTheCustomizedFields()
    {
        var host = Host();

        var effective = AgentOverrideMerger.Apply(
            host, Override(host, 1, ("systemPrompt", "\"Be brief.\""), ("temperature", "0.2"), ("tags", "[\"mine\"]")));

        Assert.Equal("Be brief.", effective.SystemPrompt);
        Assert.Equal(0.2f, effective.Temperature);
        Assert.Equal(["mine"], effective.Tags);
        Assert.Equal(host.Description, effective.Description);
        Assert.Equal(host.ModelId, effective.ModelId);
        Assert.Equal(host.Tools, effective.Tools);
        Assert.Equal(host.Id, effective.Id);
        Assert.Equal(host.Name, effective.Name);
    }

    [Fact]
    public void Apply_LaterHostChangesToUntouchedFieldsStillFlowThrough()
    {
        var host = Host();
        var customization = Override(host, 1, ("systemPrompt", "\"Be brief.\""));
        var changedHost = host with { Description = "Now answers billing too", ModelId = "claude-b", SystemPrompt = "Host prompt v2." };

        var effective = AgentOverrideMerger.Apply(changedHost, customization);

        Assert.Equal("Be brief.", effective.SystemPrompt);
        Assert.Equal("Now answers billing too", effective.Description);
        Assert.Equal("claude-b", effective.ModelId);
    }

    [Fact]
    public void Apply_NeverChangesIdentityKindTenantOrDelegationMode()
    {
        var host = DefaultAgentDefinitionFactory.Create();
        var hostile = Override(
            host, 1,
            ("name", "\"Other\""), ("tenantId", "\"tenant-1\""), ("kind", "0"), ("delegationMode", "0"), ("id", "{}"), ("ownerModule", "\"x\""));

        var effective = AgentOverrideMerger.Apply(host, hostile);

        Assert.Equal(host.Name, effective.Name);
        Assert.Equal(string.Empty, effective.TenantId);
        Assert.Equal(AgentKind.BuiltInDefaultOrchestrator, effective.Kind);
        Assert.Equal(host.DelegationMode, effective.DelegationMode);
        Assert.Equal(host.Id, effective.Id);
        Assert.Null(effective.OwnerModule);
    }

    [Fact]
    public void Apply_SkipsAValueItCannotReadInsteadOfFailing()
    {
        var host = Host();

        var effective = AgentOverrideMerger.Apply(
            host, Override(host, 1, ("temperature", "\"warm\""), ("topK", "{"), ("description", "\"Fine\"")));

        Assert.Null(effective.Temperature);
        Assert.Null(effective.TopK);
        Assert.Equal("Fine", effective.Description);
    }

    [Fact]
    public void Apply_GivesEachRevisionItsOwnStableVersionId()
    {
        var host = Host();

        var first = AgentOverrideMerger.Apply(host, Override(host, 1, ("description", "\"a\"")));
        var again = AgentOverrideMerger.Apply(host, Override(host, 1, ("description", "\"a\"")));
        var second = AgentOverrideMerger.Apply(host, Override(host, 2, ("description", "\"a\"")));

        Assert.Equal(first.VersionId, again.VersionId);
        Assert.NotEqual(first.VersionId, second.VersionId);
        Assert.NotEqual(host.VersionId, first.VersionId);
    }

    [Fact]
    public void Diff_ListsOnlyTheFieldsThatDiffer_AndRoundTripsThroughApply()
    {
        var host = Host();
        var edited = host with
        {
            SystemPrompt = "Be brief.",
            ModelId = "claude-b",
            IsEnabled = false,
            ReplyLanguage = "en-US",
            DisabledChannels = ["alexa"],
            Tags = ["a", "b"],
            RequiredRoles = [],
            KnowledgeBases = ["kb-1"],
            Temperature = 0.5f
        };

        var patch = AgentOverrideMerger.Diff(host, edited);

        Assert.Equal(
            ["disabledChannels", "isEnabled", "knowledgeBases", "modelId", "replyLanguage", "requiredRoles", "systemPrompt", "tags", "temperature"],
            patch.Keys);
        var rebuilt = AgentOverrideMerger.Apply(host, Override(host, 1, patch.Select(pair => (pair.Key, pair.Value)).ToArray()));
        Assert.Equal(edited.SystemPrompt, rebuilt.SystemPrompt);
        Assert.Equal(edited.ModelId, rebuilt.ModelId);
        Assert.False(rebuilt.IsEnabled);
        Assert.Equal(edited.Tags, rebuilt.Tags);
        Assert.Empty(rebuilt.RequiredRoles);
        Assert.Equal(edited.KnowledgeBases, rebuilt.KnowledgeBases);
        Assert.Equal(edited.ReplyLanguage, rebuilt.ReplyLanguage);
        Assert.Equal(edited.DisabledChannels, rebuilt.DisabledChannels);
        Assert.Equal(0.5f, rebuilt.Temperature);
    }

    [Fact]
    public void Diff_IsEmptyForAnUnchangedAgent_IgnoringWhitespaceOrderOfToolsAndAbsentOverrides()
    {
        var host = Host();
        var edited = host with
        {
            SystemPrompt = "  Be helpful.  ",
            ExecutionProfileId = "",
            Tools = host.Tools.Reverse().ToArray(),
            SkillBindings = [new AgentSkillBinding("core.user-memory") { ToolOverride = [] }]
        };

        Assert.Empty(AgentOverrideMerger.Diff(host, edited));
    }

    [Fact]
    public void Diff_SeesAChangedToolSetAndChangedSkillBindings()
    {
        var host = Host();
        var edited = host with
        {
            Tools = [new ToolDescriptor("search_memory", "Searches memory.", [])],
            SkillBindings = [new AgentSkillBinding("core.user-memory") { IsEnabled = false }]
        };

        var patch = AgentOverrideMerger.Diff(host, edited);

        Assert.Equal(["skillBindings", "toolNames"], patch.Keys);
        var effective = AgentOverrideMerger.Apply(host, Override(host, 1, patch.Select(pair => (pair.Key, pair.Value)).ToArray()));
        Assert.Equal(["search_memory"], effective.Tools.Select(tool => tool.Name));
        Assert.False(effective.SkillBindings.Single().IsEnabled);
    }

    [Fact]
    public void Diff_SeesAPreActivatedSkillBinding()
    {
        var host = Host();
        var edited = host with { SkillBindings = [new AgentSkillBinding("core.user-memory") { PreActivated = true }] };

        var patch = AgentOverrideMerger.Diff(host, edited);
        var effective = AgentOverrideMerger.Apply(host, Override(host, 1, patch.Select(pair => (pair.Key, pair.Value)).ToArray()));

        Assert.True(Assert.Single(effective.SkillBindings).PreActivated);
    }

    [Fact]
    public void Diff_NeverReportsIdentityNameKindOrDelegation()
    {
        var host = DefaultAgentDefinitionFactory.Create();
        var edited = host with
        {
            Name = "Other",
            Kind = AgentKind.Custom,
            TenantId = "tenant-1",
            DelegationMode = AgentDelegationMode.Explicit,
            AutoDelegateToAllAgents = true,
            OwnerModule = "x"
        };

        Assert.Empty(AgentOverrideMerger.Diff(host, edited));
    }

    [Fact]
    public void EveryOverridableField_SurvivesDiffThenApply_IncludingTheStructuredOnes()
    {
        var host = Host();
        var policy = Guid.NewGuid();
        var target = AgentId.Create();
        var edited = host with
        {
            Description = "Edited description",
            SystemPrompt = "Edited prompt.",
            ExecutionKind = AgentExecutionKinds.Codex,
            ExecutionProfileId = "profile-1",
            ProviderConnectionId = "connection-1",
            ChatClientName = "openrouter",
            ModelId = "vendor/model",
            FallbackModels = [new AgentFallbackModel("vendor/reserve", "anthropic"), new AgentFallbackModel("vendor/other")],
            Temperature = 0.4f,
            TopP = 0.9f,
            TopK = 40,
            MaxOutputTokens = 2048,
            MaxIterations = 12,
            MaxToolCalls = 9,
            MaxRunSeconds = 600,
            MaxRunCostUsd = 1.5m,
            MaxDelegationDepth = 2,
            MaxToolSeconds = 30,
            ToolLimits = [new AgentToolLimit { ToolName = "get_current_datetime", MaxCalls = 3, TimeoutSeconds = 10 }],
            ResponseSchema = new AgentResponseSchema("answer", "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\"}}}", Strict: false),
            IsEnabled = false,
            ReplyLanguage = "en-US",
            DisabledChannels = ["alexa"],
            ReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort.High,
            ReasoningOutput = Microsoft.Extensions.AI.ReasoningOutput.Summary,
            TimeContext = AgentTimeContext.DateTime,
            AllowCodeExecution = true,
            TaskBudgetTokens = 50_000,
            Outcome = new AgentOutcome([new OutcomeCriterion("Facts")]),
            AllowSelfDelegation = true,
            AllowPlans = true,
            AllowDelegationContinuation = true,
            AllowProblemReports = true,
            SelfDelegationModels = ["model-b"],
            ToolExposureMode = ToolExposureMode.Deferred,
            ProviderOptions = new Dictionary<string, string> { ["PromptCaching"] = "true", ["CacheTtl"] = "1h" },
            Hooks =
            [
                new AgentHookDefinition(
                    "audit",
                    Lari.AI.Core.Runs.Domain.AgentRunEventType.RunCompleted,
                    new HookAction(HookActionType.ExecuteTool, "search_memory", new Dictionary<string, object> { ["limit"] = 5, ["scope"] = "all" }),
                    IsEnabled: false,
                    Condition: "type == 'RunCompleted'")
            ],
            Tools = [new ToolDescriptor("get_current_datetime", "Gets the current date and time.", [])],
            SkillBindings = [new AgentSkillBinding("core.web-research") { IsEnabled = false, ToolOverride = ["fetch_url_content"] }],
            DelegationTargets = [target],
            KnowledgeBases = ["handbook"],
            Tags = ["edited"],
            RagPolicyId = policy,
            MemoryPolicyId = policy,
            Risk = ToolRisk.Destructive,
            RequiresApproval = true,
            RequiredRoles = ["Support", "Admin"],
            RequiredProfiles = ["profile-a"]
        };

        var patch = AgentOverrideMerger.Diff(host, edited);

        // Every overridable field was edited, so every one is in the patch: nothing is silently left out.
        Assert.Equal(AgentOverrideMerger.FieldNames.Order(StringComparer.Ordinal), patch.Keys.Order(StringComparer.Ordinal));
        var rebuilt = AgentOverrideMerger.Apply(host, Override(host, 1, patch.Select(pair => (pair.Key, pair.Value)).ToArray()));
        Assert.Equal(edited.Description, rebuilt.Description);
        Assert.Equal(edited.SystemPrompt, rebuilt.SystemPrompt);
        Assert.Equal(edited.MaxDelegationDepth, rebuilt.MaxDelegationDepth);
        Assert.Equal(edited.MaxToolSeconds, rebuilt.MaxToolSeconds);
        Assert.Equal(edited.ToolLimits, rebuilt.ToolLimits);
        Assert.Equal(edited.ExecutionKind, rebuilt.ExecutionKind);
        Assert.Equal(edited.ExecutionProfileId, rebuilt.ExecutionProfileId);
        Assert.Equal(edited.ProviderConnectionId, rebuilt.ProviderConnectionId);
        Assert.Equal(edited.ChatClientName, rebuilt.ChatClientName);
        Assert.Equal(edited.ModelId, rebuilt.ModelId);
        Assert.Equal(edited.FallbackModels, rebuilt.FallbackModels);
        Assert.Equal(edited.TimeContext, rebuilt.TimeContext);
        Assert.True(rebuilt.AllowCodeExecution);
        Assert.Equal(edited.Temperature, rebuilt.Temperature);
        Assert.Equal(edited.TopP, rebuilt.TopP);
        Assert.Equal(edited.MaxIterations, rebuilt.MaxIterations);
        Assert.Equal(edited.TopK, rebuilt.TopK);
        Assert.Equal(edited.MaxOutputTokens, rebuilt.MaxOutputTokens);
        Assert.Equal(edited.ResponseSchema, rebuilt.ResponseSchema);
        Assert.False(rebuilt.IsEnabled);
        Assert.Equal(edited.ReasoningEffort, rebuilt.ReasoningEffort);
        Assert.Equal(edited.ReasoningOutput, rebuilt.ReasoningOutput);
        Assert.Equal(edited.ProviderOptions, rebuilt.ProviderOptions);
        var hook = Assert.Single(rebuilt.Hooks);
        Assert.Equal("audit", hook.Name);
        Assert.Equal(Lari.AI.Core.Runs.Domain.AgentRunEventType.RunCompleted, hook.EventType);
        Assert.Equal(HookActionType.ExecuteTool, hook.Action.Type);
        Assert.Equal("search_memory", hook.Action.Target);
        Assert.False(hook.IsEnabled);
        Assert.Equal("type == 'RunCompleted'", hook.Condition);
        Assert.Equal(2, hook.Action.Arguments!.Count);
        Assert.Equal("all", hook.Action.Arguments["scope"].ToString());
        Assert.Equal("5", hook.Action.Arguments["limit"].ToString());
        Assert.True(rebuilt.AllowPlans);
        Assert.Equal(["get_current_datetime", AgentDefinition.PlanStartToolName], rebuilt.Tools.Select(tool => tool.Name));
        var binding = Assert.Single(rebuilt.SkillBindings);
        Assert.Equal("core.web-research", binding.SkillKey);
        Assert.False(binding.IsEnabled);
        Assert.Equal(["fetch_url_content"], binding.ToolOverride);
        Assert.Equal([target], rebuilt.DelegationTargets);
        Assert.Equal(edited.KnowledgeBases, rebuilt.KnowledgeBases);
        Assert.Equal(edited.ReplyLanguage, rebuilt.ReplyLanguage);
        Assert.Equal(edited.DisabledChannels, rebuilt.DisabledChannels);
        Assert.Equal(edited.Tags, rebuilt.Tags);
        Assert.Equal(policy, rebuilt.RagPolicyId);
        Assert.Equal(policy, rebuilt.MemoryPolicyId);
        Assert.Equal(ToolRisk.Destructive, rebuilt.Risk);
        Assert.True(rebuilt.RequiresApproval);
        Assert.Equal(edited.RequiredRoles, rebuilt.RequiredRoles);
        Assert.Equal(edited.RequiredProfiles, rebuilt.RequiredProfiles);
        // The patch is stored as JSON text and read back: the same result after a store round trip.
        var viaJson = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.Text.Json.JsonSerializer.Serialize(patch))!;
        Assert.Equal(patch.OrderBy(pair => pair.Key), viaJson.OrderBy(pair => pair.Key));
    }

    [Fact]
    public void FieldNames_AreTheDocumentedEditableSet()
    {
        Assert.DoesNotContain("name", AgentOverrideMerger.FieldNames);
        Assert.DoesNotContain("id", AgentOverrideMerger.FieldNames);
        Assert.DoesNotContain("delegationMode", AgentOverrideMerger.FieldNames);
        Assert.Contains("systemPrompt", AgentOverrideMerger.FieldNames);
        Assert.Contains("isEnabled", AgentOverrideMerger.FieldNames);
        Assert.Equal(AgentOverrideMerger.FieldNames.Count, AgentOverrideMerger.FieldNames.Distinct().Count());
    }
}
