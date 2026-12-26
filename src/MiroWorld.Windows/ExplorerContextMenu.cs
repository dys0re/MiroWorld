using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MiroWorld.Windows;

public static class ExplorerContextMenu
{
    private const string VerbKey = @"Software\Classes\*\shell\MiroWorld.OpenForAgent";
    private const string CommandKey = VerbKey + @"\command";

    public static string BuildCommand(string hostExePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostExePath);
        if (hostExePath.Contains('"') || hostExePath.Any(char.IsControl))
            throw new ArgumentException("Invalid Host executable path.", nameof(hostExePath));
        return $"\"{hostExePath}\" --open \"%1\"";
    }

    public static void Register(string hostExePath)
    {
        Register(hostExePath, Registry.CurrentUser);
        NotifyExplorer();
    }

    internal static void Register(string hostExePath, RegistryKey rootKey)
    {
        var command = BuildCommand(hostExePath);
        if (!Path.IsPathFullyQualified(hostExePath) || !Path.GetExtension(hostExePath).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(hostExePath))
            throw new ArgumentException("An existing Host executable is required.", nameof(hostExePath));

        using var verb = rootKey.CreateSubKey(VerbKey);
        verb.SetValue("MUIVerb", "为 Agent 打开");
        verb.SetValue("Icon", $"\"{hostExePath}\",0");
        verb.SetValue("MultiSelectModel", "Single");
        using var commandKey = rootKey.CreateSubKey(CommandKey);
        commandKey.SetValue(string.Empty, command);
    }

    public static void Unregister()
    {
        Unregister(Registry.CurrentUser);
        NotifyExplorer();
    }

    internal static void Unregister(RegistryKey rootKey) => rootKey.DeleteSubKeyTree(VerbKey, throwOnMissingSubKey: false);

    public static bool IsRegistered(string? expectedHostExePath = null) => IsRegistered(expectedHostExePath, Registry.CurrentUser);

    internal static bool IsRegistered(string? expectedHostExePath, RegistryKey rootKey)
    {
        using var key = rootKey.OpenSubKey(expectedHostExePath is null ? VerbKey : CommandKey);
        return expectedHostExePath is null ? key is not null :
            string.Equals(key?.GetValue(string.Empty) as string, BuildCommand(expectedHostExePath), StringComparison.OrdinalIgnoreCase);
    }

    private static void NotifyExplorer() => SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
