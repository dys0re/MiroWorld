using System.IO;
using MiroWorld.Host;
using HandshakeTimeout = MiroWorld.Host.MainForm.AgentHandshakeTimeoutException;

namespace MiroWorld.Tests;

public sealed class M9StartupAndUiTests
{
    [Fact]
    public async Task FirstSuccessfulConnectionDoesNotResetOrReport()
    {
        var connection = new object();
        var attempts = 0;
        var resets = 0;
        var statuses = new List<string>();

        var result = await MainForm.ConnectWithAutoResetAsync<object>(
            () => null,
            (_, _) => { attempts++; return Task.FromResult(connection); },
            (_, _) => { resets++; return Task.FromResult(true); }, statuses.Add, CancellationToken.None);

        Assert.Same(connection, result);
        Assert.Equal(1, attempts);
        Assert.Equal(0, resets);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task FreshChildHandshakeTimeoutReportsResetAndThenRetriesOnce()
    {
        var connection = new object();
        var steps = new List<string>();
        var attempts = 0;
        int? currentSessionId = null;

        var result = await MainForm.ConnectWithAutoResetAsync<object>(
            () => currentSessionId,
            (noExistingChild, _) =>
            {
                Assert.True(noExistingChild);
                steps.Add("connect");
                if (++attempts != 1)
                    return Task.FromResult(connection);
                currentSessionId = 42;
                return Task.FromException<object>(new HandshakeTimeout(42));
            },
            (sessionId, _) =>
            {
                Assert.Equal(42, sessionId);
                currentSessionId = null;
                steps.Add("reset");
                return Task.FromResult(true);
            }, steps.Add, CancellationToken.None);

        Assert.Same(connection, result);
        Assert.Equal(new[] { "connect", "首次连接 Agent 未成功，正在自动重开子会话...", "reset", "connect" }, steps);
    }

    [Theory]
    [InlineData("handshake timeout")]
    [InlineData("pipe disconnected")]
    public async Task ExistingChildIsNeverReset(string failureKind)
    {
        Exception failure = failureKind == "handshake timeout" ? new HandshakeTimeout(42)
            : new EndOfStreamException("Agent pipe disconnected.");
        await AssertNoResetAsync(42, 42, failure);
    }

    [Fact]
    public Task IdentityVerificationFailureDoesNotResetFreshChild() =>
        AssertNoResetAsync(null, 42, new UnauthorizedAccessException("Agent identity verification failed."));

    [Fact]
    public Task RdpTransportFailureDoesNotResetFreshChild() =>
        AssertNoResetAsync(null, 42, new TimeoutException("RDP connection timed out."));

    [Theory]
    [InlineData(43)]
    [InlineData(null)]
    public Task ChangedOrMissingChildSessionDoesNotReset(int? currentSessionId) =>
        AssertNoResetAsync(null, currentSessionId, new HandshakeTimeout(42));

    private static async Task AssertNoResetAsync(int? existingId, int? newId, Exception failure)
    {
        var attempts = 0;
        var resets = 0;
        var statuses = new List<string>();
        var currentId = existingId;

        var error = await Record.ExceptionAsync(() => MainForm.ConnectWithAutoResetAsync<object>(
            () => currentId,
            (noExistingChild, _) =>
            {
                Assert.Equal(existingId is null, noExistingChild);
                attempts++;
                currentId = newId;
                return Task.FromException<object>(failure);
            },
            (_, _) => { resets++; return Task.FromResult(true); }, statuses.Add, CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal(1, attempts);
        Assert.Equal(0, resets);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task SkippedLogoffDoesNotRetry()
    {
        int? currentSessionId = null;
        var attempts = 0;
        var failure = new HandshakeTimeout(42);

        var error = await Assert.ThrowsAsync<HandshakeTimeout>(() => MainForm.ConnectWithAutoResetAsync<object>(
            () => currentSessionId,
            (_, _) => { currentSessionId = 42; attempts++; return Task.FromException<object>(failure); },
            (_, _) => Task.FromResult(false), _ => { }, CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task TwoFailedConnectionsThrowWithoutAnotherReset()
    {
        int? currentSessionId = null;
        var attempts = 0;
        var resets = 0;
        var secondFailure = new HandshakeTimeout(43);
        var statuses = new List<string>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => MainForm.ConnectWithAutoResetAsync<object>(
            () => currentSessionId,
            (_, _) =>
            {
                currentSessionId = 41 + ++attempts;
                return Task.FromException<object>(attempts == 1 ? new HandshakeTimeout(42) : secondFailure);
            },
            (_, _) => { currentSessionId = null; resets++; return Task.FromResult(true); }, statuses.Add, CancellationToken.None));

        Assert.Equal(2, attempts);
        Assert.Equal(1, resets);
        Assert.Single(statuses);
        Assert.Same(secondFailure, error.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelingConnectionDoesNotReset(bool handshakeAlsoTimedOut)
    {
        using var cancellation = new CancellationTokenSource();
        int? currentSessionId = null;
        var resets = 0;
        var statuses = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MainForm.ConnectWithAutoResetAsync<object>(
            () => currentSessionId,
            (_, token) =>
            {
                currentSessionId = 42;
                cancellation.Cancel();
                return handshakeAlsoTimedOut ? Task.FromException<object>(new HandshakeTimeout(42)) : Task.FromCanceled<object>(token);
            },
            (_, _) => { resets++; return Task.FromResult(true); }, statuses.Add, cancellation.Token));

        Assert.Equal(0, resets);
        Assert.Empty(statuses);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void DeveloperControlsOnlyAppearInDebug(bool isDebugBuild, bool visible) =>
        Assert.Equal(visible, MainForm.UiVisibility.ShowDebugControls(isDebugBuild));

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, null, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, null, true)]
    public void EnableButtonAppearsInReleaseOnlyWhenNeeded(bool isDebugBuild, bool? enabled, bool visible) =>
        Assert.Equal(visible, MainForm.UiVisibility.ShowEnable(isDebugBuild, enabled));
}
