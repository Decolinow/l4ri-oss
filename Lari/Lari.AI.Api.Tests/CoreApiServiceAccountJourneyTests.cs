using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The accounts the operator lists in <c>Authentication:ServiceAccountUserIds</c> are marked <c>isServiceAccount</c> wherever the API
/// describes a user. The user list is compared with the recorded payload that the web package's tests render, so a change of the wire
/// shape shows up on both sides. Set <c>LARI_UPDATE_WIRE_FIXTURES=1</c> to record it again.
/// </summary>
public sealed partial class CoreApiServiceAccountJourneyTests
{
    private const string Password = "Valid-password-42!";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheListedAccountIsMarkedInTheUserListTheUpdateAnswerAndItsOwnProfile()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var service = await factory.Services.GetRequiredService<ILariAuthenticationService>().RegisterAsync(
            new RegisterUserCommand(admin.TenantId, "stage-runner@example.test", "Stage runner", Password, ["viewer"], UserName: "stage-runner"),
            Ct);
        factory.Services.GetRequiredService<IConfiguration>()["Authentication:ServiceAccountUserIds"] = $" other-id, {service.UserId} ";

        var users = await admin.Client.GetFromJsonAsync<JsonArray>("/api/admin/users", Ct);
        var listed = users!.Single(user => (string?)user!["userName"] == "stage-runner")!;
        var person = users!.Single(user => (string?)user!["userName"] == admin.UserName)!;
        Assert.True((bool?)listed["isServiceAccount"]);
        Assert.False((bool?)person["isServiceAccount"]);

        using var updated = await admin.Client.PutAsJsonAsync(
            $"/api/admin/users/{service.UserId}", new { isActive = true, profileIds = new[] { "viewer" } }, Ct);
        updated.EnsureSuccessStatusCode();
        Assert.True((await updated.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("isServiceAccount").GetBoolean());

        using var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login", new { tenantId = admin.TenantId, identifier = "stage-runner", password = Password }, Ct);
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(session.GetProperty("profile").GetProperty("isServiceAccount").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me", Ct);
        Assert.True(me.GetProperty("isServiceAccount").GetBoolean());

        Match(new JsonArray(person.DeepClone(), listed.DeepClone()), admin.UserName);
    }

    private static void Match(JsonArray users, string adminUserName)
    {
        var options = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var json = users.ToJsonString(options).Replace(adminUserName, "admin", StringComparison.Ordinal);
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        json = Identifier().Replace(json, match =>
        {
            if (!ids.TryGetValue(match.Value, out var number)) ids[match.Value] = number = ids.Count + 1;
            return $"00000000-0000-0000-0000-{number:D12}";
        });
        json = Instant().Replace(json, "2026-12-13T10:00:00+00:00");
        json = Version().Replace(json, "\"version\": 1") + "\n";

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Lari.slnx"))) directory = directory.Parent;
        var path = Path.Combine(
            directory!.FullName, "frontend", "packages", "web", "tests", "ui", "features", "admin-users", "usersWire", "serviceAccount.json");
        if (Environment.GetEnvironmentVariable("LARI_UPDATE_WIRE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
            return;
        }

        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), json);
    }

    [GeneratedRegex("(?<![0-9a-f])(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})(?![0-9a-f])", RegexOptions.IgnoreCase)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})")]
    private static partial Regex Instant();

    [GeneratedRegex("\"version\": [0-9]+")]
    private static partial Regex Version();
}
