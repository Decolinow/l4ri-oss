using Lari.AI.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Hosting.Tests;

public sealed class LocalDiskLayoutValidatorTests
{
    private static readonly string Base = Path.Combine(Path.GetTempPath(), "l4ri-layout-tests");

    private static string P(string name) => Path.Combine(Base, name);

    private static IConfiguration Config(params (string Key, string Value)[] settings)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    [Fact]
    public void Defaults_DoNotOverlap()
        => LocalDiskLayoutValidator.Validate(Config());

    [Fact]
    public void SeparateFolders_Pass()
        => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("workspace")),
            ("Runtime:CliAgents:WorkspaceRoot", P("cli")),
            ("Lari:DataProtection:KeysPath", P("keys")),
            ("Modules:storage:local:RootPath", P("storage"))));

    [Fact]
    public void EveryOverlappingPair_Fails_NamingBothSettings()
    {
        // equal, a inside b and b inside a, for each pair of the four folders
        var settings = new[]
        {
            "Agent:WorkspaceDirectory",
            "Runtime:CliAgents:WorkspaceRoot",
            "Lari:DataProtection:KeysPath",
            "Modules:storage:local:RootPath",
        };

        foreach (var a in settings)
        {
            foreach (var b in settings.Where(s => s != a))
            {
                AssertOverlap(a, P("one"), b, P("one"));
                // The key ring may sit strictly inside the workspace (the shared volume of a replicated install).
                var secondInsideFirstAllowed = (a, b) is ("Agent:WorkspaceDirectory", "Lari:DataProtection:KeysPath");
                var firstInsideSecondAllowed = (a, b) is ("Lari:DataProtection:KeysPath", "Agent:WorkspaceDirectory");
                if (!secondInsideFirstAllowed) AssertOverlap(a, P("one"), b, Path.Combine(P("one"), "inner"));
                if (!firstInsideSecondAllowed) AssertOverlap(a, Path.Combine(P("one"), "inner"), b, P("one"));
            }
        }
    }

    [Fact]
    public void TheNestedWorkspaceOfTheOldChart_Fails()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LocalDiskLayoutValidator.Validate(Config(
            ("Modules:storage:local:RootPath", "/var/lib/lari/storage"),
            ("Agent:WorkspaceDirectory", "/var/lib/lari/storage/workspace"))));

        Assert.Contains("Agent:WorkspaceDirectory", ex.Message);
        Assert.Contains("Modules:storage:local:RootPath", ex.Message);
    }

    [Fact]
    public void ABasePathMovesTheProviderFolder()
    {
        // the workspace sits beside the base path folder, not inside it: allowed
        LocalDiskLayoutValidator.Validate(Config(
            ("Modules:storage:local:RootPath", P("data")),
            ("Modules:storage:local:BasePath", "lari/prod"),
            ("Agent:WorkspaceDirectory", P("data") + Path.DirectorySeparatorChar + "workspace")));

        // inside the base path folder: refused, and the message names the base path as part of the setting
        var ex = Assert.Throws<InvalidOperationException>(() => LocalDiskLayoutValidator.Validate(Config(
            ("Modules:storage:local:RootPath", P("data")),
            ("Modules:storage:local:BasePath", "lari/prod"),
            ("Agent:WorkspaceDirectory", Path.Combine(P("data"), "lari", "prod", "workspace")))));
        Assert.Contains("Modules:storage:local:BasePath", ex.Message);
    }

    [Fact]
    public void TheWorkspaceAndItsOutboxAndExportTemp_AreAllowed()
        => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("workspace")),
            ("Modules:storage:local:RootPath", P("storage")),
            ("Billing:Ledger:Outbox:Path", ".lari-system/ledger-outbox"),
            ("Billing:Export:TempPath", ".lari-system/export-tmp")));

    [Fact]
    public void AnOutboxInsideTheProviderFolder_Fails()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("workspace")),
            ("Modules:storage:local:RootPath", P("storage")),
            ("Billing:Ledger:Outbox:Path", Path.Combine(P("storage"), "outbox")))));

        Assert.Contains("Billing:Ledger:Outbox:Path", ex.Message);
        Assert.Contains("Modules:storage:local:RootPath", ex.Message);
    }

    [Fact]
    public void TheKeyRingAndTheSealedCliSessions_MayLiveOnTheSharedWorkspaceVolume()
        => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("workspace")),
            ("Modules:storage:local:RootPath", P("storage")),
            ("Runtime:CliAgents:WorkspaceRoot", P("cli")),
            ("Runtime:CliAgents:SessionsRoot", Path.Combine(P("workspace"), "cli-sessions")),
            ("Lari:DataProtection:KeysPath", Path.Combine(P("workspace"), ".dataprotection"))));

    [Fact]
    public void TheDefaultSessionsFolderUnderTheCliRoot_IsAllowed()
        => LocalDiskLayoutValidator.Validate(Config(
            ("Runtime:CliAgents:WorkspaceRoot", P("cli")),
            ("Runtime:CliAgents:SessionsRoot", Path.Combine(P("cli"), "sessions"))));

    [Fact]
    public void TheSharedVolumeFolders_StillMustNotOverlapEachOtherOrTheProviderFolder()
    {
        var inProvider = Assert.Throws<InvalidOperationException>(() => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("workspace")),
            ("Modules:storage:local:RootPath", P("storage")),
            ("Runtime:CliAgents:SessionsRoot", Path.Combine(P("storage"), "cli-sessions")))));
        Assert.Contains("Runtime:CliAgents:SessionsRoot", inProvider.Message);

        var same = Assert.Throws<InvalidOperationException>(() => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("workspace")),
            ("Runtime:CliAgents:SessionsRoot", P("workspace")))));
        Assert.Contains("Runtime:CliAgents:SessionsRoot", same.Message);

        var keysInSessions = Assert.Throws<InvalidOperationException>(() => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("workspace")),
            ("Runtime:CliAgents:SessionsRoot", Path.Combine(P("workspace"), "shared")),
            ("Lari:DataProtection:KeysPath", Path.Combine(P("workspace"), "shared", "keys")))));
        Assert.Contains("Lari:DataProtection:KeysPath", keysInSessions.Message);
    }

    [Fact]
    public void SiblingFoldersWithACommonNamePrefix_DoNotOverlap()
        => LocalDiskLayoutValidator.Validate(Config(
            ("Agent:WorkspaceDirectory", P("storage-workspace")),
            ("Modules:storage:local:RootPath", P("storage"))));

    private static void AssertOverlap(string settingA, string pathA, string settingB, string pathB)
    {
        var settings = new Dictionary<string, string>
        {
            ["Agent:WorkspaceDirectory"] = P("w-default"),
            ["Runtime:CliAgents:WorkspaceRoot"] = P("c-default"),
            ["Lari:DataProtection:KeysPath"] = P("k-default"),
            ["Modules:storage:local:RootPath"] = P("s-default"),
        };
        settings[settingA] = pathA;
        settings[settingB] = pathB;

        var ex = Assert.Throws<InvalidOperationException>(() => LocalDiskLayoutValidator.Validate(
            Config(settings.Select(s => (s.Key, s.Value)).ToArray())));

        Assert.Contains(settingA, ex.Message);
        Assert.Contains(settingB, ex.Message);
    }
}
