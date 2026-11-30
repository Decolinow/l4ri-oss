using System.Text.Json;
using Lari.AI.Core.Secrets.Ports;
using Lari.Samples.Common;
using Lari.Samples.MultiTenantHost;
using Lari.Samples.MultiTenantHost.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.MultiTenantHost.Tests;

/// <summary>Hosts the sample in memory, runs the whole client scenario once and keeps what it saw.</summary>
public sealed class MultiTenantScenarioFixture : IAsyncLifetime
{
    private WebApplicationFactory<Program>? _factory;

    public MultiTenantReport Report { get; private set; } = new();

    public string Output { get; private set; } = string.Empty;

    public IReadOnlyList<AI.Core.Secrets.Domain.SecretRecord> StoredSecrets { get; private set; } = [];

    public async ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting(MultiTenantSampleHost.EncryptionKeyName, "sample-test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkspaceDirectory", Path.Combine(Path.GetTempPath(), "lari-samples", Guid.NewGuid().ToString("N")));
        });
        var writer = new StringWriter();
        Report = await MultiTenantScenario.RunAsync(
            () => _factory.CreateClient(), new SampleConsole([], writer), TestContext.Current.CancellationToken);
        Output = writer.ToString();
        StoredSecrets = await _factory.Services.GetRequiredService<ISecretStore>()
            .ListAsync("tenant-red", TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }
}

public sealed class MultiTenantHostTests(MultiTenantScenarioFixture fixture) : IClassFixture<MultiTenantScenarioFixture>
{
    private MultiTenantReport Report => fixture.Report;

    private string Body(string label) => Report.Get(label).Body;

    private int Status(string label) => Report.Get(label).Status;

    [Fact(Timeout = 120000)]
    public void After_bootstrap_each_tenant_has_an_administrator_and_the_two_cannot_see_each_others_users()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(403, Status("bootstrap-intruder"));
        Assert.Equal(201, Status("bootstrap-red"));
        Assert.Equal(409, Status("bootstrap-red-again"));
        Assert.Equal(201, Status("create-blue"));
        Assert.Equal(200, Status("blue-register-admin"));
        Assert.Contains("Administrator", Body("blue-register-admin"), StringComparison.Ordinal);

        var red = Body("red-profiles");
        var blue = Body("blue-profiles");
        Assert.Contains("red-admin", red, StringComparison.Ordinal);
        Assert.Contains("red-member-1", red, StringComparison.Ordinal);
        Assert.DoesNotContain("blue-admin", red, StringComparison.Ordinal);
        Assert.Contains("blue-admin", blue, StringComparison.Ordinal);
        Assert.DoesNotContain("red-member-1", blue, StringComparison.Ordinal);
        Assert.DoesNotContain("red-member-2", blue, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void A_module_enabled_for_one_tenant_is_refused_with_403_for_the_other()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(201, Status("red-create-agent"));
        Assert.Equal(400, Status("blue-create-agent-refused"));
        Assert.Contains("not enabled", Body("blue-create-agent-refused"), StringComparison.Ordinal);
        Assert.Equal(403, Status("blue-storage-gated"));
        Assert.Contains("sample-scripted", Body("red-modules-enabled"), StringComparison.Ordinal);
        Assert.DoesNotContain("sample-scripted", Body("blue-modules-enabled"), StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void A_stored_secret_is_encrypted_at_rest_and_never_returned_in_clear_text_by_any_route()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var tenantSecret = Report.WrittenSecrets[0];
        var parameterSecret = Report.WrittenSecrets[1];
        Assert.Equal(["crm-token"], JsonSerializer.Deserialize<string[]>(Body("red-list-secrets"))!);
        Assert.Equal("[]", Body("blue-list-secrets"));
        Assert.Contains("****", Body("red-get-parameters"), StringComparison.Ordinal);

        foreach (var secret in Report.WrittenSecrets)
        {
            Assert.All(Report.Exchanges, exchange => Assert.DoesNotContain(secret, exchange.Body, StringComparison.Ordinal));
            Assert.DoesNotContain(secret, fixture.Output, StringComparison.Ordinal);
        }

        var stored = Assert.Single(fixture.StoredSecrets);
        Assert.Equal("crm-token", stored.Key);
        Assert.DoesNotContain(tenantSecret, stored.EncryptedValue, StringComparison.Ordinal);
        Assert.NotEqual(parameterSecret, stored.EncryptedValue);
    }

    [Fact(Timeout = 120000)]
    public void The_storage_preference_changes_the_resolved_provider_for_one_tenant_only()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("storage-local", Report.ResolvedStorage["red-before"]);
        Assert.Equal("storage-memory-sample", Report.ResolvedStorage["red-after"]);
        Assert.Equal("storage-local", Report.ResolvedStorage["blue"]);
        Assert.Equal(404, Status("blue-preference"));
    }

