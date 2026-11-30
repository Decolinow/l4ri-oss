namespace Lari.Samples.EventStreaming.Consumer;

/// <summary>The command-line behavior of the stand-alone consumer, separated from <c>Main</c> so a test can drive it.</summary>
public static class ConsumerApp
{
    /// <summary>The environment variable that holds the access token for the <c>hub</c> command.</summary>
    public const string TokenVariable = "LARI_SAMPLE_ACCESS_TOKEN";

    /// <summary>Runs the <c>hub</c> or <c>file</c> command. Returns 0 on success, 2 on a usage error.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, Func<string, string?> readVariable, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(readVariable);
        var command = args.Length > 0 ? args[0] : string.Empty;
        string? Option(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();

        if (command == "file" && Option("--path") is { } path)
        {
            foreach (var run in JsonlConsumer.Consume(JsonlConsumer.ReadRecords(path)))
            {
                output.WriteLine($"run {run.RunId}: {run.Events.Count} events, {run.DuplicatesDropped} duplicate(s) dropped, topics: {string.Join(", ", run.Topics)}");
                foreach (var evt in run.Events)
                {
                    output.WriteLine($"  {evt.Sequence,3} {evt.Type}");
                }
            }

            return 0;
        }

        if (command == "hub" && Option("--url") is { } url && Guid.TryParse(Option("--run"), out var runId))
        {
            var token = readVariable(TokenVariable);
            if (string.IsNullOrWhiteSpace(token))
            {
                output.WriteLine($"Set {TokenVariable} for this terminal first (never pass a token on the command line).");
                return 2;
            }

            long? after = long.TryParse(Option("--after"), out var parsed) ? parsed : null;
            await using var client = await HubClient.ConnectAsync(
                new Uri(url), token, evt => output.WriteLine($"{evt.Sequence,3} {evt.Type}"), cancellationToken: cancellationToken);
            await client.InvokeAsync("SubscribeRun", [runId, after], cancellationToken);
            return 0;
        }

        output.WriteLine("Usage: hub --url <hub address> --run <run id> [--after <sequence>]   |   file --path <records.jsonl>");
        return 2;
    }
}
