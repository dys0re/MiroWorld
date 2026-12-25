using MiroWorld.Core;

namespace MiroWorld.Host;

internal sealed class AgentTaskViewForm : Form
{
    protected override void WndProc(ref Message m)
    {
        FocusDiagnostics.Trace(this, m);
        base.WndProc(ref m);
    }

    private readonly ListView desktop = CreateList();
    private readonly ListView child = CreateList();
    private readonly Button project = new() { Text = "投射窗口", AutoSize = true, Enabled = false };
    private readonly Button toggle = new() { Text = "接管 / 归还 Agent", AutoSize = true, Enabled = false };
    private readonly Label status = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12, 8, 0, 8) };
    public event Action<WindowInfo>? Project;
    public event Action<WindowInfo>? ToggleOwner;
    public event Action? Observe;
    public event Action? RefreshWindows;

    public AgentTaskViewForm(Rectangle workingArea)
    {
        Text = "MiroWorld - Agent Task View";
        StartPosition = FormStartPosition.Manual;
        Bounds = Rectangle.Inflate(workingArea, -32, -32);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        Opacity = 0.94;
        KeyPreview = true;
        desktop.Columns.Add("窗口", 250);
        desktop.Columns.Add("进程", 150);
        child.Columns.Add("窗口", 250);
        child.Columns.Add("进程", 150);
        child.Columns.Add("归属", 90);

        var layout = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Padding = new Padding(10) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(CreateColumn("主桌面窗口", desktop), 0, 0);
        layout.Controls.Add(CreateColumn("子会话窗口", child), 1, 0);
        var toolbar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(8) };
        var observe = new Button { Text = "切回主宿主观察", AutoSize = true };
        var refresh = new Button { Text = "刷新", AutoSize = true };
        toolbar.Controls.AddRange([project, toggle, observe, refresh]);
        Controls.Add(layout);
        Controls.Add(status);
        Controls.Add(toolbar);
        child.SelectedIndexChanged += (_, _) => UpdateActions();
        project.Click += (_, _) => { if (SelectedWindow is { } window) Project?.Invoke(window); };
        child.DoubleClick += (_, _) => { if (SelectedWindow is { } window) Project?.Invoke(window); };
        toggle.Click += (_, _) => { if (SelectedWindow is { } window) ToggleOwner?.Invoke(window); };
        observe.Click += (_, _) => Observe?.Invoke();
        refresh.Click += (_, _) => RefreshWindows?.Invoke();
    }

    private WindowInfo? SelectedWindow => child.SelectedItems.Count == 1 ? (WindowInfo?)child.SelectedItems[0].Tag : null;

    private void UpdateActions()
    {
        project.Enabled = toggle.Enabled = SelectedWindow is not null;
        toggle.Text = SelectedWindow?.Owner == OwnerRole.Human ? "归还 Agent" : "接管";
    }

    public void SetWindows(IReadOnlyList<WindowInfo> desktopWindows, IReadOnlyList<WindowInfo> childWindows, string message)
    {
        Populate(desktop, desktopWindows, false);
        Populate(child, childWindows, true);
        status.Text = message;
        UpdateActions();
    }

    public void UpdateOwner(SetWindowOwnerResult result)
    {
        foreach (ListViewItem item in child.Items)
        {
            if (item.Tag is not WindowInfo window || window.Hwnd != result.Hwnd)
                continue;
            item.Tag = window with { Owner = result.Owner };
            item.SubItems[2].Text = result.Owner.ToString();
            break;
        }
        status.Text = $"子会话输入租约：{result.InputHolder}（投射窗仅供观察）";
        UpdateActions();
    }

    private static void Populate(ListView list, IReadOnlyList<WindowInfo> windows, bool showOwner)
    {
        var selected = list.SelectedItems.Count == 1 ? ((WindowInfo?)list.SelectedItems[0].Tag)?.Hwnd : null;
        list.BeginUpdate();
        try
        {
            list.Items.Clear();
            foreach (var window in windows.OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = new ListViewItem(window.Title) { Tag = window };
                item.SubItems.Add($"{window.ProcessName} ({window.Pid})");
                if (showOwner)
                    item.SubItems.Add(window.Owner.ToString());
                list.Items.Add(item);
                item.Selected = window.Hwnd == selected;
            }
        }
        finally { list.EndUpdate(); }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape)
            return base.ProcessCmdKey(ref msg, keyData);
        Close();
        return true;
    }

    private static ListView CreateList() => new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        HideSelection = false, MultiSelect = false };

    private static GroupBox CreateColumn(string title, Control list)
    {
        var group = new GroupBox { Text = title, Dock = DockStyle.Fill, Padding = new Padding(8) };
        group.Controls.Add(list);
        return group;
    }
}
