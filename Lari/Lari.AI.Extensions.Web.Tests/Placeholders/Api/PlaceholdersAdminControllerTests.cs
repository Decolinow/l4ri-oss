using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Collections;
using System.Reflection;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Placeholders.Api;

public sealed class PlaceholdersAdminControllerTests
{
    [Fact]
    public async Task ListCatalog_ReturnsSystemAndRegisteredRuntimePlaceholdersAsReadOnly()
    {
        var registry = new InMemoryPlaceholderRegistry([
            new PlaceholderDefinition
            {
                Name = "companyName",
                Description = "Tenant company name.",
                Source = PlaceholderSourceKind.Fixed,
                Value = "Acme"
            }
        ]);
        var controller = CreateController(registry, new CatalogProvider());

        var result = await controller.ListCatalog(TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        var registered = (IEnumerable)GetProperty(body, "registered")!;
        var system = (IEnumerable)GetProperty(body, "system")!;
        var runtime = (IEnumerable)GetProperty(body, "runtime")!;

        Assert.Contains(registered.Cast<object>(), item =>
            (string)GetProperty(item, "Name")! == "companyName");
        var systemItem = system.Cast<object>().Single(item =>
            (string)GetProperty(item, "Name")! == "userId");
        Assert.Equal("System", GetProperty(systemItem, "Source"));
        Assert.True((bool)GetProperty(systemItem, "isReadOnly")!);

        var runtimeItem = runtime.Cast<object>().Single(item =>
            (string)GetProperty(item, "Name")! == "module.value");
        Assert.Equal("Runtime", GetProperty(runtimeItem, "Source"));
        Assert.Equal("Test module", GetProperty(runtimeItem, "OwnerModule"));
        Assert.True((bool)GetProperty(runtimeItem, "isReadOnly")!);
    }

    [Fact]
    public void ListReservedNames_IncludesApprovalGrantedWithTheOtherSystemNames()
    {
        var controller = CreateController(new InMemoryPlaceholderRegistry([]));

        var result = controller.ListReservedNames();

        var names = Assert.IsAssignableFrom<IEnumerable<string>>(
            Assert.IsType<OkObjectResult>(result).Value).ToArray();
        Assert.Contains("approvalGranted", names);
        Assert.Equal(11, names.Length);
        Assert.Contains("timeHour", names);
        Assert.Contains("userId", names);
    }

    [Fact]
    public async Task ListCatalog_SystemListIncludesApprovalGrantedOwnedBySystemRuntime()
    {
        var controller = CreateController(new InMemoryPlaceholderRegistry([]));

        var result = await controller.ListCatalog(TestContext.Current.CancellationToken);

        var body = Assert.IsType<OkObjectResult>(result).Value!;
        var system = (IEnumerable)GetProperty(body, "system")!;
        var item = system.Cast<object>().Single(entry =>
            (string)GetProperty(entry, "Name")! == "approvalGranted");
        Assert.Equal("System runtime", GetProperty(item, "OwnerModule"));
        Assert.False(string.IsNullOrWhiteSpace((string?)GetProperty(item, "Description")));
    }

    [Theory]
    [InlineData("tenant-a", "approvalGranted")]
    [InlineData("tenant-b", "APPROVALGRANTED")]
    public async Task Create_WhenNameIsApprovalGranted_RejectsForEveryTenant(string tenantId, string name)
    {
        var registry = new InMemoryPlaceholderRegistry([]);
        var controller = CreateController(registry, tenantId);

        var result = await controller.Create(
            new SavePlaceholderRequest(name, null, PlaceholderSourceKind.Fixed, "x", null, null, null),
            TestContext.Current.CancellationToken);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("reserved system placeholder", badRequest.Value!.ToString());
        Assert.Empty(await registry.ListAsync(tenantId, TestContext.Current.CancellationToken));
    }

    private static PlaceholdersAdminController CreateController(
        IPlaceholderRegistry registry,
        params IRuntimePlaceholderProvider[] providers)
        => CreateController(registry, null, providers);

    private static PlaceholdersAdminController CreateController(
        IPlaceholderRegistry registry,
        string? tenantId,
        params IRuntimePlaceholderProvider[] providers)
    {
        var controller = new PlaceholdersAdminController(registry, providers);
        var httpContext = new DefaultHttpContext();
        if (tenantId is not null)
        {
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(LariClaimTypes.TenantId, tenantId)], "test"));
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static object? GetProperty(object value, string name)
        => value.GetType().GetProperty(
            name,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.GetValue(value);

    private sealed class CatalogProvider : IRuntimePlaceholderProvider
    {
        public IReadOnlyList<PlaceholderDescriptor> Descriptors { get; } =
        [
            new()
            {
                Name = "module.value",
                Description = "A test runtime value.",
                OwnerModule = "Test module"
            }
        ];

        public bool CanResolve(string name)
            => name.Equals("module.value", StringComparison.OrdinalIgnoreCase);

        public ValueTask<string?> ResolveAsync(
            string name,
            PlaceholderResolutionContext context,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<string?>(CanResolve(name) ? "value" : null);
    }
}
