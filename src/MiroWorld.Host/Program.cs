using System.ComponentModel;
using MiroWorld.Windows;

namespace MiroWorld.Host;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--enable-child-sessions"])
        {
            try { WtsChildSessionService.EnableChildSessions(); return 0; }
            catch (Win32Exception ex) { return ex.NativeErrorCode == 0 ? 1 : ex.NativeErrorCode; }
        }
        if (args.Length != 0)
            return 2;

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }
}
