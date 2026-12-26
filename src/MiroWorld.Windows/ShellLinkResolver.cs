using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace MiroWorld.Windows;

public sealed record ResolvedShellLink(string TargetPath, string? Arguments, string? WorkingDirectory);

public static class ShellLinkResolver
{
    public static bool TryResolve(string shortcutPath, [NotNullWhen(true)] out ResolvedShellLink? resolved)
    {
        resolved = null;
        if (!shortcutPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(shortcutPath))
            return false;

        object? instance = null;
        try
        {
            instance = new ShellLink();
            ((IPersistFile)instance).Load(shortcutPath, 0); // STGM_READ
            var link = (IShellLinkW)instance;
            var path = new StringBuilder(260); // IShellLinkW.GetPath is limited to MAX_PATH.
            link.GetPath(path, path.Capacity, IntPtr.Zero, 0);
            var targetPath = path.ToString();
            if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
                return false;

            var arguments = new StringBuilder(32768);
            link.GetArguments(arguments, arguments.Capacity);
            var workingDirectory = new StringBuilder(260);
            link.GetWorkingDirectory(workingDirectory, workingDirectory.Capacity);
            resolved = new ResolvedShellLink(targetPath,
                arguments.Length == 0 ? null : arguments.ToString(),
                workingDirectory.Length == 0 ? null : workingDirectory.ToString());
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException or InvalidCastException or IOException)
        {
            return false;
        }
        finally
        {
            if (instance is not null)
                Marshal.ReleaseComObject(instance);
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private sealed class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        // Keep the native vtable order through GetArguments.
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity, IntPtr findData, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int capacity);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int capacity);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int capacity);
    }
}
