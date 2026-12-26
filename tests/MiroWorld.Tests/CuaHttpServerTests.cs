using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MiroWorld.Core;
using MiroWorld.Host;
using MiroWorld.SessionAgent;
using MiroWorld.Windows;
using static MiroWorld.Tests.SessionAgentPipeTests;

namespace MiroWorld.Tests;

public sealed class CuaHttpServerTests
{
    [Fact]
    public async Task LoopbackHttpAuthenticatesAndRoutesThroughRealAgentPipe()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var name = $"MiroWorld-test-{Guid.NewGuid():N}";
        var session = WtsChildSessionService.CurrentSessionId;
        var window = new WindowInfo(42, "Test Window", "test", 7, 640, 480, OwnerRole.Agent);
        var injector = new TestInputInjector();
        var agent = new SessionAgentServer(name, session, new NamedPipeSessionValidator(), () => [window],
            new TestCapture(), injector).RunAsync(budget.Token);
        try
        {
            var timeout = TimeSpan.FromSeconds(5);
            using var rpc = await new NamedPipeRpcClient(name, session).ConnectAsync(timeout, budget.Token);
            using var server = new CuaHttpServer((request, token) => rpc.SendAsync(request, timeout, token), port: 0);
            try
            {
                using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = server.Address };
                Assert.Equal("127.0.0.1", server.Address.Host);
                Assert.Equal(32, Convert.FromHexString(server.Token).Length);
                using (var denied = await http.GetAsync("windows", budget.Token))
                    Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('0', 64));
                using (var denied = await http.GetAsync("windows/42/screenshot", budget.Token))
                    Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
                using (var denied = await Action("""{"action":"click","x":3,"y":5}"""))
                    Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
                Assert.Empty(injector.Inputs);

                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);
                using (var unleased = await Action("""{"action":"click","x":3,"y":5}"""))
                {
                    Assert.Equal(HttpStatusCode.Conflict, unleased.StatusCode);
                    Assert.Contains("no application lease", await unleased.Content.ReadAsStringAsync(budget.Token));
                }
                Assert.Empty(injector.Inputs);
                using (var listed = await http.GetAsync("windows", budget.Token))
                {
                    Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
                    using var json = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(budget.Token));
                    Assert.Equal(42, json.RootElement.GetProperty("windows")[0].GetProperty("hwnd").GetInt64());
                }
                using (var screenshot = await http.GetAsync("windows/42/screenshot", budget.Token))
                {
                    Assert.Equal(HttpStatusCode.OK, screenshot.StatusCode);
                    Assert.Equal("image/png", screenshot.Content.Headers.ContentType?.MediaType);
                    Assert.Equal(PngSignature, (await screenshot.Content.ReadAsByteArrayAsync(budget.Token))[..8]);
                }
                using (var missing = await http.GetAsync("windows/99/screenshot", budget.Token))
                    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                using (var bad = await Action("""{"action":"click","x":1}"""))
                    Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
                using (var bad = await Action("""{"action":"click","x":3,"y":5,"actor":"Human"}"""))
                    Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
                using (var missing = await Action("""{"action":"type","text":"hello"}""", 99))
                    Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                using (var ok = await Action("""{"action":"click","normX":0.2,"normY":0.7,"button":"right"}"""))
                    Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
                var click = Assert.Single(injector.Inputs);
                Assert.Equal((42L, new WindowInputEvent(InputEventKind.Click, OwnerRole.Agent, 0.2, 0.7, Button: MouseButtonKind.Right)), click);
                using (var ok = await Action("""{"action":"key","virtualKey":13}"""))
                    Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
                Assert.Equal(new[] { InputEventKind.Click, InputEventKind.KeyDown, InputEventKind.KeyUp }, injector.Inputs.Select(i => i.Input.Kind));

                Assert.True((await rpc.SendAsync(RpcRequest.Create(RpcAction.SetWindowOwner, hwnd: window.Hwnd, owner: OwnerRole.Human),
                    timeout, budget.Token)).Success);
                using (var conflict = await Action("""{"action":"click","x":3,"y":5}"""))
                {
                    Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                    Assert.Contains("CONFLICT:", await conflict.Content.ReadAsStringAsync(budget.Token));
                }
                using (var conflict = await http.GetAsync("windows/42/screenshot", budget.Token))
                {
                    Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                    Assert.Contains("CONFLICT:", await conflict.Content.ReadAsStringAsync(budget.Token));
                }
                Assert.Equal(3, injector.Inputs.Count);

                async Task<HttpResponseMessage> Action(string body, long hwnd = 42)
                {
                    using var content = new StringContent(body, Encoding.UTF8, "application/json");
                    return await http.PostAsync($"windows/{hwnd}/action", content, budget.Token);
                }
            }
            finally
            {
                server.Dispose();
                await server.Completion.WaitAsync(timeout);
            }
        }
        finally { await StopAsync(agent, budget); }
    }
}
