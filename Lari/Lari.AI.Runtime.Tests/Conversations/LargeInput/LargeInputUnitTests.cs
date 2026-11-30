using System.Text;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.LargeInput;

public sealed class ChatInputOptionsTests
{
    [Fact]
    public void Defaults_AreTheDocumentedOnes()
    {
        var options = ChatInputOptions.FromConfiguration(new ConfigurationBuilder().Build());

        Assert.Equal(5_000_000, options.MaxInputCharacters);
        Assert.Equal(12_000, options.InlineInputCharacters);
        Assert.Equal(1_500, options.PreviewCharacters);
        Assert.Equal(1_000, options.MaxLineCharacters);
        Assert.Equal(TimeSpan.FromDays(30), options.LargeInputRetention);
        Assert.Equal(200L * 1024 * 1024, options.MaxLargeInputBytesPerSession);
        Assert.Equal(2L * 1024 * 1024 * 1024, options.MaxLargeInputBytesPerUser);
        Assert.Equal(200, options.MaxLargeInputFilesPerSession);
    }

    [Fact]
    public void ConfigurationKeys_UnderLariChat_AreRead()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Chat:MaxInputCharacters"] = "900000",
            ["Lari:Chat:InlineInputCharacters"] = "4000",
            ["Lari:Chat:PreviewCharacters"] = "800",
            ["Lari:Chat:MaxLineCharacters"] = "500",
            ["Lari:Chat:LargeInputRetention"] = "7.00:00:00",
            ["Lari:Chat:MaxLargeInputBytesPerSession"] = "5242880",
            ["Lari:Chat:MaxLargeInputBytesPerUser"] = "10485760",
            ["Lari:Chat:MaxLargeInputFilesPerSession"] = "7"
        }).Build();

        var options = ChatInputOptions.FromConfiguration(configuration);

        Assert.Equal(900_000, options.MaxInputCharacters);
        Assert.Equal(4_000, options.InlineInputCharacters);
        Assert.Equal(800, options.PreviewCharacters);
        Assert.Equal(500, options.MaxLineCharacters);
        Assert.Equal(TimeSpan.FromDays(7), options.LargeInputRetention);
        Assert.Equal(5_242_880, options.MaxLargeInputBytesPerSession);
        Assert.Equal(10_485_760, options.MaxLargeInputBytesPerUser);
        Assert.Equal(7, options.MaxLargeInputFilesPerSession);
    }

    [Theory]
    [InlineData("MaxInputCharacters", "500", "MaxInputCharacters")]
    [InlineData("InlineInputCharacters", "999", "InlineInputCharacters")]
    [InlineData("InlineInputCharacters", "6000000", "cannot be greater than Lari:Chat:MaxInputCharacters")]
    [InlineData("PreviewCharacters", "100", "PreviewCharacters")]
    [InlineData("PreviewCharacters", "13000", "cannot be greater than Lari:Chat:InlineInputCharacters")]
    [InlineData("MaxLineCharacters", "50", "MaxLineCharacters")]
    [InlineData("LargeInputRetention", "00:10:00", "at least one hour")]
    [InlineData("InlineInputCharacters", "200001", "between 1,000 and 200,000")]
    [InlineData("MaxInputCharacters", "50000001", "between 1,000 and 50,000,000")]
    [InlineData("PreviewCharacters", "11000", "notice overhead")]
    [InlineData("MaxLargeInputBytesPerSession", "1000", "MaxLargeInputBytesPerSession")]
    [InlineData("MaxLargeInputBytesPerUser", "1048576", "MaxLargeInputBytesPerUser")]
    [InlineData("MaxLargeInputFilesPerSession", "0", "MaxLargeInputFilesPerSession")]
    public void InvalidValues_FailAtStartupNamingTheKey(string key, string value, string expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"Lari:Chat:{key}"] = value })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => ChatInputOptions.FromConfiguration(configuration));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequestBodyLimit_FitsTheLargestMessageEvenWhenEveryCharacterIsEscaped()
    {
        var options = new ChatInputOptions { MaxInputCharacters = 5_000_000 };

        Assert.True(options.MaxRequestBodyBytes >= 5_000_000L * 6);
        Assert.True(options.MaxRequestBodyBytes <= int.MaxValue);
    }
}

