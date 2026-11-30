namespace Lari.AI.Core.Prompts.Domain;

/// <summary>Raised when nested prompt expansion would recurse or exceed its safety limit.</summary>
public sealed class PromptExpansionException : InvalidOperationException
{
    /// <summary>Creates the exception with a message that says why the prompt could not be expanded.</summary>
    public PromptExpansionException(string message)
        : base(message)
    {
    }
}
