using System.Text.RegularExpressions;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Defaults.Tests;

/// <summary>
/// Keeps the pre-filled provider configuration from drifting. A user enables a provider module, enters credentials and
/// can test at once, because every model id parameter carries a default: the cheapest current, generally available
/// model that is useful for its kind. These tests fail when
/// <list type="bullet">
/// <item>a model id parameter has no default (unless it is listed with the reason it has none),</item>
/// <item>a default is missing from the bundled price catalog of its provider or its price is unverified (unless listed
/// with a reason),</item>
/// <item>a default is a model the vendor has retired or listed as retired (the deny lists below); the few defaults whose
/// shutdown is already announced for a later date are accepted explicitly until that date and then fail,</item>
/// <item>a default is not one of the curated choices of its parameter, or</item>
/// <item>a new parameter that looks like a model, voice, workflow or engine setting is not classified here.</item>
/// </list>
/// Amazon Bedrock is deliberately not covered: its defaults are owned and verified by its own change, and this project
/// does not reference it.
/// </summary>
public sealed class ProviderDefaultsGuardTests
{
    private enum Rule
    {
        /// <summary>Non-empty default that is a priced entry of the right kind in the catalog.</summary>
        Catalog,

        /// <summary>Non-empty default that has no catalog entry (a local model, a voice name).</summary>
        NoCatalog,

        /// <summary>No default on purpose; the reason says why.</summary>
        NoDefault,

        /// <summary>Not a model id (a cache setting, a path); the reason says what it is.</summary>
        NotModelId,
    }

    private sealed record Classified(Rule Rule, string? Kind, string Reason);

    private static Classified Catalog(string kind, string reason = "") => new(Rule.Catalog, kind, reason);
    private static Classified NoCatalog(string reason) => new(Rule.NoCatalog, null, reason);
    private static Classified NoDefault(string reason) => new(Rule.NoDefault, null, reason);
    private static Classified NotModelId(string reason) => new(Rule.NotModelId, null, reason);

    /// <summary>Every model, voice, workflow or engine parameter of the covered modules, by module and parameter name.</summary>
    private static readonly Dictionary<(string Module, string Parameter), Classified> Inventory = new()
    {
        [("anthropic", "Model")] = Catalog("chat"),
        [("anthropic", "IncludeDeprecatedModels")] = NotModelId("flag"),
        [("anthropic", "ModelCatalogCacheMinutes")] = NotModelId("cache lifetime"),

        [("zai", "Model")] = Catalog("chat"),
        [("zai", "EmbedModel")] = NoDefault(
            "the international docs.z.ai pages list no embedding model and no price (only the China docs do), so none can be verified; the embedding client falls back to the chat model"),

        [("openrouter", "Model")] = Catalog("chat"),
        [("openrouter", "EmbedModel")] = Catalog("embedding"),

        [("pollinations", "Model")] = Catalog("chat"),
        [("pollinations", "EmbedModel")] = Catalog("embedding"),
        [("pollinations", "ImageModel")] = Catalog("image"),
        [("pollinations", "VideoModel")] = Catalog("video"),
        [("pollinations", "SpeechModel")] = Catalog("speech"),

        [("google", "ModelId")] = Catalog("chat"),
        [("google", "EmbedModel")] = Catalog("embedding"),
        [("google", "ModelPublisher")] = NotModelId("publisher segment of the model path"),
        [("google", "ModelPath")] = NotModelId("optional resource path override"),

        [("google-media", "ImagenModel")] = NoDefault(
            "Google retired every Imagen model on 2026-06-30 and the Veo models differ per project; the client calls the Imagen predict API, so there is no current model to pre-fill"),
        [("google-media", "ImagenEditModel")] = NoDefault("same as ImagenModel"),
        [("google-media", "VideoModel")] = NoDefault(
            "availability of Veo models differs per project (Google announces replacing Veo with gemini-omni on the Gemini API) and the user's project decides"),

        [("google-gemini", "ModelId")] = Catalog("chat"),
        [("google-gemini", "EmbedModel")] = Catalog("embedding"),
        [("google-gemini", "ModelCatalogCacheMinutes")] = NotModelId("cache lifetime"),
        [("google-gemini-media", "ImageModel")] = Catalog("image"),
        [("google-gemini-media", "VideoModel")] = Catalog("video"),
        [("google-gemini-media", "SpeechModel")] = NoDefault(
            "the speech price is not in the bundled catalog yet; an empty parameter makes the client use gemini-3.8-flash-tts (GeminiOptions.DefaultSpeechModel)"),
        [("google-gemini-media", "DefaultVoiceId")] = NoCatalog("a prebuilt voice name, not a priced model"),

        [("openai-media", "ImageModel")] = Catalog("image"),
        [("openai-speech", "Model")] = Catalog("speech"),
        [("openai-speech", "DefaultVoiceId")] = NoCatalog("a voice name, not a priced model"),
        [("openai-transcription", "Model")] = Catalog("transcription"),

        [("elevenlabs-media", "ModelId")] = Catalog("speech"),
        [("elevenlabs-media", "DesignModelId")] = Catalog("voice"),
        [("elevenlabs-media", "DefaultVoiceId")] = NoDefault(
            "the account chooses its voice; ElevenLabs retires its default voices on 2026-12-31, so no voice id is stable"),

        [("heygen-media", "DefaultVoiceId")] = NoDefault("the account chooses its HeyGen voice"),
        [("heygen-media", "Engine")] = NoDefault("optional engine name, not sent when empty"),

        [("fal-media", "ModelId")] = Catalog("video"),
        [("runway-media", "Model")] = Catalog("video"),

        [("voicestudio-media", "ModelId")] = NoCatalog("tts-1 is VoiceStudio's alias for its active local engine, not the OpenAI model"),

        [("local-speech", "DefaultVoice")] = NoCatalog("a voice of the local service, not a priced model"),

        [("comfyui-media", "WorkflowTemplate")] = NoDefault("the user's own ComfyUI workflow; there is no generic one"),
        [("comfyui-media", "ImageToImageWorkflowTemplate")] = NoDefault("the user's own ComfyUI workflow"),
        [("comfyui-media", "WorkflowTemplateId")] = NoDefault("an optional label for the user's own workflow"),
        [("comfyui-media", "MultiReferenceWorkflowTemplate")] = NoDefault("the user's own ComfyUI workflow"),
        [("comfyui-media", "InpaintWorkflowTemplate")] = NoDefault("the user's own ComfyUI workflow"),
        [("comfyui-media", "Checkpoint")] = NoDefault("a checkpoint file that exists only on the user's ComfyUI host"),
    };

