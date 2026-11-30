namespace Lari.AI.Core.Placeholders.Domain;

/// <summary>
/// Declares who authored the text passed to placeholder substitution.
/// </summary>
public enum PlaceholderTrust
{
    /// <summary>
    /// Text authored by an end user, a fetched page or a tool response. Only run-context values
    /// (identity, session, run and clock placeholders) are expanded. Secrets, module configuration,
    /// configured placeholders, prompt references and tool-backed placeholders stay literal.
    /// </summary>
    Untrusted = 0,

    /// <summary>
    /// Text authored by an operator: system prompts, agent-configured text and integration or API tool
    /// templates. Every placeholder source is expanded.
    /// </summary>
    OperatorTemplate = 1
}
