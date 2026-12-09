using System;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace NetBridge.Services;

public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Drawing.Icon _green = MakeIcon(Drawing.Color.FromArgb(0, 230, 118));
    private readonly Drawing.Icon _red = MakeIcon(Drawing.Color.FromArgb(255, 82, 82));
    private readonly Forms.ToolStripMenuItem _show = new();
    private readonly Forms.ToolStripMenuItem _toggle = new();
    private readonly Forms.ToolStripMenuItem _exit = new();
    private bool _active;

    public event Action? ShowRequested;
    public event Action? ToggleRequested;
    public event Action? ExitRequested;
    public Func<bool, string>? ToggleText { get; set; }

    public TrayService()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(_show);
        menu.Items.Add(_toggle);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_exit);
        menu.Opening += (_, _) => RefreshText();
        _show.Click += (_, _) => ShowRequested?.Invoke();
        _toggle.Click += (_, _) => ToggleRequested?.Invoke();
        _exit.Click += (_, _) => ExitRequested?.Invoke();

        _icon = new Forms.NotifyIcon { Icon = _red, Text = "NetBridge by imonz", Visible = true, ContextMenuStrip = menu };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowRequested?.Invoke(); };
        RefreshText();
    }

    public Func<string>? ShowLabel { get; set; }
    public Func<string>? ExitLabel { get; set; }

    private void RefreshText()
    {
        _show.Text = ShowLabel?.Invoke() ?? "Show NetBridge";
        _exit.Text = ExitLabel?.Invoke() ?? "Exit";
        _toggle.Text = ToggleText?.Invoke(_active) ?? (_active ? "Stop sharing" : "Start sharing");
    }

    public void SetActive(bool active)
    {
        _active = active;
        _icon.Icon = active ? _green : _red;
        RefreshText();
    }

    public void SetTooltip(string text) => _icon.Text = text.Length > 63 ? text[..63] : text;

    public void Notify(string title, string message)
        => _icon.ShowBalloonTip(3000, title, message, Forms.ToolTipIcon.Info);

    private static Drawing.Icon MakeIcon(Drawing.Color color)
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var fill = new Drawing.SolidBrush(color);
            g.FillEllipse(fill, 2, 2, 28, 28);
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(230, 13, 17, 23), 3f);
            g.DrawArc(pen, 7, 11, 18, 14, 190, 160);
            using var dot = new Drawing.SolidBrush(Drawing.Color.FromArgb(230, 13, 17, 23));
            g.FillEllipse(dot, 6, 17, 5, 5);
            g.FillEllipse(dot, 21, 17, 5, 5);
        }
        IntPtr h = bmp.GetHicon();
        var icon = (Drawing.Icon)Drawing.Icon.FromHandle(h).Clone();
        NativeMethods.DestroyIcon(h);
        return icon;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _green.Dispose();
        _red.Dispose();
    }
}
