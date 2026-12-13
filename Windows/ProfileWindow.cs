using System.ComponentModel;
using System.Drawing.Drawing2D;
using static Mobius.PopoverStyle;

namespace Mobius;

internal sealed class ProfileWindow : Form
{
    private readonly AutoSwitchController automation;
    private readonly Func<PopoverData> load;
    private readonly Action exit;
    private readonly ToolTip tips = new();
    private readonly System.Windows.Forms.Timer clock = new() { Interval = 15000 };
    private readonly Panel body = new() { AutoScroll = true, TabIndex = 4 };
    private readonly ContextMenuStrip menu = new();
    private AutoSwitchWindow? settings;
    private PopoverStyle style = PopoverStyle.Current();
    private PopoverData data = new([], []);
    private Provider? filter;
    private bool showTabs;
    private Point anchor;
    private bool busy;
    private long dismissed;
    private Point dismissalPoint;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Action? OpenUpdates { get; init; }

    public ProfileWindow(AutoSwitchController automation, Action exit, Func<PopoverData>? load = null)
    {
        this.automation = automation;
        this.load = load ?? (() => PopoverData.Load(automation));
        this.exit = exit;
        Text = "Mobius";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        Controls.Add(body);
        automation.Updated += RefreshVisible;
        clock.Tick += (_, _) => RefreshVisible();
        VisibleChanged += (_, _) => clock.Enabled = Visible;
        DpiChanged += (_, _) => BeginInvoke(() => { if (Visible) Render(); });
        menu.Closed += (_, _) => BeginInvoke(DismissIfInactive);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            automation.Updated -= RefreshVisible;
            clock.Dispose();
            tips.Dispose();
            menu.Dispose();
            settings?.Dispose();
        }
        base.Dispose(disposing);
    }

    private void RefreshVisible()
    {
        if (Visible && !busy && !menu.Visible && MouseButtons == MouseButtons.None) Reload(onlyChanges: true);
    }

    public void Open(Point point, bool toggle = false)
    {
        if (busy) return;
        // The shell can deactivate us on mouse-down before NotifyIcon sends the click.
        if (toggle && (Visible || (dismissed != 0 && Environment.TickCount64 - dismissed < SystemInformation.DoubleClickTime &&
            Math.Abs(point.X - dismissalPoint.X) < 8 && Math.Abs(point.Y - dismissalPoint.Y) < 8)))
        {
            dismissed = 0;
            Hide();
            return;
        }
        anchor = point;
        Location = Screen.FromPoint(point).WorkingArea.Location;
        if (!Reload()) return;
        Show();
        Activate();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!busy && !menu.Visible && Visible)
        {
            dismissed = Environment.TickCount64;
            dismissalPoint = Cursor.Position;
            Hide();
        }
    }

    private void DismissIfInactive()
    {
        if (!IsDisposed && Visible && !busy && !menu.Visible && ActiveForm != this) Hide();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape || menu.Visible) return base.ProcessCmdKey(ref msg, keyData);
        Hide();
        return true;
    }

    private int Px(int dip) => (int)Math.Round(dip * DeviceDpi / 96d);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
        float w = Width * 96f / DeviceDpi, h = Height * 96f / DeviceDpi;
        Box(g, style.Surface, .5f, .5f, w - 1, h - 1, 15, style.Line);
        style.Header(g, w, showTabs);
    }

    private bool Reload(bool onlyChanges = false)
    {
        try
        {
            var next = load();
            bool unchanged = onlyChanges && data.SameView(next);
            data = next;
            if (unchanged) return true;
        }
        catch (Exception error)
        {
            Hide();
            Report("Cannot load profiles. The saved list was left unchanged.", error);
            return false;
        }
        Render();
        return true;
    }

    private void Render(bool reset = false)
    {
        var pools = data.Groups.Where(g => g.Cards.Length > 0).ToArray();
        showTabs = pools.Length > 1;
        if (!showTabs || !pools.Any(g => g.Kind == filter)) filter = null;
        var groups = pools.Where(g => filter == null || g.Kind == filter).ToArray();
        int bodyTop = showTabs ? (filter == null ? 73 : 79) : 45;
        int content = groups.Length == 0 ? 64 : groups.Sum(g => g.CardsHeight + (groups.Length > 1 ? 32 : 0));
        var area = Screen.FromPoint(anchor).WorkingArea;
        int width = Math.Min(Px(430), area.Width);
        int height = Math.Min(Px(bodyTop + content + 48), area.Height);
        int x = Math.Clamp(anchor.X - width / 2, area.Left, area.Right - width);
        int y = anchor.Y < area.Top + area.Height / 2 ? anchor.Y + Px(8) : anchor.Y - height - Px(8);
        int scroll = reset ? 0 : -body.AutoScrollPosition.Y;
        string? focus = ActiveControl?.Name;
        SuspendLayout();
        body.SuspendLayout();
        tips.RemoveAll();
        while (body.Controls.Count > 0) body.Controls[0].Dispose();
        foreach (var child in Controls.Cast<Control>().Where(c => c != body).ToArray()) child.Dispose();
        Bounds = new Rectangle(x, Math.Clamp(y, area.Top, area.Bottom - height), width, height);
        using var path = Round(0, 0, Width, Height, Px(15));
        Region = new Region(path);
        style = PopoverStyle.Current();
        BackColor = style.Surface;
        body.BackColor = style.Surface;
        ForeColor = style.Ink;
        int w = (int)Math.Round(Width * 96d / DeviceDpi);
        if (groups.Length == 1) AddSwitch(groups[0], this, w - 234, 6, 220);
        Provider?[] tabs = showTabs ? [null, Provider.Claude, Provider.Codex] : [];
        for (int i = 0; i < tabs.Length; i++)
        {
            var tab = tabs[i];
            string name = tab?.ToString() ?? "All";
            int count = data.Profiles.Count(p => tab == null || p.Provider == tab);
            int left = 17 + i * (w - 34) / 3;
            var button = ActionButton(this, "tab" + name, $"{name} ({count})", left, 43, (w - 34) / 3, 26,
                (g, width, _, hover) => style.Tab(g, width, name, count, tab == filter, hover, left - 14, w - 28),
                () => { filter = tab; Render(true); });
            button.TabIndex = i + 1;
            button.AccessibleDescription = tab == filter ? "Selected" : null;
        }

        body.AutoScrollPosition = Point.Empty;
        body.Bounds = new Rectangle(Px(14), Px(bodyTop), Width - 2 * Px(14), Height - Px(bodyTop + 48));
        int available = body.Width;
        if (Px(content) > body.Height) available -= SystemInformation.VerticalScrollBarWidth;
        int inner = (int)Math.Floor(available * 96d / DeviceDpi);
        int top = 0;
        if (groups.Length == 0)
            body.Controls.Add(new Label { Text = "No accounts yet. Add an account to get started.",
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter });
        foreach (var group in groups)
        {
            if (groups.Length > 1)
            {
                AddSwitch(group, body, 0, top, inner);
                top += 32;
            }
            AddSection(group, inner, top);
            top += group.CardsHeight;
        }
        int footer = (int)Math.Round(Height * 96d / DeviceDpi) - 41;
        ActionButton(this, "add", "Add account", 12, footer, 120, 32, (g, _, _, hover) =>
        {
            Box(g, hover ? style.Accent : style.Ink, 4, 10, 12, 12, 6);
            Label(g, "+", style.Surface, 12, 4, 15, 12, true, StringAlignment.Center);
            Label(g, "Add account", style.Ink, 12, 23, 16, 95);
        }, AddProfile).TabIndex = 5;
        ActionButton(this, "gear", "Settings and Windows defaults", w - 80, footer, 32, 32,
            (g, _, _, hover) => Label(g, "\uE713", hover ? style.Accent : style.Ink, 15, 0, 16, 32,
                false, StringAlignment.Center, "Segoe MDL2 Assets"), SettingsMenu).TabIndex = 6;
        ActionButton(this, "exit", "Exit Mobius", w - 44, footer, 32, 32,
            (g, _, _, hover) => Label(g, "\uE7E8", hover ? style.Accent : style.Ink, 15, 0, 16, 32,
                false, StringAlignment.Center, "Segoe MDL2 Assets"), exit).TabIndex = 7;
        body.ResumeLayout(true);
        ResumeLayout(true);
        body.AutoScrollPosition = new Point(0, scroll);
        if (!string.IsNullOrEmpty(focus)) Controls.Find(focus, true).FirstOrDefault()?.Focus();
        Invalidate(true);
    }

    private PopoverButton ActionButton(Control parent, string key, string title, int x, int y, int width, int height,
        Action<Graphics, float, float, bool> draw, Action click)
    {
        var button = new PopoverButton
        {
            Name = key, AccessibleName = title, Draw = draw, TabIndex = parent.Controls.Count,
            BackColor = style.Surface,
            Bounds = new Rectangle(Px(x), Px(y), Px(x + width) - Px(x), Px(y + height) - Px(y))
        };
        button.Click += (_, _) => click();
        tips.SetToolTip(button, title);
        parent.Controls.Add(button);
        return button;
    }

    private void AddSwitch(AccountGroup group, Control parent, int x, int top, int width)
    {
        var toggle = new ProviderSwitch(group.Kind, style, parent == body)
        {
            Name = "auto" + group.Kind, AccessibleName = $"{group.Kind} automatic switching",
            AutoCheck = false, Checked = group.Enabled, Cursor = Cursors.Hand, TabIndex = parent == body ? body.Controls.Count : 0,
            Bounds = new Rectangle(Px(x), Px(top), Px(width), Px(32))
        };
        toggle.Click += (_, _) => Toggle(group);
        tips.SetToolTip(toggle, group.Enabled ? "Disable automatic switching" : "Resume or configure automatic switching");
        parent.Controls.Add(toggle);
    }

    private void AddSection(AccountGroup group, int width, int top)
    {
        foreach (var card in group.Cards)
        {
            var p = card.Profile;
            int index = group.Rule == null || card.Primary ? -1 : Array.IndexOf(group.Rule.Fallbacks, p.Id);
            int inset = index >= 0 ? 8 : 0;
            int span = width - 2 * inset;
            string title = card.Active ? $"{p.Name} · Windows default" : $"Set {p.Name} as Windows default";
            if (!card.Active && group.Enabled) title += " · disables automatic switching";
            var button = ActionButton(body, p.Id.ToString(), title, inset, top, span - 40, card.Height,
                (g, w, h, hover) => style.Card(g, w + 40, h, card, hover, false),
                () => { if (card.Active) AccountMenu(group, card, index); else ChangeDefault(group.Kind, p); });
            button.AccessibleDescription = (card.Primary ? "Primary. " : index >= 0 ? $"Fallback {index + 1}. " : "") +
                card.Detail + " " + (card.Rows.Length == 0 ? card.Hint :
                string.Join(", ", card.Rows.Select(r => $"{r.Label} {r.Percent} {r.Reset}")));
            var more = ActionButton(body, "menu" + p.Id, $"Actions for {p.Name}", inset + span - 40, top, 40, card.Height,
                (g, w, h, hover) =>
                {
                    g.TranslateTransform(w - span, 0);
                    style.Card(g, span, h, card, hover, true);
                }, () => AccountMenu(group, card, index));
            button.ShowActions = more.ShowActions = () => AccountMenu(group, card, index);
            if (index >= 0 && group.Rule!.Fallbacks.Length > 1)
            {
                button.Dropped = point =>
                {
                    var hit = body.GetChildAtPoint(body.PointToClient(point));
                    foreach (var id in group.Rule.Fallbacks)
                    {
                        if (id == p.Id || (hit?.Name != id.ToString() && hit?.Name != "menu" + id)) continue;
                        // Finish mouse capture before replacing the source button.
                        BeginInvoke(() => MoveFallback(group, p.Id, id));
                        break;
                    }
                };
            }
            top += card.Height + 6;
        }
    }

    private void ClearMenu()
    {
        while (menu.Items.Count > 0) menu.Items[0].Dispose();
    }

    private void MoveFallback(AccountGroup group, Guid source, Guid target)
    {
        try
        {
            using (WindowsDefaults.Lock())
                AutoSwitchController.Rules(group.Kind).MoveFallback(group.Rule!.Revision, source, target, Profile.Load());
            automation.Changed(group.Kind);
        }
        catch (Exception error) { Report("Cannot reorder fallbacks.", error); }
        if (Visible) BeginInvoke(RefreshVisible);
    }

    private void AccountMenu(AccountGroup group, AccountCard card, int index)
    {
        var p = card.Profile;
        ClearMenu();
        menu.Items.Add("&Sign in", null, (_, _) => Run(p, true));
        menu.Items.Add("&Launch CLI", null, (_, _) => Run(p, false));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Set as Windows &default", null, (_, _) => ChangeDefault(p.Provider, p)).Enabled = !card.Active;
        if (index >= 0 && group.Rule!.Fallbacks is { Length: > 1 } order)
        {
            menu.Items.Add("Move &up", null, (_, _) => MoveFallback(group, p.Id, order[index - 1])).Enabled = index > 0;
            menu.Items.Add("Move do&wn", null, (_, _) => MoveFallback(group, p.Id, order[index + 1])).Enabled = index + 1 < order.Length;
        }
        if (!card.Primary)
            menu.Items.Add("Set as &primary…", null, (_, _) => ShowAutomation(p.Provider, p));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("&Remove…", null, (_, _) => RemoveProfile(p));
        var target = body.Controls["menu" + p.Id]!;
        menu.Show(target, new Point(target.Width, target.Height / 2), ToolStripDropDownDirection.Left);
    }

    private void SettingsMenu()
    {
        ClearMenu();
        menu.Items.Add("&Automatic switching…", null, (_, _) => ShowAutomation());
        menu.Items.Add("&Refresh Usage", null, (_, _) => BeginInvoke(() =>
        {
            try { automation.RefreshUsage(Profile.Load(), manual: true); }
            catch (Exception error) { Report("Cannot refresh usage.", error); return; }
            RefreshVisible();
        }));
        if (OpenUpdates is { } openUpdates)
            menu.Items.Add("Check for &Updates", null, (_, _) =>
            {
                Hide();
                openUpdates();
            });
        foreach (var group in data.Groups)
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add($"{group.Kind} · {group.Status.Replace("&", "&&")}").Enabled = false;
            menu.Items.Add($"Restore previous {group.Kind} default", null,
                (_, _) => ChangeDefault(group.Kind, null)).Enabled = group.Restore;
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Manual changes disable automatic switching").Enabled = false;
        menu.Show(Controls["gear"]!, Point.Empty, ToolStripDropDownDirection.AboveLeft);
    }

    public void ShowAutomation(Provider? provider = null, Profile? primary = null)
    {
        Hide();
        var kind = provider ?? primary?.Provider;
        if (settings == null || settings.IsDisposed)
            settings = new AutoSwitchWindow(automation, kind ?? filter ?? data.Profiles.FirstOrDefault()?.Provider ?? Provider.Claude) { Icon = Icon };
        if (kind.HasValue) settings.SelectProvider(kind.Value, primary);
        settings.Show();
        settings.WindowState = FormWindowState.Normal;
        settings.Activate();
    }

    private void Toggle(AccountGroup group)
    {
        var kind = group.Kind;
        if (!group.Enabled && (group.Rule == null || group.Rule.DefaultChanged))
        {
            ShowAutomation(kind);
            return;
        }
        try
        {
            using (WindowsDefaults.Lock())
            {
                var rules = AutoSwitchController.Rules(kind);
                if (rules.Load()?.Revision != group.Rule!.Revision) throw new InvalidOperationException();
                if (group.Enabled) rules.Disable();
                else rules.Enable(group.Rule.Revision, group.Rule.Primary, group.Rule.Fallbacks,
                    Profile.Load(), WindowsDefaults.For(kind));
            }
            automation.Changed(kind);
        }
        catch (InvalidOperationException) { ShowAutomation(kind); }
        catch (Exception error) { Report("Cannot change automatic switching.", error); }
    }

    public void ChangeDefault(Provider kind, Profile? selected)
    {
        try { WindowsDefaults.Change(kind, selected, AutoSwitchController.Rules(kind).Disable); }
        catch (Exception error) { Report("Check the Windows default before retrying.", error); }
        automation.Changed(kind);
    }

    private void AddProfile()
    {
        using var dialog = new Form
        {
            Text = "Add account", FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false,
            AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96), ClientSize = new Size(346, 132)
        };
        var provider = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Provider",
            Location = new(14, 15), Width = 100 };
        provider.Items.AddRange(Enum.GetValues<Provider>().Cast<object>().ToArray());
        provider.SelectedItem = filter ?? Provider.Claude;
        var name = new TextBox { PlaceholderText = "Display name", AccessibleName = "Display name",
            MaxLength = 80, Location = new(122, 15), Width = 210 };
        var login = new CheckBox { Text = "Open CLI sign-in after adding", AutoSize = true, Location = new(14, 52) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new(164, 88), Size = new(80, 28) };
        var add = new Button { Text = "Add", Enabled = false, Location = new(252, 88), Size = new(80, 28) };
        dialog.Controls.AddRange([provider, name, login, cancel, add]);
        dialog.AcceptButton = add;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = name;
        name.TextChanged += (_, _) => add.Enabled = !string.IsNullOrWhiteSpace(name.Text);
        Profile? added = null;
        add.Click += (_, _) =>
        {
            var p = new Profile(Guid.NewGuid(), name.Text.Trim(), (Provider)provider.SelectedItem!);
            if (data.Profiles.Any(a => a.Provider == p.Provider && a.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(dialog, "Choose a different name for this provider.", Text);
                return;
            }
            try { Profile.Save(data.Profiles, [.. data.Profiles, p]); }
            catch (Exception error) { MessageBox.Show(dialog, error.Message, Text); return; }
            added = p;
            dialog.DialogResult = DialogResult.OK;
        };
        busy = true;
        try { dialog.ShowDialog(this); }
        finally { busy = false; }
        if (added == null) return;
        if (filter != null) filter = added.Provider;
        Reload();
        if (login.Checked) Run(added, true);
    }

    private void RemoveProfile(Profile p)
    {
        busy = true;
        try
        {
            if (MessageBox.Show(this, $"Remove {p} from the list?\n\nProvider files will be kept in " +
                $@"%LOCALAPPDATA%\Mobius\profiles\{p.Id:N} for recovery.", Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Profile.Save(data.Profiles, data.Profiles.Where(item => item != p).ToList());
        }
        catch (Exception error) { Report("Cannot remove profile.", error); }
        finally { busy = false; }
        Reload();
    }

    private void Run(Profile profile, bool signIn)
    {
        try
        {
            profile.Launch(signIn);
            if (signIn && profile.Provider == Provider.Codex) automation.ForgetUsage(profile);
            Hide();
        }
        catch (Exception error) { Report("Cannot start the terminal.", error); }
    }

    private void Report(string message, Exception error)
    {
        busy = true;
        try { MessageBox.Show(Visible ? this : null, $"{message}\n\n{error.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { busy = false; }
    }
}