    /// <summary>
    /// Defaults whose catalog entry is <c>unverified</c> (no list price recorded), with the reason that is accepted.
    /// Every other default must carry a verified price.
    /// </summary>
    private static readonly Dictionary<(string Module, string Parameter), string> UnverifiedPriceAllowed = new()
    {
        [("google", "EmbedModel")] = "Vertex prices text-embedding-005 per 1,000 characters and the page text does not allow a safe per-token conversion; the Vertex pricing provider carries 0.025 per 1M",
        [("pollinations", "SpeechModel")] = "the live model list prices openai/tts-1 at 15 pollen per 1M audio tokens but the catalog generator does not record audio-token prices as verified",
        [("elevenlabs-media", "DesignModelId")] = "voice design has no published per-character price",
    };

    /// <summary>
    /// Defaults whose vendor has already announced a shutdown date, accepted until that date because no current model
    /// is cheaper and callable by the adapter. The entry names the default it covers (so a changed default must be
    /// reviewed) and the test fails once the date has passed.
    /// </summary>
    private static readonly Dictionary<(string Module, string Parameter), (string Model, DateOnly Shutdown, string Source)> AnnouncedShutdownAccepted = new()
    {
        [("google", "EmbedModel")] = ("text-embedding-005", new DateOnly(2027, 4, 1), "docs.cloud.google.com/vertex-ai/generative-ai/docs/learn/model-versions, checked 2026-11-25"),
        [("openai-speech", "Model")] = ("gpt-4o-mini-tts", new DateOnly(2027, 1, 6), "developers.openai.com/api/docs/deprecations, checked 2026-11-25; the listed replacement is a realtime model, not a speech endpoint model"),
        [("pollinations", "SpeechModel")] = ("openai/tts-1", new DateOnly(2027, 1, 6), "OpenAI deprecates tts-1 on that date; Pollinations serves it today (gen.pollinations.ai/audio/models, checked 2026-11-25)"),
    };

    /// <summary>Retired or announced-for-shutdown ids, per module, with the date and the source (verified 2026-11-25).</summary>
    private static readonly Dictionary<string, string[]> Retired = new()
    {
        ["anthropic"] = ["claude-opus-4", "claude-opus-4-1", "claude-sonnet-4", "claude-opus-4-20250514", "claude-opus-4-1-20250805", "claude-sonnet-4-20250514"],
        ["google"] = ["text-embedding-004", "text-embedding-gecko@001", "text-embedding-gecko@003"],
        ["google-gemini"] = ["text-embedding-004", "gemini-2.5-flash", "gemini-2.5-flash-image"],
        ["google-gemini-media"] = ["gemini-2.5-flash-image", "imagen-4.0-generate-001", "imagen-4.0-fast-generate-001", "imagen-4.0-ultra-generate-001", "veo-3.1-generate-preview", "veo-3.1-fast-generate-preview"],
        ["openai-media"] = ["gpt-image-1", "gpt-image-1-mini", "gpt-image-1.5", "chatgpt-image-latest", "dall-e-2", "dall-e-3"],
        ["openrouter"] = ["google/gemini-2.0-flash-exp:free", "openai/gpt-5-nano"],
        ["pollinations"] = ["openai-fast", "openai/gpt-5-nano", "gpt-5-nano"],
        ["elevenlabs-media"] = ["eleven_turbo_v2_5", "eleven_monolingual_v1", "eleven_multilingual_v1"],
    };

