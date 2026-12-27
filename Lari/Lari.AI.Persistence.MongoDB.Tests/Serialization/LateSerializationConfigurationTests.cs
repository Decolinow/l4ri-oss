using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Lari.AI.Persistence.MongoDB.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Serialization;

/// <summary>
/// <see cref="LariMongoSerialization"/> when the driver already holds a serializer for a type. The driver's registry is process-global, so each
/// test loads its own copy of the driver and of the package.
/// </summary>
public sealed class LateSerializationConfigurationTests
{
    [Theory]
    [InlineData(typeof(object))]
    [InlineData(typeof(JsonElement))]
    [InlineData(typeof(Guid))]
    public void ATypeAlreadyInUse_WithoutAFallback_IsReportedWithWhatToDo(Type type)
    {
        using var driver = new IsolatedDriver();
        driver.LookupSerializer(type);

        var error = Assert.Throws<InvalidOperationException>(driver.Configure);

        Assert.Contains("Call LariMongoSerialization.Configure() before", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DateTimeOffsetAlreadyInUse_FallsBackToTheLariTypes()
    {
        using var driver = new IsolatedDriver();
        driver.LookupSerializer(typeof(DateTimeOffset));

        driver.Configure();

        Assert.Equal(nameof(UtcDateTimeOffsetMode.LariTypesOnly), driver.DateTimeOffsetMode);
    }

    [Fact]
    public void AnUntouchedDriver_ConfiguresGlobally()
    {
        using var driver = new IsolatedDriver();

        driver.Configure();

        Assert.Equal(nameof(UtcDateTimeOffsetMode.Global), driver.DateTimeOffsetMode);
    }

    private sealed class IsolatedDriver : AssemblyLoadContext, IDisposable
    {
        private readonly Type _serialization;

        public IsolatedDriver()
            : base(isCollectible: true)
            => _serialization = LoadFromAssemblyName(typeof(LariMongoSerialization).Assembly.GetName())
                .GetType(typeof(LariMongoSerialization).FullName!, throwOnError: true)!;

        public string DateTimeOffsetMode => _serialization.GetProperty(nameof(LariMongoSerialization.DateTimeOffsetMode))!.GetValue(null)!.ToString()!;

        public void Configure() => Invoke(_serialization.GetMethod(nameof(LariMongoSerialization.Configure), Type.EmptyTypes)!);

        public void LookupSerializer(Type type) => Invoke(
            LoadFromAssemblyName(new AssemblyName("MongoDB.Bson"))
                .GetType("MongoDB.Bson.Serialization.BsonSerializer", throwOnError: true)!
                .GetMethod("LookupSerializer", [typeof(Type)])!,
            type);

        public void Dispose() => Unload();

        protected override Assembly? Load(AssemblyName assemblyName)
            => assemblyName.Name is { } name
                && (name.StartsWith("MongoDB.", StringComparison.Ordinal) || name == "Lari.AI.Persistence.MongoDB")
                    ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name + ".dll"))
                    : null;

        private static void Invoke(MethodInfo method, params object[] arguments)
            => method.Invoke(null, BindingFlags.DoNotWrapExceptions, null, arguments, null);
    }
}
