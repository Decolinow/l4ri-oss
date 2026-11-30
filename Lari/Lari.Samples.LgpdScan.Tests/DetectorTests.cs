using System.Text.RegularExpressions;
using Lari.Samples.LgpdScan;

namespace Lari.Samples.LgpdScan.Tests;

public sealed class DetectorTests
{
    private static readonly PersonalDataDetector Detector = new();

    // Valid numbers are computed here, at test time, from random digits, and never stored: a check-digit-valid number cannot be proven
    // unissued, so no valid number appears in the source (all-equal digits are rejected because they are invalid by rule).
    private static string RandomDigits(int count)
    {
        string digits;
        do
        {
            digits = string.Concat(Enumerable.Range(0, count).Select(_ => (char)('0' + Random.Shared.Next(10))));
        }
        while (digits.Distinct().Count() == 1);

        return digits;
    }

    private static string ValidCpf(string nine)
    {
        var first = Digit(nine, 10);
        var second = Digit(nine + first, 11);
        return nine + first + second;

        static int Digit(string head, int weight)
        {
            var sum = head.Select((c, i) => (c - '0') * (weight - i)).Sum();
            var rest = sum * 10 % 11;
            return rest == 10 ? 0 : rest;
        }
    }

    private static string ValidCnpj(string twelve)
    {
        var first = Digit(twelve, [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]);
        var second = Digit(twelve + first, [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]);
        return twelve + first + second;

        static int Digit(string head, int[] weights)
        {
            var rest = head.Select((c, i) => (c - '0') * weights[i]).Sum() % 11;
            return rest < 2 ? 0 : 11 - rest;
        }
    }

    private static string Format(string cpf) => $"{cpf[..3]}.{cpf[3..6]}.{cpf[6..9]}-{cpf[9..]}";

    [Fact(Timeout = 120000)]
    public void A_cpf_with_correct_check_digits_is_validated_and_with_wrong_digits_is_format_only()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var valid = ValidCpf(RandomDigits(9));
        var wrong = valid[..10] + (valid[10] == '0' ? '1' : '0');

        var good = Assert.Single(Detector.Detect($"CPF {Format(valid)}."));
        var bad = Assert.Single(Detector.Detect($"CPF {Format(wrong)}."));

        Assert.Equal(("cpf", PersonalDataDetector.Validated), (good.Category, good.Tier));
        Assert.Equal(("cpf", PersonalDataDetector.FormatOnly), (bad.Category, bad.Tier));
        Assert.True(PersonalDataDetector.IsValidCpf(valid));
        Assert.False(PersonalDataDetector.IsValidCpf(wrong));
    }

    [Fact(Timeout = 120000)]
    public void An_unformatted_number_counts_only_when_its_check_digits_are_right()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var valid = ValidCpf(RandomDigits(9));
        var invalid = valid[..10] + (valid[10] == '0' ? '1' : '0');

        Assert.Equal(PersonalDataDetector.Validated, Assert.Single(Detector.Detect($"id {valid} end")).Tier);
        Assert.Empty(Detector.Detect($"order {invalid} end"));
        Assert.Empty(Detector.Detect("order 00000000001 end"));
        Assert.Empty(Detector.Detect("11111111111"));
    }

    [Fact(Timeout = 120000)]
    public void A_cnpj_has_the_same_two_tiers()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var valid = ValidCnpj(RandomDigits(12));
        var formatted = $"{valid[..2]}.{valid[2..5]}.{valid[5..8]}/{valid[8..12]}-{valid[12..]}";
        var wrong = formatted[..^1] + (formatted[^1] == '0' ? '1' : '0');

        Assert.Equal(PersonalDataDetector.Validated, Assert.Single(Detector.Detect($"CNPJ {formatted}")).Tier);
        Assert.Equal(PersonalDataDetector.FormatOnly, Assert.Single(Detector.Detect($"CNPJ {wrong}")).Tier);
        Assert.Equal(PersonalDataDetector.Validated, Assert.Single(Detector.Detect($"id {valid} end")).Tier);
    }

    [Theory(Timeout = 120000)]
    [InlineData("RG: 12.345.678-9", "rg")]
    [InlineData("Write to maria@example.com today", "email")]
    [InlineData("Call +55 11 91234-5678 now", "phone")]
    [InlineData("Call (11) 91234-5678 now", "phone")]
    [InlineData("Call 11 91234-5678 now", "phone")]
    [InlineData("Lives at Rua Ficticia 123 today", "address")]
    [InlineData("CEP 00000-000", "address")]
    [InlineData("The patient has diabetes", "health")]
    [InlineData("Authorization: Bearer lari_demo_token_0000000000000000", "secret")]
    [InlineData("Server=x;Password=lari_demo_key_0000000000000000;", "secret")]
    public void Each_category_is_detected_in_its_usual_shape(string text, string category)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains(Detector.Detect(text), candidate => candidate.Category == category);
    }

    [Theory(Timeout = 120000)]
    [InlineData("Version 1.2.3.4-5 of the importer")]
    [InlineData("Order reference ORD 00000000001")]
    [InlineData("Meeting on 12/03/2025 at 10:30")]
    [InlineData("Page 12 of 340")]
    public void Look_alikes_that_are_not_shaped_like_an_identifier_are_not_candidates(string text)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Empty(Detector.Detect(text));
    }

    [Fact(Timeout = 120000)]
    public void Masking_replaces_every_candidate_and_an_excerpt_never_contains_a_digit_of_a_value()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        const string Text = "Customer CPF: 123.456.789-00, phone +55 11 91234-5678, mail a@example.com ok.";
        var candidates = Detector.Detect(Text);

        var masked = PersonalDataDetector.Mask(Text, candidates);
        var excerpt = PersonalDataDetector.Excerpt(Text, candidates[1], candidates);

        Assert.Equal("Customer CPF: [CPF], phone [PHONE], mail [EMAIL] ok.", masked);
        Assert.DoesNotMatch(new Regex(@"\d"), excerpt);
        Assert.DoesNotContain("example.com", excerpt, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public void The_same_number_in_different_spellings_normalises_to_one_value()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(
            PersonalDataDetector.Normalize("cpf", "123.456.789-00"),
            PersonalDataDetector.Normalize("cpf", "12345678900"));
        Assert.Equal(
            PersonalDataDetector.Normalize("email", "A@Example.COM"),
            PersonalDataDetector.Normalize("email", "a@example.com"));
    }

    [Fact(Timeout = 120000)]
    public void A_disabled_category_is_not_detected()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var detector = new PersonalDataDetector(["phone"]);

        Assert.Empty(detector.Detect("Call +55 11 91234-5678 now"));
        Assert.Single(detector.Detect("Mail a@example.com"));
    }
}
