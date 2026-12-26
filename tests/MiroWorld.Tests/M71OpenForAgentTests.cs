using System.IO;
using Microsoft.Win32;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M71OpenForAgentTests
{
    [Fact]
    public void ParseOpenPreservesSpacesAndStartsInTray()
    {
        const string path = @"C:\foo bar\app.exe";
        Assert.Equal(new LaunchCliOptions(StartInTray: true, OpenTargetPath: path),
            SingleInstanceLauncher.ParseArgs(["--open", path]));
    }

    [Fact]
    public void ParseTrayAndStandaloneFlags()
    {
        Assert.Equal(new LaunchCliOptions(StartInTray: true), SingleInstanceLauncher.ParseArgs(["--tray"]));
        Assert.Equal(new LaunchCliOptions(EnableChildSessions: true), SingleInstanceLauncher.ParseArgs(["--enable-child-sessions"]));
        Assert.Equal(new LaunchCliOptions(RegisterContextMenu: true), SingleInstanceLauncher.ParseArgs(["--register-context-menu"]));
        Assert.Equal(new LaunchCliOptions(UnregisterContextMenu: true), SingleInstanceLauncher.ParseArgs(["--unregister-context-menu"]));
        Assert.Equal(new LaunchCliOptions(), SingleInstanceLauncher.ParseArgs([]));
        Assert.Throws<ArgumentException>(() => SingleInstanceLauncher.ParseArgs(["--open"]));
    }

    [Fact]
    public void RejectsMissingFileAndAcceptsExistingLocalFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            Assert.True(SessionAgentServer.TryValidateLaunchTarget(path, out var normalized, out var error), error);
            Assert.Equal(Path.GetFullPath(path), normalized);
            AssertRejected(path + ".does-not-exist");
            AssertRejected(path + "\r");
            AssertRejected(path + "\n");
            AssertRejected(path + "\0");
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("http://example.com/file.txt")]
    [InlineData("https://example.com/file.txt")]
    [InlineData("ms-settings:display")]
    [InlineData("shell:AppsFolder")]
    [InlineData("javascript:void(0)")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("relative.exe")]
    public void RejectsNonFilePaths(string? path) => AssertRejected(path);

    private static void AssertRejected(string? path)
    {
        Assert.False(SessionAgentServer.TryValidateLaunchTarget(path, out var normalized, out var error));
        Assert.Empty(normalized);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void MatcherPrefersNewPidMatchThenAnyNewWindowThenExistingPidMatch()
    {
        var existing = new WindowInfo(1, "Existing", "app", 10, 640, 480, OwnerRole.Agent);
        var other = existing with { Hwnd = 2, Pid = 20 };
        var preferred = existing with { Hwnd = 3 };
        HashSet<long> before = [existing.Hwnd];
        Assert.Same(preferred, MainForm.MatchLaunchedWindow([existing, other, preferred], before, 10));
        Assert.Same(other, MainForm.MatchLaunchedWindow([existing, other], before, 10));
        Assert.Same(other, MainForm.MatchLaunchedWindow([existing, other], before, null));
        Assert.Same(existing, MainForm.MatchLaunchedWindow([existing], before, 10));
        Assert.Null(MainForm.MatchLaunchedWindow([existing], before, 20));
        Assert.Null(MainForm.MatchLaunchedWindow([existing], before, null));
    }

    [Fact]
    public void BuildCommandQuotesExecutableAndExplorerArgument()
    {
        Assert.Equal("\"C:\\foo bar\\MiroWorld.Host.exe\" --open \"%1\"",
            ExplorerContextMenu.BuildCommand(@"C:\foo bar\MiroWorld.Host.exe"));
        Assert.Throws<ArgumentException>(() => ExplorerContextMenu.BuildCommand("C:\\bad\"path.exe"));
    }

    [Fact]
    public void RegistrationRoundTripsUnderIsolatedRegistryRoot()
    {
        var rootPath = $@"Software\MiroWorld.Tests\M71-{Guid.NewGuid():N}";
        var hostExePath = Path.Combine(AppContext.BaseDirectory, "MiroWorld.Host.exe");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(rootPath);
            Assert.False(ExplorerContextMenu.IsRegistered(null, root));
            ExplorerContextMenu.Register(hostExePath, root);
            Assert.True(ExplorerContextMenu.IsRegistered(null, root));
            Assert.True(ExplorerContextMenu.IsRegistered(hostExePath, root));
            Assert.False(ExplorerContextMenu.IsRegistered(@"C:\other\MiroWorld.Host.exe", root));
            using (var verb = root.OpenSubKey(@"Software\Classes\*\shell\MiroWorld.OpenForAgent"))
            {
                Assert.NotNull(verb);
                Assert.Equal("为 Agent 打开", verb.GetValue("MUIVerb"));
                Assert.Equal($"\"{hostExePath}\",0", verb.GetValue("Icon"));
                Assert.Equal("Single", verb.GetValue("MultiSelectModel"));
            }
            ExplorerContextMenu.Unregister(root);
            Assert.False(ExplorerContextMenu.IsRegistered(hostExePath, root));
            Assert.False(ExplorerContextMenu.IsRegistered(null, root));
            ExplorerContextMenu.Unregister(root);
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(rootPath, throwOnMissingSubKey: false); }
    }
}