public sealed class LargeInputTextTests
{
    [Fact]
    public void ShortLines_AreKeptAsTheyAre_AndCountedLikeReadFileCountsThem()
    {
        var result = LargeInputText.Normalize("one\ntwo\r\nthree\n", 1_000);

        Assert.Equal("one\ntwo\nthree\n", result.Text);
        Assert.Equal(3, result.Lines);
        Assert.False(result.Wrapped);
    }

    [Fact]
    public void ATextWithoutLineBreaks_IsWrappedAtSpaces_AndLosesNothing()
    {
        var text = string.Concat(Enumerable.Range(0, 5_000).Select(index => $"word{index:D4} "));

        var result = LargeInputText.Normalize(text, 400);

        Assert.True(result.Wrapped);
        Assert.All(result.Text.Split('\n'), line => Assert.True(line.Length <= 400));
        Assert.Equal(text, result.Text.Replace("\n", string.Empty));
        Assert.True(result.Lines > text.Length / 400);
    }

    [Fact]
    public void AnUnbrokenRun_IsCutHard_NeverInsideASurrogatePair()
    {
        var text = string.Concat(Enumerable.Repeat("\U0001F600", 1_000)); // 2,000 UTF-16 units, no space

        var result = LargeInputText.Normalize(text, 201);

        Assert.Equal(text, result.Text.Replace("\n", string.Empty));
        Assert.All(result.Text.Split('\n'), line =>
        {
            Assert.True(line.Length <= 201);
            if (line.Length > 0) Assert.False(char.IsHighSurrogate(line[^1]));
        });
    }

    [Theory]
    [InlineData(200_000, 200, 11)]
    [InlineData(200_000, 8_000, 150)]
    [InlineData(200_000, 20, 5)]
    public void LinesPerRead_FitsTheToolResultCap(long characters, long lines, int expected)
    {
        var perRead = LargeInputText.SuggestLinesPerRead(characters, lines);

        Assert.InRange(perRead, LargeInputText.MinLinesPerRead, LargeInputText.MaxLinesPerRead);
        Assert.Equal(expected, perRead);
    }

    [Fact]
    public void ApproximateTokens_IsAboutAQuarterOfTheCharacters()
        => Assert.Equal(50_000, LargeInputText.ApproximateTokens(200_000));
}

public sealed class LargeInputNoticeTests
{
    private static LargeInputNotice Notice(string preview = "the beginning", LargeInputDelivery delivery = LargeInputDelivery.File)
        => new("0123456789abcdef0123456789abcdef", "message-20261125-100000-89abcdef.txt", "chat-input/message-20261125-100000-89abcdef.txt",
            200_000, 4_000, 50_000, 42, preview, delivery);

