using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliStructuredOutputTests : IDisposable
{
    private const string Schema = """
        {"type":"object","properties":{"name":{"type":"string","minLength":1},"age":{"type":"integer","minimum":0},
        "tags":{"type":"array","items":{"type":"string"},"maxItems":2},"kind":{"enum":["a","b"]}},
        "required":["name","age"],"additionalProperties":false}
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-so-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { } }

    [Theory]
    [InlineData("""{"name":"x","age":3}""", null)]
    [InlineData("""{"name":"x","age":3,"tags":["a"],"kind":"b"}""", null)]
    [InlineData("""{"name":"x"}""", "missing required property 'age'")]
    [InlineData("""{"name":"","age":3}""", "too short")]
    [InlineData("""{"name":"x","age":1.5}""", "expected integer")]
    [InlineData("""{"name":"x","age":-1}""", "below the minimum")]
    [InlineData("""{"name":"x","age":3,"tags":["a","b","c"]}""", "too many items")]
    [InlineData("""{"name":"x","age":3,"kind":"z"}""", "allowed values")]
    [InlineData("""{"name":"x","age":3,"extra":1}""", "unexpected property 'extra'")]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "expected object")]
    public void ValidatorEnforcesTheSupportedKeywords(string text, string? expected)
    {
        var problem = JsonSchemaSubset.Validate(JsonSchemaSubset.ParseSchema(Schema), text);
        if (expected is null) Assert.Null(problem);
        else Assert.Contains(expected, problem);
    }

    [Fact]
    public void ViolationMessagesNeverEchoTheValue()
    {
        var problem = JsonSchemaSubset.Validate(JsonSchemaSubset.ParseSchema(Schema), """{"name":"SECRET-VALUE","age":"SECRET-AGE"}""");
        Assert.NotNull(problem);
        Assert.DoesNotContain("SECRET", problem);
    }

    [Theory]
    [InlineData("""{"$ref":"#/x"}""")]
    [InlineData("""{"oneOf":[]}""")]
    [InlineData("""{"type":"object","properties":{"a":{"pattern":"x"}}}""")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"string"}}""")]
    [InlineData("[]")]
    [InlineData("nope")]
    public void UnsupportedSchemasAreRejectedInsteadOfUnderEnforced(string schema) =>
        Assert.Throws<InvalidOperationException>(() => JsonSchemaSubset.ParseSchema(schema));

    private CliAgentOptions Options(string kind, string provider, string? schema) => new()
    {
        Enabled = true, WorkspaceRoot = _root,
        Profiles =
        [
            new CliProfileOptions
            {
                Id = "p", TenantId = "t", ExecutionKind = kind, Executable = OperatingSystem.IsWindows() ? @"C:\tools\cli.exe" : "/usr/bin/cli",
                OutputSchema = schema,
                Connections = [new CliConnectionOptions { Id = "c", Provider = provider, ApiKey = "k", Models = ["m1"] }]
            }
        ]
    };

    private static AgentExecutionContext Context(string kind) => new(
        AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = kind, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1" },
        new AgentRunRequest(AgentId.Create(), "hi") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default);

    [Fact]
    public async Task ClaudeCodeGetsTheSchemaAsAnArgument()
    {
        var options = Options(AgentExecutionKinds.ClaudeCode, "anthropic", Schema);
        options.Validate();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.ClaudeCode), TestContext.Current.CancellationToken);
        var arguments = plan.Arguments.ToList();
        Assert.Equal(Schema, arguments[arguments.IndexOf("--json-schema") + 1]);
        Assert.NotNull(plan.OutputSchema);
        await plan.Cleanup!();
    }

    [Fact]
    public async Task CodexGetsTheSchemaAsAFileBeforeTheStdinMarker()
    {
        var options = Options(AgentExecutionKinds.Codex, "openai", Schema);
        options.Validate();
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var plan = await resolver.ResolveAsync(Context(AgentExecutionKinds.Codex), TestContext.Current.CancellationToken);
        var arguments = plan.Arguments.ToList();
        var file = arguments[arguments.IndexOf("--output-schema") + 1];
        Assert.Equal(Schema, File.ReadAllText(file));
        Assert.Equal("-", arguments[^1]);
        await plan.Cleanup!();
    }

    [Fact]
    public void OpenCodeRefusesAnOutputSchema() =>
        Assert.Throws<InvalidOperationException>(Options(AgentExecutionKinds.OpenCode, "anthropic", Schema).Validate);

    [Fact]
    public void ClaudeStructuredOutputBecomesTheAnswerWhenResultIsEmpty()
    {
        var line = """{"type":"result","subtype":"success","is_error":false,"result":"","structured_output":{"name":"x","age":3},"usage":{"input_tokens":1,"output_tokens":1}}""";
        var observation = CliEventParser.Parse(AgentExecutionKinds.ClaudeCode, line)!;
        Assert.Equal("turn.completed", observation.Kind);
        Assert.Equal("""{"name":"x","age":3}""", observation.Text);
    }
}
