using System.Drawing;
using System.Windows.Forms;
using MiroWorld.Core;
using MiroWorld.Host;

namespace MiroWorld.Tests;

public sealed class M43ImeTests
{
    [Theory]
    [InlineData((Keys)0xE5, Keys.None, false)]
    [InlineData((Keys)0xE7, Keys.None, false)]
    [InlineData(Keys.LWin, Keys.None, false)]
    [InlineData(Keys.RWin, Keys.None, false)]
    [InlineData(Keys.D, Keys.None, true)]
    [InlineData(Keys.Space, Keys.Control, false)]
    [InlineData(Keys.Space, Keys.Control | Keys.Shift, false)]
    [InlineData(Keys.T, Keys.Control | Keys.Alt, false)]
    public void HostKeysStayLocal(Keys key, Keys modifiers, bool winHeld) =>
        Assert.Equal(ProjectionKeyRoute.Host, ProjectionKeyboard.ClassifyKeyDown(key, modifiers, true, false, winHeld));

    [Theory]
    [InlineData(Keys.Enter)] [InlineData(Keys.Back)] [InlineData(Keys.Space)] [InlineData(Keys.Escape)]
    [InlineData(Keys.Left)] [InlineData(Keys.D1)] [InlineData(Keys.A)]
    public void CompositionKeepsKeysLocal(Keys key) => Assert.Equal(ProjectionKeyRoute.Host, Route(key, composing: true));

    [Theory]
    [InlineData(Keys.ShiftKey, Keys.ShiftKey)] [InlineData(Keys.LShiftKey, Keys.ShiftKey)] [InlineData(Keys.RShiftKey, Keys.ShiftKey)]
    [InlineData(Keys.ControlKey, Keys.ControlKey)] [InlineData(Keys.LControlKey, Keys.ControlKey)] [InlineData(Keys.RControlKey, Keys.ControlKey)]
    [InlineData(Keys.Menu, Keys.Menu)] [InlineData(Keys.LMenu, Keys.Menu)] [InlineData(Keys.RMenu, Keys.Menu)]
    public void ModifiersAreNormalizedAndDeferred(Keys key, Keys normalized)
    {
        Assert.Equal(ProjectionKeyRoute.DeferredModifier, Route(key));
        Assert.Equal(normalized, ProjectionKeyboard.NormalizeModifier(key));
    }

    [Theory]
    [InlineData(Keys.A, Keys.None)] [InlineData(Keys.Space, Keys.None)] [InlineData(Keys.D5, Keys.None)]
    [InlineData(Keys.OemPeriod, Keys.None)] [InlineData(Keys.NumPad0, Keys.None)] [InlineData(Keys.A, Keys.Shift)]
    public void PrintableKeysUseText(Keys key, Keys modifiers) => Assert.Equal(ProjectionKeyRoute.Text, Route(key, modifiers));

    [Theory]
    [InlineData(Keys.C, Keys.Control)] [InlineData(Keys.V, Keys.Control)] [InlineData(Keys.F4, Keys.Alt)]
    [InlineData(Keys.Enter, Keys.None)] [InlineData(Keys.Back, Keys.None)] [InlineData(Keys.Left, Keys.None)]
    [InlineData(Keys.Left, Keys.Shift)] [InlineData(Keys.Space, Keys.Control | Keys.Alt)]
    public void ShortcutsAndEditingKeysUseRawInput(Keys key, Keys modifiers) => Assert.Equal(ProjectionKeyRoute.Raw, Route(key, modifiers));

    [Fact]
    public void IneligibleHumanInputIsIgnoredBeforeOtherRouting() => Assert.Equal(ProjectionKeyRoute.Ignore,
        ProjectionKeyboard.ClassifyKeyDown(Keys.ProcessKey, Keys.None, false, true, true));

    [Theory]
    [InlineData(Keys.ShiftKey, Keys.None, Keys.Shift)]
    [InlineData(Keys.ShiftKey, Keys.A, Keys.Shift)]
    [InlineData(Keys.ControlKey, Keys.Space, Keys.Control)]
    public void ModifierAloneOrWithTextOrHostKeyDoesNotForward(Keys modifier, Keys key, Keys flags)
    {
        var tracker = new ModifierDeferredTracker();
        var events = new List<WindowInputEvent>();
        tracker.KeyDown(modifier, Route(modifier), events.Add);
        if (key != Keys.None)
        {
            tracker.KeyDown(key, Route(key, flags), events.Add);
            Assert.Null(tracker.KeyUp(key));
        }
        Assert.Null(tracker.KeyUp(modifier));
        tracker.FlushPendingModifiers(events.Add);
        Assert.Empty(events);
    }

    [Theory]
    [InlineData(Keys.RShiftKey, Keys.Left, Keys.Shift, Keys.ShiftKey)]
    [InlineData(Keys.LControlKey, Keys.C, Keys.Control, Keys.ControlKey)]
    public void RawShortcutFlushesModifierThenBalancesKeyUps(Keys modifier, Keys key, Keys flags, Keys normalized)
    {
        var tracker = new ModifierDeferredTracker();
        var events = new List<WindowInputEvent>();
        tracker.KeyDown(modifier, Route(modifier), events.Add);
        tracker.KeyDown(key, Route(key, flags), events.Add);
        events.Add(Assert.IsType<WindowInputEvent>(tracker.KeyUp(key)));
        events.Add(Assert.IsType<WindowInputEvent>(tracker.KeyUp(normalized)));
        Assert.Equal(new[] { Down(normalized), Down(key), Up(key), Up(normalized) }, events);
        Assert.Null(tracker.KeyUp(key));
    }

