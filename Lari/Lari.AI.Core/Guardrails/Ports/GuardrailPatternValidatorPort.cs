namespace Lari.AI.Core.Guardrails.Ports;

/// <summary>Why an expression is refused.</summary>
/// <param name="Code">A stable code, such as <c>pattern.lookaround</c>.</param>
/// <param name="Message">The reason, in a sentence.</param>
public sealed record GuardrailPatternError(string Code, string Message);

/// <summary>What a validation concluded.</summary>
/// <param name="Errors">Empty when the expression may be saved.</param>
public sealed record GuardrailPatternValidation(IReadOnlyList<GuardrailPatternError> Errors)
{
    /// <summary>True when the expression may be saved.</summary>
    public bool IsValid => Errors.Count == 0;
}

/// <summary>Decides whether an expression written by a person is safe to run on every text.</summary>
public interface IGuardrailPatternValidator
{
    /// <summary>Validates one expression.</summary>
    GuardrailPatternValidation Validate(string pattern);
}
