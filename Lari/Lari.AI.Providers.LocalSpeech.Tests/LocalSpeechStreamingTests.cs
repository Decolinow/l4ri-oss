using System.Net.WebSockets;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.LocalSpeech.Tests;

public sealed class LocalSpeechStreamingTests
{
    private const string Ready = """{"type":"ready","sampleRate":16000,"maxSeconds":180}""";

    private static async Task<IStreamingTranscriptionSession> OpenAsync(FakeVoiceServer server)
    {
        var services = new ServiceCollection();
        services.AddLocalSpeech();
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IStreamingTranscriptionClientFactory>()
            .CreateClient("local-speech", new Dictionary<string, string> { ["BaseUrl"] = server.BaseUrl });
        return await client.OpenAsync(new StreamingTranscriptionRequest { LanguageCode = "pt" });
    }

    [Fact]
    public async Task ASession_SendsAudioAndReadsPartialAndFinalResults()
    {
        await using var server = new FakeVoiceServer();
        server.Run(async socket =>
        {
            while (await server.ReceiveCommandAsync(socket) is { } command)
            {
                if (command.Contains("\"start\"", StringComparison.Ordinal))
                {
                    await FakeVoiceServer.SendAsync(socket, Ready);
                }
                else
                {
                    await FakeVoiceServer.SendAsync(socket, """{"type":"partial","text":"bom","stable":"","audioMs":500}""");
                    await FakeVoiceServer.SendAsync(socket, """{"type":"final","text":"Bom dia.","language":"pt","confidence":0.9,"durationMs":1000}""");
                }
            }

            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        });
        await using var session = await OpenAsync(server);

        await session.SendAsync(new byte[32000]);
        await session.CompleteAsync();
        var updates = new List<TranscriptionUpdate>();
        await foreach (var update in session.ReadUpdatesAsync())
        {
            updates.Add(update);
        }

        Assert.Equal(["bom", "Bom dia."], updates.Select(u => u.Text));
        Assert.Equal([false, true], updates.Select(u => u.IsFinal));
        Assert.Equal(1.0, updates[1].EndSeconds);
        Assert.Equal(32000, server.AudioBytes);
        Assert.Equal(["""{"type":"start","partials":true,"language":"pt"}""", """{"type":"end"}"""], server.Commands);
    }

    [Fact]
    public async Task AnErrorFromTheService_FailsTheReader()
    {
        await using var server = new FakeVoiceServer();
        server.Run(async socket =>
        {
            await server.ReceiveCommandAsync(socket);
            await FakeVoiceServer.SendAsync(socket, Ready);
            await FakeVoiceServer.SendAsync(socket, """{"type":"error","code":"audio_too_long","message":"Too long."}""");
        });
        await using var session = await OpenAsync(server);

        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in session.ReadUpdatesAsync())
            {
            }
        });

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
    }
}