    [Fact]
    public void MouseFlushAndRawRepeatDoNotRepeatModifierDown()
    {
        var tracker = new ModifierDeferredTracker();
        var events = new List<WindowInputEvent>();
        tracker.KeyDown(Keys.ShiftKey, Route(Keys.ShiftKey), events.Add);
        tracker.FlushPendingModifiers(events.Add);
        Assert.Equal(Down(Keys.ShiftKey), Assert.Single(events));
        tracker.KeyDown(Keys.Left, Route(Keys.Left, Keys.Shift), events.Add);
        tracker.KeyDown(Keys.Left, Route(Keys.Left, Keys.Shift), events.Add);
        Assert.Equal(new[] { Down(Keys.ShiftKey), Down(Keys.Left), Down(Keys.Left) }, events);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void ReleaseAllClearsForwardedAndPendingState(bool emitKeyUp)
    {
        var tracker = new ModifierDeferredTracker();
        var events = new List<WindowInputEvent>();
        tracker.KeyDown(Keys.LControlKey, Route(Keys.LControlKey), events.Add);
        tracker.KeyDown(Keys.C, Route(Keys.C, Keys.Control), events.Add);
        tracker.KeyDown(Keys.V, Route(Keys.V, Keys.Control), events.Add);
        tracker.KeyDown(Keys.Menu, Route(Keys.Menu), events.Add);

        WindowInputEvent[] expected = emitKeyUp ? [Up(Keys.C), Up(Keys.V), Up(Keys.ControlKey)] : [];
        Assert.Equal(expected, tracker.ReleaseAll(emitKeyUp));
        Assert.Empty(tracker.ReleaseAll(true));
        Assert.Null(tracker.KeyUp(Keys.C));
        Assert.Null(tracker.KeyUp(Keys.ControlKey));
        events.Clear();
        tracker.FlushPendingModifiers(events.Add);
        Assert.Empty(events);
    }

    [Fact]
    public void TextPreservesBmpCharactersAndIdenticalRepeats()
    {
        var assembler = new ProjectionTextAssembler();
        Assert.Equal(new[] { "你", "好", "哈", "哈" }, "你好哈哈".Select(assembler.Push));
    }

    [Fact]
    public void TextPairsSurrogatesAndDiscardsOrphans()
    {
        var assembler = new ProjectionTextAssembler();
        Assert.Null(assembler.Push('\uDE00'));
        Assert.Null(assembler.Push('\uD83D'));
        Assert.Equal("😀", assembler.Push('\uDE00'));
        Assert.Null(assembler.Push('\uDE00'));
        Assert.Null(assembler.Push('\uD83D'));
        Assert.Equal("你", assembler.Push('你'));
        Assert.Null(assembler.Push('\uDE00'));
        Assert.Null(assembler.Push('\uD83D'));
        assembler.Reset();
        Assert.Null(assembler.Push('\uDE00'));
    }

    [Theory]
    [InlineData('\r')] [InlineData('\b')] [InlineData('\x03')]
    public void ControlCharactersClearAnIncompleteSurrogate(char control)
    {
        var assembler = new ProjectionTextAssembler();
        Assert.Null(assembler.Push('\uD83D'));
        Assert.Null(assembler.Push(control));
        Assert.Null(assembler.Push('\uDE00'));
    }

    [Theory]
    [InlineData(96, 32)] [InlineData(144, 38)] [InlineData(192, 44)] [InlineData(0, 24)]
    public void ImeAnchorOffsetsClickByDpi(int dpi, int expectedY) =>
        Assert.Equal(new Point(10, expectedY), HostIme.ResolveImeAnchor(new Point(10, 20), new Size(300, 180), dpi));

    [Fact]
    public void ImeAnchorUsesFallbackForMissingOrOutOfBoundsClick()
    {
        var size = new Size(300, 180);
        var fallback = new Point(150, 72);
        Assert.Equal(fallback, HostIme.ResolveImeAnchor(null, size, 96));
        Assert.Equal(fallback, HostIme.ResolveImeAnchor(new Point(-1, 80), size, 96));
        Assert.Equal(fallback, HostIme.ResolveImeAnchor(new Point(300, 80), size, 96));
        Assert.Equal(fallback, HostIme.ResolveImeAnchor(new Point(40, 180), size, 96));
    }

    [Theory]
    [InlineData(300, 180, 299, 176, 299, 179)]
    [InlineData(1, 1, 0, 0, 0, 0)]
    [InlineData(2, 2, 0, 0, 0, 1)]
    [InlineData(0, 180, 0, 10, 0, 0)]
    [InlineData(300, 0, 10, 0, 0, 0)]
    [InlineData(-1, 180, 0, 0, 0, 0)]
    public void ImeAnchorStaysInsideUsableClientArea(int width, int height, int x, int y, int expectedX, int expectedY) =>
        Assert.Equal(new Point(expectedX, expectedY), HostIme.ResolveImeAnchor(new Point(x, y), new Size(width, height), 96));

    private static ProjectionKeyRoute Route(Keys key, Keys modifiers = Keys.None, bool composing = false) =>
        ProjectionKeyboard.ClassifyKeyDown(key, modifiers, true, composing);

    private static WindowInputEvent Down(Keys key) => new(InputEventKind.KeyDown, OwnerRole.Human, VirtualKey: (ushort)key);
    private static WindowInputEvent Up(Keys key) => new(InputEventKind.KeyUp, OwnerRole.Human, VirtualKey: (ushort)key);
}
