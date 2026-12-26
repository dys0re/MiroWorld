namespace MiroWorld.Core;

public static class KeyChordParser
{
    public static bool TryParse(string? spec, out ushort virtualKey, out KeyModifiers modifiers, out string error)
    {
        virtualKey = 0;
        modifiers = KeyModifiers.None;
        error = "Expected a key chord of 1-64 characters (for example, Ctrl+Shift+S).";
        if (string.IsNullOrWhiteSpace(spec) || spec.Length > 64)
            return false;

        var parts = spec.ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries);
        var flags = KeyModifiers.None;
        foreach (var part in parts.AsSpan(0, parts.Length - 1))
        {
            var flag = part switch
            {
                "CTRL" or "CONTROL" => KeyModifiers.Ctrl,
                "SHIFT" => KeyModifiers.Shift,
                "ALT" => KeyModifiers.Alt,
                _ => KeyModifiers.None
            };
            if (flag == KeyModifiers.None || (flags & flag) != 0)
            {
                error = "Only distinct Ctrl, Shift and Alt modifiers may precede the base key.";
                return false;
            }
            flags |= flag;
        }

        int key = parts[^1] switch
        {
            [>= 'A' and <= 'Z' or >= '0' and <= '9'] => parts[^1][0],
            ['F', >= '1' and <= '9' and var digit] => 0x70 + digit - '1',
            ['F', '1', >= '0' and <= '2' and var digit] => 0x79 + digit - '0',
            "ENTER" or "RETURN" => 0x0D, "TAB" => 0x09, "ESCAPE" or "ESC" => 0x1B,
            "SPACE" => 0x20, "BACKSPACE" => 0x08, "DELETE" or "DEL" => 0x2E, "INSERT" => 0x2D,
            "HOME" => 0x24, "END" => 0x23, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
            "LEFT" => 0x25, "UP" => 0x26, "RIGHT" => 0x27, "DOWN" => 0x28,
            _ => 0
        };
        if (key == 0)
        {
            error = "Unsupported or missing base key.";
            return false;
        }
        if (key == 0x2E && (flags & (KeyModifiers.Ctrl | KeyModifiers.Alt)) == (KeyModifiers.Ctrl | KeyModifiers.Alt))
        {
            error = "Ctrl+Alt+Delete is not supported.";
            return false;
        }

        virtualKey = (ushort)key;
        modifiers = flags;
        error = string.Empty;
        return true;
    }
}
