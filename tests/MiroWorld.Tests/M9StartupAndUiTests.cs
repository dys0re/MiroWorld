using System.Drawing;
using System.IO;
using System.Windows.Forms;
using MiroWorld.Host;
using HandshakeTimeout = MiroWorld.Host.MainForm.AgentHandshakeTimeoutException;

namespace MiroWorld.Tests;

public sealed class M9StartupAndUiTests
{
    [Fact]
    public void MaterialControlsPaintOffscreen()
    {
        var bounds = new RectangleF(0, 0, 80, 20);
        using var square = MaterialTheme.CreateRoundedRectPath(bounds, -10);
        using var pill = MaterialTheme.CreateRoundedRectPath(bounds, 1000);
        using var empty = MaterialTheme.CreateRoundedRectPath(RectangleF.Empty, 16);
        Assert.True(square.IsVisible(1, 1));
        Assert.False(pill.IsVisible(1, 1));
        Assert.True(pill.IsVisible(40, 10));
        var pillBounds = pill.GetBounds();
        Assert.Equal(bounds.X, pillBounds.X, precision: 3);
        Assert.Equal(bounds.Y, pillBounds.Y, precision: 3);
        Assert.Equal(bounds.Width, pillBounds.Width, precision: 3);
        Assert.Equal(bounds.Height, pillBounds.Height, precision: 3);
        Assert.Equal(0, empty.PointCount);

        using var button = new MaterialButton { Text = "Connect", Variant = MaterialButtonVariant.Filled };
        using var chip = new MaterialStatusChip { Text = "Workspace online", DotColor = MaterialTheme.StatusOnline };
        using var buttonImage = new Bitmap(button.Width, button.Height);
        using var chipImage = new Bitmap(chip.Width, chip.Height);
        for (var i = 0; i < 8; i++)
        {
            button.DrawToBitmap(buttonImage, new Rectangle(Point.Empty, button.Size));
            chip.DrawToBitmap(chipImage, new Rectangle(Point.Empty, chip.Size));
        }
        Assert.Equal(MaterialTheme.Surface.ToArgb(), buttonImage.GetPixel(0, 0).ToArgb());
        Assert.Equal(MaterialTheme.Primary.ToArgb(), buttonImage.GetPixel((int)Math.Round(16 * button.DeviceDpi / 96f), button.Height / 2).ToArgb());
        Assert.Equal(MaterialTheme.Surface.ToArgb(), chipImage.GetPixel(0, 0).ToArgb());
        Assert.Equal(MaterialTheme.StatusOnline.ToArgb(), chipImage.GetPixel((int)Math.Round(18 * chip.DeviceDpi / 96f), chip.Height / 2).ToArgb());
    }

    [Fact]
    public void StartupOverlayPaintsOffscreenAndMaterialControlsLeaveRoomForText()
    {
        using var overlay = new StartupOverlayForm();
        _ = overlay.Handle;
        using var image = new Bitmap(overlay.ClientSize.Width, overlay.ClientSize.Height);
        overlay.DrawToBitmap(image, overlay.ClientRectangle);
        var scale = overlay.DeviceDpi / 96f;
        var trackY = image.Height - (int)Math.Round(16 * scale) + (int)Math.Round(4 * scale) / 2;
        Assert.Equal(MaterialTheme.SurfaceContainerHighest.ToArgb(), image.GetPixel(image.Width / 2, trackY).ToArgb());

        // An undersized client has no room for a progress track, but should still paint safely.
        overlay.ClientSize = new Size(8, 8);
        overlay.DrawToBitmap(image, overlay.ClientRectangle);

        using var button = new MaterialButton { Text = "连接工作区" };
        using var chip = new MaterialStatusChip { Text = "工作区已连接" };
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        var buttonText = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, flags);
        var chipText = TextRenderer.MeasureText(chip.Text, chip.Font, Size.Empty, flags);
        Assert.True(button.GetPreferredSize(Size.Empty).Height >= buttonText.Height + 2 * (int)Math.Round(10 * button.DeviceDpi / 96f));
        Assert.True(chip.GetPreferredSize(Size.Empty).Height >= chipText.Height + 2 * (int)Math.Round(7 * chip.DeviceDpi / 96f));
    }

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
