using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Runs.Application;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The retention settings in force, read from the options instances the runtime registered (never from raw configuration keys), so
/// the screen shows what the host does and a changed option changes the row. A row appears only for a setting the host has.
/// </summary>
public sealed class RetentionStatusContributor(
    RuntimeToolRetentionOptions? tools = null,
    RunArtifactCleanupOptions? artifacts = null,
    ChatInputOptions? chatInput = null,
    RunStepStoreCleanupOptions? runSteps = null,
    BackgroundActionOptions? backgroundActions = null,
    IEnumerable<IRetentionSettingSource>? modules = null) : ISystemStatusContributor
{
    /// <summary>The key of this contributor's section (<c>retention</c>) in the status answer.</summary>
    public const string SectionKey = "retention";

    /// <inheritdoc/>
    public string Key => SectionKey;

    /// <inheritdoc/>
    /// <remarks>Host scope.</remarks>
    public StatusScope Scope => StatusScope.Host;

    /// <inheritdoc/>
    /// <remarks>Always <c>ok</c>; the data is a list of <see cref="SystemStatusRetentionRow"/>, one per option instance the host registered.</remarks>
    public ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken)
    {
        var rows = new List<SystemStatusRetentionRow>();
        if (tools is not null)
        {
            rows.Add(Row("upload-files", "Uploaded agent files", tools.UploadRetention, "Runtime:Tools:UploadRetentionHours"));
            rows.Add(Row("tool-output", "Tool output files", tools.OutputRetention, "Runtime:Tools:OutputRetentionHours"));
        }

        if (artifacts is not null)
        {
            rows.Add(Row("run-artifacts", "Run artifact records", artifacts.Retention, "Runtime:Tools:UploadRetentionHours"));
        }

        if (chatInput is not null)
        {
            rows.Add(Row("large-input", "Saved long chat messages", chatInput.LargeInputRetention, "Lari:Chat:LargeInputRetention"));
        }

        if (runSteps is not null)
        {
            // The sweep is off unless the host turns it on: the rows are then kept for ever.
            rows.Add(new SystemStatusRetentionRow(
                "run-steps", "Completed run-step records",
                runSteps.Enabled ? (long)runSteps.Retention.TotalSeconds : null, "Runs:StepStore:RetentionDays (CleanupEnabled)"));
        }

        if (backgroundActions is not null)
        {
            rows.Add(Row("background-pending-expiry", "Background action approval wait", backgroundActions.PendingExpiry,
                "Lari:Runtime:BackgroundActions:PendingExpiry"));
            rows.Add(Row("background-result", "Finished background actions", backgroundActions.ResultRetention,
                "Lari:Runtime:BackgroundActions:ResultRetention"));
        }

        foreach (var setting in (modules ?? []).SelectMany(module => module.RetentionSettings))
        {
            rows.Add(Row(setting.Key, setting.Label, setting.Retention, setting.Source));
        }

        return ValueTask.FromResult(new StatusSection(Key, StatusSeverity.Ok, null, rows, []));
    }

    private static SystemStatusRetentionRow Row(string key, string label, TimeSpan retention, string source)
        => new(key, label, (long)retention.TotalSeconds, source);
}
