using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using MiroWorld.Core;

namespace MiroWorld.Windows;

public sealed class TaskbarUnityBridge : IDisposable
{
    private const uint ToggleId = 1001, TaskViewId = 1002, CloseId = 1003;
    private const uint IconAndTooltip = 0x2 | 0x4; // THB_ICON | THB_TOOLTIP
    private const int WmCommand = 0x0111, ThumbButtonClicked = 0x1800;
    private static readonly Guid TaskbarClass = new("56FDF344-FD6D-11D0-958A-006097C9A090");
    private static readonly uint TaskbarButtonCreated = RegisterWindowMessage("TaskbarButtonCreated");
    private readonly Func<ITaskbarList3?> createTaskbar;
    private readonly uint createdMessage;
    private ITaskbarList3? taskbar;
    private nint hwnd;
    private OwnerRole owner;
    private bool disposed;

    public TaskbarUnityBridge() : this(CreateTaskbar, TaskbarButtonCreated) { }

    internal TaskbarUnityBridge(Func<ITaskbarList3?> createTaskbar, uint createdMessage)
    {
        this.createTaskbar = createTaskbar;
        this.createdMessage = createdMessage;
    }

    public event Action? ToggleOwner;
    public event Action? OpenTaskView;
    public event Action? CloseProjection;

    public bool ProcessMessage(nint window, int message, nint wParam)
    {
        if (disposed)
            return false;
        if (createdMessage != 0 && message == createdMessage)
        {
            Initialize(window);
            return true;
        }
        var command = unchecked((uint)(long)wParam);
        if (message != WmCommand || command >> 16 != ThumbButtonClicked)
            return false;
        switch (command & 0xFFFF)
        {
            case ToggleId: ToggleOwner?.Invoke(); return true;
            case TaskViewId: OpenTaskView?.Invoke(); return true;
            case CloseId: CloseProjection?.Invoke(); return true;
            default: return false;
        }
    }

    public void UpdateOwnerState(OwnerRole value)
    {
        if (disposed || owner == value)
            return;
        owner = value;
        ApplyOwnerState(updateButton: true);
    }

    private void Initialize(nint window)
    {
        DetachWindow(); // Explorer can recreate its taskbar while this HWND is alive.
        hwnd = window;
        try
        {
            taskbar = createTaskbar();
            if (taskbar is not { } shell)
                return;
            Marshal.ThrowExceptionForHR(shell.HrInit());
            using var toggle = OwnerIcon();
            using var view = new ButtonIcon(Color.RoyalBlue, Glyph.View);
            using var close = new ButtonIcon(Color.Firebrick, Glyph.Close);
            Marshal.ThrowExceptionForHR(shell.ThumbBarAddButtons(hwnd, 3,
                [OwnerButton(toggle.Handle), Button(TaskViewId, view.Handle, "打开 Task View"),
                 Button(CloseId, close.Handle, "关闭投射")]));
            ApplyOwnerState(updateButton: false);
        }
        catch (Exception ex) when (IsInteropFailure(ex)) { DetachWindow(); }
    }

    private void ApplyOwnerState(bool updateButton)
    {
        if (taskbar is not { } shell)
            return;
        try
        {
            using var icon = OwnerIcon();
            if (updateButton)
                shell.ThumbBarUpdateButtons(hwnd, 1, [OwnerButton(icon.Handle)]);
            var agent = owner == OwnerRole.Agent;
            shell.SetProgressState(hwnd, agent ? 2u : 0u); // TBPF_NORMAL (green) / TBPF_NOPROGRESS.
            if (agent)
                shell.SetProgressValue(hwnd, 100, 100);
            shell.SetOverlayIcon(hwnd, icon.Handle, agent ? "Agent 控制" : "Human 已接管");
        }
        catch (Exception ex) when (IsInteropFailure(ex)) { DetachWindow(); }
    }

    private static bool IsInteropFailure(Exception ex) => ex is ExternalException or InvalidComObjectException
        or InvalidCastException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException;

    private ButtonIcon OwnerIcon() => owner == OwnerRole.Agent
        ? new(Color.DarkCyan, Glyph.Agent) : new(Color.DarkOrange, Glyph.Human);

    private ThumbButton OwnerButton(nint icon) => Button(ToggleId, icon, owner == OwnerRole.Agent ? "接管" : "归还 Agent");
    private static ThumbButton Button(uint id, nint icon, string tooltip) =>
        new() { Mask = IconAndTooltip, Id = id, Icon = icon, Tooltip = tooltip };

    public void DetachWindow()
    {
        var shell = taskbar;
        taskbar = null;
        hwnd = 0;
        Release(shell);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        DetachWindow();
    }

