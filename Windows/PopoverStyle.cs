using System.Drawing.Drawing2D;
using System.Globalization;
using Microsoft.Win32;

namespace Mobius;

internal sealed class PopoverStyle(bool dark, bool contrast)
{
    private Color Tone(int light, int night, Color system) =>
        contrast ? system : Color.FromArgb(unchecked((int)0xff000000) | (dark ? night : light));

    public Color Surface => Tone(0xb3b3b3, 0x222326, SystemColors.Window);
    public Color Ink => Tone(0x191b20, 0xf5f6f8, SystemColors.WindowText);
    public Color Muted => Tone(0x33373d, 0xb6bbc4, SystemColors.WindowText);
    public Color Accent => Tone(0x004585, 0x63aeff, SystemColors.Highlight);
    private Color Blue => Tone(0x58a7ff, 0x63aeff, SystemColors.Highlight);
    public Color Line => Tone(0x999da1, 0x47494f, SystemColors.WindowText);
    private Color Track => Tone(0xaaaaaa, 0x37393f, SystemColors.Window);
    private Color Paper => Tone(0xffffff, 0x383b40, SystemColors.Window);
    private Color Highlight => Tone(0xdcecff, 0x243e59, SystemColors.Window);
    private Color OnAccent => contrast ? SystemColors.HighlightText : Color.White;

    public static PopoverStyle Current()
    {
        bool dark = false;
        try
        {
            dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        }
        catch (Exception) { /* Personalization may be restricted. */ }
        return new(dark, SystemInformation.HighContrast);
    }

    public static GraphicsState BeginButtonPaint(Graphics g, ButtonBase button, float scale)
    {
        // ButtonBase is opaque. Cover the clipped client pixels, including rounded
        // corners, before switching to logical coordinates for the foreground.
        using var brush = new SolidBrush(button.BackColor);
        g.FillRectangle(brush, button.ClientRectangle);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(scale, scale);
        return state;
    }

    public static GraphicsPath Round(float x, float y, float width, float height, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(width, height));
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void Box(Graphics g, Color color, float x, float y, float w, float h, float radius, Color? edge = null)
    {
        using var shape = Round(x, y, w, h, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, shape);
        if (edge is Color stroke)
        {
            using var pen = new Pen(stroke);
            g.DrawPath(pen, shape);
        }
    }

    public static float Label(Graphics g, string text, Color color, float size, float x, float y, float width,
        bool bold = false, StringAlignment align = StringAlignment.Near, string family = "Segoe UI")
    {
        using var font = new Font(family, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter, Alignment = align, LineAlignment = StringAlignment.Center
        };
        g.DrawString(text, font, brush, new RectangleF(x, y - 11, Math.Max(1, width), 22), format);
        return Math.Min(width, g.MeasureString(text, font, int.MaxValue, format).Width);
    }

    public void Header(Graphics g, float w, bool showTabs)
    {
        using var pen = new Pen(Blue, 2);
        g.DrawBeziers(pen, new PointF[] { new(23,22), new(12,8), new(12,36), new(23,22),
            new(34,8), new(34,36), new(23,22) });
        Label(g, "Mobius", Ink, 15, 41, 22, 100, true);
        if (showTabs) Box(g, Track, 14, 41, w - 28, 30, 15, contrast ? Ink : null);
    }

    public void Tab(Graphics g, float w, string name, int count, bool selected, bool hover, int offset, int total)
    {
        Box(g, Track, -offset, -2, total, 30, 15, contrast ? Ink : null);
        if (selected || hover)
            Box(g, selected ? Paper : Surface, 1, 1, w - 2, 24, 12, selected ? Line : null);
        Label(g, $"{name}  {count}", selected ? Ink : Muted, 12, 0, 13, w, selected, StringAlignment.Center);
    }

    public void Section(Graphics g, float w, Provider provider, bool enabled, bool section)
    {
        if (section)
        {
            Label(g, provider == Provider.Claude ? "C L A U D E" : "C O D E X", Ink, 10, 2, 16, 70, true);
            using var line = new Pen(Line);
            g.DrawLine(line, 72, 16, w - 216, 16);
        }
        Label(g, $"{(provider == Provider.Claude ? "Claude Code" : "Codex")} CLI auto switch",
            Ink, 11, w - 214, 16, 170, false, StringAlignment.Far);
        Box(g, enabled ? Tone(0x0074dc, 0x63aeff, SystemColors.Highlight) : Line, w - 36, 8, 36, 16, 8);
        Box(g, enabled ? OnAccent : Paper, w - (enabled ? 21 : 35), 9, 20, 14, 7);
    }

