using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>The provider and settings of the Claude Code CLI: environment per provider, allowlists, secrets, validation, tenant layer.</summary>
public sealed class ClaudeCodeEnvironmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-cc-env-" + Guid.NewGuid().ToString("N"));
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";
    private static readonly string AbsoluteFile = OperatingSystem.IsWindows() ? @"C:\secrets\gcp.json" : "/etc/lari/gcp.json";
    private const string BedrockModel = "us.anthropic.claude-sonnet-4-6";

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static CliConnectionOptions Bedrock(Action<CliClaudeCodeSettings>? configure = null, string? apiKey = null)
    {
        var connection = new CliConnectionOptions
        {
            Id = "c", Provider = ClaudeCodeEnvironment.Bedrock, ApiKey = apiKey, Models = [BedrockModel],
            ClaudeCode = new CliClaudeCodeSettings { AwsRegion = "us-east-1", AccessKeyId = "AKIAEXAMPLEKEYID", SecretAccessKey = "aws-secret-access-key-value" }
        };
        configure?.Invoke(connection.ClaudeCode);
        return connection;
    }

    private static CliConnectionOptions Vertex(Action<CliClaudeCodeSettings>? configure = null)
    {
        var connection = new CliConnectionOptions
        {
            Id = "c", Provider = ClaudeCodeEnvironment.Vertex, Models = ["claude-sonnet-4-6"],
            ClaudeCode = new CliClaudeCodeSettings { VertexProjectId = "my-project-123", VertexRegion = "global", GoogleApplicationCredentials = AbsoluteFile }
        };
        configure?.Invoke(connection.ClaudeCode);
        return connection;
    }

    private CliAgentOptions Options(CliConnectionOptions connection, CliBudgetContainment containment = CliBudgetContainment.None) => new()
    {
        Enabled = true,
        WorkspaceRoot = _root,
        Profiles =
        [
            new CliProfileOptions
            {
                Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.ClaudeCode, Executable = Exe,
                BudgetContainment = containment, Connections = [connection]
            }
        ]
    };

    private static AgentExecutionContext Context(string model, Action<AgentDefinition>? _ = null, ReasoningEffort? effort = null, int? maxOutput = null) =>
        new(AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.ClaudeCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = model,
            ReasoningEffort = effort, MaxOutputTokens = maxOutput, SystemPrompt = "be brief"
        }, new AgentRunRequest(AgentId.Create(), "hello") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default);

    private async Task<CliExecutionPlan> PlanAsync(CliAgentOptions options, string model, IModuleConfigStore? store = null, ReasoningEffort? effort = null, int? maxOutput = null)
    {
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, tenantSettings: store));
        return await resolver.ResolveAsync(Context(model, null, effort, maxOutput), TestContext.Current.CancellationToken);
    }

    private static string[] Errors(CliConnectionOptions connection, CliBudgetContainment containment = CliBudgetContainment.None)
        => ClaudeCodeEnvironment.Validate(connection.Provider, connection, containment).Errors.ToArray();

    // ---- Environment per provider ----

    [Fact]
    public async Task Bedrock_PlanSetsTheDocumentedVariablesAndNoAnthropicKey()
    {
        var connection = Bedrock(s =>
        {
            s.SessionToken = "aws-session-token-value";
            s.BedrockServiceTier = "priority";
            s.BedrockRegionPrefix = "global";
            s.HaikuModel = "us.anthropic.claude-haiku-4-5-20251001-v1:0";
            s.SmallFastModelRegion = "us-west-2";
        });
        var plan = await PlanAsync(Options(connection), BedrockModel);
        var environment = plan.Environment;

        Assert.Equal("1", environment["CLAUDE_CODE_USE_BEDROCK"]);
        Assert.Equal("us-east-1", environment["AWS_REGION"]);
        Assert.Equal("AKIAEXAMPLEKEYID", environment["AWS_ACCESS_KEY_ID"]);
        Assert.Equal("aws-secret-access-key-value", environment["AWS_SECRET_ACCESS_KEY"]);
        Assert.Equal("aws-session-token-value", environment["AWS_SESSION_TOKEN"]);
        Assert.Equal("priority", environment["ANTHROPIC_BEDROCK_SERVICE_TIER"]);
        Assert.Equal("global", environment["ANTHROPIC_BEDROCK_REGION_PREFIX"]);
        Assert.Equal("us-west-2", environment["ANTHROPIC_SMALL_FAST_MODEL_AWS_REGION"]);
        Assert.Equal("us.anthropic.claude-haiku-4-5-20251001-v1:0", environment["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", environment.Keys);
        Assert.DoesNotContain("AWS_BEARER_TOKEN_BEDROCK", environment.Keys);
        Assert.Contains(BedrockModel, plan.Arguments);
        // Lari's own values are untouched.
        Assert.StartsWith(_root, environment["HOME"]);
        Assert.Equal("1", environment["DISABLE_TELEMETRY"]);
    }

    [Fact]
    public void Bedrock_ApiKeyBecomesTheBearerTokenAndAGatewayUrlTheBaseUrl()
    {
        var settings = new CliClaudeCodeSettings { AwsRegion = "eu-west-1", SkipCloudAuth = true };

        var result = ClaudeCodeEnvironment.Build(ClaudeCodeEnvironment.Bedrock, settings, "https://gw.example.com", "bedrock-api-key-value");

        Assert.Equal("bedrock-api-key-value", result.Variables["AWS_BEARER_TOKEN_BEDROCK"]);
        Assert.Equal("https://gw.example.com", result.Variables["ANTHROPIC_BEDROCK_BASE_URL"]);
        Assert.Equal("1", result.Variables["CLAUDE_CODE_SKIP_BEDROCK_AUTH"]);
        Assert.Contains("AWS_BEARER_TOKEN_BEDROCK", result.SecretNames);
    }

    [Fact]
    public async Task Vertex_PlanSetsProjectRegionOverridesAndTheCredentialFile_WithoutAnApiKey()
    {
        var connection = Vertex(s => s.VertexRegionOverrides["HAIKU_4_5"] = "us-east5");
        var plan = await PlanAsync(Options(connection), "claude-sonnet-4-6");

        Assert.Equal("1", plan.Environment["CLAUDE_CODE_USE_VERTEX"]);
        Assert.Equal("my-project-123", plan.Environment["ANTHROPIC_VERTEX_PROJECT_ID"]);
        Assert.Equal("global", plan.Environment["CLOUD_ML_REGION"]);
        Assert.Equal("us-east5", plan.Environment["VERTEX_REGION_CLAUDE_HAIKU_4_5"]);
        Assert.Equal(AbsoluteFile, plan.Environment["GOOGLE_APPLICATION_CREDENTIALS"]);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", plan.Environment.Keys);
        Assert.DoesNotContain("CLAUDE_CODE_USE_BEDROCK", plan.Environment.Keys);
    }

    [Fact]
    public async Task Anthropic_StaysAsItWas_AndABearerSchemeUsesTheAuthToken()
    {
        var api = new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "sk-ant-secret-key-1", Models = ["claude-sonnet-5-5"] };
        var plan = await PlanAsync(Options(api), "claude-sonnet-5-5");
        Assert.Equal("sk-ant-secret-key-1", plan.Environment["ANTHROPIC_API_KEY"]);
        Assert.DoesNotContain("ANTHROPIC_AUTH_TOKEN", plan.Environment.Keys);

        var gateway = new CliConnectionOptions
        {
            Id = "c", Provider = "anthropic", ApiKey = "gateway-token-value", BaseUrl = "https://llm.example.com", Models = ["claude-sonnet-5-5"],
            ClaudeCode = new CliClaudeCodeSettings { CredentialScheme = CliCredentialScheme.BearerToken }
        };
        var gatewayPlan = await PlanAsync(Options(gateway), "claude-sonnet-5-5");
        Assert.Equal("gateway-token-value", gatewayPlan.Environment["ANTHROPIC_AUTH_TOKEN"]);
        Assert.Equal("https://llm.example.com", gatewayPlan.Environment["ANTHROPIC_BASE_URL"]);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", gatewayPlan.Environment.Keys);
    }

    [Fact]
    public void CommonSettings_MapToTheirVariables_AndAFalseSwitchIsNeverEmitted()
    {
        var settings = new CliClaudeCodeSettings
        {
            OpusModel = "claude-opus-5-5", SonnetModel = "claude-sonnet-5-5", HaikuModel = "claude-haiku-5-5", SubagentModel = "claude-haiku-5-5",
            DisablePromptCaching = false, DisablePromptCachingHaiku = true, PromptCacheTtl = "1h", MaxThinkingTokens = 8000,
            EffortLevel = "xhigh", DisableAdaptiveThinking = false, MaxOutputTokens = 32000, SecretCustomHeaders = "X-Amzn-Bedrock-GuardrailIdentifier: gr-1234"
        };

        var variables = ClaudeCodeEnvironment.Build(ClaudeCodeEnvironment.Anthropic, settings, null, "key-key-key-key").Variables;

        Assert.Equal("claude-opus-5-5", variables["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("claude-sonnet-5-5", variables["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.Equal("claude-haiku-5-5", variables["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
        Assert.Equal("claude-haiku-5-5", variables["CLAUDE_CODE_SUBAGENT_MODEL"]);
        Assert.Equal("1", variables["DISABLE_PROMPT_CACHING_HAIKU"]);
        Assert.Equal("1h", variables["CLAUDE_CODE_PROMPT_CACHE_TTL"]);
        Assert.Equal("1h", variables["CLAUDE_CODE_SUBAGENT_PROMPT_CACHE_TTL"]);
        Assert.Equal("8000", variables["MAX_THINKING_TOKENS"]);
        Assert.Equal("xhigh", variables["CLAUDE_CODE_EFFORT_LEVEL"]);
        Assert.Equal("32000", variables["CLAUDE_CODE_MAX_OUTPUT_TOKENS"]);
        Assert.Equal("X-Amzn-Bedrock-GuardrailIdentifier: gr-1234", variables["ANTHROPIC_CUSTOM_HEADERS"]);
        // The CLI reads these as "any value turns it on": a false setting must leave the variable out, not set it to 0.
        Assert.DoesNotContain("DISABLE_PROMPT_CACHING", variables.Keys);
        Assert.DoesNotContain("DISABLE_PROMPT_CACHING_OPUS", variables.Keys);
        Assert.DoesNotContain("CLAUDE_CODE_DISABLE_ADAPTIVE_THINKING", variables.Keys);
        Assert.DoesNotContain("ANTHROPIC_MODEL", variables.Keys);
    }

    [Fact]
    public void NoSettingCombination_EverProducesAVariableLariSetsItself()
    {
        var everything = new CliClaudeCodeSettings
        {
            AwsRegion = "us-east-1", AwsProfile = "p", AwsConfigFile = AbsoluteFile, AccessKeyId = "AKIAEXAMPLEKEYID", SecretAccessKey = "aws-secret-access-key-value",
            VertexProjectId = "my-project-123", VertexRegion = "global", OpusModel = "m", SecretCustomHeaders = "X-A: b",
            InheritEnvironment = ["PATH", "HOME", "CLAUDE_CONFIG_DIR", "LARI_BRIDGE_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_API_KEY", "AWS_ROLE_ARN"]
        };

        foreach (var provider in ClaudeCodeEnvironment.Providers)
        {
            var variables = ClaudeCodeEnvironment.Build(provider, everything, null, null, name => "from-host-" + name).Variables;
            foreach (var reserved in ClaudeCodeEnvironment.Reserved.Where(name => provider != ClaudeCodeEnvironment.Anthropic || !name.StartsWith("ANTHROPIC_")))
                Assert.DoesNotContain(reserved, variables.Keys);
        }
    }

    // ---- Inherited ambient credentials ----

    [Fact]
    public void Inherit_PassesOnlyTheNamesTheProviderAllowsAndTheHostHas()
    {
        var settings = new CliClaudeCodeSettings { AwsRegion = "us-east-1", InheritEnvironment = ["AWS_ROLE_ARN", "AWS_WEB_IDENTITY_TOKEN_FILE", "GOOGLE_APPLICATION_CREDENTIALS", "HTTPS_PROXY"] };
        var host = new Dictionary<string, string> { ["AWS_ROLE_ARN"] = "arn:aws:iam::123456789012:role/lari", ["AWS_WEB_IDENTITY_TOKEN_FILE"] = "/var/run/token", ["GOOGLE_APPLICATION_CREDENTIALS"] = "/x", ["AWS_SECRET_ACCESS_KEY"] = "must-not-leak" };

        var variables = ClaudeCodeEnvironment.Build(ClaudeCodeEnvironment.Bedrock, settings, null, null, name => host.GetValueOrDefault(name)).Variables;

        Assert.Equal("arn:aws:iam::123456789012:role/lari", variables["AWS_ROLE_ARN"]);
        Assert.Equal("/var/run/token", variables["AWS_WEB_IDENTITY_TOKEN_FILE"]);
        Assert.DoesNotContain("GOOGLE_APPLICATION_CREDENTIALS", variables.Keys);
        Assert.DoesNotContain("HTTPS_PROXY", variables.Keys);
        Assert.DoesNotContain("AWS_SECRET_ACCESS_KEY", variables.Keys);
    }

    [Fact]
    public void Inherit_ANameOutsideTheAllowlistIsRefusedAtStartup()
    {
        var connection = Bedrock(s => s.InheritEnvironment = ["AWS_SECRET_ACCESS_KEY", "PATH"]);

        var errors = string.Join(" ", Errors(connection));

        Assert.Contains("AWS_SECRET_ACCESS_KEY", errors);
        Assert.Contains("PATH", errors);
    }

    [Fact]
    public void Inherit_AProxyAlwaysExcludesLoopbackSoTheBridgeTokenNeverReachesIt()
    {
        var settings = new CliClaudeCodeSettings { InheritEnvironment = ["HTTPS_PROXY", "NO_PROXY"] };
        var host = new Dictionary<string, string> { ["HTTPS_PROXY"] = "http://user:pw@proxy.example.com:3128", ["NO_PROXY"] = ".corp.example.com,LOCALHOST" };

        var variables = ClaudeCodeEnvironment.Build(ClaudeCodeEnvironment.Anthropic, settings, null, "k-k-k-k-k", name => host.GetValueOrDefault(name)).Variables;

        Assert.Equal(".corp.example.com,LOCALHOST,127.0.0.1,::1", variables["NO_PROXY"]);
        // Without a proxy nothing is added.
        var plain = ClaudeCodeEnvironment.Build(ClaudeCodeEnvironment.Anthropic, new CliClaudeCodeSettings(), null, "k-k-k-k-k").Variables;
        Assert.DoesNotContain("NO_PROXY", plain.Keys);
    }

    // ---- Secret references ----

    private sealed class ReversingEncryption : Lari.AI.Core.Secrets.Ports.ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (new string(plainText.Reverse().ToArray()), "iv");
        public string Decrypt(string encryptedValue, string iv) => new string(encryptedValue.Reverse().ToArray());
    }

    private static async Task<Lari.AI.Runtime.Integrations.IntegrationSecrets> SecretsAsync(string tenant, string key, string value)
    {
        var secrets = new Lari.AI.Runtime.Integrations.IntegrationSecrets(new Lari.AI.Runtime.Secrets.Infrastructure.InMemorySecretStore(), new ReversingEncryption());
        await secrets.StoreWithoutOverwriteAsync(tenant, key, value, TestContext.Current.CancellationToken);
        return secrets;
    }

    [Fact]
    public async Task SecretReferences_AreReadFromTheTenantSecretsWhenTheAttemptStarts()
    {
        var connection = Bedrock(s =>
        {
            s.SecretAccessKey = "secret:aws-secret";
            s.SessionToken = "secret:aws-session";
            s.SecretCustomHeaders = "secret:headers";
        });
        var secrets = await SecretsAsync("t", "aws-secret", "resolved-aws-secret-value");
        await secrets.StoreWithoutOverwriteAsync("t", "aws-session", "resolved-session-token", TestContext.Current.CancellationToken);
        await secrets.StoreWithoutOverwriteAsync("t", "headers", "X-Team: resolved-header-value", TestContext.Current.CancellationToken);
        var options = Options(connection);
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, secrets: secrets));

        var plan = await resolver.ResolveAsync(Context(BedrockModel), TestContext.Current.CancellationToken);

        Assert.Equal("resolved-aws-secret-value", plan.Environment["AWS_SECRET_ACCESS_KEY"]);
        Assert.Equal("resolved-session-token", plan.Environment["AWS_SESSION_TOKEN"]);
        Assert.Equal("X-Team: resolved-header-value", plan.Environment["ANTHROPIC_CUSTOM_HEADERS"]);
        Assert.DoesNotContain(plan.Environment.Values, value => value.StartsWith("secret:"));
        // A failing attempt that echoes only the header value still has it removed from the log.
        Assert.DoesNotContain("resolved-header-value", CliDiagnosticScrubber.Scrub("failed: resolved-header-value", plan.Environment));
    }

    [Fact]
    public async Task SecretReferences_TheConnectionApiKeyWorksForAnyCliAndAMissingSecretFailsWithoutNamingAValue()
    {
        var connection = new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "secret:anthropic-key", Models = ["m1"] };
        var options = Options(connection);
        var present = await SecretsAsync("t", "anthropic-key", "sk-ant-from-the-store");
        var plan = await new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, secrets: present))
            .ResolveAsync(Context("m1"), TestContext.Current.CancellationToken);
        Assert.Equal("sk-ant-from-the-store", plan.Environment["ANTHROPIC_API_KEY"]);

        foreach (var store in new Lari.AI.Runtime.Integrations.IntegrationSecrets?[] { null, new Lari.AI.Runtime.Integrations.IntegrationSecrets(new Lari.AI.Runtime.Secrets.Infrastructure.InMemorySecretStore(), new ReversingEncryption()) })
        {
            var error = await Assert.ThrowsAsync<LariException>(async () => await new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options, secrets: store))
                .ResolveAsync(Context("m1"), TestContext.Current.CancellationToken));
            Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
            Assert.DoesNotContain("anthropic-key", error.Message);
        }
    }

    [Fact]
    public void SecretReferences_AMalformedKeyIsRefusedAtStartup()
    {
        var connection = Bedrock(s => s.SecretAccessKey = "secret:bad key!");
        Assert.Contains(Errors(connection), error => error.Contains("invalid key"));
        var apiKey = new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "secret:no good", Models = ["m"] };
        Assert.Throws<InvalidOperationException>(Options(apiKey).Validate);
    }

    // ---- Validation ----

    [Fact]
    public void Validation_RejectsBedrockWithoutARegionOrWithAMalformedOne()
    {
        Assert.Contains(Errors(Bedrock(s => s.AwsRegion = null)), error => error.Contains("AwsRegion is required"));
        Assert.Contains(Errors(Bedrock(s => s.AwsRegion = "us_east_1")), error => error.Contains("not a region name"));
        Assert.Empty(Errors(Bedrock(s => s.AwsRegion = "us-gov-west-1")));
    }

    [Fact]
    public void Validation_RejectsIncompatibleCombinations()
    {
        Assert.Contains(Errors(Bedrock(s => s.VertexProjectId = "my-project-123")), error => error.Contains("Bedrock and Vertex cannot be combined"));
        Assert.Contains(Errors(Vertex(s => s.AwsRegion = "us-east-1")), error => error.Contains("Bedrock and Vertex cannot be combined"));
        Assert.Contains(Errors(Bedrock(apiKey: "bedrock-api-key-value")), error => error.Contains("cannot be combined with AWS access keys"));
        Assert.Contains(Errors(Bedrock(s => { s.AccessKeyId = null; s.SecretAccessKey = null; s.AwsProfile = "dev"; })), error => error.Contains("AwsProfile needs"));
        Assert.Contains(Errors(Bedrock(s => s.SecretAccessKey = null)), error => error.Contains("must be set together"));
        Assert.Contains(Errors(Bedrock(s => s.SkipCloudAuth = true)), error => error.Contains("needs the connection's BaseUrl"));
    }

    [Fact]
    public void Validation_Vertex_NeedsProjectAndRegionAndKnownOverrideKeys()
    {
        Assert.Contains(Errors(Vertex(s => s.VertexProjectId = null)), error => error.Contains("VertexProjectId is required"));
        Assert.Contains(Errors(Vertex(s => s.VertexRegion = "us east")), error => error.Contains("not global, us, eu or a region"));
        Assert.Contains(Errors(Vertex(s => s.VertexRegionOverrides["NOT_A_MODEL"] = "us-east5")), error => error.Contains("NOT_A_MODEL"));
        var withKey = Vertex();
        withKey.ApiKey = "an-api-key-value";
        Assert.Contains(Errors(withKey), error => error.Contains("not used by vertex-ai"));
    }

    [Fact]
    public void Validation_TheMeteringGatewayCannotFrontBedrockOrVertex_AndABearerSchemeNeedsNoMeter()
    {
        Assert.Contains(Errors(Bedrock(), CliBudgetContainment.Gateway), error => error.Contains("cannot meter"));
        Assert.Contains(Errors(Vertex(), CliBudgetContainment.Gateway), error => error.Contains("cannot meter"));
        var bearer = new CliConnectionOptions { Id = "c", Provider = "anthropic", ApiKey = "k-k-k-k-k-k", Models = ["m"], ClaudeCode = new CliClaudeCodeSettings { CredentialScheme = CliCredentialScheme.BearerToken } };
        Assert.Contains(Errors(bearer, CliBudgetContainment.Gateway), error => error.Contains("API key"));
    }

    [Fact]
    public void Validation_NumbersEffortTtlAndShortSecretsAreChecked()
    {
        var errors = string.Join(" ", Errors(Bedrock(s =>
        {
            s.MaxThinkingTokens = 500; s.EffortLevel = "extreme"; s.PromptCacheTtl = "2h"; s.MaxOutputTokens = 0; s.SessionToken = "short";
            s.TenantOverridable = ["VertexProjectId"];
        })));

        Assert.Contains("MaxThinkingTokens", errors);
        Assert.Contains("EffortLevel", errors);
        Assert.Contains("PromptCacheTtl", errors);
        Assert.Contains("MaxOutputTokens", errors);
        Assert.Contains("SessionToken is shorter than 8", errors);
        Assert.Contains("TenantOverridable 'VertexProjectId'", errors);
    }

    [Fact]
    public void Validation_AModelThatDoesNotLookLikeTheProvidersFormatIsOnlyAWarning()
    {
        var connection = Bedrock();
        connection.Models = ["claude-sonnet-5-5"];

        var report = ClaudeCodeEnvironment.Validate(connection.Provider, connection, CliBudgetContainment.None);

        Assert.Empty(report.Errors);
        Assert.Contains(report.Warnings, warning => warning.Contains("does not look like an Amazon Bedrock id"));
        Assert.Null(ClaudeCodeEnvironment.ModelWarning(ClaudeCodeEnvironment.Bedrock, "arn:aws:bedrock:us-east-1:123456789012:application-inference-profile/abc"));
        Assert.Null(ClaudeCodeEnvironment.ModelWarning(ClaudeCodeEnvironment.Vertex, "claude-haiku-4-5@20251001"));
        Assert.NotNull(ClaudeCodeEnvironment.ModelWarning(ClaudeCodeEnvironment.Vertex, BedrockModel));
        Assert.NotNull(ClaudeCodeEnvironment.ModelWarning(ClaudeCodeEnvironment.Anthropic, BedrockModel));
    }

    [Fact]
    public void Validation_RunsAtStartupThroughTheOptionsAndReportsWarningsSeparately()
    {
        var options = Options(Bedrock(s => s.AwsRegion = null));
        Assert.Throws<InvalidOperationException>(options.Validate);

        var warn = Options(Bedrock(s => { s.AccessKeyId = null; s.SecretAccessKey = null; }));
        warn.Validate();
        Assert.Contains(warn.Warnings(), warning => warning.Contains("no AWS credential source"));
    }

    [Fact]
    public void Configuration_BindsTheTypedSettingsAndTheVertexDictionary()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:0:TenantId"] = "t",
            ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "claude-code",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "c",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "vertex-ai",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "claude-opus-4-8",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:VertexProjectId"] = "my-project-123",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:VertexRegion"] = "global",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:VertexRegionOverrides:HAIKU_4_5"] = "us-east5",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:InheritEnvironment:0"] = "GOOGLE_APPLICATION_CREDENTIALS",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:TenantOverridable:0"] = "EffortLevel",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:DisablePromptCaching"] = "true"
        }).Build();

        var connection = CliAgentOptions.Load(configuration).Profiles[0].Connections[0];

        Assert.Equal("my-project-123", connection.ClaudeCode.VertexProjectId);
        Assert.Equal("us-east5", connection.ClaudeCode.VertexRegionOverrides["HAIKU_4_5"]);
        Assert.Equal(["GOOGLE_APPLICATION_CREDENTIALS"], connection.ClaudeCode.InheritEnvironment);
        Assert.Equal(["EffortLevel"], connection.ClaudeCode.TenantOverridable);
        Assert.True(connection.ClaudeCode.DisablePromptCaching);
    }

    [Fact]
    public void Configuration_BlankValuesFromAnOverlayAreTreatedAsUnset()
    {
        // compose.cli-agents.yaml passes every optional setting as an empty string when its variable is not set.
        var settings = new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:0:TenantId"] = "t",
            ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "claude-code",
            ["Runtime:CliAgents:Profiles:0:Executable"] = Exe,
            ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "anthropic",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "anthropic",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ApiKey"] = "sk-ant-secret-key-1",
            ["Runtime:CliAgents:Profiles:0:Connections:0:BaseUrl"] = "",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "claude-sonnet-5-5",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:AwsRegion"] = "",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:VertexProjectId"] = "",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:EffortLevel"] = "",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:HaikuModel"] = "",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ClaudeCode:DisablePromptCaching"] = "false"
        };
        var options = CliAgentOptions.Load(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        options.Validate();
        var connection = options.Profiles[0].Connections[0];
        var variables = ClaudeCodeEnvironment.Build(connection.Provider, connection.ClaudeCode, connection.BaseUrl, connection.ApiKey).Variables;

        Assert.Equal(["ANTHROPIC_API_KEY"], variables.Keys.ToArray());
    }

    // ---- Tenant and agent layer ----

    private sealed class FakeStore(params (string Name, string Value, bool Secret)[] values) : IModuleConfigStore
    {
        public ValueTask<ModuleConfigValue?> GetAsync(string tenantId, string moduleName, string parameterName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(List(tenantId, moduleName).FirstOrDefault(v => v.ParameterName == parameterName));

        public ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ModuleConfigValue>>(List(tenantId, moduleName).ToArray());

        public ValueTask UpsertAsync(ModuleConfigValue value, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        private IEnumerable<ModuleConfigValue> List(string tenantId, string moduleName)
            => moduleName == "claude-code" && tenantId == "t"
                ? values.Select(v => new ModuleConfigValue(tenantId, moduleName, v.Name, v.Value, v.Secret, DateTimeOffset.UtcNow, "test"))
                : [];
    }

    [Fact]
    public async Task Tenant_OnlyChangesTheSettingsTheHostOpened()
    {
        var connection = Bedrock(s => { s.TenantOverridable = ["MaxThinkingTokens", "DisablePromptCaching"]; s.MaxThinkingTokens = 16000; });
        var store = new FakeStore(("MaxThinkingTokens", "4000", false), ("DisablePromptCaching", "true", false), ("EffortLevel", "max", false), ("AwsRegion", "eu-west-1", false), ("AwsSecretAccessKey", "x", true));

        var environment = (await PlanAsync(Options(connection), BedrockModel, store)).Environment;

        Assert.Equal("4000", environment["MAX_THINKING_TOKENS"]);
        Assert.Equal("1", environment["DISABLE_PROMPT_CACHING"]);
        Assert.DoesNotContain("CLAUDE_CODE_EFFORT_LEVEL", environment.Keys);
        Assert.Equal("us-east-1", environment["AWS_REGION"]);
    }

    [Fact]
    public async Task Tenant_WithNothingOpened_ChangesNothing()
    {
        var environment = (await PlanAsync(Options(Bedrock()), BedrockModel, new FakeStore(("MaxThinkingTokens", "4000", false)))).Environment;

        Assert.DoesNotContain("MAX_THINKING_TOKENS", environment.Keys);
    }

    [Theory]
    [InlineData("MaxThinkingTokens", "20000", "host limit")]
    [InlineData("MaxThinkingTokens", "500", "0 (off) or at least 1024")]
    [InlineData("EffortLevel", "ludicrous", "expected one of")]
    [InlineData("HaikuModel", "claude-opus-5-5", "one of the models of the connection")]
    [InlineData("PromptCacheTtl", "1d", "5m or 1h")]
    public async Task Tenant_AnInvalidValueFailsTheAttemptNamingTheSetting(string name, string value, string reason)
    {
        var connection = Bedrock(s => { s.TenantOverridable = [name]; s.MaxThinkingTokens = 16000; });

        var error = await Assert.ThrowsAsync<LariException>(() => PlanAsync(Options(connection), BedrockModel, new FakeStore((name, value, false))));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.Contains(name, error.Message);
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public async Task Tenant_ModelPinsMustBeModelsOfTheConnection()
    {
        var connection = Bedrock(s => s.TenantOverridable = ["HaikuModel"]);
        connection.Models = [BedrockModel, "us.anthropic.claude-haiku-4-5-20251001-v1:0"];

        var environment = (await PlanAsync(Options(connection), BedrockModel, new FakeStore(("HaikuModel", "us.anthropic.claude-haiku-4-5-20251001-v1:0", false)))).Environment;

        Assert.Equal("us.anthropic.claude-haiku-4-5-20251001-v1:0", environment["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
    }

    [Fact]
    public async Task Agent_ReasoningEffortAndOutputLimitReachTheCliOnlyWhenTheHostOpenedThem_AndTheHostLimitCaps()
    {
        var closed = (await PlanAsync(Options(Bedrock()), BedrockModel, effort: ReasoningEffort.ExtraHigh, maxOutput: 9000)).Environment;
        Assert.DoesNotContain("CLAUDE_CODE_EFFORT_LEVEL", closed.Keys);
        Assert.DoesNotContain("CLAUDE_CODE_MAX_OUTPUT_TOKENS", closed.Keys);

        var open = Bedrock(s => { s.TenantOverridable = ["EffortLevel", "MaxOutputTokens"]; s.MaxOutputTokens = 8000; });
        var environment = (await PlanAsync(Options(open), BedrockModel, effort: ReasoningEffort.ExtraHigh, maxOutput: 9000)).Environment;
        Assert.Equal("xhigh", environment["CLAUDE_CODE_EFFORT_LEVEL"]);
        Assert.Equal("8000", environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"]);
    }

    // ---- Secrets ----

    [Fact]
    public async Task Secrets_AreMarked_ScrubbedFromDiagnostics_AndNeverInTheCatalogOrArguments()
    {
        var connection = Bedrock(s => { s.SessionToken = "aws-session-token-value"; s.SecretCustomHeaders = "X-Header: custom-header-secret"; });
        connection.ApiKey = null;
        var options = Options(connection);
        var plan = await PlanAsync(options, BedrockModel);

        var result = ClaudeCodeEnvironment.Build(connection.Provider, connection.ClaudeCode, null, "bedrock-bearer-token-value");
        Assert.Contains("AWS_SECRET_ACCESS_KEY", result.SecretNames);
        Assert.Contains("AWS_SESSION_TOKEN", result.SecretNames);
        Assert.Contains("ANTHROPIC_CUSTOM_HEADERS", result.SecretNames);

        // A failing attempt whose stderr echoes every secret value: the host log line holds none of them.
        var stderr = "request failed: aws-secret-access-key-value / aws-session-token-value / custom-header-secret";
        var scrubbed = CliDiagnosticScrubber.Scrub(stderr, plan.Environment);
        Assert.DoesNotContain("aws-secret-access-key-value", scrubbed);
        Assert.DoesNotContain("aws-session-token-value", scrubbed);
        Assert.DoesNotContain("custom-header-secret", scrubbed);

        Assert.DoesNotContain(plan.Arguments, argument => argument.Contains("aws-secret-access-key-value") || argument.Contains("custom-header-secret"));
        var catalog = JsonSerializer.Serialize(options.BuildCatalog().ListForTenant("t"));
        Assert.DoesNotContain("aws-secret-access-key-value", catalog);
        Assert.DoesNotContain("AKIAEXAMPLEKEYID", catalog);
        Assert.DoesNotContain("custom-header-secret", catalog);
    }

    // ---- Route and cost ----

    [Theory]
    [InlineData(ClaudeCodeEnvironment.Bedrock, "amazon-bedrock")]
    [InlineData(ClaudeCodeEnvironment.Vertex, "vertex-ai")]
    public async Task Route_UsesTheProviderNameOfThePricingCatalogSoCostIsComputedFromTheRealPrice(string provider, string pricingName)
    {
        var connection = provider == ClaudeCodeEnvironment.Bedrock ? Bedrock() : Vertex();
        var model = provider == ClaudeCodeEnvironment.Bedrock ? BedrockModel : "claude-sonnet-4-6";
        var context = Context(model) with { Usage = new AgentExecutionUsage() };
        var resolver = new CatalogCliExecutionPlanResolver(Options(connection).BuildCatalog(), new DefaultCliExecutionPlanFactory(Options(connection)));

        await resolver.ResolveAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal((pricingName, model), context.Usage!.Route);
    }

    // ---- Descriptor ----

    [Fact]
    public void Descriptor_IsTypedHelpfulAndOffersTenantsOnlySafeSettings()
    {
        var descriptor = ClaudeCodeEnvironment.Descriptor();

        Assert.Equal("claude-code", descriptor.Name);
        var provider = descriptor.Parameters.Single(parameter => parameter.Name == "Provider");
        Assert.True(provider.IsReadOnly);
        Assert.Equal(ModuleParameterType.Enum, provider.Type);
        Assert.Equal(["anthropic", "amazon-bedrock", "vertex-ai"], provider.AllowedValues!.Select(option => option.Value));
        Assert.Null(provider.DefaultValue);
        // The host's provider is shown when all its Claude Code connections use the same one.
        Assert.Equal("vertex-ai", ClaudeCodeEnvironment.Descriptor(["vertex-ai", "vertex-ai"]).Parameters.Single(parameter => parameter.Name == "Provider").DefaultValue);
        Assert.Null(ClaudeCodeEnvironment.Descriptor(["vertex-ai", "anthropic"]).Parameters.Single(parameter => parameter.Name == "Provider").DefaultValue);

        var editable = descriptor.Parameters.Where(parameter => !parameter.IsReadOnly).Select(parameter => parameter.Name).ToArray();
        Assert.Equal(ClaudeCodeEnvironment.TenantSafeSettings.OrderBy(name => name), editable.OrderBy(name => name));
        Assert.All(descriptor.Parameters, parameter =>
        {
            Assert.False(parameter.IsSecret);
            Assert.False(string.IsNullOrWhiteSpace(parameter.Description));
            Assert.NotNull(parameter.Type);
            if (!string.IsNullOrEmpty(parameter.DefaultValue)) Assert.Null(ModuleParameterTypes.Validate(parameter, parameter.DefaultValue));
        });
        Assert.Equal(ModuleParameterType.Bool, descriptor.Parameters.Single(parameter => parameter.Name == "DisablePromptCaching").Type);
        Assert.Equal(ModuleParameterType.Int, descriptor.Parameters.Single(parameter => parameter.Name == "MaxThinkingTokens").Type);
        Assert.NotNull(ModuleParameterTypes.Validate(descriptor.Parameters.Single(parameter => parameter.Name == "EffortLevel"), "extreme"));
    }
}
