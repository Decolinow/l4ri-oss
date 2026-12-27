using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;

namespace Lari.AI.Runtime.Voice;

/// <summary>Runs ffmpeg with the arguments and returns its exit code and standard output.</summary>
/// <param name="arguments">The arguments, one per item.</param>
/// <param name="cancellationToken">Stops the process.</param>
public delegate Task<(int ExitCode, byte[] Output)> FfmpegRunner(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

/// <summary>
/// <see cref="IVoiceAudioConverter"/> over an installed ffmpeg. Audio that already is 16 kHz mono 16-bit WAV is used as it is,
/// without ffmpeg. The media type chooses the demuxer and only local files can be read, so the bytes cannot make ffmpeg
/// open anything else.
/// </summary>
public sealed class FfmpegVoiceAudioConverter : IVoiceAudioConverter
{
    private const int BytesPerSecond = VoiceAudio.StreamingSampleRate * VoiceAudio.StreamingChannels * VoiceAudio.StreamingBitsPerSample / 8;
    private const int HeaderBytes = 44;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static readonly Dictionary<string, string> Demuxers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/webm"] = "webm",
        ["audio/mp4"] = "mp4",
        ["audio/m4a"] = "mp4",
        ["audio/x-m4a"] = "mp4",
        ["audio/aac"] = "aac",
        ["audio/ogg"] = "ogg",
        ["audio/opus"] = "ogg",
        ["audio/mpeg"] = "mp3",
        ["audio/mp3"] = "mp3",
        ["audio/wav"] = "wav",
        ["audio/x-wav"] = "wav",
        ["audio/wave"] = "wav",
    };

    private readonly FfmpegRunner _run;
    private readonly SemaphoreSlim _slots = new(Math.Max(2, Environment.ProcessorCount / 2));

    /// <summary>Creates the converter over the ffmpeg at <paramref name="ffmpegPath"/>.</summary>
    public FfmpegVoiceAudioConverter(string ffmpegPath = "ffmpeg")
        : this((arguments, cancellationToken) => RunAsync(ffmpegPath, arguments, cancellationToken))
    {
    }

    /// <summary>Creates the converter over a runner, for tests and hosts that start ffmpeg their own way.</summary>
    public FfmpegVoiceAudioConverter(FfmpegRunner run)
    {
        ArgumentNullException.ThrowIfNull(run);
        _run = run;
    }

    /// <summary>The media type without parameters, in lower case.</summary>
    public static string BaseType(string? contentType)
        => (contentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();

    /// <inheritdoc />
    public async Task<PreparedVoiceAudio> ConvertAsync(byte[] audio, string contentType, int maxSeconds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSeconds, 1);
        if (!Demuxers.TryGetValue(BaseType(contentType), out var demuxer))
        {
            throw new VoiceRefusedException(VoiceRefusalReason.UnsupportedFormat, "This audio format is not accepted. Send webm, mp4, ogg, mp3 or wav.");
        }

        // A native file longer than the ceiling is not cut: its real length is reported and the caller refuses it.
        if (demuxer == "wav" && TryReadNativeWave(audio) is { } native)
        {
            return new PreparedVoiceAudio(audio, (double)native / BytesPerSecond);
        }

        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        // A file, not a pipe: an mp4 recording may keep its index at the end.
        var input = Path.Combine(Path.GetTempPath(), $"lari-voice-{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(input, audio, cancellationToken).ConfigureAwait(false);
            var (exitCode, pcm) = await _run(
                [
                    "-nostdin", "-hide_banner", "-loglevel", "error",
                    "-protocol_whitelist", "file,pipe",
                    "-f", demuxer, "-i", input,
                    "-t", maxSeconds.ToString(CultureInfo.InvariantCulture),
                    "-vn", "-ac", "1", "-ar", "16000", "-acodec", "pcm_s16le", "-f", "s16le", "pipe:1",
                ],
                cancellationToken).ConfigureAwait(false);
            if (exitCode != 0 || pcm.Length == 0)
            {
                throw Unreadable();
            }

            return new PreparedVoiceAudio(ToWave(pcm), (double)pcm.Length / BytesPerSecond);
        }
        finally
        {
            File.Delete(input);
            _slots.Release();
        }
    }

    private static VoiceRefusedException Unreadable()
        => new(VoiceRefusalReason.UnreadableAudio, "The audio could not be read. Record it again.");

    private static byte[] ToWave(byte[] pcm)
    {
        var wave = new byte[HeaderBytes + pcm.Length];
        var header = wave.AsSpan(0, HeaderBytes);
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], HeaderBytes - 8 + pcm.Length);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], VoiceAudio.StreamingChannels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], VoiceAudio.StreamingSampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], BytesPerSecond);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], VoiceAudio.StreamingBitsPerSample / 8);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], VoiceAudio.StreamingBitsPerSample);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], pcm.Length);
        pcm.CopyTo(wave, HeaderBytes);
        return wave;
    }

    // The data length of a WAV that already has the target format; null for anything else, which then goes through ffmpeg.
    private static long? TryReadNativeWave(byte[] audio)
    {
        var bytes = audio.AsSpan();
        if (bytes.Length < HeaderBytes || !bytes.StartsWith("RIFF"u8) || !bytes[8..12].SequenceEqual("WAVE"u8))
        {
            return null;
        }

        var native = false;
        for (long offset = 12; offset + 8 <= bytes.Length;)
        {
            var chunk = bytes[(int)offset..];
            long size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunk.StartsWith("fmt "u8) && size >= 16 && chunk.Length >= 24)
            {
                native = BinaryPrimitives.ReadInt16LittleEndian(chunk[8..]) == 1
                    && BinaryPrimitives.ReadInt16LittleEndian(chunk[10..]) == VoiceAudio.StreamingChannels
                    && BinaryPrimitives.ReadInt32LittleEndian(chunk[12..]) == VoiceAudio.StreamingSampleRate
                    && BinaryPrimitives.ReadInt16LittleEndian(chunk[22..]) == VoiceAudio.StreamingBitsPerSample;
            }
            else if (chunk.StartsWith("data"u8))
            {
                // The bytes really present count: a header that declares less or more goes through ffmpeg.
                var present = bytes.Length - offset - 8;
                return native && size == present && present > 0 ? present : null;
            }

            offset += 8 + size + (size % 2);
        }

        return null;
    }

    private static async Task<(int ExitCode, byte[] Output)> RunAsync(string path, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception("ffmpeg did not start.");
        }
        catch (Win32Exception exception)
        {
            throw new VoiceRefusedException(VoiceRefusalReason.EngineUnavailable, "Audio cannot be converted on this server.", exception);
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            try
            {
                using var output = new MemoryStream();
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                await process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token).ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                return (process.ExitCode, output.ToArray());
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                throw Unreadable();
            }
        }
    }
}
