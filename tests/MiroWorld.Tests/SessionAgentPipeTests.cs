using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using MiroWorld.Core;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed partial class SessionAgentPipeTests
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void CreateServerUsesTokenOwnerAndGrantsFullControlOnlyToCurrentUser()
    {
        using var server = ChildSessionPipeSecurity.CreateServer($"MiroWorld-test-{Guid.NewGuid():N}");
        using var identity = WindowsIdentity.GetCurrent();
        var sid = WtsChildSessionService.CurrentUser;
        var security = server.GetAccessControl();
        Assert.Equal(identity.Owner ?? sid, security.GetOwner(typeof(SecurityIdentifier)));

        var rule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>());
        Assert.Equal(sid, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, rule.PipeAccessRights);
    }

    [Fact]
    public async Task LoopbackSupportsHandshakeHeartbeatAllowlistRejectionAndShutdown()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var validator = new TestValidator(session, true);
        var server = new SessionAgentServer(name, session, validator).RunAsync(budget.Token);
        try
        {
            var client = new NamedPipeRpcClient(name, session);
            async Task<RpcResponse> Send(RpcAction action, string? key = null)
            {
                var request = RpcRequest.Create(action, key);
                var (response, pid) = await client.SendAsync(request, CallTimeout, budget.Token);
                Assert.Equal((uint)Environment.ProcessId, pid);
                Assert.Equal(request.Id, response.Id);
                return response;
            }

            var identity = (await Send(RpcAction.Handshake)).ReadResult<HandshakeResult>();
            Assert.Equal(Environment.ProcessId, identity.Pid);
            Assert.Equal(session, identity.SessionId);
            Assert.Equal(WtsChildSessionService.CurrentUser.Value, identity.UserSid);
            Assert.False(string.IsNullOrWhiteSpace(identity.Version));
            var before = DateTimeOffset.UtcNow;
            var beat = (await Send(RpcAction.Heartbeat)).ReadResult<HeartbeatResult>();
            Assert.Equal(session, beat.SessionId);
            Assert.InRange(beat.TimestampUtc, before, DateTimeOffset.UtcNow);
            var denied = await Send(RpcAction.LaunchApp, @"C:\Windows\notepad.exe /a");
            Assert.False(denied.Success);
            Assert.Equal("Application is not allowlisted.", denied.Error);
            Assert.True((await Send(RpcAction.Shutdown)).ReadResult<ShutdownResult>().Accepted);
            await server.WaitAsync(budget.Token);
            Assert.Equal(4, validator.Calls);
        }
        finally { await StopAsync(server, budget); }
    }

    [Fact]
    public async Task DisallowedSessionCannotReadRpcResponse()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var validator = new TestValidator(session, false);
        var server = new SessionAgentServer(name, session, validator).RunAsync(budget.Token);
        try
        {
            using var pipe = ChildSessionPipeSecurity.CreateClient(name);
            await pipe.ConnectAsync(budget.Token);
            await validator.Called.Task.WaitAsync(budget.Token);
            // The connection is rejected before any frame is read.
            var read = await Record.ExceptionAsync(async () =>
            {
                await RpcMessages.WriteAsync(pipe, RpcRequest.Create(RpcAction.Handshake), budget.Token);
                Assert.Null(await RpcMessages.ReadAsync<RpcResponse>(pipe, budget.Token));
            });
            if (read is not null)
                Assert.IsAssignableFrom<IOException>(read);
            Assert.Equal(1, validator.Calls);
        }
        finally { await StopAsync(server, budget); }
    }

    [Fact]
    public async Task ClientRejectsServerInUnexpectedSessionBeforeSendingRequest()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator()).RunAsync(budget.Token);
        try
        {
            var client = new NamedPipeRpcClient(name, session + 1);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                client.SendAsync(RpcRequest.Create(RpcAction.Handshake), CallTimeout, budget.Token));
            var validClient = new NamedPipeRpcClient(name, session, Environment.ProcessId);
            var (response, _) = await validClient.SendAsync(RpcRequest.Create(RpcAction.Shutdown), CallTimeout, budget.Token);
            Assert.True(response.Success);
            await server.WaitAsync(budget.Token);
        }
        finally { await StopAsync(server, budget); }
    }

    [Theory]
    [InlineData("current", 0)]
    [InlineData("other", 3)]
    [InlineData(null, 3)]
    [InlineData("invalid", 2)]
    public async Task AgentEntryPointDoesNotStayInParentSession(string? guard, int expectedExitCode)
    {
        var session = WtsChildSessionService.CurrentSessionId;
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "MiroWorld.SessionAgent.exe"))
        {
            UseShellExecute = false
        };
        foreach (var arg in new[] { "--pipe", $"MiroWorld-test-{Guid.NewGuid():N}", "--parent-session",
                     session.ToString(CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(arg);
        if (guard is not null)
        {
            start.ArgumentList.Add("--only-if-not-session");
            start.ArgumentList.Add(guard switch
            {
                "current" => session.ToString(CultureInfo.InvariantCulture),
                "other" => (session == 0 ? 1 : 0).ToString(CultureInfo.InvariantCulture),
                _ => guard
            });
        }

        using var process = Process.Start(start)!;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(budget.Token);
            Assert.Equal(expectedExitCode, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }

    [Fact]
    public async Task WorkspaceReconnectCanHandshakeWithTheSameRunningAgent()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workspace = new WorkspaceStateMachine();
        var session = WtsChildSessionService.CurrentSessionId;
        workspace.BeginConnect();
        var server = new SessionAgentServer(workspace.AgentPipeName, session, new NamedPipeSessionValidator())
            .RunAsync(budget.Token);
        try
        {
            async Task<HandshakeResult> HandshakeAsync()
            {
                var client = new NamedPipeRpcClient(workspace.AgentPipeName, session);
                var (response, _) = await client.SendAsync(RpcRequest.Create(RpcAction.Handshake), CallTimeout, budget.Token);
                return response.ReadResult<HandshakeResult>();
            }

            workspace.ConfirmConnected();
            var original = await HandshakeAsync();
            workspace.Disconnect();
            workspace.BeginConnect();
            workspace.ConfirmConnected();
            Assert.Equal(original, await HandshakeAsync());
            Assert.Equal(WorkspaceState.ConnectedReadOnly, workspace.State);
        }
        finally { await StopAsync(server, budget); }
    }

    private static readonly WindowInfo TestWindow = new(0x101, "Test Child", "fixture", 123, 4, 4, OwnerRole.Agent);

    [Fact]
    public async Task M2RequestsRoundTripAndDeliverFrameOverRealFileMapping()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () => [TestWindow], new TestCapture())
            .RunAsync(budget.Token);
        try
        {
            using var rpc = await new NamedPipeRpcClient(name, session, Environment.ProcessId).ConnectAsync(CallTimeout, budget.Token);
            Task<RpcResponse> Send(RpcAction action, long? hwnd = null, OwnerRole? owner = null) =>
                rpc.SendAsync(RpcRequest.Create(action, hwnd: hwnd, owner: owner), CallTimeout, budget.Token);
            Assert.Equal(TestWindow, Assert.Single((await Send(RpcAction.ListWindows)).ReadResult<ListWindowsResult>().Windows));
            var owner = (await Send(RpcAction.SetWindowOwner, TestWindow.Hwnd, OwnerRole.Human)).ReadResult<SetWindowOwnerResult>();
            Assert.Equal(new SetWindowOwnerResult(TestWindow.Hwnd, OwnerRole.Human, OwnerRole.Human), owner);
            Assert.Equal(TestWindow with { Owner = OwnerRole.Human },
                Assert.Single((await Send(RpcAction.ListWindows)).ReadResult<ListWindowsResult>().Windows));
            var projected = (await Send(RpcAction.StartProjection, TestWindow.Hwnd)).ReadResult<StartProjectionResult>();
            Assert.Equal(TestWindow.Hwnd, projected.Hwnd);
            Assert.Equal(projected, (await Send(RpcAction.StartProjection, TestWindow.Hwnd)).ReadResult<StartProjectionResult>());
            using (var reader = SharedMemoryFrameChannel.OpenReader(projected.ChannelPath, projected.CapacityBytes))
            {
                var bytes = Array.Empty<byte>();
                uint? sequence = null;
                FrameInfo frame;
                while (!reader.TryReadFrame(ref bytes, out frame, ref sequence))
                    await Task.Delay(10, budget.Token);
                Assert.Equal(new FrameInfo(4, 4, 16, 1234), frame);
                Assert.Equal(Enumerable.Repeat((byte)42, 64), bytes);
            }
            Assert.Equal(new StopProjectionResult(TestWindow.Hwnd, true),
                (await Send(RpcAction.StopProjection, TestWindow.Hwnd)).ReadResult<StopProjectionResult>());
            Assert.False(File.Exists(projected.ChannelPath));
            Assert.False((await Send(RpcAction.StopProjection, TestWindow.Hwnd)).ReadResult<StopProjectionResult>().Stopped);
        }
        finally { await StopAsync(server, budget); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectOrShutdownDisposesActiveProjectionAndClearsLeases(bool shutdown)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () => [TestWindow], new TestCapture())
            .RunAsync(budget.Token);
        try
        {
            var client = new NamedPipeRpcClient(name, session);
            string path;
            using (var rpc = await client.ConnectAsync(CallTimeout, budget.Token))
            {
                var assigned = await rpc.SendAsync(RpcRequest.Create(RpcAction.SetWindowOwner, hwnd: TestWindow.Hwnd, owner: OwnerRole.Human),
                    CallTimeout, budget.Token);
                Assert.Equal(OwnerRole.Human, assigned.ReadResult<SetWindowOwnerResult>().InputHolder);
                var result = await rpc.SendAsync(RpcRequest.Create(RpcAction.StartProjection, hwnd: TestWindow.Hwnd), CallTimeout, budget.Token);
                path = result.ReadResult<StartProjectionResult>().ChannelPath;
                Assert.True(File.Exists(path));
                if (shutdown)
                {
                    Assert.True((await rpc.SendAsync(RpcRequest.Create(RpcAction.Shutdown), CallTimeout, budget.Token))
                        .ReadResult<ShutdownResult>().Accepted);
                    Assert.False(File.Exists(path));
                }
            }
            if (shutdown)
                await server.WaitAsync(budget.Token);
            else
            {
                var (response, _) = await client.SendAsync(RpcRequest.Create(RpcAction.ListWindows), CallTimeout, budget.Token);
                Assert.Equal(TestWindow, Assert.Single(response.ReadResult<ListWindowsResult>().Windows));
                Assert.False(File.Exists(path));
            }
        }
        finally { await StopAsync(server, budget); }
    }

    [Theory]
    [InlineData(RpcAction.StartProjection, null, null)]
    [InlineData(RpcAction.StartProjection, 0L, null)]
    [InlineData(RpcAction.StartProjection, 1024L, null)]
    [InlineData(RpcAction.StopProjection, -1L, null)]
    [InlineData(RpcAction.SetWindowOwner, 1024L, OwnerRole.Human)]
    [InlineData(RpcAction.SetWindowOwner, 257L, null)]
    [InlineData(RpcAction.StartProjection, 257L, OwnerRole.Human)]
    [InlineData(RpcAction.ListWindows, 257L, null)]
    public async Task M2RejectsInvalidWindowRequests(RpcAction action, long? hwnd, OwnerRole? owner)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () => [TestWindow], new TestCapture())
            .RunAsync(budget.Token);
        try
        {
            var client = new NamedPipeRpcClient(name, session);
            var (result, _) = await client.SendAsync(RpcRequest.Create(action, hwnd: hwnd, owner: owner), CallTimeout, budget.Token);
            Assert.False(result.Success);
            Assert.NotNull(result.Error);
        }
        finally { await StopAsync(server, budget); }
    }

    [Theory]
    [InlineData(RpcAction.ListWindows)]
    [InlineData(RpcAction.StartProjection)]
    [InlineData(RpcAction.StopProjection)]
    [InlineData(RpcAction.SetWindowOwner)]
    public async Task M2RequestsFromDisallowedSessionNeverDispatch(RpcAction action)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var calls = 0;
        // Real validator, deliberately expecting a different client's session ID.
        var server = new SessionAgentServer(name, session + 1, new NamedPipeSessionValidator(), () =>
            { Interlocked.Increment(ref calls); return [TestWindow]; }, new TestCapture()).RunAsync(budget.Token);
        try
        {
            using var pipe = ChildSessionPipeSecurity.CreateClient(name);
            await pipe.ConnectAsync(budget.Token);
            var rejected = await Record.ExceptionAsync(async () =>
            {
                await RpcMessages.WriteAsync(pipe, RpcRequest.Create(action, hwnd: action == RpcAction.ListWindows ? null : TestWindow.Hwnd,
                    owner: action == RpcAction.SetWindowOwner ? OwnerRole.Human : null), budget.Token);
                Assert.Null(await RpcMessages.ReadAsync<RpcResponse>(pipe, budget.Token));
            });
            if (rejected is not null)
                Assert.IsAssignableFrom<IOException>(rejected);
            Assert.Equal(0, Volatile.Read(ref calls));
        }
        finally { await StopAsync(server, budget); }
    }

    internal sealed class TestCapture : IWindowFrameCapture
    {
        public bool TryCapture(WindowInfo window, int capacityBytes, ref byte[] scratch, out FrameInfo info)
        {
            info = new FrameInfo(4, 4, 16, 1234);
            if (scratch.Length != 64)
                scratch = Enumerable.Repeat((byte)42, 64).ToArray();
            return true;
        }
    }

    internal static async Task StopAsync(Task server, CancellationTokenSource budget)
    {
        await budget.CancelAsync();
        try { await server.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
    }

    private sealed class TestValidator(int session, bool allow) : ISessionValidator
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAllowed(NamedPipeServerStream pipe, int expectedSessionId)
        {
            Calls++;
            // Also check the real local Win32 identity; the injected decision can still deny it.
            var matches = expectedSessionId == session && new NamedPipeSessionValidator().IsAllowed(pipe, session);
            Called.TrySetResult();
            return allow && matches;
        }
    }
}
