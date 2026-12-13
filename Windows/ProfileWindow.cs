namespace Mobius;

internal sealed class ProfileWindow : Form
{
    private readonly ListBox list = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
    private readonly TextBox name = new() { PlaceholderText = "Display name", MaxLength = 80, Width = 230 };
    private readonly ComboBox provider = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly Button add = new() { Text = "&Add", AutoSize = true, Enabled = false };
    private readonly Button login = new() { Text = "&Sign in", AutoSize = true };
    private readonly Button launch = new() { Text = "&Launch CLI", AutoSize = true };
    private readonly Button remove = new() { Text = "&Remove…", AutoSize = true };
    private readonly Button setDefault = new() { Text = "Set as Windows &default", AutoSize = true };
    private readonly Dictionary<Provider, (Label Status, Button Restore)> defaults = [];
    private List<Profile> profiles = [];

    private readonly AutoSwitchController automation;
    private AutoSwitchWindow? settings;

    public void ShowAutomation()
    {
        if (settings == null || settings.IsDisposed)
            settings = new AutoSwitchWindow(automation, list.SelectedItem is Profile p ? p.Provider : Provider.Claude) { Icon = Icon };
        settings.Show();
        settings.WindowState = FormWindowState.Normal;
        settings.Activate();
    }

    public ProfileWindow(AutoSwitchController automation)
    {
        this.automation = automation;
        automation.Updated += () => { if (Visible) RefreshDefaults(); };
        Text = "Mobius";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(640, 510);
        MinimumSize = new Size(640, 470);
        provider.DataSource = Enum.GetValues<Provider>();

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 9, Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int row in Enumerable.Range(0, layout.RowCount))
            layout.RowStyles.Add(row == 2 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = "Account profiles", AutoSize = true });
        layout.Controls.Add(Row(provider, name, add));
        layout.Controls.Add(list);
        layout.Controls.Add(Row(login, launch, setDefault, remove));
        layout.Controls.Add(new Label { AutoSize = true, Text = "Windows defaults for this user apply to fresh terminals from a refreshed launcher.\nEach CLI home also selects its own settings and history. Restart existing terminals." });
        foreach (var kind in Enum.GetValues<Provider>())
        {
            var restore = new Button { Text = $"Restore previous {kind} default", AutoSize = true };
            var status = new Label { Width = 350, AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
            defaults.Add(kind, (status, restore));
            restore.Click += (_, _) => ChangeDefault(kind, null);
            layout.Controls.Add(Row(restore, status));
        }
        var automatic = new Button { AutoSize = true, Text = "Automatic switching…" };
        automatic.Click += (_, _) => ShowAutomation();
        layout.Controls.Add(Row(automatic, new Label { AutoSize = true, Text = "Manual defaults and restores disable that provider’s rule." }));
        layout.Controls.Add(new Label { Text = "Terminals open in your home folder. Closing this window keeps Mobius in the tray.", AutoSize = true });
        Controls.Add(layout);

        name.AccessibleName = "Display name";
        provider.AccessibleName = "Provider";
        list.AccessibleName = "Account profiles";
        name.TextChanged += (_, _) => add.Enabled = !string.IsNullOrWhiteSpace(name.Text);
        add.Click += (_, _) => AddProfile();
        remove.Click += (_, _) => RemoveProfile();
        list.SelectedIndexChanged += (_, _) => UpdateActions();
        login.Click += (_, _) => Run(true);
        launch.Click += (_, _) => Run(false);
        setDefault.Click += (_, _) =>
        {
            if (list.SelectedItem is Profile selected) ChangeDefault(selected.Provider, selected);
        };
        Activated += (_, _) =>
        {
            try
            {
                var items = Profile.Load();
                if (!profiles.SequenceEqual(items) || list.DataSource is null)
                    Display(items, list.SelectedItem is Profile selected ? Math.Max(0, items.IndexOf(selected)) : 0);
                else RefreshDefaults();
                layout.Enabled = true;
            }
            catch (Exception error)
            {
                if (!layout.Enabled) return;
                layout.Enabled = false;
                Report("Cannot load profiles. The saved list was left unchanged.", error);
            }
        };
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        row.Controls.AddRange(controls);
        return row;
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

    private void UpdateActions() => setDefault.Enabled = login.Enabled = launch.Enabled = remove.Enabled = list.SelectedIndex >= 0;

    private void RefreshDefaults()
    {
        foreach (var (kind, controls) in defaults)
        {
            try
            {
                var status = WindowsDefaults.For(kind).Status(profiles.Where(p => p.Provider == kind));
                controls.Status.Text = $"{kind} · {status.Label}";
                controls.Restore.Enabled = status.CanRestore;
            }
            catch (Exception)
            {
                controls.Status.Text = $"{kind} · Cannot read Windows default";
                controls.Restore.Enabled = false;
            }
        }
    }

    public void ChangeDefault(Provider kind, Profile? selected)
    {
        try { WindowsDefaults.Change(kind, selected, AutoSwitchController.Rules(kind).Disable); }
        catch (Exception error) { Report("Check the Windows default before retrying.", error); }
        automation.Changed(kind);
    }

    private void Display(List<Profile> items, int index)
    {
        profiles = items;
        list.DataSource = items;
        list.SelectedIndex = Math.Min(index, items.Count - 1);
        UpdateActions();
        RefreshDefaults();
    }

    private void AddProfile()
    {
        var profile = new Profile(Guid.NewGuid(), name.Text.Trim(), (Provider)provider.SelectedItem!);
        if (profiles.Any(p => p.Provider == profile.Provider &&
            p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Choose a different name for this provider.", Text);
            return;
        }
        if (Save([.. profiles, profile], profiles.Count)) name.Clear();
    }

    private void RemoveProfile()
    {
        if (list.SelectedItem is not Profile profile) return;
        if (MessageBox.Show(this, $"Remove {profile} from the list?\n\nProvider files will be kept in " +
            $@"%LOCALAPPDATA%\Mobius\profiles\{profile.Id:N} for recovery.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
            != DialogResult.Yes) return;
        Save(profiles.Where(p => p.Id != profile.Id).ToList(), list.SelectedIndex);
    }

    private bool Save(List<Profile> items, int index)
    {
        try { Profile.Save(profiles, items); }
        catch (Exception error) { Report("Cannot save profiles.", error); return false; }
        Display(items, index);
        return true;
    }

    private void Run(bool signIn)
    {
        if (list.SelectedItem is not Profile profile) return;
        try { profile.Launch(signIn); }
        catch (Exception error) { Report("Cannot start the terminal.", error); }
    }

    private void Report(string message, Exception error) =>
        MessageBox.Show(this, $"{message}\n\n{error.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
