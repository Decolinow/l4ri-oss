using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Channels.Telegram;

/// <summary>A voice note or audio file of an update, not yet downloaded.</summary>
/// <param name="FileId">What <c>getFile</c> takes.</param>
/// <param name="MimeType">The media type Telegram declares.</param>
/// <param name="DurationSeconds">The declared length, when declared.</param>
/// <param name="SizeBytes">The declared size, when declared.</param>
/// <param name="FileName">The name of an audio file; a voice note has none.</param>
public sealed record TelegramAudio(string FileId, string MimeType, long? DurationSeconds, long? SizeBytes, string? FileName);

/// <summary>Joins the spoken sentences of a reply into the one OGG/Opus file a voice note takes, with ffmpeg.</summary>
public class TelegramVoiceNoteEncoder
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>The voice note of the segments, in order. A single OGG segment is used as it is.</summary>
    /// <exception cref="InvalidOperationException">ffmpeg is missing or failed, or a segment has an unknown format.</exception>
    public virtual async Task<ReadOnlyMemory<byte>> EncodeAsync(
        IReadOnlyList<VoiceReplySegment> segments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentOutOfRangeException.ThrowIfZero(segments.Count);
        if (segments.Count == 1 && Demuxer(segments[0].ContentType) == "ogg")
        {
            return segments[0].Audio;
        }

        var directory = Directory.CreateTempSubdirectory("lari-telegram-voice-");
        try
        {
            var arguments = new List<string> { "-nostdin", "-hide_banner", "-loglevel", "error" };
            for (var index = 0; index < segments.Count; index++)
            {
                var path = Path.Combine(directory.FullName, index.ToString(CultureInfo.InvariantCulture));
                await File.WriteAllBytesAsync(path, segments[index].Audio.ToArray(), cancellationToken);
                arguments.AddRange(["-protocol_whitelist", "file,pipe", "-f", Demuxer(segments[index].ContentType), "-i", path]);
            }

            arguments.AddRange(
            [
                "-filter_complex", string.Create(CultureInfo.InvariantCulture, $"concat=n={segments.Count}:v=0:a=1"),
                "-ac", "1", "-c:a", "libopus", "-f", "ogg", "pipe:1"
            ]);
            return await RunAsync(arguments, cancellationToken);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Demuxer(string contentType)
        => contentType.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "audio/ogg" or "audio/opus" => "ogg",
            "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
            "audio/mpeg" or "audio/mp3" => "mp3",
            _ => throw new InvalidOperationException("The speech engine returned an audio format that cannot be sent.")
        };

    private static async Task<byte[]> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start.");
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException("ffmpeg is not installed on this server.", exception);
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            try
            {
                using var output = new MemoryStream();
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
                await errors;
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 && output.Length > 0
                    ? output.ToArray()
                    : throw new InvalidOperationException("ffmpeg could not encode the voice note.");
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("ffmpeg took too long to encode the voice note.");
            }
        }
    }
}

// What the sender of an audio is told.
internal static class TelegramVoiceMessages
{
    public const string Unavailable = "Ainda não consigo ouvir áudios. Escreva a mensagem.";
    public const string NotDownloaded = "Não consegui baixar o áudio. Envie de novo ou escreva a mensagem.";
    public const string NoSpeech = "Não entendi o áudio. Grave de novo ou escreva a mensagem.";
    public const string NotSpoken = "Não consegui gerar o áudio da resposta; o texto está na mensagem.";
    public const string RestNotRead = "Parte não lida: o texto completo está na mensagem.";

    public static string TooLong(long seconds)
        => string.Create(CultureInfo.InvariantCulture, $"O áudio passa do limite de {seconds} segundos. Envie um mais curto.");

    public static string TooLarge(long bytes)
        => string.Create(CultureInfo.InvariantCulture, $"O áudio passa do limite de {bytes / (1024 * 1024)} MB. Envie um menor.");

    public static string Refused(VoiceRefusedException refused) => refused.Reason switch
    {
        VoiceRefusalReason.AudioTooLong when refused.Limit is { } seconds => TooLong(seconds),
        VoiceRefusalReason.AudioTooLarge when refused.Limit is { } bytes => TooLarge(bytes),
        VoiceRefusalReason.DailyMinutesExhausted => string.Create(
            CultureInfo.InvariantCulture, $"O limite de {refused.Limit} minutos de voz por dia acabou. Escreva a mensagem."),
        VoiceRefusalReason.UnsupportedFormat or VoiceRefusalReason.UnreadableAudio =>
            "Não consegui ler esse áudio. Grave de novo ou escreva a mensagem.",
        _ => "A transcrição de voz não está disponível agora. Escreva a mensagem."
    };
}
