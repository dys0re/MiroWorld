using MiroWorld.Host;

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
            _ => { attempts++; return Task.FromResult<object?>(connection); },
            _ => { resets++; return Task.CompletedTask; }, statuses.Add, CancellationToken.None);

        Assert.Same(connection, result);
        Assert.Equal(1, attempts);
        Assert.Equal(0, resets);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task MissingHandshakeReportsResetAndThenRetriesOnce()
    {
        var connection = new object();
        var steps = new List<string>();
        var attempts = 0;

        var result = await MainForm.ConnectWithAutoResetAsync<object>(
            _ =>
            {
                steps.Add("connect");
                return Task.FromResult<object?>(++attempts == 1 ? null : connection);
            },
            _ => { steps.Add("reset"); return Task.CompletedTask; }, steps.Add, CancellationToken.None);

        Assert.Same(connection, result);
        Assert.Equal(new[] { "connect", "首次连接 Agent 未成功，正在自动重开子会话...", "reset", "connect" }, steps);
    }

    [Fact]
    public async Task TwoFailedConnectionsThrowWithoutAnotherReset()
    {
        var attempts = 0;
        var resets = 0;
        var timeout = new TimeoutException("Agent handshake timed out.");
        var statuses = new List<string>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => MainForm.ConnectWithAutoResetAsync<object>(
            _ => { attempts++; return Task.FromException<object?>(timeout); },
            _ => { resets++; return Task.CompletedTask; }, statuses.Add, CancellationToken.None));

        Assert.Equal(2, attempts);
        Assert.Equal(1, resets);
        Assert.Single(statuses);
        Assert.Same(timeout, error.InnerException);
    }

    [Fact]
    public async Task CancelingConnectionDoesNotReset()
    {
        using var cancellation = new CancellationTokenSource();
        var resets = 0;
        var statuses = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MainForm.ConnectWithAutoResetAsync<object>(
            token => { cancellation.Cancel(); return Task.FromCanceled<object?>(token); },
            _ => { resets++; return Task.CompletedTask; }, statuses.Add, cancellation.Token));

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
