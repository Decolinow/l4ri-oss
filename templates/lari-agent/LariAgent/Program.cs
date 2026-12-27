using LariAgent;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Runtime.Providers.Recording;
using Microsoft.Extensions.AI;

// With ANTHROPIC_API_KEY the agent talks to the model; without it, it replays recordings/sum.jsonl.
// Set LARI_RECORD=<file> to record a real conversation (secrets are masked), then replay it in a test.
var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
var options = new AnthropicOptions { ApiKey = apiKey ?? string.Empty };
IChatClient client = string.IsNullOrWhiteSpace(apiKey)
    ? new ReplayChatClient(Path.Combine(AppContext.BaseDirectory, "recordings", "sum.jsonl"))
    : new AnthropicChatClient(options);
if (Environment.GetEnvironmentVariable("LARI_RECORD") is { Length: > 0 } recording)
{
    client = new RecordingChatClient(client, recording);
}

using (client)
{
    var host = await AgentHost.CreateAsync(client, options.Model);
    var input = args.Length > 0 ? string.Join(' ', args) : "What is 2 + 3?";
    var (answer, _) = await host.AskAsync(input, CancellationToken.None);
    Console.WriteLine(answer);
}
