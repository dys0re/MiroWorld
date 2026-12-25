using MiroWorld.Core;
using MiroWorld.Windows;
using MiroWorld.SessionAgent;

namespace MiroWorld.Tests;

public sealed class WindowFamilyTests
{
    [Theory]
    [InlineData(1, 2, 3, false, "Main", true, true)]
    [InlineData(4, 2, 5, true, "Dialog", true, true)]
    [InlineData(4, 2, 3, false, "#32768", true, true)]
    [InlineData(4, 2, 3, false, "ComboLBox", true, true)]
    [InlineData(4, 2, 3, false, "Main", true, false)]
    [InlineData(4, 2, 3, false, "#32768", false, false)]
    [InlineData(4, 2, 5, false, "#32768", true, false)]
    [InlineData(4, 9, 3, true, "#32768", true, false)]
    public void Membership(int hwnd, int pid, int tid, bool owned, string name, bool context, bool expected) =>
        Assert.Equal(expected, WindowFamilyResolver.IsFamilyMember(1, 2, 3, hwnd, pid, (uint)tid, owned, name, context));
}

public sealed partial class SessionAgentPipeTests
{
    [Fact]
    public async Task DestroyedOrReusedWindowIsGone()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        WindowInfo[] live = [TestWindow];
        var server = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () => live).RunAsync(budget.Token);
        try
        {
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(CallTimeout, budget.Token);
            foreach (var reused in new[] { false, true })
            {
                live = reused ? [TestWindow with { Pid = TestWindow.Pid + 1 }] : [];
                foreach (var action in new[] { RpcAction.SetWindowOwner, RpcAction.SendWindowInput, RpcAction.ResizeWindow,
                    RpcAction.StartProjection, RpcAction.CaptureWindowPng })
                {
                    var request = RpcRequest.Create(action, hwnd: TestWindow.Hwnd, targetPid: TestWindow.Pid,
                        owner: action == RpcAction.SetWindowOwner ? OwnerRole.Human : null,
                        input: action == RpcAction.SendWindowInput ? new(InputEventKind.MouseMove, OwnerRole.Human) : null,
                        width: action == RpcAction.ResizeWindow ? 800 : null, height: action == RpcAction.ResizeWindow ? 600 : null);
                    Assert.StartsWith("WINDOW_GONE:", (await rpc.SendAsync(request, CallTimeout, budget.Token)).Error);
                }
            }
        }
        finally { await StopAsync(server, budget); }
    }
}
