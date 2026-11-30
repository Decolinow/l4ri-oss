using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Runtime.Retrieval.EntityExtraction;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>The thresholds of the entity extraction in force, read from the registered <see cref="EntityExtractionOptions"/>.</summary>
public sealed class ExtractionStatusContributor(EntityExtractionOptions? registered = null) : ISystemStatusContributor
{
    /// <summary>The key of this contributor's section (<c>extraction</c>) in the status answer.</summary>
    public const string SectionKey = "extraction";

    /// <inheritdoc/>
    public string Key => SectionKey;

    /// <inheritdoc/>
    /// <remarks>Host scope.</remarks>
    public StatusScope Scope => StatusScope.Host;

    /// <inheritdoc/>
    /// <remarks>Always <c>ok</c>; the data is a <see cref="SystemStatusExtraction"/>. Falls back to the default <see cref="EntityExtractionOptions"/> when the host registered none.</remarks>
    public ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken)
    {
        var options = registered ?? new EntityExtractionOptions();
        return ValueTask.FromResult(new StatusSection(
            Key, StatusSeverity.Ok, null,
            new SystemStatusExtraction(options.BatchSize, options.MaxEntitiesPerChunk, options.MinChunkCharacters, options.MinMentions), []));
    }
}
