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
    private List<Profile> profiles = [];

    public ProfileWindow()
    {
        Text = "Mobius";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(580, 380);
        MinimumSize = new Size(530, 320);
        provider.DataSource = Enum.GetValues<Provider>();

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int row in Enumerable.Range(0, 5))
            layout.RowStyles.Add(row == 2 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = "Account profiles", AutoSize = true });
        layout.Controls.Add(Row(provider, name, add));
        layout.Controls.Add(list);
        layout.Controls.Add(Row(login, launch, remove));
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
        Shown += (_, _) =>
        {
            try { Display(Profile.Load(), 0); }
            catch (Exception error)
            {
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

    private void UpdateActions() => login.Enabled = launch.Enabled = remove.Enabled = list.SelectedIndex >= 0;

    private void Display(List<Profile> items, int index)
    {
        profiles = items;
        list.DataSource = items;
        list.SelectedIndex = Math.Min(index, items.Count - 1);
        UpdateActions();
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
        try { Profile.Save(items); }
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
