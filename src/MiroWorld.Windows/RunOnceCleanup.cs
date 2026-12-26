using Microsoft.Win32;

namespace MiroWorld.Windows;

public static class RunOnceCleanup
{
    public const string ValuePrefix = "MiroWorldSessionAgent-";
    private const string DefaultSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";

    public static int ClearOwnedEntries(RegistryKey? rootKey = null, string subKeyPath = DefaultSubKeyPath)
    {
        using var key = (rootKey ?? Registry.CurrentUser).OpenSubKey(subKeyPath, writable: true);
        if (key is null)
            return 0;

        var deleted = 0;
        foreach (var name in key.GetValueNames())
        {
            if (!name.StartsWith(ValuePrefix, StringComparison.Ordinal))
                continue;
            try
            {
                key.DeleteValue(name, throwOnMissingValue: true);
                deleted++;
            }
            catch (ArgumentException) { } // Windows may have consumed the value since enumeration.
        }
        return deleted;
    }
}
