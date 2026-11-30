using Lari.Samples.Common;

namespace Lari.Samples.SocialPublisher;

/// <summary>Entry point of the sample: the offline pipeline by default; real mode only on explicit opt-in and never public by default.</summary>
public static class SocialPublisherApp
{
    /// <summary>Runs the sample. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken)
    {
        var console = new SampleConsole(args, output);
        console.Banner("Social publishing pipeline", mode);
        if (mode.IsReal)
        {
            return await RealMode.RunAsync(args, console, output, mode, cancellationToken);
        }

        var campaign = Campaign.Load();
        await using var harness = await SocialHarness.StartAsync(campaign, cancellationToken);
        await SocialScenario.RunAsync(harness, campaign, console, Approver(args), cancellationToken);
        console.WriteResults();
        return 0;
    }

    /// <summary>Offline approval: every proposal, unless <c>--approve-each</c> asks on the console.</summary>
    public static Func<PostProposal, bool> Approver(string[] args)
        => args.Contains("--approve-each", StringComparer.Ordinal)
            ? proposal =>
            {
                Console.Write($"Publish {proposal.PostId} to {proposal.Network}? [y/N] ");
                return string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase);
            }
            : _ => true;
}
