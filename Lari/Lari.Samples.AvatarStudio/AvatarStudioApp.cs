using System.Globalization;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.AvatarStudio;

/// <summary>One line of the cost table.</summary>
/// <param name="Operation">What was billed (<c>speech.character</c> or <c>avatar.second</c>).</param>
/// <param name="Provider">The provider that did the work.</param>
/// <param name="Units">The units billed.</param>
/// <param name="UnitCost">The price of one unit, in <paramref name="Currency"/>.</param>
/// <param name="Total">Units times unit cost.</param>
/// <param name="Currency">The currency.</param>
public sealed record CostLine(string Operation, string Provider, int Units, decimal UnitCost, decimal Total, string Currency);

/// <summary>What one run of the studio produced, for the smoke test.</summary>
/// <param name="OutputDirectory">Where the files were written.</param>
/// <param name="Backend">The offline clients (null in real mode).</param>
/// <param name="Files">The object keys stored, in order.</param>
/// <param name="Cost">The cost table.</param>
/// <param name="Ledger">The rows recorded in the generation usage store.</param>
/// <param name="Notes">Facts the run established, keyed by name.</param>
/// <param name="Completed">True when the avatar video was fetched; false when the poll cap stopped the run.</param>
public sealed record StudioResult(
    string OutputDirectory,
    OfflineMediaBackend? Backend,
    IReadOnlyList<string> Files,
    IReadOnlyList<CostLine> Cost,
    IReadOnlyList<GenerationUsageRecord> Ledger,
    IReadOnlyDictionary<string, string> Notes,
    bool Completed);

/// <summary>The scenario of the avatar studio, separated from <c>Main</c> so a test can run it.</summary>
public static class AvatarStudioApp
{
    /// <summary>Exit code when the poll cap stopped the run with a saved handle (run again with <c>--resume</c>).</summary>
    public const int ExitCapReached = 3;

    // Prices of the offline fake provider, in USD. A real price comes from your provider module's configuration.
    private const decimal SpeechUnitCost = 0.00002m;
    private const decimal AvatarUnitCost = 0.05m;
    private const string Currency = "USD";
    private const string User = "studio-user";

    /// <summary>The environment variables real mode reads.</summary>
    public static class Variables
    {
        /// <summary>ElevenLabs key (speech and voice design).</summary>
        public const string ElevenLabsKey = "ELEVENLABS_API_KEY";

        /// <summary>HeyGen key (talking avatar).</summary>
        public const string HeyGenKey = "HEYGEN_API_KEY";

        /// <summary>Address of an operator-hosted VoiceStudio service (cloning). No default.</summary>
        public const string VoiceStudioUrl = "LARI_SAMPLE_VOICESTUDIO_BASE_URL";

        /// <summary>A recording you own and have consent for; cloning in real mode needs it.</summary>
        public const string ConsentedAudio = "LARI_SAMPLE_CONSENTED_AUDIO";
    }

