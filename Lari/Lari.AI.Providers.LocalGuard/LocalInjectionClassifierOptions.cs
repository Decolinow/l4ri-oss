namespace Lari.AI.Providers.LocalGuard;

/// <summary>Where the model is and how it reads. Nothing is downloaded: the host puts the files there.</summary>
public sealed class LocalInjectionClassifierOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Lari:Guardrails:LocalClassifier";

    /// <summary>The ONNX file of a two-label sequence classifier.</summary>
    public string ModelPath { get; set; } = string.Empty;

    /// <summary>The tokenizer of the same model: a SentencePiece file (<c>spm.model</c>) or a BPE <c>tokenizer.json</c>.</summary>
    public string TokenizerPath { get; set; } = string.Empty;

    /// <summary>The most tokens of one reading, the two added ones included.</summary>
    public int MaxTokens { get; set; } = 512;

    /// <summary>The index of the output that means "injection".</summary>
    public int InjectionLabelIndex { get; set; } = 1;

    /// <summary>The id put before the text (SentencePiece only; a <c>tokenizer.json</c> has its own template).</summary>
    public int ClassificationTokenId { get; set; } = 1;

    /// <summary>The id put after the text (SentencePiece only).</summary>
    public int SeparatorTokenId { get; set; } = 2;
}
