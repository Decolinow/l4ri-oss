using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Conversations.LargeInput;

/// <summary>Where the counters of the saved-message caps are kept (<c>Lari:Chat:QuotaStore</c>).</summary>
public enum LargeInputQuotaStoreMode
{
    /// <summary><c>durable</c> when the persistence provider is MongoDB or PostgreSQL, otherwise <c>local</c>.</summary>
    Auto = 0,

    /// <summary>Counters in this process, rebuilt from <c>usage.json</c> (one replica; refused by the replicated-mode validator).</summary>
    Local = 1,

    /// <summary>The atomic quota store of the durable provider, shared by every replica.</summary>
    Durable = 2,
}

/// <summary>
/// Limits of a chat message and the point at which it is kept out of the model context
/// (configuration section <c>Lari:Chat</c>).
/// </summary>
/// <remarks>
/// A message of up to <see cref="InlineInputCharacters"/> characters reaches the model as typed. A longer one is saved as a file
/// and the model receives a preview and the path. A message longer than <see cref="MaxInputCharacters"/> is refused, so memory
/// cannot be exhausted by one request. The saved files are bounded per session and per user
/// (<see cref="MaxLargeInputBytesPerSession"/>, <see cref="MaxLargeInputBytesPerUser"/>, <see cref="MaxLargeInputFilesPerSession"/>).
/// </remarks>
public sealed record ChatInputOptions
{
    /// <summary>Where the counters of the saved-message caps live (<c>Lari:Chat:QuotaStore</c>: auto, local or durable).</summary>
    public LargeInputQuotaStoreMode QuotaStore { get; init; } = LargeInputQuotaStoreMode.Auto;

    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Lari:Chat";

    /// <summary>Default of <see cref="MaxInputCharacters"/>.</summary>
    public const int DefaultMaxInputCharacters = 5_000_000;
    /// <summary>Default of <see cref="InlineInputCharacters"/>.</summary>
    public const int DefaultInlineInputCharacters = 12_000;
    /// <summary>Default of <see cref="PreviewCharacters"/>.</summary>
    public const int DefaultPreviewCharacters = 1_500;
    /// <summary>Default of <see cref="MaxLineCharacters"/>.</summary>
    public const int DefaultMaxLineCharacters = 1_000;
    /// <summary>Default of <see cref="MaxLargeInputBytesPerSession"/>: 200 MiB.</summary>
    public const long DefaultMaxLargeInputBytesPerSession = 200L * 1024 * 1024;
    /// <summary>Default of <see cref="MaxLargeInputBytesPerUser"/>: 2 GiB.</summary>
    public const long DefaultMaxLargeInputBytesPerUser = 2L * 1024 * 1024 * 1024;
    /// <summary>Default of <see cref="MaxLargeInputFilesPerSession"/>.</summary>
    public const int DefaultMaxLargeInputFilesPerSession = 200;
    /// <summary>Default of <see cref="LargeInputRetention"/>: 30 days.</summary>
    public static readonly TimeSpan DefaultLargeInputRetention = TimeSpan.FromDays(30);

    /// <summary>The highest value <see cref="InlineInputCharacters"/> may take.</summary>
    public const int InlineInputCharactersCeiling = 200_000;

    /// <summary>The highest value <see cref="MaxInputCharacters"/> may take.</summary>
    public const int MaxInputCharactersCeiling = 50_000_000;

    /// <summary>
    /// What the notice adds around the preview (its header and instructions). The preview plus this must stay below
    /// <see cref="InlineInputCharacters"/>, or saving a message as a file would make what the model receives longer than the message.
    /// </summary>
    public const int NoticeOverheadCharacters = 1_500;

    /// <summary>The absolute limit: a message (and each inline attachment text) longer than this is refused with 413.</summary>
    public int MaxInputCharacters { get; init; } = DefaultMaxInputCharacters;

    /// <summary>A message longer than this is saved as a file and not placed in the model context as is.</summary>
    public int InlineInputCharacters { get; init; } = DefaultInlineInputCharacters;

    /// <summary>How much of a saved message the model still sees at the start of the text.</summary>
    public int PreviewCharacters { get; init; } = DefaultPreviewCharacters;

    /// <summary>
    /// Longest line of the saved file. A longer line is wrapped, because <c>read_file</c> reads whole lines and a
    /// text without line breaks would otherwise be one line that no read could return.
    /// </summary>
    public int MaxLineCharacters { get; init; } = DefaultMaxLineCharacters;

    /// <summary>How long a saved message is kept after the last activity of its session.</summary>
    public TimeSpan LargeInputRetention { get; init; } = DefaultLargeInputRetention;

    /// <summary>The most bytes of saved long messages one session may hold. Over it a new one is refused with <c>large_input_quota_exceeded</c>.</summary>
    public long MaxLargeInputBytesPerSession { get; init; } = DefaultMaxLargeInputBytesPerSession;

    /// <summary>The most bytes of saved long messages one user may hold across all sessions.</summary>
    public long MaxLargeInputBytesPerUser { get; init; } = DefaultMaxLargeInputBytesPerUser;

    /// <summary>The most saved long messages one session may hold.</summary>
    public int MaxLargeInputFilesPerSession { get; init; } = DefaultMaxLargeInputFilesPerSession;

