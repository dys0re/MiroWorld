using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using MiroWorld.Core;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;

namespace MiroWorld.Tests;

public sealed class SessionAgentPipeTests
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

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

    private static async Task StopAsync(Task server, CancellationTokenSource budget)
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
