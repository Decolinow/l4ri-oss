using System.Text.Json.Nodes;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Tools.Domain;

public class ApprovalArgumentsTests
{
    [Fact]
    public void Redact_KeepsTheShapeAndTheValuesOfAnOrdinaryObject()
    {
        var result = ApprovalArguments.Redact("""{"title":"Launch","sections":[{"name":"hook","body":"Hello"}],"count":3,"flag":true}""")!;

        Assert.False(result.Truncated);
        Assert.Empty(result.TruncatedFields);
        var json = result.Value;
        Assert.Equal("Launch", (string?)json["title"]);
        Assert.Equal("hook", (string?)json["sections"]![0]!["name"]);
        Assert.Equal(3, (int?)json["count"]);
        Assert.True((bool?)json["flag"]);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("apiKey")]
    [InlineData("api_key")]
    [InlineData("accessToken")]
    [InlineData("clientSecret")]
    [InlineData("Authorization")]
    [InlineData("connectionString")]
    [InlineData("pwd")]
    public void Redact_MasksTheValueOfASensitiveKeyAtAnyDepth(string key)
    {
        var result = ApprovalArguments.Redact("{\"" + key + "\":\"hunter2-value\",\"nested\":{\"inner\":[{\"" + key + "\":\"hunter2-value\"}]}}")!;

        var text = result.Value.ToJsonString();
        Assert.DoesNotContain("hunter2-value", text);
        Assert.Equal(SensitiveText.Mask, (string?)result.Value[key]);
        Assert.Equal(SensitiveText.Mask, (string?)result.Value["nested"]!["inner"]![0]![key]);
    }

    [Theory]
    [InlineData("auth")]
    [InlineData("x-auth-token")]
    [InlineData("dsn")]
    [InlineData("sas")]
    [InlineData("otp")]
    [InlineData("pin")]
    [InlineData("ssn")]
    [InlineData("sasToken")]
    [InlineData("secretKey")]
    [InlineData("privateKey")]
    [InlineData("X-Api-Key")]
    public void Redact_MasksMoreNamesOfSecrets(string key)
    {
        var result = ApprovalArguments.Redact("{\"" + key + "\":\"hunter2-value\"}")!;

        Assert.Equal(SensitiveText.Mask, (string?)result.Value[key]);
    }

    [Theory]
    [InlineData("passage")]
    [InlineData("bypass")]
    [InlineData("passenger")]
    [InlineData("compass")]
    [InlineData("keyword")]
    [InlineData("spinner")]
    [InlineData("author")]
    [InlineData("pinned")]
    public void Redact_KeepsTheValueOfANameThatOnlyContainsASensitiveLookingSyllable(string key)
    {
        var result = ApprovalArguments.Redact("{\"" + key + "\":\"plain words\"}")!;

        Assert.Equal("plain words", (string?)result.Value[key]);
        Assert.False(SensitiveText.IsSensitiveName(key));
    }

    [Theory]
    [InlineData("""{"headers":[{"name":"X-Api-Key","value":"abc123"},{"name":"Accept","value":"json"}]}""")]
    [InlineData("""{"env":[{"key":"DB_PASSWORD","value":"abc123"},{"key":"MODE","value":"json"}]}""")]
    [InlineData("""{"headers":{"name":"Authorization","value":"abc123"},"other":{"name":"Accept","value":"json"}}""")]
    public void Redact_MasksTheValueNextToANameThatIsSensitive_AndKeepsTheOthers(string json)
    {
        var text = ApprovalArguments.Redact(json)!.Value.ToJsonString();

        Assert.DoesNotContain("abc123", text);
        Assert.Contains("json", text);
    }

    [Fact]
    public void RedactSecrets_MasksTheValueOfAHeaderPairInText_AndLeavesPassageAlone()
    {
        var text = SensitiveText.RedactSecrets("""x-api-key: abc123456 and "passage": "keep this" and passage=keep and Auth: abc999""");

        Assert.DoesNotContain("abc123456", text);
        Assert.DoesNotContain("abc999", text);
        Assert.Contains("keep this", text);
        Assert.Contains("passage=keep", text);
    }

