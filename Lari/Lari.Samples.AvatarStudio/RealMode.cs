using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.AvatarStudio;

/// <summary>The module names the studio resolves its clients under.</summary>
/// <param name="Speech">Speech synthesis module.</param>
/// <param name="Design">Voice design module.</param>
/// <param name="Cloning">Voice cloning module; empty when cloning is not configured.</param>
/// <param name="Avatar">Talking avatar module.</param>
/// <param name="EnabledModules">The modules to enable for the tenant.</param>
public sealed record MediaNames(string Speech, string Design, string Cloning, string Avatar, params string[] EnabledModules);

/// <summary>
/// The real mode: ElevenLabs for speech and voice design, an operator-hosted VoiceStudio service for cloning, and HeyGen or an
/// operator-hosted MuseTalk service for the talking avatar. It is opt-in, costs money (HeyGen renders are billed per video),
/// sends the script, the portrait and any recording to those providers, and was not run in this repository. Keys come only from
/// the environment of the terminal, never from a file or a command line, and service addresses have no default.
/// </summary>
public static class RealMode
{
    /// <summary>Chooses the avatar provider: <c>heygen</c> (default) or <c>musetalk</c>.</summary>
    public const string AvatarProviderVariable = "LARI_SAMPLE_AVATAR_PROVIDER";

    /// <summary>Address of an operator-hosted MuseTalk service. No default.</summary>
    public const string MuseTalkUrlVariable = "LARI_SAMPLE_MUSETALK_BASE_URL";

    /// <summary>
    /// Checks the cost confirmation and the variables, prints the data-handling notice and maps the variables to module
    /// configuration. Returns the module names, or null when real mode was refused (nothing was started).
    /// </summary>
    public static MediaNames? Prepare(SampleConsole console, TextWriter output, SampleMode mode, Func<string, string?> read, SampleOptions options)
    {
        if (!mode.TryConfirmCost(output))
        {
            return null;
        }

        var elevenLabsKey = read(AvatarStudioApp.Variables.ElevenLabsKey);
        var avatarProvider = (read(AvatarProviderVariable) ?? "heygen").Trim().ToLowerInvariant();
        var heyGenKey = read(AvatarStudioApp.Variables.HeyGenKey);
        var museTalkUrl = read(MuseTalkUrlVariable);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(elevenLabsKey))
        {
            missing.Add(AvatarStudioApp.Variables.ElevenLabsKey);
        }

        if (avatarProvider == "musetalk" ? string.IsNullOrWhiteSpace(museTalkUrl) : string.IsNullOrWhiteSpace(heyGenKey))
        {
            missing.Add(avatarProvider == "musetalk" ? MuseTalkUrlVariable : AvatarStudioApp.Variables.HeyGenKey);
        }

        if (missing.Count > 0)
        {
            console.Line($"Real mode needs {string.Join(" and ", missing)} in this terminal (keys are entered with the secure prompt; service addresses have no default).");
            console.Line("Nothing was started.");
            return null;
        }

        console.Line("Real mode: the script, the portrait and the synthesized audio are sent to the providers you configured;");
        console.Line("a talking-avatar render is billed by the provider. A recording sent for cloning is biometric-adjacent data:");
        console.Line("use only a recording you own and have consent for, and delete the voice when you are done.");

        options.Configuration["Modules:elevenlabs-media:ApiKey"] = elevenLabsKey;
        var enabled = new List<string> { "elevenlabs-media" };
        string avatarModule;
        if (avatarProvider == "musetalk")
        {
            options.Configuration["Modules:musetalk-media:BaseUrl"] = museTalkUrl;
            avatarModule = "musetalk-media";
        }
        else
        {
            options.Configuration["Modules:heygen-media:ApiKey"] = heyGenKey;
            avatarModule = "heygen-media";
        }

        enabled.Add(avatarModule);
        var cloning = string.Empty;
        if (read(AvatarStudioApp.Variables.VoiceStudioUrl) is { Length: > 0 } voiceStudioUrl)
        {
            options.Configuration["Modules:voicestudio-media:BaseUrl"] = voiceStudioUrl;
            // The person who runs the sample is the host operator: the address they give is the one host the adapter accepts.
            if (Uri.TryCreate(voiceStudioUrl, UriKind.Absolute, out var voiceStudioUri))
            {
                options.Configuration["Lari:Providers:VoiceStudio:AllowedBaseHosts"] = voiceStudioUri.IdnHost;
                options.Configuration["Lari:Providers:VoiceStudio:AllowInsecureLoopback"] =
                    voiceStudioUri.Scheme == Uri.UriSchemeHttp ? "true" : "false";
            }
            enabled.Add("voicestudio-media");
            cloning = "voicestudio-media";
        }

        return new MediaNames("elevenlabs-media", "elevenlabs-media", cloning, avatarModule, [.. enabled]);
    }

    /// <summary>Registers the four provider adapters whose modules the studio may use.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddElevenLabs();
        services.AddVoiceStudio();
        services.AddHeyGen();
        services.AddMuseTalk();
    }
}
