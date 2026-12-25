using System.IO;

namespace MiroWorld.Host;

internal static class FocusDiagnostics
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("MIROWORLD_TRACE_FOCUS") == "1";

    internal static void Trace(Form form, in Message message)
    {
        if (!Enabled) return;
        var name = message.Msg switch
        {
            0x06 => "WM_ACTIVATE",
            0x21 => "WM_MOUSEACTIVATE",
            0x46 => "WM_WINDOWPOSCHANGING",
            0x112 => "WM_SYSCOMMAND",
            0x215 => "WM_CAPTURECHANGED",
            _ => null
        };
        if (name is null) return;
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "MiroWorld-focus-trace.log"),
                $"{DateTime.UtcNow:O} {form.GetType().Name} {message.HWnd:X} {name} {message.WParam:X} {message.LParam:X}\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
