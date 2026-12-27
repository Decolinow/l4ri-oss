using System.Reflection;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

/// <summary>A tool that declares neither a role nor a permission runs for anyone, with no identity at all: only a deliberate list may.</summary>
public sealed class BuiltInToolPermissionDeclarationTests
{
    private static readonly string[] OpenTools = ["generate_guid", "get_random_number", "get_current_datetime"];

    [Fact]
    public void EveryBuiltInToolDeclaresARoleOrAPermission_ExceptTheDeliberatelyOpenOnes()
    {
        var open = typeof(FileSystemTools).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(method => (Method: method, Tool: method.GetCustomAttribute<LariToolAttribute>()))
            .Where(entry => entry.Tool is not null && entry.Tool.RequiredPermissions.Length == 0 && entry.Tool.RequiredRoles.Length == 0)
            .Select(entry => entry.Tool!.Name ?? entry.Method.Name)
            .Order()
            .ToArray();

        Assert.Equal(OpenTools.Order().ToArray(), open.Where(name => OpenTools.Contains(name)).ToArray());
        Assert.Empty(open.Except(OpenTools));
    }
}
