namespace MiroWorld.Core;

public static class AppAllowlist
{
    public static bool TryResolve(string? key, out string executable)
    {
        executable = key switch
        {
            "notepad" => "notepad.exe",
            "calc" => "calc.exe",
            _ => string.Empty
        };
        return executable.Length != 0;
    }
}
