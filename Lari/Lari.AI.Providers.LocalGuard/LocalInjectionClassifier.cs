using Lari.AI.Core.Guardrails.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace Lari.AI.Providers.LocalGuard;

/// <summary>Runs the classifier in the process. Without its two files it is not available and says so once.</summary>
public sealed class LocalInjectionClassifier : IInjectionClassifier, IDisposable
{
    private readonly LocalInjectionClassifierOptions _options;
    private readonly Lazy<Func<string, long[]>> _tokenizer;
    private readonly Lazy<InferenceSession> _session;

    /// <summary>Creates the classifier; the files are read on the first use.</summary>
    public LocalInjectionClassifier(LocalInjectionClassifierOptions options, ILogger<LocalInjectionClassifier>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        IsAvailable = File.Exists(options.ModelPath) && File.Exists(options.TokenizerPath);
        if (!IsAvailable)
        {
            logger?.LogWarning(
                "The local injection classifier is off: the model or the tokenizer file of {Section} does not exist.",
                LocalInjectionClassifierOptions.Section);
        }

        _tokenizer = new Lazy<Func<string, long[]>>(LoadTokenizer);
        _session = new Lazy<InferenceSession>(() => new InferenceSession(options.ModelPath));
    }

    /// <inheritdoc />
    public bool IsAvailable { get; }

    /// <summary>The ids the model reads for <paramref name="text"/>, cut to the token limit.</summary>
    internal long[] Encode(string text) => _tokenizer.Value(text);

    // A tokenizer.json starts with an object; anything else is read as a SentencePiece file.
    private Func<string, long[]> LoadTokenizer()
    {
        using var stream = File.OpenRead(_options.TokenizerPath);
        var first = stream.ReadByte();
        while (first is ' ' or '\t' or '\r' or '\n' or 0xEF or 0xBB or 0xBF)
        {
            first = stream.ReadByte();
        }

        stream.Position = 0;
        if (first == '{')
        {
            var bpe = HuggingFaceBpeTokenizer.Load(stream);
            return text => bpe.Encode(text, _options.MaxTokens);
        }

        var sentencePiece = SentencePieceTokenizer.Create(stream, false, false);
        return text =>
        {
            var ids = sentencePiece.EncodeToIds(text);
            var body = Math.Min(ids.Count, Math.Max(0, _options.MaxTokens - 2));
            var result = new long[body + 2];
            result[0] = _options.ClassificationTokenId;
            for (var index = 0; index < body; index++)
            {
                result[index + 1] = ids[index];
            }

            result[^1] = _options.SeparatorTokenId;
            return result;
        };
    }

    /// <inheritdoc />
    public async ValueTask<double> ScoreAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!IsAvailable)
        {
            throw new InvalidOperationException("The local injection classifier has no model file.");
        }

        return await Task.Run(() => Score(text), cancellationToken).ConfigureAwait(false);
    }

    private double Score(string text)
    {
        var ids = Encode(text);
        var mask = new long[ids.Length];
        Array.Fill(mask, 1L);
        int[] shape = [1, ids.Length];
        NamedOnnxValue[] inputs =
        [
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, shape)),
        ];
        using var results = _session.Value.Run(inputs);
        return Probability(results.First().AsEnumerable<float>().ToArray(), _options.InjectionLabelIndex);
    }

    /// <summary>Softmax of one row of logits, at <paramref name="index"/>.</summary>
    internal static double Probability(IReadOnlyList<float> logits, int index)
    {
        if (index < 0 || index >= logits.Count)
        {
            throw new InvalidOperationException("The model does not have the configured output label.");
        }

        var highest = logits.Max();
        return Math.Exp(logits[index] - highest) / logits.Sum(value => Math.Exp(value - highest));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_session.IsValueCreated)
        {
            _session.Value.Dispose();
        }
    }
}
