using Lari.AI.Providers.ComfyUi.Configuration;
using Xunit;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiBaseUrlTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8188", "http://127.0.0.1:8188/")]
    [InlineData("http://localhost:8188/", "http://localhost:8188/")]
    [InlineData("http://10.0.0.5:8188", "http://10.0.0.5:8188/")]
    [InlineData("http://172.20.1.2", "http://172.20.1.2/")]
    [InlineData("http://192.168.1.10:8188", "http://192.168.1.10:8188/")]
    [InlineData("http://comfyui:8188", "http://comfyui:8188/")]
    [InlineData("http://[::1]:8188", "http://[::1]:8188/")]
    [InlineData("https://comfy.example.test", "https://comfy.example.test/")]
    [InlineData("https://comfy.example.test/api/", "https://comfy.example.test/api/")]
    public void Accepts_AndNormalizes(string input, string expected)
        => Assert.Equal(expected, ComfyUiBaseUrl.Parse(input).AbsoluteUri);

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://comfy.example.test")]
    [InlineData("http://comfy.example.test")]
    [InlineData("http://8.8.8.8:8188")]
    [InlineData("https://user:pass@comfy.example.test")]
    [InlineData("https://comfy.example.test/?token=abc")]
    [InlineData("https://comfy.example.test/#frag")]
    [InlineData("http://169.254.169.254")]
    [InlineData("https://169.254.169.254/latest")]
    [InlineData("http://[fe80::1]:8188")]
    [InlineData("http://[fd00:ec2::254]")]
    [InlineData("http://metadata.google.internal")]
    [InlineData("https://metadata.google.internal")]
    [InlineData("http://0.0.0.0:8188")]
    public void Refuses(string input)
        => Assert.False(ComfyUiBaseUrl.TryParse(input, out _, out _));

    [Fact]
    public void IsSameBase_ComparesSchemeHostPortAndPath()
    {
        var a = ComfyUiBaseUrl.Parse("http://127.0.0.1:8188");
        Assert.True(ComfyUiBaseUrl.IsSameBase(a, ComfyUiBaseUrl.Parse("http://127.0.0.1:8188/")));
        Assert.False(ComfyUiBaseUrl.IsSameBase(a, ComfyUiBaseUrl.Parse("http://127.0.0.1:8189")));
        Assert.False(ComfyUiBaseUrl.IsSameBase(a, ComfyUiBaseUrl.Parse("http://127.0.0.1:8188/x")));
    }
}
