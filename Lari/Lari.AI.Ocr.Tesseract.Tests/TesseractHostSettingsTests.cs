using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Ocr.Tesseract.Tests;

public sealed class TesseractHostSettingsTests
{
    [Fact]
    public void TheDescriptorShowsTheHostOnlySettingsReadOnly()
    {
        var services = new ServiceCollection().AddLariTesseractOcr();
        var descriptor = (ModuleDescriptor)services.Single(d => d.ServiceType == typeof(ModuleDescriptor)).ImplementationInstance!;

        Assert.Equal(["DataPath", "Language"], descriptor.Parameters.Select(p => p.Name));
        Assert.All(descriptor.Parameters, p => Assert.True(p.IsReadOnly));
    }

    [Fact]
    public void TheEngineSettingsComeFromTheHostConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:tesseract:DataPath"] = "/data/tess",
                ["TESSERACT_LANGUAGE"] = "por"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddLariTesseractOcr()
            .BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<TesseractOptions>>().Value;

        Assert.Equal("/data/tess", options.DataPath);
        Assert.Equal("por", options.Language);
    }
}
