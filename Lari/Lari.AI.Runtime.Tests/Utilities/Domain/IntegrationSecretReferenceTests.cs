using Lari.AI.Runtime.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class IntegrationSecretReferenceTests
{
    private const string Tenant = "tenant-a";
    private const string FakeToken = "fake-token-value-0001";
    private const string FakeLegacyToken = "fake-legacy-value-7777";

    private sealed class Harness
    {
        public InMemoryIntegrationCatalogStore Catalog { get; } = new();
        public InMemorySecretStore Store { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public CapturingLogger Log { get; } = new();
        public FakeEncryption Encryption { get; } = new();
        public IntegrationSecrets Secrets { get; }
        public IntegrationCredentialMigrator Migrator { get; }
        public DefaultIntegrationManagementService Service { get; }
        public CapturingHandler Handler { get; } = new();
        public ManagedToolInvoker Invoker { get; }

        public Harness(bool withSecretStore = true)
        {
            Secrets = withSecretStore ? new IntegrationSecrets(Store, Encryption) : new IntegrationSecrets();
            Migrator = new IntegrationCredentialMigrator(Catalog, Secrets, [Audit], Log);
            Service = new DefaultIntegrationManagementService(Catalog, secrets: Secrets, credentialMigrator: Migrator);
            Invoker = new ManagedToolInvoker(
                Catalog,
                OutboundHttpClients.FromUnguarded(new HttpClient(Handler)),
                secrets: Secrets,
                credentialMigrator: Migrator);
        }

        public async Task SetSecretAsync(string key, string value, string tenant = Tenant)
        {
            var (cipher, iv) = Encryption.Encrypt(value);
            var now = DateTimeOffset.UtcNow;
            await Store.UpsertAsync(new SecretRecord(tenant, key, cipher, iv, now, now), TestContext.Current.CancellationToken);
        }

        public async Task<string?> ReadSecretAsync(string key, string tenant = Tenant)
        {
            var record = await Store.GetAsync(tenant, key, TestContext.Current.CancellationToken);
            return record is null ? null : Encryption.Decrypt(record.EncryptedValue, record.Iv);
        }

        public async Task<ApiToolRecord> CreateToolAsync(
            ApiToolAuthentication? authentication = null,
            Dictionary<string, string>? headers = null)
            => await Service.CreateApiToolAsync(
                Tenant,
                new SaveApiToolCommand(
                    "Lookup",
                    "Looks up an item.",
                    "GET",
                    "https://api.example.com/items/1",
                    null,
                    "application/json",
                    headers,
                    [],
                    true,
                    ToolRisk.ReadOnly,
                    false,
                    [],
                    [],
                    10)
                {
                    Authentication = authentication
                },
                TestContext.Current.CancellationToken);

        public async Task<ToolInvocationResult> CallAsync(ApiToolRecord tool)
            => await Invoker.InvokeAsync(
                new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), Tenant),
                TestContext.Current.CancellationToken);

        public async Task<IReadOnlyList<SecurityAuditEntry>> AuditAsync()
            => await Audit.ListAsync(Tenant, null, 100, TestContext.Current.CancellationToken);

        /// <summary>Everything an operator could read afterwards: audit, logs, the admin response of the tool.</summary>
        public async Task<string> EverythingVisibleAsync(ApiToolRecord tool)
        {
            var stored = await Catalog.GetApiToolAsync(tool.Id, Tenant, TestContext.Current.CancellationToken);
            var masked = ApiToolHeaderMasking.MaskHeaders(stored!);
            var audit = string.Join('\n', (await AuditAsync()).Select(entry => entry.Detail));
            return JsonSerializer.Serialize(masked) + audit + string.Join('\n', Log.Messages);
        }
    }

    [Fact]
    public async Task Bearer_ResolvesTheSecretAtCallTimeAndNeverShowsItAnywhere()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-token", FakeToken);
        var tool = await h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "orders-token"));

        var result = await h.CallAsync(tool);

        Assert.False(result.IsError);
        Assert.Equal("Bearer " + FakeToken, h.Handler.Header("Authorization"));
        Assert.DoesNotContain(FakeToken, result.Response);
        Assert.DoesNotContain(FakeToken, await h.EverythingVisibleAsync(tool));
        Assert.Equal("orders-token", tool.Authentication!.SecretKey);
    }

    [Fact]
    public async Task ApiKey_SendsTheSecretInTheNamedHeader()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-key", FakeToken);
        var tool = await h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "orders-key", "X-Orders-Key"));

        await h.CallAsync(tool);

        Assert.Equal(FakeToken, h.Handler.Header("X-Orders-Key"));
        Assert.Null(h.Handler.Header("Authorization"));
    }

    [Fact]
    public async Task Basic_SendsTheUserNameAndTheSecretAsPassword()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-password", FakeToken);
        var tool = await h.CreateToolAsync(new ApiToolAuthentication(
            ApiToolAuthenticationType.Basic, "orders-password", Username: "service"));

        await h.CallAsync(tool);

        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("service:" + FakeToken));
        Assert.Equal("Basic " + expected, h.Handler.Header("Authorization"));
    }

    [Fact]
    public async Task Create_RejectsASecretThatDoesNotExistForTheTenant()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-token", FakeToken, tenant: "tenant-b");

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "orders-token")));

        Assert.Contains("orders-token", exception.Message);
        Assert.Contains("does not exist", exception.Message);
        Assert.DoesNotContain(FakeToken, exception.Message);
    }

    [Theory]
    [InlineData(ApiToolAuthenticationType.ApiKey, null, null)]
    [InlineData(ApiToolAuthenticationType.ApiKey, "Bad Header", null)]
    [InlineData(ApiToolAuthenticationType.ApiKey, "Host", null)]
    [InlineData(ApiToolAuthenticationType.Basic, null, null)]
    [InlineData(ApiToolAuthenticationType.Basic, null, "a:b")]
    [InlineData(ApiToolAuthenticationType.Bearer, null, null)]
    public async Task Create_ValidatesTheShapeOfTheAuthentication(ApiToolAuthenticationType type, string? header, string? username)
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-token", FakeToken);
        var key = type == ApiToolAuthenticationType.Bearer ? "" : "orders-token";

        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.CreateToolAsync(new ApiToolAuthentication(type, key, header, username)));
    }

    [Fact]
    public async Task Create_WithoutASecretStore_IsRefusedForAReference()
    {
        var h = new Harness(withSecretStore: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "orders-token")));
    }

    [Fact]
    public async Task Call_WhenTheSecretWasDeleted_FailsNamingTheKeyOnly()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-token", FakeToken);
        var tool = await h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "orders-token"));
        await h.Store.DeleteAsync(Tenant, "orders-token", TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => h.CallAsync(tool));

        Assert.Contains("orders-token", exception.Message);
        Assert.Null(h.Handler.LastRequestHeaders);
    }

    [Fact]
    public async Task Call_DoesNotResolveASecretOfAnotherTenant()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-token", FakeToken);
        var tool = await h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "orders-token"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.Invoker.InvokeAsync(
                new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), "tenant-b"),
                TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task Call_RefusesASecretWithNewlines()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-token", "line1\r\nX-Injected: 1");
        var tool = await h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "orders-token"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => h.CallAsync(tool));

        Assert.DoesNotContain("X-Injected", exception.Message);
    }

    [Fact]
    public async Task Update_WithoutAuthenticationKeepsTheStoredOne_AndNoneClearsIt()
    {
        var h = new Harness();
        await h.SetSecretAsync("orders-token", FakeToken);
        var tool = await h.CreateToolAsync(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "orders-token"));
        var command = new SaveApiToolCommand(
            tool.Name, tool.Description, "GET", tool.EndpointTemplate, null, "application/json", null, [],
            true, ToolRisk.ReadOnly, false, [], [], 10);

        var kept = await h.Service.UpdateApiToolAsync(tool.Id, Tenant, command, TestContext.Current.CancellationToken);
        Assert.Equal("orders-token", kept!.Authentication!.SecretKey);

        var cleared = await h.Service.UpdateApiToolAsync(
            tool.Id,
            Tenant,
            command with { Authentication = ApiToolAuthentication.None },
            TestContext.Current.CancellationToken);
        Assert.Null(cleared!.Authentication);
    }

    // ---- legacy credential migration ----

    [Fact]
    public async Task Migration_BearerHeaderBecomesBearerAuthentication_AndTheRawValueIsGone()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer " + FakeLegacyToken, ["X-Tenant"] = "acme" });

        var migrated = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(ApiToolAuthenticationType.Bearer, migrated.Authentication!.Type);
        var key = migrated.Authentication.SecretKey!;
        Assert.Equal($"tool-{legacy.Id:N}-authorization", key);
        Assert.Equal(FakeLegacyToken, await h.ReadSecretAsync(key));
        Assert.False(migrated.Headers.ContainsKey("Authorization"));
        Assert.Equal("acme", migrated.Headers["X-Tenant"]);
        var stored = await h.Catalog.GetApiToolAsync(legacy.Id, Tenant, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(FakeLegacyToken, JsonSerializer.Serialize(stored));
        Assert.DoesNotContain(FakeLegacyToken, await h.EverythingVisibleAsync(legacy));
        var audit = Assert.Single(await h.AuditAsync());
        Assert.Equal(SecurityAuditAction.IntegrationCredentialMigrated, audit.Action);
        Assert.Contains(key, audit.Detail);
    }

    [Fact]
    public async Task Migration_BasicHeaderBecomesBasicAuthentication()
    {
        var h = new Harness();
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("service:" + FakeLegacyToken));
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Basic " + basic });

        var migrated = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(ApiToolAuthenticationType.Basic, migrated.Authentication!.Type);
        Assert.Equal("service", migrated.Authentication.Username);
        Assert.Equal(FakeLegacyToken, await h.ReadSecretAsync(migrated.Authentication.SecretKey!));
    }

    [Fact]
    public async Task Migration_OtherHeaderBecomesAnApiKeyHeader()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["X-Api-Key"] = FakeLegacyToken });

        var migrated = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(ApiToolAuthenticationType.ApiKey, migrated.Authentication!.Type);
        Assert.Equal("X-Api-Key", migrated.Authentication.HeaderName);
        Assert.Equal(FakeLegacyToken, await h.ReadSecretAsync(migrated.Authentication.SecretKey!));
        Assert.Empty(migrated.Headers);
    }

    [Fact]
    public async Task Migration_UnparseableBasicAndCustomSchemesStayWholeAsAnApiKeyHeader()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Token " + FakeLegacyToken });

        var migrated = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(ApiToolAuthenticationType.ApiKey, migrated.Authentication!.Type);
        Assert.Equal("Authorization", migrated.Authentication.HeaderName);
        Assert.Equal("Token " + FakeLegacyToken, await h.ReadSecretAsync(migrated.Authentication.SecretKey!));
    }

    [Fact]
    public async Task Migration_AdditionalCredentialHeadersAndCookiesBecomeSecretPlaceholders()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new()
        {
            ["Authorization"] = "Bearer " + FakeLegacyToken,
            ["X-Partner-Token"] = "partner-value-1",
            ["Cookie"] = "session=cookie-value-1",
            ["Idempotency-Key"] = "not-a-credential"
        });

        var migrated = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(ApiToolAuthenticationType.Bearer, migrated.Authentication!.Type);
        Assert.Equal($"${{{{secret:tool-{legacy.Id:N}-x-partner-token}}}}", migrated.Headers["X-Partner-Token"]);
        Assert.Equal($"${{{{secret:tool-{legacy.Id:N}-cookie}}}}", migrated.Headers["Cookie"]);
        Assert.Equal("not-a-credential", migrated.Headers["Idempotency-Key"]);
        Assert.Equal("partner-value-1", await h.ReadSecretAsync($"tool-{legacy.Id:N}-x-partner-token"));
        Assert.Equal(3, (await h.AuditAsync()).Count);
        var visible = await h.EverythingVisibleAsync(legacy);
        Assert.DoesNotContain("partner-value-1", visible);
        Assert.DoesNotContain("cookie-value-1", visible);
    }

    [Fact]
    public async Task Migration_LeavesPlaceholdersAndTemplatesAlone()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer ${{secret:already}}" });

        var result = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Same(legacy, result);
        Assert.Empty(await h.AuditAsync());
    }

    [Fact]
    public async Task Migration_IsIdempotent_AcrossRepeatsAndRestarts()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer " + FakeLegacyToken });

        await h.Migrator.MigrateTenantAsync(Tenant, TestContext.Current.CancellationToken);
        await h.Migrator.MigrateTenantAsync(Tenant, TestContext.Current.CancellationToken);
        // A restarted host has a new migrator over the same stores.
        var restarted = new IntegrationCredentialMigrator(h.Catalog, h.Secrets, [h.Audit], h.Log);
        await restarted.MigrateTenantAsync(Tenant, TestContext.Current.CancellationToken);

        Assert.Single(await h.Store.ListAsync(Tenant, TestContext.Current.CancellationToken));
        Assert.Single(await h.AuditAsync());
        var stored = await h.Catalog.GetApiToolAsync(legacy.Id, Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(ApiToolAuthenticationType.Bearer, stored!.Authentication!.Type);
    }

    [Fact]
    public async Task Migration_UnderConcurrency_CreatesOneSecretAndOneAuditEntry()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer " + FakeLegacyToken });

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken).AsTask()));

        Assert.Single(await h.Store.ListAsync(Tenant, TestContext.Current.CancellationToken));
        Assert.Single(await h.AuditAsync());
    }

    [Fact]
    public async Task Migration_NeverOverwritesAnExistingSecret_ItSuffixesTheKeyAndReportsIt()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer " + FakeLegacyToken });
        var wanted = $"tool-{legacy.Id:N}-authorization";
        await h.SetSecretAsync(wanted, "someone-elses-value");

        var migrated = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(wanted + "-2", migrated.Authentication!.SecretKey);
        Assert.Equal("someone-elses-value", await h.ReadSecretAsync(wanted));
        Assert.Equal(FakeLegacyToken, await h.ReadSecretAsync(wanted + "-2"));
        Assert.Contains("Suffixed", Assert.Single(await h.AuditAsync()).Detail);
    }

    [Fact]
    public async Task Migration_ReusesASecretThatAlreadyHoldsTheSameValue()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer " + FakeLegacyToken });
        var wanted = $"tool-{legacy.Id:N}-authorization";
        await h.SetSecretAsync(wanted, FakeLegacyToken);

        var migrated = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(wanted, migrated.Authentication!.SecretKey);
        Assert.Single(await h.Store.ListAsync(Tenant, TestContext.Current.CancellationToken));
        Assert.Contains("Reused", Assert.Single(await h.AuditAsync()).Detail);
    }

    [Fact]
    public async Task Migration_WithoutASecretStore_LeavesTheToolUnchangedFlaggedAndAuditedOnce()
    {
        var h = new Harness(withSecretStore: false);
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer " + FakeLegacyToken });

        var first = await h.Migrator.EnsureApiToolAsync(legacy, Tenant, TestContext.Current.CancellationToken);
        var second = await h.Migrator.EnsureApiToolAsync(first, Tenant, TestContext.Current.CancellationToken);

        Assert.True(first.CredentialMigrationFailed);
        Assert.Equal("Bearer " + FakeLegacyToken, first.Headers["Authorization"]);
        Assert.Null(first.Authentication);
        Assert.True(second.CredentialMigrationFailed);
        var audit = Assert.Single(await h.AuditAsync());
        Assert.Equal(SecurityAuditAction.IntegrationCredentialMigrationFailed, audit.Action);
        Assert.DoesNotContain(FakeLegacyToken, audit.Detail + string.Join('\n', h.Log.Messages));
        var stored = await h.Catalog.GetApiToolAsync(legacy.Id, Tenant, TestContext.Current.CancellationToken);
        Assert.True(stored!.CredentialMigrationFailed);
    }

    [Fact]
    public async Task Migration_RunsOnTheFirstCall_AndTheRequestStillCarriesTheCredential()
    {
        var h = new Harness();
        var legacy = await CreateLegacyAsync(h, new() { ["Authorization"] = "Bearer " + FakeLegacyToken });

        var result = await h.CallAsync(legacy);

        Assert.False(result.IsError);
        Assert.Equal("Bearer " + FakeLegacyToken, h.Handler.Header("Authorization"));
        var stored = await h.Catalog.GetApiToolAsync(legacy.Id, Tenant, TestContext.Current.CancellationToken);
        Assert.False(stored!.Headers.ContainsKey("Authorization"));
        Assert.Equal(ApiToolAuthenticationType.Bearer, stored.Authentication!.Type);
        Assert.DoesNotContain(FakeLegacyToken, await h.EverythingVisibleAsync(legacy));
    }

    [Fact]
    public void HeaderMasking_ShowsASecretReferenceButMasksARawValue_AndRecognisesCredentialNames()
    {
        Assert.True(ApiToolHeaderMasking.IsSensitiveHeaderName("X-Auth-Token"));
        Assert.True(ApiToolHeaderMasking.IsSensitiveHeaderName("Client-Secret"));
        Assert.True(ApiToolHeaderMasking.IsSensitiveHeaderName("Cookie"));
        Assert.True(ApiToolHeaderMasking.IsSensitiveHeaderName("X-Partner-Key"));
        Assert.False(ApiToolHeaderMasking.IsSensitiveHeaderName("Idempotency-Key"));
        Assert.False(ApiToolHeaderMasking.IsSensitiveHeaderName("X-Correlation-Id"));
        Assert.True(ApiToolHeaderMasking.IsSecretReference("${{secret:orders-token}}"));
        Assert.False(ApiToolHeaderMasking.IsSecretReference("Bearer ${{secret:orders-token}}"));
    }

    [Fact]
    public void ReconcileMaskedHeaders_DropsAStaleMaskWhoseHeaderWasMovedToASecret()
    {
        var incoming = new Dictionary<string, string>
        {
            ["Authorization"] = ApiToolHeaderMasking.Mask("Bearer " + FakeLegacyToken),
            ["X-Tenant"] = "acme"
        };

        var reconciled = ApiToolHeaderMasking.ReconcileMaskedHeaders(incoming, new Dictionary<string, string> { ["X-Tenant"] = "acme" });

        Assert.Equal(new[] { "X-Tenant" }, reconciled.Keys.ToArray());
    }

    // ---- MCP ----

    [Fact]
    public async Task Mcp_RejectsUnavailableTransportMissingSecretAndDoubleDefinition()
    {
        var h = new Harness();
        await h.SetSecretAsync("gh", FakeToken);
        SaveMcpServerCommand Server(string? transport = null, Dictionary<string, string>? plain = null, Dictionary<string, string>? secret = null)
            => new("Files", "cmd", null, null, true)
            {
                Transport = transport,
                EnvironmentVariables = plain,
                SecretEnvironmentVariables = secret
            };

        var transport = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Service.CreateMcpServerAsync(Tenant, Server(transport: "websocket"), TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("not supported", transport.Message);
        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Service.CreateMcpServerAsync(Tenant, Server(secret: new() { ["GH_TOKEN"] = "nope" }), TestContext.Current.CancellationToken).AsTask());
        Assert.Contains("'nope'", missing.Message);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Service.CreateMcpServerAsync(
                Tenant,
                Server(plain: new() { ["GH_TOKEN"] = "x" }, secret: new() { ["GH_TOKEN"] = "gh" }),
                TestContext.Current.CancellationToken).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.Service.CreateMcpServerAsync(
                Tenant,
                Server(secret: new() { ["1BAD NAME"] = "gh" }),
                TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task Mcp_SecretReferencesAreKeptByUpdateWhenOmitted_AndNeverContainTheValue()
    {
        var h = new Harness();
        await h.SetSecretAsync("gh", FakeToken);
        var server = await h.Service.CreateMcpServerAsync(
            Tenant,
            new SaveMcpServerCommand("Files", "cmd", null, null, true)
            {
                EnvironmentVariables = new Dictionary<string, string> { ["LOG_LEVEL"] = "debug" },
                SecretEnvironmentVariables = new Dictionary<string, string> { ["GH_TOKEN"] = "gh" }
            },
            TestContext.Current.CancellationToken);

        var updated = await h.Service.UpdateMcpServerAsync(
            server.Id,
            Tenant,
            new SaveMcpServerCommand("Files", "cmd", null, null, true)
            {
                EnvironmentVariables = McpEnvironmentVariableMasking.Mask(server).EnvironmentVariables
            },
            TestContext.Current.CancellationToken);

        Assert.Equal("gh", updated!.SecretEnvironmentVariables["GH_TOKEN"]);
        Assert.Equal("debug", updated.EnvironmentVariables["LOG_LEVEL"]);
        Assert.Equal("stdio", updated.Transport);
        Assert.DoesNotContain(FakeToken, JsonSerializer.Serialize(McpEnvironmentVariableMasking.Mask(updated)));
    }

    [Fact]
    public async Task Mcp_Migration_MovesCredentialNamedVariablesOnly_AndConvertsWholeReferences()
    {
        var h = new Harness();
        var server = await h.Service.CreateMcpServerAsync(
            Tenant,
            new SaveMcpServerCommand("Files", "cmd", null, null, true)
            {
                EnvironmentVariables = new Dictionary<string, string>
                {
                    ["GITHUB_TOKEN"] = FakeLegacyToken,
                    ["DB_PASSWORD"] = "${{secret:db-pass}}",
                    ["LOG_LEVEL"] = "debug"
                }
            },
            TestContext.Current.CancellationToken);

        var migrated = await h.Migrator.EnsureMcpServerAsync(server, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "LOG_LEVEL" }, migrated.EnvironmentVariables.Keys.ToArray());
        Assert.Equal("db-pass", migrated.SecretEnvironmentVariables["DB_PASSWORD"]);
        var key = migrated.SecretEnvironmentVariables["GITHUB_TOKEN"];
        Assert.Equal($"mcp-{server.Id:N}-github_token", key);
        Assert.Equal(FakeLegacyToken, await h.ReadSecretAsync(key));
        var stored = await h.Catalog.GetMcpServerAsync(server.Id, Tenant, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(FakeLegacyToken, JsonSerializer.Serialize(stored));
        Assert.DoesNotContain(FakeLegacyToken, string.Join('\n', (await h.AuditAsync()).Select(entry => entry.Detail)) + string.Join('\n', h.Log.Messages));
        Assert.Equal(2, (await h.AuditAsync()).Count);

        await h.Migrator.MigrateTenantAsync(Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(2, (await h.AuditAsync()).Count);
    }

    [Fact]
    public async Task Mcp_ProcessReceivesTheResolvedSecretInItsEnvironment()
    {
        var h = new Harness();
        await h.SetSecretAsync("probe-secret", FakeToken);
        var outputFile = Path.Combine(Path.GetTempPath(), $"lari_mcp_secret_{Guid.NewGuid():N}.txt");
        try
        {
            var command = OperatingSystem.IsWindows() ? "cmd" : "sh";
            var arguments = OperatingSystem.IsWindows()
                ? $"/c echo %LARI_PROBE_SECRET%>\"{outputFile}\" & ping -n 100 127.0.0.1"
                : $"-c \"printf '%s' \\\"$LARI_PROBE_SECRET\\\" > '{outputFile}'; sleep 100\"";
            var server = await h.Service.CreateMcpServerAsync(
                Tenant,
                new SaveMcpServerCommand("Probe", command, arguments, null, true)
                {
                    SecretEnvironmentVariables = new Dictionary<string, string> { ["LARI_PROBE_SECRET"] = "probe-secret" }
                },
                TestContext.Current.CancellationToken);
            var tool = new ManagedMcpTool("noop", "secret_probe", "Probe", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
            await h.Catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, TestContext.Current.CancellationToken);
            var invoker = new ManagedToolInvoker(
                h.Catalog,
                OutboundHttpClients.FromUnguarded(new HttpClient(h.Handler)),
                mcpCallTimeout: TimeSpan.FromSeconds(120),
                mcpCommandAllowlist: new McpCommandAllowlist([command]),
                secrets: h.Secrets,
                credentialMigrator: h.Migrator);

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var written = string.Empty;
            var watcher = Task.Run(async () =>
            {
                while (!cancellation.IsCancellationRequested)
                {
                    try
                    {
                        written = await File.ReadAllTextAsync(outputFile, cancellation.Token);
                    }
                    catch (IOException)
                    {
                        // Not created yet, or being written.
                    }

                    if (written.Contains(FakeToken, StringComparison.Ordinal))
                    {
                        cancellation.Cancel();
                        return;
                    }

                    await Task.Delay(20, cancellation.Token);
                }
            }, TestContext.Current.CancellationToken);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                invoker.InvokeAsync(
                    new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), Tenant),
                    cancellation.Token).AsTask());
            cancellation.Cancel();
            try { await watcher; } catch (OperationCanceledException) { }

            Assert.Contains(FakeToken, written);
        }
        finally
        {
            if (File.Exists(outputFile))
            {
                File.Delete(outputFile);
            }
        }
    }

    private static async Task<ApiToolRecord> CreateLegacyAsync(Harness h, Dictionary<string, string> headers)
    {
        // A definition saved before secret references existed: the management service without authentication stores it as is.
        var plain = new DefaultIntegrationManagementService(h.Catalog);
        return await plain.CreateApiToolAsync(
            Tenant,
            new SaveApiToolCommand(
                "Legacy",
                "Looks up an item.",
                "GET",
                "https://api.example.com/items/1",
                null,
                "application/json",
                headers,
                [],
                true,
                ToolRisk.ReadOnly,
                false,
                [],
                [],
                10),
            TestContext.Current.CancellationToken);
    }

    private sealed class FakeEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText)
            => (Convert.ToBase64String(Encoding.UTF8.GetBytes("enc:" + plainText)), "iv");

        public string Decrypt(string encryptedValue, string iv)
            => Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue))["enc:".Length..];
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public Dictionary<string, string>? LastRequestHeaders { get; private set; }

        public string? Header(string name)
            => LastRequestHeaders is not null && LastRequestHeaders.TryGetValue(name, out var value) ? value : null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestHeaders = request.Headers.ToDictionary(
                header => header.Key,
                header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class CapturingLogger : ILogger<IntegrationCredentialMigrator>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_messages)
            {
                _messages.Add(formatter(state, exception) + exception);
            }
        }
    }
}
