using Lari.AI.Social.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.SocialPublisher;

/// <summary>
/// Real mode: the same pipeline against the real networks, with the networks' own credentials from environment
/// variables. It never publishes anything public by default: without <c>--publish</c> it only prints what it would send;
/// with it, only drafts and private uploads go out (a Facebook post is created unpublished, a YouTube video is private,
/// a TikTok video goes to the creator's inbox). X and LinkedIn have no draft, so they are skipped unless
/// <c>--allow-public-posts</c> is given as well. Every post is confirmed by a person. This path is code and documentation
/// only here: it has not been run against any real network.
/// </summary>
public static class RealMode
{
    /// <summary>The variables a network needs; a network without its variables is skipped.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Variables = new Dictionary<string, string[]>
    {
        [Networks.Facebook] = ["META_ACCESS_TOKEN", "META_PAGE_ID"],
        [Networks.X] = ["X_BEARER_TOKEN"],
        [Networks.LinkedIn] = ["LINKEDIN_ACCESS_TOKEN", "LINKEDIN_AUTHOR_URN"],
        [Networks.YouTube] = ["YOUTUBE_ACCESS_TOKEN"],
        [Networks.TikTok] = ["TIKTOK_ACCESS_TOKEN", "TIKTOK_OPEN_ID"]
    };

    /// <summary>The variable that names a real video file for the video posts. No default.</summary>
    public const string VideoVariable = "LARI_SAMPLE_SOCIAL_VIDEO";

    /// <summary>Runs real mode. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, SampleConsole console, TextWriter output, SampleMode mode, CancellationToken ct)
    {
        if (!mode.TryConfirmCost(output))
        {
            return 2;
        }

        var publish = args.Contains("--publish", StringComparer.Ordinal);
        var allowPublic = args.Contains("--allow-public-posts", StringComparer.Ordinal);
        string? Read(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
        var networks = Networks.All.Where(n => Variables[n].All(v => Read(v) is not null)).ToArray();
        console.Line("Networks with credentials in the environment: " + (networks.Length == 0 ? "none" : string.Join(", ", networks)));
        if (networks.Length == 0)
        {
            console.Line("Set the variables of at least one network (values are never printed): "
                + string.Join("; ", Variables.Select(pair => $"{pair.Key}: {string.Join(", ", pair.Value)}")));
            return 2;
        }

        console.Line(publish
            ? "Publishing drafts and private posts only. Posts to X and LinkedIn are public and are skipped unless --allow-public-posts is given."
            : "Dry run: nothing is sent. Add --publish to send drafts and private posts.");
        var clock = TimeProvider.System;
        var start = clock.GetUtcNow();
        var campaign = Campaign.Load();
        var credentials = new SocialCredentials(
            Read("META_ACCESS_TOKEN") ?? string.Empty, Read("META_PAGE_ID") ?? string.Empty, Read("X_BEARER_TOKEN") ?? string.Empty,
            Read("LINKEDIN_ACCESS_TOKEN") ?? string.Empty, Read("LINKEDIN_AUTHOR_URN") ?? string.Empty,
            Read("YOUTUBE_ACCESS_TOKEN") ?? string.Empty, Read("TIKTOK_ACCESS_TOKEN") ?? string.Empty, Read("TIKTOK_OPEN_ID") ?? string.Empty);
        var work = Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N"));
        var services = new ServiceCollection();
        services.AddSocialStack(
            new SocialStackOptions
            {
                BaseAddress = null,
                Clock = clock,
                StorageRoot = Path.Combine(work, "storage"),
                Networks = networks,
                AccountRouting = false,
                Credentials = credentials,
                RequestTimeoutSeconds = 15,
                ChatClient = CampaignPlanner.ScriptFor(campaign, start)
            },
            new CredentialFingerprints());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "storage-local", "meta", "x", "linkedin", "youtube", "tiktok");

        var video = Read(VideoVariable);
        string? mediaKey = null;
        if (video is not null && File.Exists(video))
        {
            mediaKey = await SocialStack.PutFileAsync(provider, SampleHostDefaults.TenantId, "videos/launch.mp4", video, ct);
        }

        var proposals = (await CampaignPlanner.PlanAsync(provider, campaign, ct)).Where(p => networks.Contains(p.Network)).ToList();
        var approved = new List<PostProposal>();
        foreach (var proposal in proposals)
        {
            var isPublic = proposal.Network is Networks.X or Networks.LinkedIn;
            if (proposal.MediaKey is not null && mediaKey is null)
            {
                console.Line($"skip {proposal.PostId} -> {proposal.Network}: no video file ({VideoVariable} is not set)");
                continue;
            }

            if (isPublic && !allowPublic)
            {
                console.Line($"skip {proposal.PostId} -> {proposal.Network}: the post would be public (no draft exists)");
                continue;
            }

            // Real posts go out at once: no native schedule (it would make the post public later) and no runner wait.
            var local = proposal with { ScheduleAt = null, Native = false };
            if (!publish)
            {
                console.Line($"would send {proposal.PostId} -> {proposal.Network} ({(isPublic ? "PUBLIC" : "draft or private")})");
                continue;
            }

            Console.Write($"Send {proposal.PostId} to {proposal.Network} ({(isPublic ? "PUBLIC" : "draft or private")})? [y/N] ");
            if (string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
            {
                approved.Add(local);
            }
        }

        if (!publish || approved.Count == 0)
        {
            return 0;
        }

        var runner = new CampaignRunner(
            provider.GetRequiredService<IContentPublisher>(),
            provider.GetRequiredService<IContentPublishingStatusResolver>(),
            new PublishLedger(Path.Combine(work, "ledger.json")),
            clock,
            span => Task.Delay(span, ct),
            locator: null,
            console,
            new RunnerOptions { CampaignId = campaign.CampaignId, NonPublicOnly = true });
        await runner.RunAsync(approved, start, ct);
        console.Line($"Ledger: {Path.Combine(work, "ledger.json")}");
        return 0;
    }
}
