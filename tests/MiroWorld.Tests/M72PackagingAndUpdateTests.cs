using System.ComponentModel;
using Microsoft.Win32;
using MiroWorld.Host;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class M72PackagingAndUpdateTests
{
    private const int ParentSession = 1;
    private const int ChildSession = 2;
    private static readonly TimeSpan LogoffTimeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(ParentSession)]
    public void UpdateProceedsWithoutAttemptingLogoffWhenThereIsNoChild(int? sessionId)
    {
        Assert.True(MainForm.CanProceedWithUpdateLogoff(ParentSession, () => sessionId,
            _ => throw new Exception("Logon state must not be queried without a child session."),
            _ => throw new Exception("Logoff must not be attempted without a child session."), LogoffTimeout));
    }

    [Fact]
    public void UpdateProceedsAfterSuccessfulChildLogoff()
    {
        Assert.True(MainForm.CanProceedWithUpdateLogoff(ParentSession, () => ChildSession,
            _ => throw new Exception("Logon state must not be queried after successful logoff."),
            session => { Assert.Equal(ChildSession, session); return true; }, LogoffTimeout));
    }

    [Theory]
    [InlineData(ChildLogonState.NotLoggedOn, true)]
    [InlineData(ChildLogonState.LoggedOn, false)]
    [InlineData(ChildLogonState.Unknown, false)]
    public void FailedChildLogoffAllowsUpdateOnlyIfChildIsConfirmedNotLoggedOn(ChildLogonState state, bool expected)
    {
        var logoffCalls = 0;
        var result = MainForm.CanProceedWithUpdateLogoff(ParentSession, () => ChildSession,
            session => { Assert.Equal(ChildSession, session); return state; },
            session => { Assert.Equal(ChildSession, session); Interlocked.Increment(ref logoffCalls); return false; },
            LogoffTimeout);

        Assert.Equal(expected, result);
        Assert.Equal(1, Volatile.Read(ref logoffCalls));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChildSessionLookupFailureBlocksUpdate(bool win32Failure)
    {
        Exception failure = win32Failure ? new Win32Exception(5) : new InvalidOperationException("WTS is unavailable.");
        Assert.False(MainForm.CanProceedWithUpdateLogoff(ParentSession, () => throw failure,
            _ => throw new Exception("Logon state must not be queried when lookup fails."),
            _ => throw new Exception("Logoff must not be attempted when lookup fails."), LogoffTimeout));
    }

    [Fact]
    public void ChildLogonStateLookupFailureAfterFailedLogoffBlocksUpdate()
    {
        Assert.False(MainForm.CanProceedWithUpdateLogoff(ParentSession, () => ChildSession,
            _ => throw new Win32Exception(5), _ => false, LogoffTimeout));
    }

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
