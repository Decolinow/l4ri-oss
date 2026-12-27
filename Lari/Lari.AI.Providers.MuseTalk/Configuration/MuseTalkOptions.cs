namespace Lari.AI.Providers.MuseTalk.Configuration;

/// <summary>Host and tenant limits for the local MuseTalk 1.5 service.</summary>
public sealed class MuseTalkOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: <c>http://127.0.0.1:8091</c>, the loopback endpoint of the local service.</summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:8091";
    /// <summary>Default <see cref="ModelId"/>: <c>musetalk-1.5</c>.</summary>
    public const string DefaultModelId = "musetalk-1.5";

    /// <summary>Lowest frame rate the service accepts.</summary>
    public const int MinFramesPerSecond = 15;
    /// <summary>Highest frame rate the service accepts.</summary>
    public const int MaxFramesPerSecond = 30;

    /// <summary>Operator-owned WSL2 FastAPI endpoint. Tenant module configuration cannot override this address.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>Optional host-owned bearer token shared with the WSL2 service.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Timeout in seconds of one HTTP call to the service (submit, status, result or cancel) and, divided by the poll interval, the number of status checks of the synchronous call. Default 3600. Host key <c>Modules:musetalk-media:TimeoutSeconds</c>; a tenant module parameter of the same name overrides it. Positive values only.</summary>
    public int TimeoutSeconds { get; set; } = 3600;
    /// <summary>Seconds between two status checks of the synchronous call; at least 1 is used. Default 3. Host key <c>Modules:musetalk-media:PollIntervalSeconds</c>; a tenant value overrides it. Positive values only.</summary>
    public int PollIntervalSeconds { get; set; } = 3;
    /// <summary>Longest output a request may ask for, in seconds; a request <c>DurationSeconds</c> must be from 1 to this value. Default 30 (the 4 GB GPU profile). Host key <c>Modules:musetalk-media:MaxDurationSeconds</c>; a tenant value overrides it. Positive values only.</summary>
    public int MaxDurationSeconds { get; set; } = 30;
    /// <summary>Frames per second sent as <c>fps</c> with every job, used by the service when the reference is a still image. Default 25; from <see cref="MinFramesPerSecond"/> to <see cref="MaxFramesPerSecond"/>, another value is refused at submission. Host key <c>Modules:musetalk-media:FramesPerSecond</c>; a tenant value overrides it.</summary>
    public int FramesPerSecond { get; set; } = 25;
    /// <summary>Largest single input (image, video or audio) and largest combined size of the reference and the audio, in bytes. Default 100,000,000. Set by the host only (<c>Modules:musetalk-media:MaxInputBytes</c>); a tenant cannot change it.</summary>
    public long MaxInputBytes { get; set; } = 100_000_000;
    /// <summary>Largest result video accepted, in bytes, checked against the declared length and the bytes read. Default 500,000,000. Set by the host only (<c>Modules:musetalk-media:MaxResultBytes</c>); a tenant cannot change it.</summary>
    public long MaxResultBytes { get; set; } = 500_000_000;
    /// <summary>Model id sent as <c>model_id</c> and reported in the handle and result. Default <see cref="DefaultModelId"/>. Not configurable through the module parameters.</summary>
    public string ModelId { get; set; } = DefaultModelId;
}