    [Fact]
    public void Redact_MasksMaskedKeysWhatEverTheValueKind()
    {
        var result = ApprovalArguments.Redact("""{"token":{"a":1},"secret":42}""")!;

        Assert.Equal(SensitiveText.Mask, (string?)result.Value["token"]);
        Assert.Equal(SensitiveText.Mask, (string?)result.Value["secret"]);
    }

    [Fact]
    public void Redact_MasksSecretsInsideOrdinaryValues()
    {
        var result = ApprovalArguments.Redact(
            """{"note":"call with Authorization: Bearer abcdefghijklmnop1234 now","db":"Server=db;User Id=sa;Password=p4ss;Database=x","other":"Server=db;Pwd=p4ss2;","key":"sk-abcdefghijklmnop"}""")!;

        var text = result.Value.ToJsonString();
        Assert.DoesNotContain("abcdefghijklmnop1234", text);
        Assert.DoesNotContain("p4ss", text);
        Assert.DoesNotContain("sk-abcdefghijklmnop", text);
        Assert.Contains("Database=x", text);
    }

    [Fact]
    public void Redact_CutsAValueOverThePerValueCapAndFlagsTheField()
    {
        var long16k = new string('a', ApprovalArguments.MaxValueLength + 500);
        var result = ApprovalArguments.Redact("{\"short\":\"ok\",\"body\":\"" + long16k + "\",\"list\":[\"x\",\"" + long16k + "\"]}")!;

        Assert.True(result.Truncated);
        Assert.Equal(["body", "list[1]"], result.TruncatedFields);
        var body = (string)result.Value["body"]!;
        Assert.EndsWith(ApprovalArguments.TruncationMarker, body, StringComparison.Ordinal);
        Assert.Equal(ApprovalArguments.MaxValueLength + ApprovalArguments.TruncationMarker.Length, body.Length);
        Assert.Equal("ok", (string?)result.Value["short"]);
    }

    [Fact]
    public void Redact_StopsAtTheTotalCapAndMarksTheLaterValues()
    {
        var chunk = new string('b', ApprovalArguments.MaxValueLength - 10);
        var properties = string.Join(",", Enumerable.Range(0, 8).Select(i => $"\"f{i}\":\"{chunk}\""));
        var result = ApprovalArguments.Redact("{" + properties + "}")!;

        Assert.True(result.Truncated);
        Assert.NotEmpty(result.TruncatedFields);
        Assert.Contains("f7", result.TruncatedFields);
        Assert.True(result.Value.ToJsonString().Length <= ApprovalArguments.MaxTotalLength + 2_000);
    }

    [Fact]
    public void Redact_DoesNotCutAtAHalfSurrogate()
    {
        var text = new string('a', ApprovalArguments.MaxValueLength - 1) + "😀tail";
        var result = ApprovalArguments.Redact("{\"v\":\"" + text + "\"}")!;

        var value = (string)result.Value["v"]!;
        Assert.True(result.Truncated);
        Assert.False(char.IsHighSurrogate(value[value.Length - ApprovalArguments.TruncationMarker.Length - 1]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    public void Redact_ReturnsNullWhenThereIsNoObject(string? json)
    {
        Assert.Null(ApprovalArguments.Redact(json));
    }

    [Fact]
    public void Redact_BoundsNesting()
    {
        var json = string.Concat(Enumerable.Repeat("{\"a\":", 100)) + "1" + new string('}', 100);

        var result = ApprovalArguments.Redact(json);

        // Either way no exception, and the deep part is replaced by a marker.
        Assert.NotNull(result);
        Assert.True(result!.Truncated);
    }

    [Fact]
    public void ToolDescriptor_IncludesRedactedArgumentsInApprovalsByDefault()
    {
        var descriptor = new ToolDescriptor("t", "d", []);

        Assert.False(descriptor.HideApprovalArguments);
        Assert.IsType<JsonObject>(ApprovalArguments.Redact("{}")!.Value);
    }
}
