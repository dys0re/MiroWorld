using MiroWorld.Core;

namespace MiroWorld.Tests;

public sealed class AppAllowlistTests
{
    [Theory]
    [InlineData("notepad", "notepad.exe")]
    [InlineData("calc", "calc.exe")]
    public void ExactKeysResolve(string key, string expected)
    {
        Assert.True(AppAllowlist.TryResolve(key, out var executable));
        Assert.Equal(expected, executable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Notepad")]
    [InlineData(" notepad")]
    [InlineData("notepad.exe")]
    [InlineData(@"C:\Windows\System32\notepad.exe")]
    [InlineData(@"..\calc")]
    [InlineData("notepad /a")]
    [InlineData("calc&notepad")]
    [InlineData("notepad\0")]
    [InlineData("powershell")]
    public void RejectsPathsArgumentsAndUnknownKeys(string? key)
    {
        Assert.False(AppAllowlist.TryResolve(key, out var executable));
        Assert.Empty(executable);
    }
}
