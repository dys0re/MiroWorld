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
