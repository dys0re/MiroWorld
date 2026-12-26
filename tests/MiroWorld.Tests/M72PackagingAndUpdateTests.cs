using Microsoft.Win32;
using MiroWorld.Host;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M72PackagingAndUpdateTests
{
    [Fact]
    public void ClearOwnedEntriesDeletesOnlyExactPrefix()
    {
        var path = $@"Software\MiroWorld.Tests\M72-{Guid.NewGuid():N}";
        try
        {
            Assert.Equal(0, RunOnceCleanup.ClearOwnedEntries(Registry.CurrentUser, path));
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("MiroWorldSessionAgent-first", "one");
            key.SetValue("MiroWorldSessionAgent-second", "two");
            key.SetValue("miroworldsessionagent-other", "different case");
            key.SetValue("OtherApplication", "leave me alone");

            Assert.Equal(2, RunOnceCleanup.ClearOwnedEntries(Registry.CurrentUser, path));
            Assert.Equal(new[] { "OtherApplication", "miroworldsessionagent-other" }, key.GetValueNames().Order(StringComparer.Ordinal));
            Assert.Equal("leave me alone", key.GetValue("OtherApplication"));
            Assert.Equal("different case", key.GetValue("miroworldsessionagent-other"));
            Assert.Equal(0, RunOnceCleanup.ClearOwnedEntries(Registry.CurrentUser, path));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
    }

    [Fact]
    public void ResolveStableHostExePathPrefersExistingRootStub()
    {
        var root = Directory.CreateTempSubdirectory("MiroWorld-M72-");
        try
        {
            var currentPath = Path.Combine(root.FullName, "current", "MiroWorld.Host.exe");
            var stubPath = Path.Combine(root.FullName, "MiroWorld.Host.exe");

            Assert.Equal(currentPath, AppUpdater.ResolveStableHostExePath(null, currentPath));
            Assert.Equal(currentPath, AppUpdater.ResolveStableHostExePath(" ", currentPath));
            Assert.Equal(currentPath, AppUpdater.ResolveStableHostExePath(Path.Combine(root.FullName, "missing"), currentPath));
            Assert.Equal(currentPath, AppUpdater.ResolveStableHostExePath(root.FullName, currentPath));

            File.WriteAllBytes(stubPath, []);
            Assert.Equal(stubPath, AppUpdater.ResolveStableHostExePath(root.FullName, currentPath));
        }
        finally { root.Delete(recursive: true); }
    }
}
