using Confluent.Kafka;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Data.Streaming;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Data.Streaming.Kafka;

/// <summary>Service-collection extensions that register the Kafka event sink.</summary>
public static class LariKafkaStreamingExtensions
{
    /// <summary>
    /// Registers Kafka as an <see cref="ILariEventSink"/> — self-registers a
    /// <see cref="ModuleDescriptor"/> (<see cref="ModuleCategory.Streaming"/>)
    /// with a <see cref="ModuleDescriptor.RequiredCategory"/> of
    /// <see cref="ModuleCategory.EventBus"/> (M3): a sink only makes sense
    /// forwarding events <em>from</em> a run-event bus, so enabling "kafka"
    /// with no <see cref="ModuleCategory.EventBus"/> module enabled is
    /// refused, not a silent no-op. Does not eagerly connect — the
    /// <see cref="Confluent.Kafka.IProducer{TKey,TValue}"/> is built inside
    /// <see cref="KafkaEventSink"/>'s constructor the first time the sink is
    /// resolved, same lazy-construction shape as the four model providers.
    /// Also registers the default catch-all route for Kafka. A host can add a
    /// more specific route in <see cref="StreamingOptions"/> before options
    /// are created; the default is added only when no Kafka route exists.
    /// </summary>
    public static IServiceCollection AddLariKafkaEventSink(
        this IServiceCollection services,
        Action<KafkaStreamingOptions>? configure = null)
        => AddLariKafkaEventSinkCore(services, configure, producerFactory: null, ownsProducer: false);

    /// <summary>
    /// Same registration as <see cref="AddLariKafkaEventSink(IServiceCollection, Action{KafkaStreamingOptions}?)"/>,
    /// but the sink publishes through the producer returned by <paramref name="producerFactory"/> instead of
    /// building one from the options. The factory runs once, the first time the sink is resolved. When
    /// <paramref name="ownsProducer"/> is <c>false</c> (the default) the sink never flushes or disposes that
    /// producer; pass <c>true</c> to hand its lifetime to the sink.
    /// </summary>
    public static IServiceCollection AddLariKafkaEventSink(
        this IServiceCollection services,
        Func<IServiceProvider, IProducer<string, string>> producerFactory,
        Action<KafkaStreamingOptions>? configure = null,
        bool ownsProducer = false)
    {
        ArgumentNullException.ThrowIfNull(producerFactory);
        return AddLariKafkaEventSinkCore(services, configure, producerFactory, ownsProducer);
    }

    private static IServiceCollection AddLariKafkaEventSinkCore(
        IServiceCollection services,
        Action<KafkaStreamingOptions>? configure,
        Func<IServiceProvider, IProducer<string, string>>? producerFactory,
        bool ownsProducer)
    {
        var options = new KafkaStreamingOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        if (producerFactory is null)
        {
            services.AddSingleton<ILariEventSink>(sp =>
                new KafkaEventSink(sp.GetRequiredService<KafkaStreamingOptions>()));
        }
        else
        {
            services.AddSingleton<ILariEventSink>(sp =>
                new KafkaEventSink(sp.GetRequiredService<KafkaStreamingOptions>(), producerFactory(sp), ownsProducer));
        }
        services.AddLariEventStreamingObserverHost();
        services.PostConfigure<StreamingOptions>(streamingOptions =>
        {
            if (!streamingOptions.Routes.Any(route => string.Equals(
                    route.SinkName,
                    KafkaEventSink.SinkName,
                    StringComparison.Ordinal)))
            {
                streamingOptions.Routes.Add(new SinkRouteOptions
                {
                    SinkName = KafkaEventSink.SinkName
                });
            }
        });
        services.AddSingleton(new ModuleDescriptor(
            KafkaEventSink.SinkName, ModuleCategory.Streaming, "Kafka")
        {
            RequiredCategory = ModuleCategory.EventBus,
            Parameters =
            [
                new ModuleParameterDefinition("BootstrapServers", "Bootstrap Servers", "Kafka broker addresses (comma-separated host:port).", IsRequired: true, IsSecret: false, DefaultValue: "localhost:9092") { Type = ModuleParameterType.List },
                new ModuleParameterDefinition("DefaultTopic", "Default Topic", "Topic used for event types with no explicit mapping.", IsRequired: false, IsSecret: false, DefaultValue: "lari-events")
            ]
        });

        return services;
    }
}
