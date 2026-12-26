using System.IO;
using System.Reflection;
using MiroWorld.Windows;
using Velopack;
using Velopack.Sources;

namespace MiroWorld.Host;

internal sealed class AppUpdater
{
    private readonly UpdateManager manager = new(new GithubSource(
        "https://github.com/dys0re/MiroWorld", accessToken: null, prerelease: false));

    public bool IsInstalled => manager.IsInstalled;
    public string CurrentVersion => manager.CurrentVersion?.ToString()
        ?? typeof(AppUpdater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    internal static string ResolveStableHostExePath(string? rootAppDir, string currentProcessPath)
    {
        if (!string.IsNullOrWhiteSpace(rootAppDir))
        {
            var candidate = Path.Combine(rootAppDir, "MiroWorld.Host.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return currentProcessPath;
    }

    internal static void ConfigureVelopackBootstrap() => VelopackApp.Build()
        .SetAutoApplyOnStartup(false)
        .OnAfterInstallFastCallback(_ => SafeRegisterContextMenu())
        .OnAfterUpdateFastCallback(_ => SafeRegisterContextMenu())
        .OnBeforeUninstallFastCallback(_ => { SafeUnregisterContextMenu(); SafeClearRunOnce(); })
        .Run();

    private static void SafeRegisterContextMenu() => RunFastHook(() => ExplorerContextMenu.Register(Program.HostExePath));
    private static void SafeUnregisterContextMenu() => RunFastHook(ExplorerContextMenu.Unregister);
    private static void SafeClearRunOnce() => RunFastHook(() => RunOnceCleanup.ClearOwnedEntries());

    private static void RunFastHook(Action action)
    {
        try { action(); }
        catch (Exception) { } // Registry integration is best-effort and must not fail the installer.
    }

    public async Task<UpdateInfo?> CheckAndDownloadAsync(CancellationToken ct)
    {
        if (!IsInstalled)
            return null;
        ct.ThrowIfCancellationRequested();
        var update = await manager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
        if (update is not null)
            await manager.DownloadUpdatesAsync(update, cancelToken: ct).ConfigureAwait(false);
        return update;
    }

    public void ApplyAndRestart(UpdateInfo update) => manager.ApplyUpdatesAndRestart(update.TargetFullRelease, ["--tray"]);
}
