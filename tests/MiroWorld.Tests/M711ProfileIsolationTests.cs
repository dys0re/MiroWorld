using MiroWorld.SessionAgent;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public class M711ProfileIsolationTests
{
    private const string ProfilesRoot = @"C:\Agent Profiles";

    [Theory]
    [InlineData("msedge.exe", "msedge")]
    [InlineData("chrome.exe", "chrome")]
    [InlineData("CODE.EXE", "code")]
    [InlineData("brave.exe", "brave")]
    [InlineData("vivaldi.exe", "vivaldi")]
    [InlineData("opera.exe", "opera")]
    public void IsolatesKnownExecutableRunningInAnotherSession(string executable, string processName)
    {
        var executablePath = Path.Combine(@"C:\Program Files", executable);
        var result = SessionAgentServer.ApplyCrossSessionProfileIsolation(executablePath, null, ProfilesRoot, name =>
        {
            Assert.Equal(processName, name);
            return true;
        });

        Assert.True(result.UsedIsolatedProfile);
        Assert.Equal($"--user-data-dir=\"{Path.Combine(ProfilesRoot, processName)}\" --no-first-run", result.Arguments);
    }

    [Theory]
    [InlineData("msedge.exe")]
    [InlineData("chrome.exe")]
    [InlineData("code.exe")]
    public void KeepsArgumentsWhenExecutableIsNotRunningInAnotherSession(string executable)
    {
        const string arguments = "--new-window";
        var result = SessionAgentServer.ApplyCrossSessionProfileIsolation(executable, arguments, ProfilesRoot, _ => false);

        Assert.Equal((arguments, false), result);
    }

    [Theory]
    [InlineData("chrome.exe", "--USER-DATA-DIR=custom --new-window")]
    [InlineData("notepad.exe", "document.txt")]
    [InlineData("test.txt", null)]
    [InlineData("chrome.txt", null)]
    public void SkipsExistingProfileFlagsAndIneligibleTargets(string executable, string? arguments)
    {
        var result = SessionAgentServer.ApplyCrossSessionProfileIsolation(executable, arguments, ProfilesRoot,
            _ => throw new InvalidOperationException("No process lookup is needed."));

        Assert.Equal((arguments ?? string.Empty, false), result);
    }

    [Fact]
    public void PreservesExistingArgumentsWhenAddingProfileFlags()
    {
        const string arguments = "--new-window \"C:\\Some Folder\\document.html\"";
        var result = SessionAgentServer.ApplyCrossSessionProfileIsolation("msedge.exe", arguments, ProfilesRoot, _ => true);

        Assert.Equal(($"--user-data-dir=\"{Path.Combine(ProfilesRoot, "msedge")}\" --no-first-run {arguments}", true), result);
    }

    [Fact]
    public void RejectsNonShortcutAndMissingShortcut()
    {
        var path = Path.GetTempFileName();
        try
        {
            Assert.False(ShellLinkResolver.TryResolve(path, out var nonShortcut));
            Assert.Null(nonShortcut);
            Assert.False(ShellLinkResolver.TryResolve(path + ".LNK", out var missingShortcut));
            Assert.Null(missingShortcut);
        }
        finally { File.Delete(path); }
    }
}
