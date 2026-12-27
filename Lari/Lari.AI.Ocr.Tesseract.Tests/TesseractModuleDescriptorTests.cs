using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Ocr.Tesseract.Tests;

public sealed class TesseractModuleDescriptorTests
{
    [Fact]
    public void AddLariTesseractOcr_RegistersTheOcrServiceAndTheTesseractModuleDescriptor()
    {
        var services = new ServiceCollection().AddLariTesseractOcr();

        Assert.Contains(services, d => d.ServiceType == typeof(IOcrService));
        var descriptor = Assert.Single(
            services.Where(d => d.ServiceType == typeof(ModuleDescriptor))
                .Select(d => (ModuleDescriptor)d.ImplementationInstance!));
        Assert.Equal("tesseract", descriptor.Name);
        Assert.Equal(ModuleCategory.Ocr, descriptor.Category);
    }

    [Fact]
    public void ModuleDescriptor_DescribesTenantEnablement()
    {
        var services = new ServiceCollection().AddLariTesseractOcr();

        var descriptor = (ModuleDescriptor)services
            .Single(d => d.ServiceType == typeof(ModuleDescriptor))
            .ImplementationInstance!;

        Assert.Contains("organizations that have enabled this module", descriptor.Description);
    }
}
