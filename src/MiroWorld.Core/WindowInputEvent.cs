using System.Text.Json.Serialization;

namespace MiroWorld.Core;

public enum InputEventKind { MouseMove, MouseDown, MouseUp, MouseWheel, KeyDown, KeyUp, TextInput, Click, DoubleClick, KeyChord, MouseHWheel }
[Flags]
public enum KeyModifiers { None = 0, Ctrl = 1, Shift = 2, Alt = 4 }
public enum MouseButtonKind { Left, Right, Middle }

public sealed record WindowInputEvent([property: JsonRequired] InputEventKind Kind, [property: JsonRequired] OwnerRole Actor,
    double? NormX = null, double? NormY = null, int? X = null, int? Y = null, MouseButtonKind? Button = null,
    int WheelDelta = 0, ushort VirtualKey = 0, string? Text = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] KeyModifiers Modifiers = KeyModifiers.None)
{
    public bool IsValid() => Enum.IsDefined(Kind) && Enum.IsDefined(Actor) &&
        (Button is null || Enum.IsDefined(Button.Value)) && (X is null) == (Y is null) &&
        (NormX is null) == (NormY is null) &&
        (NormX is null || double.IsFinite(NormX.Value) && double.IsFinite(NormY!.Value)) &&
        (Kind switch
        {
            InputEventKind.KeyDown or InputEventKind.KeyUp => VirtualKey is > 0 and < 255,
            InputEventKind.KeyChord => VirtualKey != 0 && (Modifiers & ~(KeyModifiers.Ctrl | KeyModifiers.Shift | KeyModifiers.Alt)) == 0,
            InputEventKind.TextInput => Text is { Length: > 0 and <= 4096 },
            InputEventKind.MouseWheel or InputEventKind.MouseHWheel => WheelDelta != 0,
            _ => true
        });
}
