using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using MiroWorld.Windows;
using Velopack.Locators;

namespace MiroWorld.Host;

internal static class Program
{
    internal static string HostExePath
    {
        get
        {
            var path = AppUpdater.ResolveStableHostExePath(VelopackLocator.Current?.RootAppDir,
                Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MiroWorld.Host.exe"));
            return Path.GetFileName(path).Equals("MiroWorld.Host.exe", StringComparison.OrdinalIgnoreCase)
                ? path : throw new InvalidOperationException("Run MiroWorld.Host.exe to register the Explorer menu.");
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--enable-child-sessions"])
        {
            try { WtsChildSessionService.EnableChildSessions(); return 0; }
            catch (Win32Exception ex) { return ex.NativeErrorCode == 0 ? 1 : ex.NativeErrorCode; }
        }

        try
        {
            AppUpdater.ConfigureVelopackBootstrap();
            LaunchCliOptions options;
            try { options = SingleInstanceLauncher.ParseArgs(args); }
            catch (ArgumentException) { return 2; }
            if (options.EnableChildSessions)
                return 2;

            if (options.RegisterContextMenu) { ExplorerContextMenu.Register(HostExePath); return 0; }
            if (options.UnregisterContextMenu) { ExplorerContextMenu.Unregister(); return 0; }

            using var launcher = new SingleInstanceLauncher();
            if (!launcher.IsPrimary)
            {
                launcher.Forward(options.OpenTargetPath);
                return 0;
            }

            ApplicationConfiguration.Initialize();
            using var form = new MainForm(options);
            form.Shown += (_, _) => launcher.StartListening(path => form.BeginInvoke(() =>
            {
                if (path is null)
                    form.ShowConsole();
                else
                    _ = form.OpenTargetForAgentAsync(path);
            }));
            Application.Run(form);
            return 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or TimeoutException or OperationCanceledException or SecurityException)
        {
            Trace.TraceError("Host launcher: {0}", ex.Message);
            return 1;
        }
    }
}