    /// <summary>Id prefixes that no module may default to, whatever the provider.</summary>
    private static readonly string[] RetiredPrefixes =
    [
        "gemini-1.0", "gemini-1.5", "gemini-pro", "claude-3", "claude-2", "claude-instant", "text-bison", "chat-bison",
        "dall-e", "imagen-3", "veo-2", "veo-3.0", "embedding-gecko", "textembedding-gecko", "gpt-3.5", "gpt-4-",
    ];

    private static readonly Regex LooksLikeModelSetting = new("Model|Voice|Checkpoint|Workflow|Engine", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static IReadOnlyList<ModuleDescriptor> Descriptors()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddAnthropic();
        services.AddZAI();
        services.AddOpenRouter();
        services.AddPollinations();
        services.AddVertexAIChatClient();
        services.AddGoogleMediaGeneration();
        services.AddGoogleGemini();
        services.AddOpenAISpeech();
        services.AddOpenAITranscription();
        services.AddOpenAIMediaGeneration();
        services.AddElevenLabs();
        services.AddHeyGen();
        services.AddFal();
        services.AddRunwayMediaGeneration();
        services.AddMuseTalk();
        services.AddVoiceStudio();
        services.AddLocalSpeech();
        services.AddComfyUi();
        return services.BuildServiceProvider().GetServices<ModuleDescriptor>().ToList();
    }

    private static IEnumerable<(ModuleDescriptor Module, ModuleParameterDefinition Parameter)> ModelParameters()
        => Descriptors().SelectMany(module => module.Parameters
            .Where(parameter => LooksLikeModelSetting.IsMatch(parameter.Name))
            .Select(parameter => (module, parameter)));

    [Fact]
    public void EveryModelLikeParameterIsClassified()
    {
        var unclassified = ModelParameters()
            .Where(item => !Inventory.ContainsKey((item.Module.Name, item.Parameter.Name)))
            .Select(item => $"{item.Module.Name}.{item.Parameter.Name}")
            .ToList();

        Assert.True(unclassified.Count == 0,
            "A model, voice, workflow or engine parameter needs a pre-filled default and an entry in Inventory (or a reason it has none): "
            + string.Join(", ", unclassified));
    }

    [Fact]
    public void EveryInventoryEntryStillExists()
    {
        var present = ModelParameters().Select(item => (item.Module.Name, item.Parameter.Name)).ToHashSet();
        var stale = Inventory.Keys.Where(key => !present.Contains(key)).Select(key => $"{key.Module}.{key.Parameter}").ToList();

        Assert.True(stale.Count == 0, "Inventory lists parameters that no module declares any more: " + string.Join(", ", stale));
    }