    [Fact(Timeout = 120000)]
    public void Tenant_blue_gets_no_data_of_tenant_red_from_any_run_session_or_agent_route()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(404, Status("blue-reads-red-run"));
        using var run = JsonDocument.Parse(Body("member1-run"));
        var runId = run.RootElement.GetProperty("runId").GetString()!;
        foreach (var label in new[] { "blue-list-agents", "blue-list-runs", "blue-list-sessions" })
        {
            Assert.Equal(200, Status(label));
            Assert.DoesNotContain("red-agent", Body(label), StringComparison.Ordinal);
            Assert.DoesNotContain(runId, Body(label), StringComparison.Ordinal);
            Assert.DoesNotContain("tenant-red", Body(label), StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = 120000)]
    public void A_member_cannot_read_another_members_run_and_an_administrator_of_the_same_tenant_can()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("RunCompleted", Report.RunOutcomes["member1-run"]);
        Assert.Equal(404, Status("member2-reads-member1-run"));
        Assert.Equal(200, Status("admin-reads-member1-run"));
        Assert.Contains("RunCompleted", Body("admin-reads-member1-run"), StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void The_budget_stops_one_tenant_only_and_the_burst_answers_429()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(201, Status("red-budget"));
        Assert.Equal("BudgetExceeded", Report.RunOutcomes["red-budget-last"]);
        Assert.Equal("RunCompleted", Report.RunOutcomes["blue-run"]);
        Assert.True(Report.FirstThrottledRequest > 0, "The burst never reached the run rate limit.");
        Assert.True(Report.ThrottleHadRetryAfter);
        Assert.Equal(400, Status("blue-after-burst"));
    }

    [Fact(Timeout = 120000)]
    public async Task The_host_refuses_to_start_without_a_long_enough_encryption_key()
    {
        var token = TestContext.Current.CancellationToken;
        token.ThrowIfCancellationRequested();
        foreach (var key in new[] { null, "too-short" })
        {
            var exception = Assert.Throws<InvalidOperationException>(() => MultiTenantSampleHost.Build(
                [],
                builder =>
                {
                    builder.Configuration.Sources.Clear();
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [MultiTenantSampleHost.EncryptionKeyName] = key });
                }));
            Assert.Contains(MultiTenantSampleHost.EncryptionKeyName, exception.Message, StringComparison.Ordinal);
        }

        await Task.CompletedTask;
    }

    [Fact(Timeout = 120000)]
    public async Task Two_offline_client_runs_print_the_same_lines_and_the_output_has_no_identifiers()
    {
        var first = new StringWriter();
        var second = new StringWriter();

        Assert.Equal(0, await MultiTenantClientApp.RunAsync([], first, SampleMode.Offline, TestContext.Current.CancellationToken));
        Assert.Equal(0, await MultiTenantClientApp.RunAsync([], second, SampleMode.Offline, TestContext.Current.CancellationToken));

        Assert.Equal(first.ToString(), second.ToString());
        Assert.Contains("bootstrap-intruder", first.ToString(), StringComparison.Ordinal);
        Assert.Contains("then BudgetExceeded. Blue's run: RunCompleted.", first.ToString(), StringComparison.Ordinal);
    }
}