    // Per-window IDs keep different projections and their ownership badges in separate shell groups.
    public static void SetAppUserModelId(nint window, string id)
    {
        IPropertyStore? store = null;
        var variant = new StringPropVariant();
        try
        {
            if (SHGetPropertyStoreForWindow(window, typeof(IPropertyStore).GUID, out store) < 0 || store is null)
                return;
            var key = new PropertyKey { FormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
            variant = new StringPropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(id) }; // VT_LPWSTR
            store.SetValue(in key, in variant);
        }
        catch (Exception ex) when (IsInteropFailure(ex)) { }
        finally
        {
            Marshal.FreeCoTaskMem(variant.Pointer);
            Release(store);
        }
    }

    private static ITaskbarList3? CreateTaskbar() =>
        CoCreateInstance(in TaskbarClass, 0, 1, typeof(ITaskbarList3).GUID, out var shell) >= 0 ? shell : null;

    private static void Release(object? instance)
    {
        if (instance is not null && Marshal.IsComObject(instance))
        {
            try { Marshal.ReleaseComObject(instance); }
            catch (InvalidComObjectException) { }
        }
    }

    private enum Glyph { Agent, Human, View, Close }
    private sealed class ButtonIcon : IDisposable
    {
        public nint Handle { get; }

        public ButtonIcon(Color color, Glyph glyph)
        {
            using var image = new Bitmap(32, 32);
            using var graphics = Graphics.FromImage(image);
            using var fill = new SolidBrush(color);
            using var pen = new Pen(Color.White, 2.6f);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.FillEllipse(fill, 1, 1, 30, 30);
            switch (glyph)
            {
                case Glyph.Agent:
                    graphics.DrawRectangle(pen, 8, 12, 16, 10);
                    graphics.DrawLine(pen, 16, 8, 16, 12);
                    graphics.FillEllipse(Brushes.White, 11, 16, 3, 3);
                    graphics.FillEllipse(Brushes.White, 18, 16, 3, 3);
                    break;
                case Glyph.Human:
                    graphics.FillEllipse(Brushes.White, 12, 7, 8, 8);
                    graphics.FillPie(Brushes.White, 8, 17, 16, 15, 180, 180);
                    break;
                case Glyph.View:
                    graphics.DrawRectangle(pen, 8, 10, 6, 12);
                    graphics.DrawRectangle(pen, 18, 10, 6, 12);
                    break;
                case Glyph.Close:
                    graphics.DrawLine(pen, 10, 10, 22, 22);
                    graphics.DrawLine(pen, 22, 10, 10, 22);
                    break;
            }
            Handle = image.GetHicon(); // Shell copies these handles synchronously.
        }

        public void Dispose() => DestroyIcon(Handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    internal struct ThumbButton
    {
        public uint Mask, Id, Bitmap;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Tooltip;
        public uint Flags;
    }

    // Flatten ITaskbarList, ITaskbarList2, and ITaskbarList3 in shobjidl_core.h vtable order.
    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(nint hwnd);
        [PreserveSig] int DeleteTab(nint hwnd);
        [PreserveSig] int ActivateTab(nint hwnd);
        [PreserveSig] int SetActiveAlt(nint hwnd);
        [PreserveSig] int MarkFullscreenWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        [PreserveSig] int SetProgressValue(nint hwnd, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(nint hwnd, uint flags);
        [PreserveSig] int RegisterTab(nint tab, nint mdi);
        [PreserveSig] int UnregisterTab(nint tab);
        [PreserveSig] int SetTabOrder(nint tab, nint insertBefore);
        [PreserveSig] int SetTabActive(nint tab, nint mdi, uint reserved);
        [PreserveSig] int ThumbBarAddButtons(nint hwnd, uint count,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] ThumbButton[] buttons);
        [PreserveSig] int ThumbBarUpdateButtons(nint hwnd, uint count,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] ThumbButton[] buttons);
        [PreserveSig] int ThumbBarSetImageList(nint hwnd, nint imageList);
        [PreserveSig] int SetOverlayIcon(nint hwnd, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
        [PreserveSig] int SetThumbnailTooltip(nint hwnd, [MarshalAs(UnmanagedType.LPWStr)] string? tip);
        [PreserveSig] int SetThumbnailClip(nint hwnd, nint rect); // RECT*, nullable.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid FormatId; public uint Id; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct StringPropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out StringPropVariant value);
        [PreserveSig] int SetValue(in PropertyKey key, in StringPropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context,
        in Guid iid, [MarshalAs(UnmanagedType.Interface)] out ITaskbarList3? taskbar);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(nint window, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