    [Fact]
    public void EveryModelIdParameterHasANonEmptyDefaultUnlessItIsListedWithAReason()
    {
        var problems = new List<string>();
        foreach (var (module, parameter) in ModelParameters())
        {
            var classified = Inventory[(module.Name, parameter.Name)];
            var label = $"{module.Name}.{parameter.Name}";
            var hasDefault = !string.IsNullOrWhiteSpace(parameter.DefaultValue);
            if (classified.Rule is Rule.Catalog or Rule.NoCatalog && !hasDefault)
            {
                problems.Add($"{label}: no default");
            }
            else if (classified.Rule == Rule.NoDefault && hasDefault)
            {
                problems.Add($"{label}: now has a default ('{parameter.DefaultValue}'); move it to Catalog or NoCatalog in Inventory");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void EveryCatalogDefaultIsAPricedEntryOfTheRightKindInTheBundledCatalog()
    {
        var catalog = PricingCatalog.Embedded;
        var problems = new List<string>();
        foreach (var (module, parameter) in ModelParameters())
        {
            var classified = Inventory[(module.Name, parameter.Name)];
            if (classified.Rule != Rule.Catalog || string.IsNullOrWhiteSpace(parameter.DefaultValue))
            {
                continue;
            }

            var label = $"{module.Name}.{parameter.Name} = '{parameter.DefaultValue}'";
            var entry = catalog.Find(module.Name, parameter.DefaultValue);
            if (entry is null)
            {
                problems.Add($"{label}: not in the bundled price catalog of '{module.Name}'");
                continue;
            }

            if (!string.Equals(entry.Kind, classified.Kind, StringComparison.Ordinal))
            {
                problems.Add($"{label}: catalog kind is '{entry.Kind}', expected '{classified.Kind}'");
            }

            if (!entry.IsVerified && !UnverifiedPriceAllowed.ContainsKey((module.Name, parameter.Name)))
            {
                problems.Add($"{label}: the catalog price is unverified; verify it on the vendor page or list it in UnverifiedPriceAllowed with a reason");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void NoDefaultIsARetiredModel()
    {
        var problems = new List<string>();
        foreach (var (module, parameter) in ModelParameters())
        {
            var value = parameter.DefaultValue;
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (RetiredPrefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add($"{module.Name}.{parameter.Name} = '{value}' starts with a retired family prefix");
            }

            if (Retired.TryGetValue(module.Name, out var ids) && ids.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"{module.Name}.{parameter.Name} = '{value}' is retired or announced for shutdown");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void ADefaultWithAnAnnouncedShutdownIsListedAndNotYetPastItsDate()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var defaults = ModelParameters().ToDictionary(item => (item.Module.Name, item.Parameter.Name), item => item.Parameter.DefaultValue);
        foreach (var (key, accepted) in AnnouncedShutdownAccepted)
        {
            Assert.True(defaults.TryGetValue(key, out var current) && current == accepted.Model,
                $"{key.Module}.{key.Parameter}: the default is '{defaults.GetValueOrDefault(key)}', the accepted announcement covers '{accepted.Model}'; review the entry");
            Assert.True(today < accepted.Shutdown,
                $"{key.Module}.{key.Parameter} = '{accepted.Model}' was shut down on {accepted.Shutdown:yyyy-MM-dd} ({accepted.Source}); pick a current model");
        }
    }

    [Fact]
    public async Task AModuleWithNoStoredValueResolvesEveryDefaultAtRuntime()
    {
        var configuration = new ConfigurationBuilder().Build();
        foreach (var module in Descriptors())
        {
            var resolved = await Lari.AI.Runtime.Modules.Application.ModuleParameterResolver.ResolveAsync(
                module, "tenant-without-stored-values", module.Name, null, configuration, null, TestContext.Current.CancellationToken);
            foreach (var parameter in module.Parameters.Where(p => !string.IsNullOrEmpty(p.DefaultValue) && !p.IsSecret && LooksLikeModelSetting.IsMatch(p.Name)))
            {
                Assert.True(resolved.TryGetValue(parameter.Name, out var value) && value == parameter.DefaultValue,
                    $"{module.Name}.{parameter.Name}: the declared default '{parameter.DefaultValue}' does not resolve when nothing is stored");
            }
        }
    }

    [Fact]
    public void ADefaultIsOneOfTheCuratedChoicesOfItsParameter()
    {
        var problems = new List<string>();
        foreach (var (module, parameter) in ModelParameters())
        {
            if (string.IsNullOrWhiteSpace(parameter.DefaultValue) || parameter.AllowedValues is not { Count: > 0 } allowed)
            {
                continue;
            }

            if (!allowed.Any(option => string.Equals(option.Value, parameter.DefaultValue, StringComparison.Ordinal)))
            {
                problems.Add($"{module.Name}.{parameter.Name}: default '{parameter.DefaultValue}' is not among the allowed values");
            }

            foreach (var option in allowed)
            {
                if (RetiredPrefixes.Any(prefix => option.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    || (Retired.TryGetValue(module.Name, out var ids) && ids.Contains(option.Value, StringComparer.OrdinalIgnoreCase)))
                {
                    problems.Add($"{module.Name}.{parameter.Name}: the retired model '{option.Value}' is still offered as a choice");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void TheOpenRouterChatDefaultIsAPaidModelNotARateLimitedFreeOne()
    {
        var model = Descriptors().Single(module => module.Name == "openrouter").Parameters.Single(parameter => parameter.Name == "Model");
        var entry = PricingCatalog.Embedded.Find("openrouter", model.DefaultValue!);

        Assert.NotNull(entry);
        Assert.False(entry.Free, "free OpenRouter models are rate limited and expire; the default must be a paid model");
        Assert.False(model.DefaultValue!.EndsWith(":free", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EveryExemptionStillHasAReasonAndNothingElseIsExempt()
    {
        foreach (var (key, classified) in Inventory.Where(item => item.Value.Rule is Rule.NoDefault or Rule.NoCatalog or Rule.NotModelId))
        {
            Assert.False(string.IsNullOrWhiteSpace(classified.Reason), $"{key.Module}.{key.Parameter}: an exemption needs a reason");
        }

        foreach (var (key, reason) in UnverifiedPriceAllowed)
        {
            Assert.False(string.IsNullOrWhiteSpace(reason), $"{key.Module}.{key.Parameter}: an unverified price needs a reason");
            Assert.Equal(Rule.Catalog, Inventory[key].Rule);
        }
    }
}
