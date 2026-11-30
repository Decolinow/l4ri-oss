using Lari.Samples.MultiTenantHost;

var app = MultiTenantSampleHost.Build(args);
await MultiTenantSampleHost.InitializeAsync(app, CancellationToken.None);
await app.RunAsync();

/// <summary>Entry point type, public so the smoke tests can host it with <c>WebApplicationFactory</c>.</summary>
public partial class Program;
