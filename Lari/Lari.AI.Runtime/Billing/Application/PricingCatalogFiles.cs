using Lari.AI.Core.Billing.Catalog;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>Reads the operator's external price files (<c>Lari:Billing:CatalogPath</c>) and lays them over the bundled catalog.</summary>
public static class PricingCatalogFiles
{
    /// <summary>
    /// Returns the bundled catalog with the files at <paramref name="path"/> (one file, or every <c>*.json</c> of a folder) laid over it.
    /// A missing path, an unreadable file or an invalid one never stops the host: the bundled prices stay and each file's outcome is logged.
    /// </summary>
    public static PricingCatalog Overlay(PricingCatalog bundled, string? path, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(bundled);
        if (string.IsNullOrWhiteSpace(path))
        {
            return bundled;
        }

        IReadOnlyList<string> files;
        if (File.Exists(path)) files = [path];
        else if (Directory.Exists(path)) files = Directory.GetFiles(path, "*.json").Order(StringComparer.Ordinal).ToArray();
        else
        {
            logger?.LogWarning("The external pricing catalog path {Path} does not exist; the bundled prices are used.", path);
            return bundled;
        }

        var documents = new List<(string, PricingCatalogDocument)>();
        foreach (var file in files)
        {
            try
            {
                documents.Add((Path.GetFileName(file), PricingCatalog.Parse(File.ReadAllText(file))));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                logger?.LogWarning(exception, "The external pricing catalog file {File} could not be read and is not used.", file);
            }
        }

        var result = bundled.WithExternal(documents);
        foreach (var note in result.Notes)
        {
            logger?.LogInformation("External pricing catalog: {Note}", note);
        }

        return result.Catalog;
    }
}
