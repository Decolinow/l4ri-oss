using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>Builds the fixed non-interactive arguments for a qualified CLI profile.</summary>
public static class CliArguments
{
    /// <summary>
    /// Returns the fixed arguments for the CLI <paramref name="kind"/> and <paramref name="model"/>, optionally with the paths of the MCP configuration and the system prompt. Throws <see cref="ArgumentException"/> when the model is blank or starts with <c>-</c>.
    /// </summary>
    public static IReadOnlyList<string> Create(string kind, string model, string? mcpConfigPath = null, string? systemPromptPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (model.StartsWith('-'))
            throw new ArgumentException("Model cannot start with an option prefix.", nameof(model));

        if (kind == AgentExecutionKinds.Codex)
            return ["exec", "--json", "--ephemeral", "--sandbox", "read-only", "--model", model, "-"];

        if (kind == AgentExecutionKinds.ClaudeCode)
        {
            if (mcpConfigPath is null || systemPromptPath is null
                || !Path.IsPathFullyQualified(mcpConfigPath) || !Path.IsPathFullyQualified(systemPromptPath))
                throw new ArgumentException("Claude Code requires absolute MCP and system prompt paths.");
            return ["-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
                "--no-session-persistence", "--strict-mcp-config", "--mcp-config", mcpConfigPath,
                "--append-system-prompt-file", systemPromptPath, "--model", model,
                "--tools", "", "--permission-prompts", "none"];
        }

        if (kind == AgentExecutionKinds.OpenCode)
            return ["run", "--standalone", "--format", "json", "--model", model];

        throw new ArgumentException("Unsupported CLI execution kind.", nameof(kind));
    }
}
