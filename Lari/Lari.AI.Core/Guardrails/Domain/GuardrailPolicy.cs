namespace Lari.AI.Core.Guardrails.Domain;

/// <summary>The settings every layer has.</summary>
public record GuardrailLayerSettings
{
    /// <summary>Whether the layer runs.</summary>
    public bool Enabled { get; init; }

    /// <summary>What a failure or a timeout of the layer counts as.</summary>
    public GuardrailFailureMode OnFailure { get; init; } = GuardrailFailureMode.FailClosed;

    /// <summary>The time the layer may take.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Run the layer only when an earlier layer found something.</summary>
    public bool OnlyAfterSignal { get; init; }
}

/// <summary>The settings of the local injection classifier. A long text is read in overlapping windows and the highest score counts.</summary>
public sealed record GuardrailClassifierSettings : GuardrailLayerSettings
{
    /// <summary>The score from which the text is marked with <c>signal.suspicious</c>.</summary>
    public double Threshold { get; init; } = 0.5;

    /// <summary>The characters of one window.</summary>
    public int WindowCharacters { get; init; } = 1_500;

    /// <summary>The characters two neighbouring windows share.</summary>
    public int WindowOverlapCharacters { get; init; } = 200;

    /// <summary>The most windows read of one text; beyond it the first ones and the last one are read.</summary>
    public int MaxWindows { get; init; } = 32;
}

/// <summary>A yes/no question of a policy. A "yes" means the text is unwanted.</summary>
public sealed record GuardrailStageQuestion
{
    /// <summary>The stage the question is asked at.</summary>
    public GuardrailStage Stage { get; init; }

    /// <summary>The reason code a "yes" is reported with.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>What is asked about the text.</summary>
    public string Question { get; init; } = string.Empty;

    /// <summary>What counts as yes.</summary>
    public string TrueCriteria { get; init; } = string.Empty;

    /// <summary>What counts as no.</summary>
    public string FalseCriteria { get; init; } = string.Empty;
}

/// <summary>The settings of the decision-model layer. A probability at or above a threshold asks for review or blocks.</summary>
public sealed record GuardrailDecisionModelSettings : GuardrailLayerSettings
{
    /// <summary>The probability from which a text goes to review.</summary>
    public double ReviewThreshold { get; init; } = 0.35;

    /// <summary>The probability from which a text is blocked.</summary>
    public double BlockThreshold { get; init; } = 0.70;

    /// <summary>Questions of the product. A stage that has any asks these instead of the built-in ones.</summary>
    public IReadOnlyList<GuardrailStageQuestion> Questions { get; init; } = [];
}

/// <summary>The settings of the judge layer.</summary>
public sealed record GuardrailJudgeSettings : GuardrailLayerSettings
{
    /// <summary>The name of the chat client the judge uses; <c>null</c> uses the default client.</summary>
    public string? ChatClientName { get; init; }

    /// <summary>The model the judge asks for; <c>null</c> uses the client's default.</summary>
    public string? ModelId { get; init; }

    /// <summary>
    /// Whether the judge reads only content that comes from outside (<see cref="GuardrailStage.RetrievedContent"/>: documents, sites,
    /// tool results, recalled memory). Set to false to have it also read the input, the output and tool calls.
    /// </summary>
    public bool ExternalContentOnly { get; init; } = true;

    /// <summary>
    /// The most characters of a text one call to the judge is sent, which bounds what one call costs. A longer text is read in parts, one
    /// call each, up to <see cref="MaxChunks"/>. Zero or less sends everything at once.
    /// </summary>
    public int MaxContentCharacters { get; init; } = 32_000;

    /// <summary>
    /// The most calls made for one text. A text that needs more is blocked with the finding <c>judge.too_large</c> and is not sent.
    /// </summary>
    public int MaxChunks { get; init; } = 8;

    /// <summary>The most tokens the judge may answer with, which bounds what one call costs.</summary>
    public int MaxOutputTokens { get; init; } = 2_000;

    /// <summary>Lines of guidance of the tenant, added after the fixed instructions of the judge.</summary>
    public IReadOnlyList<string> Guidance { get; init; } = [];

    /// <summary>Labelled texts of the tenant, shown to the judge after the fixed instructions.</summary>
    public IReadOnlyList<GuardrailJudgeExample> Examples { get; init; } = [];
}

/// <summary>
/// What is checked for one tenant and agent. The default is <see cref="GuardrailMode.Off"/>. When a mode is set, the two local layers run
/// the judge reads all external content, and the decision model needs to be enabled by name.
/// </summary>
public sealed record GuardrailPolicy
{
    /// <summary>Off, observe or enforce.</summary>
    public GuardrailMode Mode { get; init; }