    /// <summary>Runs the studio and prints it. Returns 0, <see cref="ExitCapReached"/> or 2 (real mode refused or the avatar failed).</summary>
    /// <param name="args">
    /// <c>--out &lt;dir&gt;</c> (default <c>out/avatar-studio</c>), <c>--pick &lt;n&gt;</c> (voice preview, default 1), <c>--resume</c>,
    /// <c>--max-polls &lt;n&gt;</c> (default 10), <c>--consent &lt;file&gt;</c> (default <c>data/consent-example.json</c>), <c>--json</c>.
    /// </param>
    /// <param name="output">Where text goes.</param>
    /// <param name="mode">The run mode. Tests pass it explicitly.</param>
    /// <param name="readVariable">Environment lookup; tests substitute it.</param>
    /// <param name="delay">The wait between status checks; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> by default.</param>
    /// <param name="dataDirectory">The folder with the portrait, script and consent example; <c>data</c> next to the program by default.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        SampleMode mode,
        Func<string, string?>? readVariable = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        string? dataDirectory = null,
        CancellationToken cancellationToken = default)
        => (await RunWithResultAsync(args, output, mode, readVariable, delay, dataDirectory, cancellationToken)).ExitCode;

    /// <summary>Same as <see cref="RunAsync"/> and also returns what the run produced (null when real mode was refused).</summary>
    public static async Task<(int ExitCode, StudioResult? Result)> RunWithResultAsync(
        string[] args,
        TextWriter output,
        SampleMode mode,
        Func<string, string?>? readVariable = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        string? dataDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var console = new SampleConsole(args, output);
        console.Banner("Talking avatar and voice studio", mode);
        string? Option(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        var read = readVariable ?? (_ => null);
        var outDirectory = Path.GetFullPath(Option("--out") ?? Path.Combine("out", "avatar-studio"));
        dataDirectory ??= Path.Combine(AppContext.BaseDirectory, "data");
        var pick = int.TryParse(Option("--pick"), out var parsedPick) ? parsedPick : 1;
        var maxPolls = int.TryParse(Option("--max-polls"), out var parsedPolls) ? parsedPolls : 10;
        var consentPath = Option("--consent") ?? Path.Combine(dataDirectory, "consent-example.json");
        var resume = args.Contains("--resume", StringComparer.Ordinal);
        var clock = new ManualTimeProvider();
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);

        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:storage:local:RootPath"] = outDirectory })
            .Build();
        var options = new SampleOptions { TimeProvider = clock };
        // The sample bills with its own fixed rate card below; the automatic cost recording of the generation clients would
        // record each call a second time (and the offline fakes have no catalog price).
        options.Configuration["Lari:Billing:RecordGenerationUsage"] = "false";
        MediaNames names;
        OfflineMediaBackend? backend = null;
        if (mode.IsReal)
        {
            var real = RealMode.Prepare(console, output, mode, read, options);
            if (real is null)
            {
                return (2, null);
            }

            names = real;
        }
        else
        {
            // A new run starts with no offline provider jobs: the ids are deterministic, so a job left by an earlier run in the
            // same folder would answer as already finished. --resume keeps them.
            var providerState = Path.Combine(outDirectory, ".provider");
            if (!resume && Directory.Exists(providerState))
            {
                Directory.Delete(providerState, recursive: true);
            }

            backend = new OfflineMediaBackend(providerState);
            names = new MediaNames(OfflineMediaBackend.ModuleName, OfflineMediaBackend.ModuleName, OfflineMediaBackend.ModuleName, OfflineMediaBackend.ModuleName, OfflineMediaBackend.ModuleName);
            services.AddOfflineMedia(backend);
        }

        services.AddLariSampleHost(options);
        services.AddLariStorageLocal(configuration);
        if (mode.IsReal)
        {
            RealMode.Register(services);
        }

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, [.. names.EnabledModules, Lari.AI.Storage.Local.Infrastructure.LocalFileObjectStorage.ProviderNameValue]).ConfigureAwait(false);
        Directory.CreateDirectory(outDirectory);
        var tenant = SampleHostDefaults.TenantId;

        console.Step("Resolve the providers for the tenant");
        var speechClient = await provider.GetRequiredService<ISpeechSynthesisClientProvider>().GetClientAsync(names.Speech, tenant, cancellationToken)
            ?? throw new InvalidOperationException($"No speech client for '{names.Speech}'.");
        var designClient = await provider.GetRequiredService<IVoiceDesignClientProvider>().GetClientAsync(names.Design, tenant, cancellationToken)
            ?? throw new InvalidOperationException($"No voice design client for '{names.Design}'.");
        var cloningClient = await provider.GetRequiredService<IVoiceCloningClientProvider>().GetClientAsync(names.Cloning, tenant, cancellationToken);
        var avatarClient = await provider.GetRequiredService<ITalkingAvatarGenerationClientProvider>().GetClientAsync(names.Avatar, tenant, cancellationToken)
            ?? throw new InvalidOperationException($"No talking avatar client for '{names.Avatar}'.");
        console.Line($"speech: {names.Speech}; voice design: {names.Design}; voice cloning: {names.Cloning}; talking avatar: {names.Avatar}");
        console.Line("(resolved through the tenant-aware providers; the module is enabled for this tenant only)");
        if (avatarClient is not IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult> asyncAvatar)
        {
            console.Line("This avatar provider has no restartable job API; the example needs one.");
            return (2, null);
        }

        // The outputs go where the generated-media usage resolves for the tenant: a preference, else the host binding,
        // else the local provider, which is the only one this sample wires.
        var storage = await provider.GetRequiredService<Lari.AI.Storage.Application.IStorageUsageResolver>()
            .ResolveAsync(StorageUsages.GeneratedMedia, tenant, cancellationToken).ConfigureAwait(false);
        var files = new List<string>();
        var script = await File.ReadAllTextAsync(Path.Combine(dataDirectory, "script.txt"), cancellationToken).ConfigureAwait(false);
        script = script.Trim();
        string? voiceId = null;
        var speechProvider = names.Speech;
        int speechCharacters = 0;
        byte[]? audio = null;

        if (!resume)
        {
            console.Step("Design a voice (two steps: previews first, a voice only after a pick)");
            var design = await designClient.DesignAsync(
                new VoiceDesignRequest("A warm, calm narrator.", PreviewText: "Hello from the studio."), cancellationToken);
            console.Line($"previews: {string.Join(", ", design.Previews.Select(p => p.GeneratedVoiceId))} (nothing is stored yet)");
            if (backend is not null)
            {
                console.Line($"voices created before the pick: {backend.Design.CreateCalls}");
                notes["createCallsBeforePick"] = backend.Design.CreateCalls.ToString(CultureInfo.InvariantCulture);
            }

            var chosen = design.Previews[Math.Clamp(pick, 1, design.Previews.Count) - 1];
            var created = await designClient.CreateVoiceAsync(
                new VoiceCreationRequest("Studio narrator", "A warm, calm narrator.", chosen.GeneratedVoiceId), cancellationToken);
            voiceId = created.ExternalVoiceId;
            console.Line($"picked {chosen.GeneratedVoiceId}; voice profile id: {voiceId}");
            notes["voiceId"] = voiceId;

            console.Step("Clone a voice only with a valid consent record");
            await CloneAsync(console, cloningClient, backend, consentPath, clock, mode, read, notes, cancellationToken);

            console.Step("Speak the script");
            var speech = await speechClient.SynthesizeAsync(new SpeechSynthesisRequest(script, VoiceProfileId: voiceId), cancellationToken);
            audio = speech.Content ?? throw new InvalidOperationException("The speech provider returned no audio bytes.");
            speechCharacters = (int)(speech.Usage?.Characters ?? script.Length);
            speechProvider = speech.ProviderName;
            files.Add(await StoreAsync(storage, "speech.wav", audio, speech.ContentType, cancellationToken));
            console.Line($"speech: {script.Length} characters, {audio.Length} bytes of {speech.ContentType}, saved as speech.wav");
        }
        else
        {
            console.Step("Resume");
            console.Line("resuming from handle.json: no design, cloning or speech call is repeated");
        }

        console.Step("Talking avatar: validate, submit once, poll, fetch");
        var portrait = await File.ReadAllBytesAsync(Path.Combine(dataDirectory, "portrait.png"), cancellationToken).ConfigureAwait(false);
        var handlePath = Path.Combine(outDirectory, "handle.json");
        var gate = TalkingAvatarGenerationRequestValidator.Validate(new TalkingAvatarGenerationRequest(
            Image: portrait, ImageContentType: "image/png", ImageUri: "https://example.test/portrait.png",
            Audio: audio ?? FakeMedia.SilentWav(), AudioContentType: FakeMedia.WavContentType));
        console.Line($"two visual sources are rejected before any provider call: {gate}");
        notes["twoSources"] = gate ?? "accepted";

        var request = new TalkingAvatarGenerationRequest(
            Image: portrait, ImageContentType: "image/png",
            Audio: audio ?? FakeMedia.SilentWav(), AudioContentType: FakeMedia.WavContentType,
            DurationSeconds: mode.IsReal ? 15 : null, GenerateCaptions: true);
        var invalid = TalkingAvatarGenerationRequestValidator.Validate(request);
        if (invalid is not null)
        {
            throw new InvalidOperationException(invalid);
        }

        var budgets = provider.GetRequiredService<IBudgetService>();
        var attempt = ReadAttempt(handlePath) ?? new Attempt("avatar-attempt-1", null);
        GenerationJobHandle handle;
        GenerationBudgetReservation? reservation = null;
        if (resume)
        {
            handle = attempt.Handle ?? throw new InvalidOperationException("There is no saved handle to resume from.");
            console.Line($"attempt {attempt.AttemptId}: using the saved handle (job {handle.ProviderRequestId})");
        }
        else
        {
            await provider.GetRequiredService<IBudgetStore>().UpsertAsync(
                new LariBudget(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), tenant, null, BudgetLimitType.Currency, 5m,
                    BudgetPeriod.Lifetime, 0.8m, Currency: Currency),
                cancellationToken);
            var projected = AvatarUnitCost * 10;
            reservation = await budgets.ReserveGenerationCostAsync(tenant, User, null, projected, Currency, cancellationToken);
            console.Line($"reserved {projected.ToString("0.00", CultureInfo.InvariantCulture)} {Currency} of the generation budget before the first paid call");

            var key = $"avatar:{attempt.AttemptId}";
            handle = await asyncAvatar.SubmitAsync(request, key, cancellationToken);
            WriteAttempt(handlePath, attempt with { IdempotencyKey = key, Handle = handle });
            var again = await asyncAvatar.SubmitAsync(request, key, cancellationToken);
            console.Line($"attempt {attempt.AttemptId} submitted with idempotency key {key}; a retry with the same key got the same job: {(again.ProviderRequestId == handle.ProviderRequestId ? "yes" : "no")}");
            notes["retrySameJob"] = (again.ProviderRequestId == handle.ProviderRequestId).ToString();
            console.Line("the handle was saved to handle.json (its provider data is never printed)");
        }

        var policy = new PollPolicy(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), maxPolls);
        var runner = new PollingRunner(delay);
        var outcome = await runner.RunAsync(
            asyncAvatar, handle, policy,
            (n, status) => console.Line($"  check {n}: {status.State}{(status.Note is null ? string.Empty : $" ({status.Note})")}"),
            cancellationToken);
        console.Line($"waits between checks: {(outcome.Waits.Count == 0 ? "none" : string.Join(", ", outcome.Waits.Select(w => $"{w.TotalMilliseconds:0} ms")))}");
        notes["checks"] = outcome.Attempts.ToString(CultureInfo.InvariantCulture);
        if (outcome.CapReached)
        {
            console.Line($"stopped after {outcome.Attempts} checks (the cap); the job keeps running at the provider.");
            console.Line("the handle is in handle.json: run again with --resume to finish without paying for a second job");
            if (reservation is not null)
            {
                await budgets.ReleaseGenerationReservationAsync(reservation, cancellationToken);
            }

            console.WriteResults();
            return (ExitCapReached, new StudioResult(outDirectory, backend, files, [], [], notes, false));
        }

        if (outcome.Failed)
        {
            console.Line($"the provider reported the job failed ({outcome.Final.FailureCode}).");
            return (2, new StudioResult(outDirectory, backend, files, [], [], notes, false));
        }

        var result = await asyncAvatar.GetResultAsync(handle, cancellationToken);
        var video = result.Video;
        files.Add(await StoreAsync(storage, "avatar.mp4", video.Content, video.ContentType, cancellationToken));
        if (video.Subtitle is not null)
        {
            files.Add(await StoreAsync(storage, "avatar.srt", video.Subtitle, video.SubtitleContentType ?? "text/plain", cancellationToken));
        }

        if (video.Thumbnail is not null)
        {
            files.Add(await StoreAsync(storage, "avatar.png", video.Thumbnail, video.ThumbnailContentType ?? "image/png", cancellationToken));
        }

        console.Line($"saved: {string.Join(", ", files.Select(f => f).Where(f => f.StartsWith("avatar", StringComparison.Ordinal)))}");

        console.Step("Usage and cost");
        var cost = new List<CostLine>();
        var ledger = provider.GetRequiredService<IGenerationUsageStore>();
        var calculator = provider.GetRequiredService<IGenerationCostCalculator>();
        if (!resume)
        {
            cost.Add(await RecordAsync(ledger, calculator, tenant, "speech.character", speechProvider, speechCharacters, SpeechUnitCost, "speech", clock, cancellationToken));
        }

        // Usage is read once per call (the call-level usage), never summed across the items of a result.
        var avatarSeconds = (int)Math.Ceiling(video.Usage?.DurationSeconds ?? video.DurationSeconds);
        cost.Add(await RecordAsync(ledger, calculator, tenant, "avatar.second", result.ProviderName, avatarSeconds, AvatarUnitCost, $"avatar:{attempt.AttemptId}", clock, cancellationToken));
        if (reservation is not null)
        {
            await budgets.ReleaseGenerationReservationAsync(reservation, cancellationToken);
            console.Line("the budget reservation was released after the usage was recorded");
        }

        console.Table(
            "cost",
            ["operation", "provider", "units", "unit cost", "total"],
            cost.Select(line => (IReadOnlyList<string>)
            [
                line.Operation, line.Provider, line.Units.ToString(CultureInfo.InvariantCulture),
                line.UnitCost.ToString("0.00000", CultureInfo.InvariantCulture), $"{line.Total.ToString("0.00000", CultureInfo.InvariantCulture)} {line.Currency}"
            ]).ToList());
        console.Line($"total: {cost.Sum(l => l.Total).ToString("0.00000", CultureInfo.InvariantCulture)} {Currency} (one ledger row per provider call)");
        var rows = await ledger.ListAsync(tenant, cancellationToken: cancellationToken);
        console.Line($"ledger rows recorded: {rows.Count}");

        console.Line("handle.json holds provider data (it can contain signed URLs): keep it private and delete it when the job is done");
        console.WriteResults();
        return (0, new StudioResult(outDirectory, backend, files, cost, rows, notes, true));
    }

    private static async Task CloneAsync(
        SampleConsole console, IVoiceCloningClient? cloning, OfflineMediaBackend? backend, string consentPath,
        ManualTimeProvider clock, SampleMode mode, Func<string, string?> read, Dictionary<string, string> notes, CancellationToken cancellationToken)
    {
        if (cloning is null)
        {
            console.Line("no voice cloning provider is configured; skipped");
            return;
        }

        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var refused = ConsentGate.Evaluate(null, today);
        console.Line($"without a record: refused ({refused.Reason})");
        console.Line($"clone calls at the provider after the refusal: {backend?.Cloning.CloneCalls.ToString(CultureInfo.InvariantCulture) ?? "0"}");
        notes["refusal"] = refused.Reason;
        notes["cloneCallsAfterRefusal"] = backend?.Cloning.CloneCalls.ToString(CultureInfo.InvariantCulture) ?? "0";

        var decision = ConsentGate.Evaluate(consentPath, today);
        if (!decision.Allowed)
        {
            console.Line($"with the record you supplied: refused ({decision.Reason})");
            notes["consent"] = decision.Reason;
            return;
        }

        console.Line($"with the record: accepted (speaker '{decision.Record!.Speaker}', scope {string.Join(", ", decision.Record.Scope)})");
        byte[] reference;
        if (mode.IsReal)
        {
            var audioPath = read(Variables.ConsentedAudio);
            if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            {
                console.Line($"real mode clones only a recording you own: set {Variables.ConsentedAudio} to its path; skipped");
                return;
            }

            reference = await File.ReadAllBytesAsync(audioPath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            reference = FakeMedia.SilentWav();
        }

        var cloned = await ConsentGate.CloneIfConsentedAsync(
            cloning, decision, new VoiceCloningRequest("Consented speaker", reference, FakeMedia.WavContentType, "reference.wav"), cancellationToken);
        console.Line($"cloned voice profile: {cloned!.VoiceProfileId}");
        var saved = await cloning.ListProfilesAsync(cancellationToken);
        console.Line($"profiles the provider holds: {saved.Count} (ListProfilesAsync; delete them under your retention policy)");
        notes["consent"] = "accepted";
        notes["clonedVoiceId"] = cloned.VoiceProfileId;
        notes["profiles"] = saved.Count.ToString(CultureInfo.InvariantCulture);
    }

    private static async Task<CostLine> RecordAsync(
        IGenerationUsageStore ledger, IGenerationCostCalculator calculator, string tenant, string operation, string provider,
        int units, decimal unitCost, string idempotencyKey, ManualTimeProvider clock, CancellationToken cancellationToken)
    {
        var item = calculator.Calculate(provider, units, new GenerationPricing(operation, unitCost, Currency));
        await ledger.RecordAsync(
            new GenerationUsageRecord(Guid.NewGuid(), tenant, item, User, Timestamp: clock.GetUtcNow(), IdempotencyKey: idempotencyKey),
            cancellationToken);
        return new CostLine(operation, provider, units, unitCost, item.TotalCost, Currency);
    }

    private static async Task<string> StoreAsync(IObjectStorage storage, string key, byte[] content, string contentType, CancellationToken cancellationToken)
    {
        var stored = await storage.PutAsync(new StoredObject(key, content, contentType, content.Length, key), cancellationToken);
        return stored;
    }

    private sealed record Attempt(string AttemptId, string? IdempotencyKey, GenerationJobHandle? Handle = null);

    private static Attempt? ReadAttempt(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var handle = root.GetProperty("handle");
        var data = handle.TryGetProperty("providerData", out var providerData) && providerData.ValueKind == JsonValueKind.Object
            ? providerData.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty)
            : null;
        return new Attempt(
            root.GetProperty("attemptId").GetString()!,
            root.GetProperty("idempotencyKey").GetString(),
            new GenerationJobHandle(
                handle.GetProperty("providerRequestId").GetString()!,
                handle.GetProperty("providerName").GetString()!,
                handle.TryGetProperty("modelId", out var model) ? model.GetString() : null,
                data));
    }

    private static void WriteAttempt(string path, Attempt attempt)
    {
        var handle = attempt.Handle!;
        File.WriteAllText(path, JsonSerializer.Serialize(
            new
            {
                attemptId = attempt.AttemptId,
                idempotencyKey = attempt.IdempotencyKey,
                handle = new { providerRequestId = handle.ProviderRequestId, providerName = handle.ProviderName, modelId = handle.ModelId, providerData = handle.ProviderData }
            },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
