using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal sealed record LaunchCliOptions(bool EnableChildSessions = false, bool StartInTray = false,
    string? OpenTargetPath = null, bool RegisterContextMenu = false, bool UnregisterContextMenu = false);

internal sealed class SingleInstanceLauncher : IDisposable
{
    private const int MaxPathLength = 4096;
    private const int MaxLineLength = 6 * MaxPathLength + 128; // JSON can escape each UTF-16 code unit as six characters.
    private static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(3);
    private readonly int sessionId = WtsChildSessionService.CurrentSessionId;
    private readonly string pipeName;
    private readonly Mutex mutex;
    private readonly CancellationTokenSource lifetime = new();
    private Task? listener;

    private sealed record LauncherCommand([property: JsonPropertyName("action")] string Action,
        [property: JsonPropertyName("path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path = null);

    public bool IsPrimary { get; }

    public SingleInstanceLauncher()
    {
        pipeName = $"MiroWorld-Host-Launcher-S{sessionId}";
        var sid = WtsChildSessionService.CurrentUser;
        var security = new MutexSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new MutexAccessRule(sid, MutexRights.FullControl, AccessControlType.Allow));
        mutex = MutexAcl.Create(true, $@"Local\MiroWorld-Host-S{sessionId}", out var created, security);
        try { IsPrimary = created || mutex.WaitOne(0); }
        catch (AbandonedMutexException) { IsPrimary = true; }
    }

    internal static LaunchCliOptions ParseArgs(string[] args)
    {
        var options = new LaunchCliOptions();
        for (var i = 0; i < args.Length; i++)
        {
            options = args[i] switch
            {
                "--enable-child-sessions" => options with { EnableChildSessions = true },
                "--tray" => options with { StartInTray = true },
                "--open" when i + 1 < args.Length && args[i + 1] is { Length: > 0 and <= MaxPathLength } path &&
                    !string.IsNullOrWhiteSpace(path) && !path.StartsWith("--", StringComparison.Ordinal) =>
                    options with { OpenTargetPath = args[++i], StartInTray = true },
                "--register-context-menu" => options with { RegisterContextMenu = true },
                "--unregister-context-menu" => options with { UnregisterContextMenu = true },
                _ => throw new ArgumentException("Invalid Host command-line arguments.", nameof(args))
            };
        }
        return options;
    }

    public void Forward(string? path)
    {
        using var deadline = new CancellationTokenSource(ForwardTimeout);
        using var pipe = ChildSessionPipeSecurity.CreateClient(pipeName);
        pipe.Connect((int)ForwardTimeout.TotalMilliseconds);
        if (ChildSessionPipeSecurity.GetServerIdentity(pipe).SessionId != sessionId)
            throw new UnauthorizedAccessException("Host launcher pipe is in another session.");
        var message = new LauncherCommand(path is null ? "show" : "open", path);
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
        pipe.WriteAsync(line.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult();
    }

    public void StartListening(Action<string?> dispatch)
    {
        var pipe = ChildSessionPipeSecurity.CreateServer(pipeName);
        listener = ListenAsync(pipe, dispatch, lifetime.Token);
    }

    private async Task ListenAsync(NamedPipeServerStream pipe, Action<string?> dispatch, CancellationToken token)
    {
        using (pipe)
        {
            while (!token.IsCancellationRequested)
            {
                var connected = false;
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    connected = true;
                    if (!ChildSessionPipeSecurity.TryGetClientSessionId(pipe, out var callerSession) || callerSession != sessionId)
                        continue;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(ForwardTimeout);
                    var command = await ReadCommandAsync(pipe, deadline.Token).ConfigureAwait(false);
                    if (command is { Action: "show", Path: null })
                        dispatch(null);
                    else if (command is { Action: "open", Path: { Length: > 0 and <= MaxPathLength } path } &&
                        !string.IsNullOrWhiteSpace(path))
                        dispatch(path);
                }
                catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or InvalidOperationException)
                {
                    Debug.WriteLine($"Host launcher: {ex.Message}");
                }
                finally
                {
                    if (connected)
                        pipe.Disconnect();
                }
            }
        }
    }

    private static async Task<LauncherCommand?> ReadCommandAsync(Stream pipe, CancellationToken token)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        var line = new StringBuilder();
        var next = new char[1];
        while (line.Length < MaxLineLength && await reader.ReadAsync(next.AsMemory(), token).ConfigureAwait(false) != 0)
        {
            if (next[0] == '\n')
                return JsonSerializer.Deserialize<LauncherCommand>(line.ToString());
            line.Append(next[0]);
        }
        return null;
    }

    public void Dispose()
    {
        lifetime.Cancel();
        try { listener?.GetAwaiter().GetResult(); }
        finally
        {
            lifetime.Dispose();
            if (IsPrimary)
                mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