    /// <summary>
    /// Binds the <c>Lari:Chat</c> section and validates it. Throws <see cref="InvalidOperationException"/> when <c>QuotaStore</c> is not auto, local or durable, or a value is outside its range.
    /// </summary>
    public static ChatInputOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        var defaults = new ChatInputOptions();
        var quotaStore = section[nameof(QuotaStore)];
        var parsedQuotaStore = defaults.QuotaStore;
        if (!string.IsNullOrWhiteSpace(quotaStore)
            && (!Enum.TryParse(quotaStore.Trim(), ignoreCase: true, out parsedQuotaStore) || !Enum.IsDefined(parsedQuotaStore)))
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(QuotaStore)} must be one of auto, local or durable, but is '{quotaStore}'.");
        }

        var options = new ChatInputOptions
        {
            QuotaStore = parsedQuotaStore,
            MaxInputCharacters = section.GetValue(nameof(MaxInputCharacters), defaults.MaxInputCharacters),
            InlineInputCharacters = section.GetValue(nameof(InlineInputCharacters), defaults.InlineInputCharacters),
            PreviewCharacters = section.GetValue(nameof(PreviewCharacters), defaults.PreviewCharacters),
            MaxLineCharacters = section.GetValue(nameof(MaxLineCharacters), defaults.MaxLineCharacters),
            LargeInputRetention = section.GetValue(nameof(LargeInputRetention), defaults.LargeInputRetention),
            MaxLargeInputBytesPerSession = section.GetValue(nameof(MaxLargeInputBytesPerSession), defaults.MaxLargeInputBytesPerSession),
            MaxLargeInputBytesPerUser = section.GetValue(nameof(MaxLargeInputBytesPerUser), defaults.MaxLargeInputBytesPerUser),
            MaxLargeInputFilesPerSession = section.GetValue(nameof(MaxLargeInputFilesPerSession), defaults.MaxLargeInputFilesPerSession)
        };
        return options.EnsureValid();
    }

    /// <summary>The problems of these values, empty when they are usable.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (MaxInputCharacters is < 1_000 or > MaxInputCharactersCeiling)
            problems.Add($"{SectionName}:{nameof(MaxInputCharacters)} must be between 1,000 and {MaxInputCharactersCeiling.ToString("N0", inv)}.");
        if (InlineInputCharacters is < 1_000 or > InlineInputCharactersCeiling)
            problems.Add($"{SectionName}:{nameof(InlineInputCharacters)} must be between 1,000 and {InlineInputCharactersCeiling.ToString("N0", inv)}.");
        if (InlineInputCharacters > MaxInputCharacters)
            problems.Add($"{SectionName}:{nameof(InlineInputCharacters)} cannot be greater than {SectionName}:{nameof(MaxInputCharacters)}.");
        if (PreviewCharacters is < 200 or > 20_000)
            problems.Add($"{SectionName}:{nameof(PreviewCharacters)} must be between 200 and 20,000.");
        if (PreviewCharacters > InlineInputCharacters)
            problems.Add($"{SectionName}:{nameof(PreviewCharacters)} cannot be greater than {SectionName}:{nameof(InlineInputCharacters)}.");
        else if (PreviewCharacters + NoticeOverheadCharacters >= InlineInputCharacters)
            problems.Add($"{SectionName}:{nameof(PreviewCharacters)} plus the notice overhead ({NoticeOverheadCharacters.ToString("N0", inv)} characters) must be less than {SectionName}:{nameof(InlineInputCharacters)}, or a saved message would reach the model longer than the message itself.");
        if (MaxLineCharacters is < 200 or > 10_000)
            problems.Add($"{SectionName}:{nameof(MaxLineCharacters)} must be between 200 and 10,000.");
        if (LargeInputRetention < TimeSpan.FromHours(1))
            problems.Add($"{SectionName}:{nameof(LargeInputRetention)} must be at least one hour.");
        if (MaxLargeInputBytesPerSession < 1024 * 1024)
            problems.Add($"{SectionName}:{nameof(MaxLargeInputBytesPerSession)} must be at least 1 MiB (1,048,576 bytes).");
        if (MaxLargeInputBytesPerUser < MaxLargeInputBytesPerSession)
            problems.Add($"{SectionName}:{nameof(MaxLargeInputBytesPerUser)} cannot be less than {SectionName}:{nameof(MaxLargeInputBytesPerSession)}.");
        if (MaxLargeInputFilesPerSession is < 1 or > 100_000)
            problems.Add($"{SectionName}:{nameof(MaxLargeInputFilesPerSession)} must be between 1 and 100,000.");
        return problems;
    }

    /// <summary>Returns this value, or throws one <see cref="InvalidOperationException"/> naming every invalid key.</summary>
    public ChatInputOptions EnsureValid()
    {
        var problems = Validate();
        if (problems.Count > 0) throw new InvalidOperationException(string.Join(" ", problems));
        return this;
    }

    /// <summary>The request body limit that fits the largest accepted message in bytes (UTF-8, JSON escaping and attachments).</summary>
    public long MaxRequestBodyBytes => Math.Min(int.MaxValue, (long)MaxInputCharacters * 6 + 4L * 1024 * 1024);
}