    public void Card(Graphics g, float w, float h, AccountCard card, bool hover, bool menu)
    {
        Box(g, card.Active ? Tone(0xdde1e3, 0x383b40, SystemColors.Window) : Tone(0xc4c7ca, 0x303135, SystemColors.Window),
            1, 1, w - 2, h - 2, 12, card.Active ? Blue : contrast ? Ink : null);
        float mid = h / 2;
        if (menu)
        {
            if (hover) Box(g, Highlight, w - 35, mid - 13, 26, 26, 13);
            Label(g, "•••", Ink, 10, w - 40, mid, 36, false, StringAlignment.Center);
            return;
        }
        Color avatar = card.Active || hover ? Accent : Muted;
        using var ring = new Pen(card.Active || hover ? Blue : Line, 2);
        g.DrawEllipse(ring, 13, mid - 17, 34, 34);
        Label(g, StringInfo.GetNextTextElement(card.Profile.Name.Trim()).ToUpperInvariant(),
            avatar, 15, 15, mid, 30, true, StringAlignment.Center);
        if (card.Active)
        {
            Box(g, Blue, w - 62, mid - 8, 16, 16, 8);
            using var tick = new Pen(OnAccent, 1.6f);
            g.DrawLines(tick, new PointF[] { new(w - 58, mid), new(w - 55, mid + 3), new(w - 50, mid - 4) });
        }
        float space = w - 128;
        g.TranslateTransform(0, card.Rows.Length == 0 ? 5 : 4);
        float name = Label(g, card.Profile.Name.ReplaceLineEndings(" "), Ink, 14, 58, 19, space - (card.Primary ? 64 : 0), true);
        if (card.Primary)
        {
            Box(g, Highlight, 65 + name, 12, 55, 15, 7);
            Label(g, "PRIMARY", Accent, 9, 65 + name, 19, 55, true, StringAlignment.Center);
        }
        Label(g, card.Detail, Muted, 11, 58, 37, space);
        int y = 56;
        if (card.Rows.Length == 0) Label(g, card.Hint, Muted, 11, 58, y, space);
        foreach (var row in card.Rows)
        {
            Color color = row.Used >= 85 ? Tone(0x8a170e, 0xff887e, Ink)
                : row.Used >= 60 ? Tone(0x803400, 0xffae59, Ink) : contrast ? Ink : Accent;
            Color fill = row.Used >= 85 ? Tone(0xd03127, 0xff887e, Ink)
                : row.Used >= 60 ? Tone(0xdb6b00, 0xffae59, Ink) : contrast ? Ink : Blue;
            Label(g, row.Label, Muted, 11, 58, y, 58);
            float bar = Math.Max(10, space - 204);
            Box(g, Tone(0xb5b9bc, 0x47494f, SystemColors.Window), 119, y - 2, bar, 5, 3, contrast ? Ink : null);
            if (row.Used > 0) Box(g, fill, 119, y - 2, Math.Max(3, bar * (float)row.Used / 100), 5, 3);
            Label(g, row.Percent, color, 11, 119 + bar, y, 42, true, StringAlignment.Far);
            Label(g, row.Reset, Muted, 11, 167 + bar, y, 101);
            y += 18;
        }
    }
}

// Keep native button and checkbox navigation, accessibility and invocation.
internal sealed class PopoverButton : Button
{
    internal required Action<Graphics, float, float, bool> Draw;
    private bool hover;
    internal Action? ShowActions;
    internal Action<Point>? Dropped;
    private Rectangle dragThreshold;
    private bool dragging;

    protected override void WndProc(ref Message m)
    {
        // WM_CONTEXTMENU covers right-click, Shift+F10 and the Menu key.
        if (m.Msg == 0x007B && ShowActions != null) ShowActions();
        else base.WndProc(ref m);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && Dropped != null)
        {
            var size = SystemInformation.DragSize;
            dragThreshold = new Rectangle(e.X - size.Width / 2, e.Y - size.Height / 2, size.Width, size.Height);
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Capture && e.Button == MouseButtons.Left && !dragThreshold.IsEmpty && !dragThreshold.Contains(e.Location))
        {
            dragging = true;
            Cursor = Cursors.SizeNS;
        }
        base.OnMouseMove(e);
    }

    protected override void OnClick(EventArgs e)
    {
        if (!dragging) base.OnClick(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool drop = dragging && e.Button == MouseButtons.Left;
        base.OnMouseUp(e);
        if (drop) Dropped?.Invoke(PointToScreen(e.Location));
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture)
        {
            dragging = false;
            dragThreshold = Rectangle.Empty;
            Cursor = Cursors.Hand;
        }
        base.OnMouseCaptureChanged(e);
    }

    public PopoverButton()
    {
        FlatStyle = FlatStyle.Flat;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; base.OnMouseLeave(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        float scale = DeviceDpi / 96f;
        var state = PopoverStyle.BeginButtonPaint(e.Graphics, this, scale);
        try { Draw(e.Graphics, Width / scale, Height / scale, hover); }
        finally { e.Graphics.Restore(state); }
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -4, -4), ForeColor, BackColor);
    }
}

internal sealed class ProviderSwitch : CheckBox
{
    private readonly Provider kind;
    private readonly PopoverStyle style;
    private readonly bool section;

    public ProviderSwitch(Provider kind, PopoverStyle style, bool section)
    {
        this.kind = kind;
        this.style = style;
        this.section = section;
        FlatStyle = FlatStyle.Flat;
        DoubleBuffered = true;
        BackColor = style.Surface;
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Enter) return base.ProcessDialogKey(keyData);
        OnClick(EventArgs.Empty);
        return true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float scale = DeviceDpi / 96f;
        var state = PopoverStyle.BeginButtonPaint(e.Graphics, this, scale);
        try { style.Section(e.Graphics, Width / scale, kind, Checked, section); }
        finally { e.Graphics.Restore(state); }
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -2, -2), ForeColor, BackColor);
    }
}
