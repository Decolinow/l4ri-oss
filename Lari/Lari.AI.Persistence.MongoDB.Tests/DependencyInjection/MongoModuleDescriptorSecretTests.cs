using Lari.AI.Core.Modules.Domain;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.DependencyInjection;

public sealed class MongoModuleDescriptorSecretTests
{
    [Fact]
    public void ModuleDescriptor_NeverPublishesTheConnectionStringAsADefault()
    {
        var services = new ServiceCollection();
        services.AddLariMongoPersistence("mongodb://user:s3cret-value@mongo.invalid:27017", "lari");

        var descriptor = services.Select(d => d.ImplementationInstance)
            .OfType<ModuleDescriptor>().Single(d => d.Name == "mongodb");
        var connection = descriptor.Parameters.Single(p => p.Name == "ConnectionString");

        Assert.True(connection.IsSecret);
        Assert.Null(connection.DefaultValue);
        Assert.Equal("lari", descriptor.Parameters.Single(p => p.Name == "Database").DefaultValue);
    }
}
