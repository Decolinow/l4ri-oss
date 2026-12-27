using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Ocr.Tesseract;

/// <summary>Service-collection extensions that register the Tesseract OCR service and its module descriptor.</summary>
public static class TesseractServiceExtensions
{
    /// <summary>Name of the OCR module, <c>tesseract</c>: the module descriptor, the tenant enablement record and the configuration section <c>Modules:tesseract</c> use it.</summary>
    public const string ModuleName = "tesseract";

    /// <summary>
    /// Registers the Tesseract OCR service and its module. The engine is built once for the process, so its two settings are
    /// host settings, read from <c>Modules:tesseract:DataPath</c> and <c>Modules:tesseract:Language</c> (environment names
    /// <c>TESSERACT_DATA_PATH</c> and <c>TESSERACT_LANGUAGE</c>) when a host configuration exists, after the delegate of
    /// <see cref="AddLariTesseractOcr(IServiceCollection, Action{TesseractOptions})"/>. The Configure dialog shows them
    /// read-only; a tenant switches OCR on or off with the module enablement.
    /// </summary>
    public static IServiceCollection AddLariTesseractOcr(this IServiceCollection services)
    {
        services.AddOptions<TesseractOptions>().Configure<IServiceProvider>((options, provider) =>
        {
            if (provider.GetService(typeof(IConfiguration)) is not IConfiguration configuration)
            {
                return;
            }

            options.DataPath = Read(configuration, "DataPath", "TESSERACT_DATA_PATH") ?? options.DataPath;
            options.Language = Read(configuration, "Language", "TESSERACT_LANGUAGE") ?? options.Language;
        });
        services.AddSingleton<IOcrService, TesseractOcrService>();

        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.Ocr,
            "Tesseract OCR",
            "Extracts text from images in documents using the Tesseract OCR engine. Document extraction runs OCR on image attachments only for organizations that have enabled this module.")
        {
            Parameters =
            [
                ModuleParameterDefinition.HostOnly("DataPath", "Language data folder", "Folder with the Tesseract language data files (*.traineddata). Read from host configuration at start.", TesseractOptions.DefaultDataPath),
                ModuleParameterDefinition.HostOnly("Language", "Recognition language", "Tesseract language code (for example eng, por or eng+por). Read from host configuration at start.", TesseractOptions.DefaultLanguage)
            ]
        });

        return services;
    }

    /// <summary>
    /// Same registration as the overload without a delegate, after applying <paramref name="configure"/> to the <see cref="TesseractOptions"/>. Settings found in host configuration still override the values
    /// the delegate sets.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="configure">Sets the initial options.</param>
    /// <returns>The same <paramref name="services"/>, for chaining.</returns>
    public static IServiceCollection AddLariTesseractOcr(
        this IServiceCollection services,
        Action<TesseractOptions> configure)
    {
        services.Configure(configure);
        return services.AddLariTesseractOcr();
    }

    private static string? Read(IConfiguration configuration, string name, string environmentName)
        => configuration[$"Modules:{ModuleName}:{name}"] is { Length: > 0 } value
            ? value
            : configuration[environmentName] is { Length: > 0 } fromEnvironment ? fromEnvironment : null;
}
