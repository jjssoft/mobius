namespace Mobius;

internal sealed class AutoSwitchWindow : Form
{
    private readonly AutoSwitchController controller;
    private readonly ComboBox provider = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly ComboBox primary = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330, DisplayMember = "Name" };
    private readonly CheckedListBox order = new()
    {
        DisplayMember = "Name", Width = 450, Height = 118, CheckOnClick = true, HorizontalScrollbar = true
    };
    private readonly Label instructions = Note();
    private readonly Label status = Note();
    private readonly Button install = new() { AutoSize = true, Text = "Install recorder" };
    private readonly Button remove = new() { AutoSize = true, Text = "Remove recorder" };
    private readonly ComboBox recording = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220, DisplayMember = "Name" };
    private readonly FlowLayoutPanel recorder;
    private List<Profile> profiles = [];
    private Guid? revision;
    private Provider Kind => (Provider)provider.SelectedItem!;

    public AutoSwitchWindow(AutoSwitchController controller, Provider initial)
    {
        this.controller = controller;
        Text = "Automatic switching";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(564, 562);
        AutoScroll = true;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        var panel = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12)
        };
        Controls.Add(panel);
        var up = new Button { Text = "Up" };
        var down = new Button { Text = "Down" };
        var enable = new Button { AutoSize = true, Text = "Save and enable" };
        var disable = new Button { AutoSize = true, Text = "Disable" };
        var reload = new Button { AutoSize = true, Text = "Reload" };
        recorder = Row(recording, install, remove);
        provider.Items.AddRange(Enum.GetValues<Provider>().Cast<object>().ToArray());
        provider.SelectedItem = initial;
        provider.AccessibleName = "Provider";
        primary.AccessibleName = "Primary";
        order.AccessibleName = "Ordered fallbacks";
        recording.AccessibleName = "Claude recorder profile";
        panel.Controls.AddRange([
            Note("Provider and primary · first set this primary as the Windows default in Mobius."),
            Row(provider, primary),
            Note("Check fallbacks in priority order. At 100%, use the first with recent capacity."),
            Row(order, new FlowLayoutPanel { Width = 80, Height = 90, Controls = { up, down } }),
            Note("Only fresh sessions inherit changes. Manual defaults and restores disable this rule. Disabling keeps the current Windows default."),
            instructions, recorder, Row(enable, disable, reload), status
        ]);
        provider.SelectedIndexChanged += (_, _) => Reload();
        primary.SelectedIndexChanged += (_, _) => PopulateFallbacks(SelectedFallbacks());
        up.Click += (_, _) => MoveItem(-1);
        down.Click += (_, _) => MoveItem(1);
        reload.Click += (_, _) => Reload();
        enable.Click += (_, _) => Save(true);
        disable.Click += (_, _) => Save(false);
        install.Click += (_, _) => ConfigureRecorder(true);
        remove.Click += (_, _) => ConfigureRecorder(false);
        controller.Updated += RefreshStatus;
        FormClosed += (_, _) => controller.Updated -= RefreshStatus;
        Reload();
    }

    private static Label Note(string text = "") => new()
    {
        AutoSize = true, MaximumSize = new Size(515, 0), Text = text, UseMnemonic = false, Margin = new Padding(4, 6, 4, 6)
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
        panel.Controls.AddRange(controls);
        return panel;
    }

    public void SelectProvider(Provider kind, Profile? chosen)
    {
        if (Kind != kind) provider.SelectedItem = kind;
        else if (chosen != null && !primary.Items.Contains(chosen)) Reload();
        if (chosen != null && primary.Items.Contains(chosen)) primary.SelectedItem = chosen;
    }

    private void RefreshStatus() => status.Text = controller.Status(Kind);

    private void Reload()
    {
        revision = null;
        primary.Items.Clear();
        recording.Items.Clear();
        order.Items.Clear();
        recorder.Visible = Kind == Provider.Claude;
        instructions.Text = Kind == Provider.Claude
            ? "Install separately for each profile, then run Claude in each to get recent usage. Custom statusLine entries are preserved. Versions without usage cannot supply samples. Recording continues until removed."
            : "While enabled, Mobius checks Codex app-server about every two minutes. Check sign-in and CLI support if usage is missing.";
        try
        {
            profiles = Profile.Load().Where(p => p.Provider == Kind).ToList();
            var rule = AutoSwitchController.Rules(Kind).Load();
            revision = rule?.Revision;
            primary.Items.AddRange(profiles.ToArray());
            recording.Items.AddRange(profiles.ToArray());
            if (profiles.Count > 0)
            {
                recording.SelectedIndex = 0;
                primary.SelectedIndex = Math.Max(0, profiles.FindIndex(p => p.Id == rule?.Primary));
            }
            PopulateFallbacks(rule?.Fallbacks ?? []);
            RefreshStatus();
        }
        catch { status.Text = "Cannot load profiles or rule. Check files and permissions, or disable to reset the rule."; }
    }

    private Guid[] SelectedFallbacks() => order.CheckedItems.Cast<Profile>().Select(p => p.Id).ToArray();

    private void PopulateFallbacks(Guid[] selected)
    {
        order.Items.Clear();
        var priority = selected.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        foreach (var p in profiles.Where(p => p != (Profile?)primary.SelectedItem)
                     .OrderBy(p => priority.GetValueOrDefault(p.Id, int.MaxValue)))
            order.Items.Add(p, selected.Contains(p.Id));
    }

    private void MoveItem(int delta)
    {
        int i = order.SelectedIndex, j = i + delta;
        if (i < 0 || j < 0 || j >= order.Items.Count) return;
        var item = order.Items[i];
        bool check = order.GetItemChecked(i);
        order.Items.RemoveAt(i);
        order.Items.Insert(j, item);
        order.SetItemChecked(j, check);
        order.SelectedIndex = j;
    }

    private void Save(bool enable)
    {
        try
        {
            using (WindowsDefaults.Lock())
            {
                var rules = AutoSwitchController.Rules(Kind);
                if (!enable) rules.Disable();
                else if (primary.SelectedItem is Profile chosen)
                    rules.Enable(revision, chosen.Id, SelectedFallbacks(), Profile.Load(), WindowsDefaults.For(Kind));
                else throw new InvalidOperationException("Add at least two profiles and reload.");
            }
            controller.Changed(Kind);
            Reload();
        }
        catch (InvalidOperationException error) { MessageBox.Show(this, error.Message, Text); }
        catch { MessageBox.Show(this, "Cannot save rule. Check permissions, reload and retry.", Text); }
    }

    private void ConfigureRecorder(bool add)
    {
        if (recording.SelectedItem is not Profile chosen) return;
        try
        {
            using (WindowsDefaults.Lock())
            {
                if (!Profile.Load().Contains(chosen)) throw new IOException();
                if (add) ClaudeUsage.Install(chosen);
                else ClaudeUsage.Remove(chosen);
            }
            MessageBox.Show(this, add ? "Recorder installed. Restart Claude and use this profile." :
                "Mobius recorder removed if present. Restart Claude.", Text);
        }
        catch
        {
            MessageBox.Show(this, "Check this profile's settings.json and permissions. A custom statusLine blocks installation. Reload and retry.", Text);
        }
    }
}
