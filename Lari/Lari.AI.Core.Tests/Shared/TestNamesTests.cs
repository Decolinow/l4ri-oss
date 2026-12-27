using Xunit;
using Lari.AI.Core.Shared;

namespace Lari.AI.Core.Tests.Shared;

public sealed class TestNamesTests
{
    [Theory]
    [InlineData("QA Channel")]
    [InlineData("Campanha TESTE")]
    [InlineData("eval 2026-12-23T21:08:39")]
    [InlineData("Harness G-07")]
    [InlineData("ComfyUI local still 7f90")]
    [InlineData("CG-09 regression test only")]
    [InlineData("Test-only vertical export")]
    [InlineData("CLI parent probe")]
    [InlineData("qa_private")]
    [InlineData("teste-a1-chat")]
    [InlineData("lari-smoke-my2rnxu4b574-campaign")]
    [InlineData("Eval UI Tester")]
    [InlineData("Disposable user 12")]
    [InlineData("disposable-7f3a")]
    [InlineData("claude-nao-existe-9")]
    [InlineData("PV14 Tester")]
    [InlineData("=HYPERLINK(1)")]
    [InlineData("PV14 DL")]
    [InlineData("cli-sec-a-5189d0")]
    [InlineData("lari-demo-tmp-measure-pt")]
    [InlineData("Teste Natal")]
    [InlineData("ZEBRA campanha =HYPERLINK(1)")]
    public void Recognises_test_names(string name) => Assert.True(TestNames.IsTest(name));

    [Theory]
    [InlineData("A taste test of five coffees")]
    [InlineData("Space probe documentary")]
    [InlineData("Christmas offers")]
    [InlineData("Disposable cups 200ml")]
    [InlineData("disposable-razors")]
    [InlineData("Eval Uniforms")]
    [InlineData("Product Tester")]
    [InlineData("Teste de sabor")]
    [InlineData("Lari smoke flavour sauce")]
    [InlineData("Hyperlink building guide")]
    [InlineData("")]
    [InlineData(null)]
    public void Leaves_real_names_alone(string? name) => Assert.False(TestNames.IsTest(name));
}
