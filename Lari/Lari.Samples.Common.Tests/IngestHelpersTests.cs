using System.Text;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.Common.Tests;

public sealed class IngestHelpersTests
{
    [Fact(Timeout = 120000)]
    public async Task A_text_file_chunks_the_same_with_lf_and_crlf_line_endings()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions
        {
            EmbeddingGenerator = new BagOfWordsEmbeddingGenerator(),
            EmbeddingDimensions = BagOfWordsEmbeddingGenerator.Dimensions
        });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "in-memory-vector");
        // Two collections: once the line endings are normalized the two files are the same content, and a collection refuses a duplicate document.
        var lfCollection = await SampleIngest.CreateCollectionAsync(provider, "lines-lf", cancellationToken: ct);
        var crlfCollection = await SampleIngest.CreateCollectionAsync(provider, "lines-crlf", cancellationToken: ct);
        var text = string.Join("\n\n", Enumerable.Range(1, 12).Select(i => $"Paragraph {i} of the synthetic file with a few more words to fill space."));

        var chunking = new ChunkingOptions { MaxTokensPerChunk = 40 };
        var lf = (await SampleIngest.IngestAsync(provider, lfCollection, [new SampleFile("lf.txt", Encoding.UTF8.GetBytes(text))], chunking, cancellationToken: ct))[0];
        var crlf = (await SampleIngest.IngestAsync(provider, crlfCollection, [new SampleFile("crlf.txt", Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n", StringComparison.Ordinal)))], chunking, cancellationToken: ct))[0];

        Assert.True(lf.Succeeded && crlf.Succeeded);
        Assert.True(lf.ChunkCount > 1);
        Assert.Equal(lf.ChunkCount, crlf.ChunkCount);
    }

    [Fact(Timeout = 120000)]
    public async Task The_ingest_helper_names_an_archive_guard_refusal_and_a_size_limit_with_stable_codes()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions
        {
            EmbeddingGenerator = new BagOfWordsEmbeddingGenerator(),
            EmbeddingDimensions = BagOfWordsEmbeddingGenerator.Dimensions
        });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "in-memory-vector");
        var collection = await SampleIngest.CreateCollectionAsync(provider, "limits", cancellationToken: ct);
        await provider.GetRequiredService<IRagImportSettingsStore>()
            .UpsertAsync(RagImportSettings.CreateDefault(SampleHostDefaults.TenantId) with { MaxFileSizeMb = 1 }, ct);
        using var bomb = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(bomb, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = archive.CreateEntry("word/filler.bin", System.IO.Compression.CompressionLevel.SmallestSize).Open();
            entry.Write(new byte[4 * 1024 * 1024]);
        }

        var results = await SampleIngest.IngestAsync(
            provider,
            collection,
            [
                new SampleFile("bomb.docx", bomb.ToArray()),
                new SampleFile("big.txt", Encoding.UTF8.GetBytes(new string('a', (1024 * 1024) + 10))),
                new SampleFile("notes.exe", [1, 2, 3])
            ],
            cancellationToken: ct);

        Assert.Equal(["archive_rejected", "file_too_large", "unsupported_format"], results.Select(result => result.ErrorCode));
    }

    [Fact(Timeout = 120000)]
    public void The_capturing_log_provider_keeps_lines_at_or_above_its_level_and_ignores_the_rest()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var capture = new CapturingLogProvider(Microsoft.Extensions.Logging.LogLevel.Warning);
        var logger = capture.CreateLogger("Demo");

        Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, "quiet {Value}", 1);
        Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger, "loud {Value}", 2);
        Microsoft.Extensions.Logging.LoggerExtensions.LogError(logger, new InvalidOperationException("secret detail"), "failed");

        Assert.Equal(
            [new CapturedLog(Microsoft.Extensions.Logging.LogLevel.Warning, "Demo", "loud 2"), new CapturedLog(Microsoft.Extensions.Logging.LogLevel.Error, "Demo", "failed InvalidOperationException")],
            capture.Lines);
    }

    [Fact(Timeout = 120000)]
    public async Task The_scripted_request_helper_lists_the_tool_calls_of_the_current_turn_only()
    {
        var ct = TestContext.Current.CancellationToken;
        ScriptedRequest? request = null;
        var client = new ScriptedChatClient().WhenRequest(seen =>
        {
            request = seen;
            return ScriptStep.Text("seen");
        });
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "first question"),
            new(ChatRole.Assistant, [new FunctionCallContent("old", "search_old", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("old", "old result")]),
            new(ChatRole.User, "second question"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "search_new", new Dictionary<string, object?> { ["query"] = "q" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "new result")])
        };
        await client.GetResponseAsync(messages, cancellationToken: ct);

        var calls = request!.ToolCallsOfCurrentTurn();

        var call = Assert.Single(calls);
        Assert.Equal(new ScriptedToolCall("search_new", "{\"query\":\"q\"}", "new result"), call);
    }
}
