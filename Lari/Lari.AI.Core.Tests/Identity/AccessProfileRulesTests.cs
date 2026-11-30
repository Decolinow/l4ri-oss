using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Identity;

public sealed class AccessProfileRulesTests
{
    [Fact]
    public void ACustomIdIsApfAnd26Base32CharactersAndEveryIdIsNew()
    {
        var ids = Enumerable.Range(0, 200).Select(_ => AccessProfileRules.NewCustomId()).ToArray();

        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.All(ids, id =>
        {
            Assert.StartsWith("apf_", id, StringComparison.Ordinal);
            Assert.Equal(4 + 26, id.Length);
            Assert.True(AccessProfileRules.IsCustomId(id));
        });
        Assert.False(AccessProfileRules.IsCustomId("viewer"));
        Assert.False(AccessProfileRules.IsCustomId("apf_short"));
        Assert.False(AccessProfileRules.IsCustomId(null));
    }

    [Theory]
    [InlineData("  Run auditor  ", "Run auditor")]
    [InlineData("Ｒｕｎ ａｕｄｉｔｏｒ", "Run auditor")]
    public void ANameIsTrimmedAndNormalizedToNfkc(string input, string expected)
    {
        Assert.True(AccessProfileRules.TryNormalizeName(input, out var normalized, out var error));
        Assert.Equal(expected, normalized);
        Assert.Null(error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("name with \u0007 control")]
    [InlineData("line one\nline two")]
    public void ANameThatIsTooShortOrHasControlCharactersIsInvalid(string? input)
    {
        Assert.False(AccessProfileRules.TryNormalizeName(input, out _, out var error));
        Assert.Equal("invalid_name", error);
    }

    [Fact]
    public void ANameLongerThan60CharactersIsInvalid()
    {
        Assert.True(AccessProfileRules.TryNormalizeName(new string('a', AccessProfileLimits.NameMaxLength), out _, out _));
        Assert.False(AccessProfileRules.TryNormalizeName(new string('a', AccessProfileLimits.NameMaxLength + 1), out _, out var error));
        Assert.Equal("invalid_name", error);
    }

    [Fact]
    public void TheNameKeyIgnoresCaseAndWidthSoLookalikesCollide()
    {
        var plain = AccessProfileRules.NameKey("Supervisor");

        Assert.Equal(plain, AccessProfileRules.NameKey("SUPERVISOR"));
        Assert.Equal(plain, AccessProfileRules.NameKey("Ｓｕｐｅｒｖｉｓｏｒ"));
        Assert.NotEqual(plain, AccessProfileRules.NameKey("Supervisors"));
    }

    [Theory]
    [InlineData("Аdministrator")]
    [InlineData("аdministrator")]
    [InlineData("Administratоr")]
    [InlineData("Admіnistrator")]
    [InlineData("Αdministrator")]
    [InlineData("Admin1strator")]
    [InlineData("AdmInistrator")]
    [InlineData("Adm|nistrator")]
    [InlineData("Adrninistrator")]
    [InlineData("Administrâtor")]
    [InlineData("Administrat0r")]
    [InlineData("Аdmіnіstrаtоr")]
    public void ANameThatOnlyImitatesAReservedNameHasTheSameKey(string imitation)
    {
        Assert.Equal(AccessProfileRules.NameKey("Administrator"), AccessProfileRules.NameKey(imitation));
        Assert.True(BuiltInAccessProfiles.IsReservedNameKey(AccessProfileRules.NameKey(imitation)), imitation);
    }

    [Theory]
    [InlineData("Operators", "Operations")]
    [InlineData("Supervisor", "Supervisors")]
    [InlineData("Viewer", "Reviewer")]
    public void DifferentNamesKeepDifferentKeys(string left, string right)
        => Assert.NotEqual(AccessProfileRules.NameKey(left), AccessProfileRules.NameKey(right));

    [Fact]
    public void ABuiltInNameIsReservedWhateverItsCase()
    {
        foreach (var name in new[] { "Administrator", "DEVELOPER", "operator", "Viewer" })
        {
            Assert.True(BuiltInAccessProfiles.IsReservedNameKey(AccessProfileRules.NameKey(name)), name);
        }

        Assert.False(BuiltInAccessProfiles.IsReservedNameKey(AccessProfileRules.NameKey("Auditor")));
    }

    [Fact]
    public void ADescriptionIsLimitedInLengthAndLines()
    {
        Assert.True(AccessProfileRules.TryNormalizeDescription(null, out var empty, out _));
        Assert.Equal(string.Empty, empty);
        Assert.True(AccessProfileRules.TryNormalizeDescription("one\ntwo\nthree\nfour", out _, out _));
        Assert.False(AccessProfileRules.TryNormalizeDescription("1\n2\n3\n4\n5", out _, out var lines));
        Assert.Equal("invalid_description", lines);
        Assert.False(AccessProfileRules.TryNormalizeDescription(new string('d', AccessProfileLimits.DescriptionMaxLength + 1), out _, out var length));
        Assert.Equal("invalid_description", length);
    }

    [Theory]
    [InlineData("lari.runs.execute", true)]
    [InlineData("mail.send", true)]
    [InlineData("crm:contacts.write", true)]
    [InlineData("ab", false)]
    [InlineData("has space", false)]
    [InlineData("UPPER.case", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void APermissionIdHasTheDocumentedShape(string? id, bool valid)
        => Assert.Equal(valid, AccessProfileRules.IsValidPermissionId(id));

    [Fact]
    public void PermissionsAreTrimmedDeduplicatedAndSortedOrdinally()
    {
        var normalized = AccessProfileRules.NormalizePermissions([" lari.runs.execute", "lari.audit.read", "lari.runs.execute", ""]);

        Assert.Equal(["lari.audit.read", "lari.runs.execute"], normalized);
        Assert.Empty(AccessProfileRules.NormalizePermissions(null));
    }

    [Fact]
    public void TheFourBuiltInProfilesAreCodeAtVersionZeroAndNeverHoldAHostLevelPermission()
    {
        Assert.Equal(
            ["administrator", "developer", "operator", "viewer"],
            BuiltInAccessProfiles.All.Select(profile => profile.Id).ToArray());
        Assert.All(BuiltInAccessProfiles.All, profile =>
        {
            Assert.True(profile.BuiltIn);
            Assert.Equal(0, profile.Version);
            Assert.Equal(string.Empty, profile.TenantId);
            Assert.DoesNotContain(profile.Permissions, LariPermissionCatalog.IsHostLevel);
            Assert.Equal(profile.Permissions.Order(StringComparer.Ordinal).ToArray(), profile.Permissions.ToArray());
        });
        Assert.Equal(LariPermissionCatalog.TenantLevelIds.Order(StringComparer.Ordinal), BuiltInAccessProfiles.Administrator.Permissions);
        Assert.Equal(BuiltInAccessProfiles.Viewer, BuiltInAccessProfiles.Find(" VIEWER "));
        Assert.Null(BuiltInAccessProfiles.Find("apf_00000000000000000000000000"));
    }

    [Fact]
    public void TheHostLevelPermissionsAreTheTwoOnTheMembershipAndNoneIsTenantLevel()
    {
        Assert.True(LariPermissionCatalog.IsHostLevel(LariPermissions.TenantsManage));
        Assert.True(LariPermissionCatalog.IsHostLevel(LariPermissions.PlatformView));
        Assert.DoesNotContain(LariPermissions.TenantsManage, LariPermissionCatalog.TenantLevelIds);
        Assert.DoesNotContain(LariPermissions.PlatformView, LariPermissionCatalog.TenantLevelIds);
        Assert.False(LariPermissionCatalog.IsHostLevel(LariPermissions.RunsExecute));
    }
}