    [Fact]
    public void Format_CarriesPreviewSizePathAndHowToReadIt()
    {
        var text = Notice().Format();

        Assert.Contains("Characters: 200000", text, StringComparison.Ordinal);
        Assert.Contains("Lines: 4000", text, StringComparison.Ordinal);
        Assert.Contains("ApproxTokens: 50000", text, StringComparison.Ordinal);
        Assert.Contains("Path for read_file/find_in_file/grep_search/get_file_info: chat-input/message-20261125-100000-89abcdef.txt", text, StringComparison.Ordinal);
        Assert.Contains("read_file (startLine and endLine, about 42 lines per call", text, StringComparison.Ordinal);
        Assert.Contains("grep_search or find_in_file", text, StringComparison.Ordinal);
        Assert.Contains("Do not load all of it at once", text, StringComparison.Ordinal);
        Assert.Contains("the beginning", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ReturnsWhatFormatWrote()
    {
        var original = Notice("line one\nline two");

        Assert.True(LargeInputNotice.TryParse("before\n" + original.Format() + "\nafter", out var parsed));

        Assert.Equal(original, parsed);
    }

    [Fact]
    public void Parse_ReadsAPreviewThatItselfContainsTheClosingLine()
    {
        var preview = "x\n" + LargeInputNotice.LastLine + "\ny";
        var text = Notice(preview).Format();

        Assert.True(LargeInputNotice.TryParse(text, out var parsed));

        Assert.Equal(preview, parsed.Preview);
    }

    [Theory]
    [InlineData("")]
    [InlineData("an ordinary message")]
    [InlineData("--- LARGE USER MESSAGE (FULL TEXT SAVED AS A FILE) ---\nno fields")]
    public void Parse_RejectsOrdinaryText(string text)
        => Assert.False(LargeInputNotice.TryParse(text, out _));

    [Fact]
    public void Format_WithoutAReadFileTool_SaysOnlyThePreviewWasDelivered()
    {
        var text = Notice().Format(["search_knowledge_base"]);

        Assert.Contains("Delivery: PreviewOnly", text, StringComparison.Ordinal);
        Assert.Contains("NOT delivered", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", text, StringComparison.Ordinal);
        Assert.DoesNotContain("chat-input/", text, StringComparison.Ordinal);
        Assert.Contains("the beginning", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Adapt_RewritesEveryNoticeForTheToolsOfTheRun_AndLeavesTheRestAlone()
    {
        var first = Notice("first").Format();
        var second = (Notice("second") with { FileId = "ffffffffffffffffffffffffffffffff" }).Format();
        var message = $"intro\n{first}\nmiddle\n{second}\nend";

        var without = LargeInputNotice.Adapt(message, ["write_file"]);
        var with = LargeInputNotice.Adapt(message, ["read_file"]);

        Assert.Equal(2, without.Split("Delivery: PreviewOnly").Length - 1);
        Assert.StartsWith("intro\n", without, StringComparison.Ordinal);
        Assert.Contains("\nmiddle\n", without, StringComparison.Ordinal);
        Assert.EndsWith("\nend", without, StringComparison.Ordinal);
        Assert.Equal(message, with);
        Assert.Equal("a plain message", LargeInputNotice.Adapt("a plain message", []));
    }

    [Fact]
    public void Adapt_TurnsACliAttachmentNoticeIntoTheFileToolsFormForAModelAgent()
    {
        var message = Notice(delivery: LargeInputDelivery.CliAttachment).Format();

        Assert.Contains("read-only file", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Path for read_file", message, StringComparison.Ordinal);

        var adapted = LargeInputNotice.Adapt(message, ["read_file"]);

        Assert.Contains("Delivery: File", adapted, StringComparison.Ordinal);
        Assert.Contains("Path for read_file/find_in_file/grep_search/get_file_info: chat-input/message-20261125-100000-89abcdef.txt", adapted, StringComparison.Ordinal);
        Assert.DoesNotContain("read-only file", adapted, StringComparison.Ordinal);
        Assert.Contains("Delivery: PreviewOnly", LargeInputNotice.Adapt(message, ["write_file"]), StringComparison.Ordinal);
    }

    [Fact]
    public void Canonicalize_RestoresThePathOfAnAdaptedNotice_SoTheDeliveryCanChangeBackAndForth()
    {
        var canonical = Notice().Format();
        var previewOnly = LargeInputNotice.Adapt(canonical, ["search_knowledge_base"]);
        var cli = LargeInputNotice.AdaptForExternal(canonical, new HashSet<string> { "message-20261125-100000-89abcdef.txt" });
        var cliWithoutFile = LargeInputNotice.AdaptForExternal(canonical, new HashSet<string>());

        Assert.Contains("Delivery: PreviewOnly", previewOnly, StringComparison.Ordinal);
        Assert.Contains("Delivery: CliAttachment", cli, StringComparison.Ordinal);
        Assert.Contains("Delivery: PreviewOnly", cliWithoutFile, StringComparison.Ordinal);
        Assert.Equal(canonical, LargeInputNotice.Canonicalize(canonical));
        Assert.Equal(canonical, LargeInputNotice.Canonicalize(previewOnly));
        Assert.Equal(canonical, LargeInputNotice.Canonicalize(cli));
        Assert.Equal(canonical, LargeInputNotice.Canonicalize(cliWithoutFile));
        // File -> no file tool -> File: the second hop starts from the canonical notice, so the path is back.
        Assert.Equal(canonical, LargeInputNotice.Adapt(LargeInputNotice.Canonicalize(previewOnly), ["read_file"]));
        Assert.Equal("a plain message", LargeInputNotice.Canonicalize("a plain message"));
    }

    [Fact]
    public void Adapt_MarksAFileThatTheRetentionRemovedAsExpired_InsteadOfClaimingItCanBeRead()
    {
        var canonical = Notice().Format();
        var expired = new HashSet<string> { "0123456789abcdef0123456789abcdef" };

        var withTools = LargeInputNotice.Adapt(canonical, ["read_file"], expired);
        var forCli = LargeInputNotice.AdaptForExternal(canonical, new HashSet<string>(), expired);

        foreach (var text in new[] { withTools, forCli })
        {
            Assert.Contains("Delivery: Expired", text, StringComparison.Ordinal);
            Assert.Contains("no longer available", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Path for read_file", text, StringComparison.Ordinal);
            Assert.Contains("the beginning", text, StringComparison.Ordinal);
        }

        Assert.Equal(canonical, LargeInputNotice.Canonicalize(withTools));
        Assert.Equal(canonical, LargeInputNotice.Adapt(canonical, ["read_file"], new HashSet<string> { "ffffffffffffffffffffffffffffffff" }));
    }

    [Fact]
    public void ANoticeWhoseFileIdIsNotAGuid_IsNotANotice()
    {
        var forged = Notice().Format().Replace("0123456789abcdef0123456789abcdef", "../../etc/passwd", StringComparison.Ordinal);

        Assert.False(LargeInputNotice.TryParse(forged, out _));
        Assert.Equal(forged, LargeInputNotice.PlainText(forged));
        Assert.Empty(LargeInputNotice.FileIds(forged));
        Assert.Equal(["0123456789abcdef0123456789abcdef"], LargeInputNotice.FileIds("x\n" + Notice().Format()));
    }

    [Fact]
    public void TheCliHistoryCursor_TreatsTheCliAndTheCanonicalFormOfAMessageAsTheSameMessage()
    {
        var canonical = Notice().Format();
        var sent = Notice(delivery: LargeInputDelivery.CliAttachment).Format();
        var session = Guid.NewGuid();
        var history = new[]
        {
            new Lari.AI.Core.Conversations.Domain.ChatMessageRecord(Guid.NewGuid(), session, ChatRole.User, DateTimeOffset.UtcNow) { Content = canonical },
            new Lari.AI.Core.Conversations.Domain.ChatMessageRecord(Guid.NewGuid(), session, ChatRole.Assistant, DateTimeOffset.UtcNow) { Content = "answer" }
        };

        // The turn committed the cursor of what it sent; the next turn reads the stored (canonical) form of the same message.
        Assert.Equal(
            Lari.AI.Runtime.Agents.Execution.Cli.CliHistoryCursor.Next([], sent),
            Lari.AI.Runtime.Agents.Execution.Cli.CliHistoryCursor.Expected(history));
    }

    [Fact]
    public void FirstDelivery_ReportsTheDeliveryOfTheFirstNotice()
    {
        Assert.Null(LargeInputNotice.FirstDelivery("plain"));
        Assert.Equal(LargeInputDelivery.CliAttachment, LargeInputNotice.FirstDelivery(Notice(delivery: LargeInputDelivery.CliAttachment).Format()));
    }

    [Fact]
    public void PlainText_ReplacesEveryNoticeByItsPreview_AndStripRemovesIt()
    {
        var message = $"intro\n{Notice("first part").Format()}\nmiddle\n{Notice("second part").Format()}\nend";

        Assert.Equal("intro\nfirst part\nmiddle\nsecond part\nend", LargeInputNotice.PlainText(message));
        Assert.Equal("intro\n\nmiddle\n\nend", LargeInputNotice.Strip(message));
        Assert.Equal("nothing special", LargeInputNotice.PlainText("nothing special"));
    }

    [Fact]
    public void TakePreview_NeverSplitsASurrogatePair()
    {
        var text = "ab" + "\U0001F600" + "cd";

        Assert.Equal("ab", LargeInputNotice.TakePreview(text, 3));
        Assert.Equal("ab\U0001F600", LargeInputNotice.TakePreview(text, 4));
        Assert.Equal(text, LargeInputNotice.TakePreview(text, 100));
    }
}

public sealed class LargeInputIntakeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "l4ri-large-input-intake", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        // The directory is under the temp folder and holds a few small files; it is left for the system's temp cleanup.
    }

    private LargeInputIntake Intake(ChatInputOptions? options = null)
    {
        var effective = options ?? new ChatInputOptions { InlineInputCharacters = 5_000, PreviewCharacters = 1_000, MaxInputCharacters = 50_000 };
        var workspace = new Lari.AI.Runtime.Agents.Files.LocalAgentWorkspaceDirectory(_root);
        return new LargeInputIntake(effective, new LocalLargeInputStore(workspace, effective));
    }

    [Fact]
    public async Task AMessageAtTheInlineLimit_IsReturnedUnchanged_AndNothingIsWritten()
    {
        var intake = Intake();
        var text = new string('a', 5_000);

        var outcome = await intake.PrepareAsync(text, "t", "u", "s", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(text, outcome.ModelText);
        Assert.Null(outcome.Saved);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task AMessageOneCharacterOverTheInlineLimit_IsSavedAndReplacedByPreviewAndPath()
    {
        var intake = Intake();
        var text = new string('a', 5_000) + "b";

        var outcome = await intake.PrepareAsync(text, "t", "u", "s", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(outcome.Saved);
        Assert.Equal(5_001, outcome.Notice!.Characters);
        Assert.Equal(1_000, outcome.Notice.Preview.Length);
        Assert.StartsWith(text[..1_000], outcome.Notice.Preview, StringComparison.Ordinal);
        Assert.DoesNotContain(text, outcome.ModelText, StringComparison.Ordinal);
        Assert.True(outcome.ModelText.Length < 3_000);
    }

    [Fact]
    public async Task AMessageOverTheAbsoluteLimit_IsRefused()
    {
        var intake = Intake();

        Assert.True(intake.IsOverLimit(new string('a', 50_001)));
        Assert.False(intake.IsOverLimit(new string('a', 50_000)));
        await Assert.ThrowsAsync<ArgumentException>(() => intake.PrepareAsync(
            new string('a', 50_001), "t", "u", "s", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheModelTextNeverCarriesMoreThanThePreviewOfTheMessage()
    {
        var intake = Intake(new ChatInputOptions());
        var text = string.Concat(Enumerable.Range(0, 100_000).Select(index => $"row {index}\n"));

        var outcome = await intake.PrepareAsync(text, "t", "u", "s", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(Encoding.UTF8.GetByteCount(outcome.ModelText) < 6_000);
        Assert.Equal(text.Length, outcome.Notice!.Characters);
    }
}