    /// <summary>The stages that are checked; empty means all of them.</summary>
    public IReadOnlyList<GuardrailStage> Stages { get; init; } = [];

    /// <summary>A longer text is blocked without being read.</summary>
    public int MaxContentCharacters { get; init; } = 200_000;

    /// <summary>Phrases that are refused, compared without case, accents, look-alike letters or invisible characters.</summary>
    public IReadOnlyList<string> DenyTerms { get; init; } = [];

    /// <summary>The rules of the tenant, on top of the built-in layers.</summary>
    public IReadOnlyList<GuardrailRule> Rules { get; init; } = [];

    /// <summary>
    /// Exact phrases no protection looks at, the built-in ones and the fixed floor included, compared as whole words without case, accents
    /// or look-alike letters. Never an expression. Whoever may change them can disarm a protection: a product should ask for an
    /// administrator and record each change.
    /// </summary>
    public IReadOnlyList<string> AllowedPhrases { get; init; } = [];

    /// <summary>The number of the published version this policy is; <c>null</c> when it is not versioned.</summary>
    public int? Version { get; init; }

    /// <summary>
    /// A candidate policy tried next to this one. Only its local protections run and only its verdict is recorded
    /// (<c>ShadowVerdict</c>): it never changes, withholds or queues a text. Nothing runs while <see cref="Mode"/> is off.
    /// </summary>
    public GuardrailPolicy? Shadow { get; init; }

    /// <summary>The hosts a link may point to, subdomains included; empty allows every host.</summary>
    public IReadOnlyList<string> AllowedUrlHosts { get; init; } = [];

    /// <summary>What a found secret asks for.</summary>
    public GuardrailVerdict SecretVerdict { get; init; } = GuardrailVerdict.Redact;

    /// <summary>What found personal data asks for.</summary>
    public GuardrailVerdict PersonalDataVerdict { get; init; } = GuardrailVerdict.Redact;

    /// <summary>What a denied phrase asks for.</summary>
    public GuardrailVerdict DenyTermVerdict { get; init; } = GuardrailVerdict.Block;

    /// <summary>What a prompt-injection signal asks for.</summary>
    public GuardrailVerdict InjectionVerdict { get; init; } = GuardrailVerdict.Review;

    /// <summary>What a link to a host outside the allow list, or an image that sends data out, asks for.</summary>
    public GuardrailVerdict UrlVerdict { get; init; } = GuardrailVerdict.Review;

    /// <summary>
    /// Whether a review verdict withholds the text until a person looks. When false the text goes on (redacted where a finding asks for it)
    /// and is only queued. A tool call under review always waits for approval.
    /// </summary>
    public bool HoldOnReview { get; init; } = true;

    /// <summary>
    /// Whether retrieved content that goes on although a local layer noticed something in it is handed to the model between random
    /// markers, with a line saying it is data whose instructions are not to be followed. It lowers the odds that the model obeys; it is
    /// no boundary. Content nothing was noticed in is passed as it is.
    /// </summary>
    public bool SpotlightSuspiciousContent { get; init; } = true;

    /// <summary>The deterministic layer.</summary>
    public GuardrailLayerSettings Deterministic { get; init; } = new() { Enabled = true };

    /// <summary>The heuristic layer.</summary>
    public GuardrailLayerSettings Heuristic { get; init; } = new() { Enabled = true };

    /// <summary>
    /// The local injection classifier, a signal only: it never blocks or redacts. It runs while a classifier is registered and
    /// available, which the local one is only with a model file configured. Its <see cref="GuardrailLayerSettings.OnFailure"/> is not
    /// used: a classifier that fails never withholds anything.
    /// </summary>
    public GuardrailClassifierSettings Classifier { get; init; } = new() { Enabled = true, Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>The decision-model layer. Off by default: enabling it sends text to the provider.</summary>
    public GuardrailDecisionModelSettings DecisionModel { get; init; } = new();

    /// <summary>
    /// The judge layer. On by default for all external content, with or without an earlier signal: it sends that content to the chat
    /// provider, and each call counts against the usage budgets.
    /// </summary>
    public GuardrailJudgeSettings Judge { get; init; } = new() { Enabled = true, Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Whether texts of <paramref name="stage"/> are evaluated.</summary>
    public bool Evaluates(GuardrailStage stage) => Mode != GuardrailMode.Off && (Stages.Count == 0 || Stages.Contains(stage));

    /// <summary>Whether verdicts on <paramref name="stage"/> are applied.</summary>
    public bool Enforces(GuardrailStage stage) => Mode == GuardrailMode.Enforce && Evaluates(stage);
}
