using MiroWorld.Core;

namespace MiroWorld.Host;

internal enum ProjectionKeyRoute { Host, Text, Raw, DeferredModifier, Ignore }

internal sealed class ProjectionTextAssembler
{
    private char? highSurrogate;

    internal string? Push(char codeUnit)
    {
        if (char.IsHighSurrogate(codeUnit))
        {
            highSurrogate = codeUnit;
            return null;
        }

        var high = highSurrogate;
        Reset();
        if (char.IsControl(codeUnit))
            return null;
        if (char.IsLowSurrogate(codeUnit))
            return high is { } h ? string.Concat(h, codeUnit) : null;
        return codeUnit.ToString();
    }

    internal void Reset() => highSurrogate = null;
}

internal static class ProjectionKeyboard
{
    internal static bool IsHostKey(Keys keyData, bool winHeld = false)
    {
        var keyCode = keyData & Keys.KeyCode;
        var modifiers = keyData & Keys.Modifiers;
        return winHeld || keyCode is Keys.ProcessKey or Keys.Packet or Keys.LWin or Keys.RWin ||
            (keyCode == Keys.Space && (modifiers & (Keys.Control | Keys.Alt)) == Keys.Control) ||
            keyData == (Keys.Control | Keys.Alt | Keys.T);
    }

    internal static bool IsModifierKey(Keys keyCode) => NormalizeModifier(keyCode) is Keys.ShiftKey or Keys.ControlKey or Keys.Menu;

    internal static Keys NormalizeModifier(Keys keyCode) => keyCode switch
    {
        Keys.LShiftKey or Keys.RShiftKey => Keys.ShiftKey,
        Keys.LControlKey or Keys.RControlKey => Keys.ControlKey,
        Keys.LMenu or Keys.RMenu => Keys.Menu,
        _ => keyCode
    };

    internal static ProjectionKeyRoute ClassifyKeyDown(Keys keyCode, Keys modifiers, bool canForwardHumanInput,
        bool imeComposing, bool winHeld = false)
    {
        if (!canForwardHumanInput)
            return ProjectionKeyRoute.Ignore;
        if (imeComposing || IsHostKey(keyCode | modifiers, winHeld))
            return ProjectionKeyRoute.Host;
        if (IsModifierKey(keyCode))
            return ProjectionKeyRoute.DeferredModifier;
        var printable = keyCode is >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 or
            >= Keys.NumPad0 and <= Keys.Divide or >= Keys.OemSemicolon and <= Keys.OemBackslash or Keys.Space;
        return printable && (modifiers & (Keys.Control | Keys.Alt)) == 0 ? ProjectionKeyRoute.Text : ProjectionKeyRoute.Raw;
    }
}

internal sealed class ModifierDeferredTracker
{
    private readonly HashSet<Keys> pendingModifiers = [];
    private readonly HashSet<Keys> forwardedKeys = [];

    internal void KeyDown(Keys keyCode, ProjectionKeyRoute route, Action<WindowInputEvent> emit)
    {
        if (route == ProjectionKeyRoute.DeferredModifier)
            pendingModifiers.Add(ProjectionKeyboard.NormalizeModifier(keyCode));
        else if (route == ProjectionKeyRoute.Raw)
        {
            FlushPendingModifiers(emit);
            forwardedKeys.Add(keyCode);
            emit(KeyEvent(InputEventKind.KeyDown, keyCode));
        }
    }

    internal void FlushPendingModifiers(Action<WindowInputEvent> emit)
    {
        foreach (var modifier in pendingModifiers)
            if (forwardedKeys.Add(modifier))
                emit(KeyEvent(InputEventKind.KeyDown, modifier));
    }

    internal WindowInputEvent? KeyUp(Keys keyCode)
    {
        var key = ProjectionKeyboard.NormalizeModifier(keyCode);
        pendingModifiers.Remove(key);
        return forwardedKeys.Remove(key) ? KeyEvent(InputEventKind.KeyUp, key) : null;
    }

    internal WindowInputEvent[] ReleaseAll(bool emitKeyUp)
    {
        WindowInputEvent[] releases = emitKeyUp && forwardedKeys.Count != 0
            ? forwardedKeys.OrderBy(ProjectionKeyboard.IsModifierKey).ThenBy(key => key)
                .Select(key => KeyEvent(InputEventKind.KeyUp, key)).ToArray()
            : [];
        pendingModifiers.Clear();
        forwardedKeys.Clear();
        return releases;
    }

    private static WindowInputEvent KeyEvent(InputEventKind kind, Keys key) => new(kind, OwnerRole.Human, VirtualKey: (ushort)key);
}
