using System.ComponentModel;
using System.Diagnostics;
using MiroWorld.Host;

namespace MiroWorld.Tests;

public sealed class M44ExitCleanupTests
{
    private const int ParentSession = 1;
    private const int ChildSession = 2;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DistinctChildSessionIsPassedToLogoff(bool logoffResult)
    {
        var calls = new List<int>();
        var result = MainForm.TryLogoffChildSessionOnExit(ParentSession, () => ChildSession, session =>
        {
            calls.Add(session);
            return logoffResult;
        }, Timeout);

        Assert.Equal(logoffResult, result);
        Assert.Equal(ChildSession, Assert.Single(calls));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ParentSession)]
    public void InvalidChildSessionIsNeverLoggedOff(int? sessionId)
    {
        Assert.False(MainForm.TryLogoffChildSessionOnExit(ParentSession, () => sessionId,
            _ => throw new Exception("Logoff must not be called for an invalid session."), Timeout));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QueryFailureIsSwallowed(bool win32Failure)
    {
        Assert.False(MainForm.TryLogoffChildSessionOnExit(ParentSession, () => throw OperationalFailure(win32Failure),
            _ => throw new Exception("Logoff must not be called when the query fails."), Timeout));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LogoffFailureIsSwallowed(bool win32Failure)
    {
        Assert.False(MainForm.TryLogoffChildSessionOnExit(ParentSession, () => ChildSession,
            _ => throw OperationalFailure(win32Failure), Timeout));
    }

    [Fact]
    public void SlowLogoffDoesNotBlockExit()
    {
        var elapsed = Stopwatch.StartNew();
        var result = MainForm.TryLogoffChildSessionOnExit(ParentSession, () => ChildSession, _ =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(3));
            return true;
        }, TimeSpan.FromMilliseconds(50));

        Assert.False(result);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"Logoff took {elapsed.Elapsed}.");
    }

    private static Exception OperationalFailure(bool win32Failure) =>
        win32Failure ? new Win32Exception(5) : new InvalidOperationException("WTS is unavailable.");
}
