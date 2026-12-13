namespace Mobius;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--apply-update", ..])
        {
            PortableUpdate.RunHelper(args);
            return;
        }
        using var instance = new Mutex(false, @"Local\Jjssoft.Mobius.Windows", out bool first);
        if (!first) return;

        ApplicationConfiguration.Initialize();
        using var context = new TrayContext();
        if (args is ["--updated", var job, "--ready"])
            PortableUpdate.SignalOnFirstIdle(job);
        else if (args is ["--updated", var restoredJob])
            PortableUpdate.CleanHelper(restoredJob);
        Application.Run(context);
    }
}

internal sealed class TrayContext : ApplicationContext
{
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon tray;
    private readonly Icon icon;
    private readonly ProfileWindow window;
    private readonly AutoSwitchController automation = new();
    private readonly UpdateController updates;
    private bool disposed;

    public TrayContext()
    {
        using var stream = typeof(TrayContext).Assembly.GetManifestResourceStream("Mobius.Mobius.ico")!;
        icon = new Icon(stream, SystemInformation.SmallIconSize);
        window = new ProfileWindow(automation, RequestExit) { Icon = icon, OpenUpdates = ShowUpdates };
        // Application.Run would automatically show an assigned MainForm.
        window.FormClosed += (_, _) => ExitThread();
        // Receive session shutdown messages even before the first tray click.
        _ = window.Handle;
        Point anchor = default;
        menu.Opening += (_, _) => anchor = Cursor.Position;
        menu.Items.Add("&Open Mobius", null, (_, _) => window.Open(anchor));
        menu.Items.Add("&Automatic switching…", null, (_, _) => window.ShowAutomation());
        menu.Items.Add("Check for &Updates…", null, (_, _) => ShowUpdates());
        foreach (var provider in Enum.GetValues<Provider>())
        {
            var choices = new ToolStripMenuItem();
            menu.Items.Add(choices);
            menu.Opening += (_, _) => Populate(choices, provider);
        }
        menu.Items.Add("E&xit", null, (_, _) => RequestExit());
        tray = new NotifyIcon { Icon = icon, Text = "Mobius", ContextMenuStrip = menu, Visible = true };
        updates = new UpdateController(tray, ExitThread);
        tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) window.Open(Cursor.Position, toggle: true);
        };
    }

    internal void ShowUpdates() => updates.Show();

    private void RequestExit() => updates.RequestExit();

    private void Populate(ToolStripMenuItem choices, Provider provider)
    {
        while (choices.DropDownItems.Count > 0) choices.DropDownItems[0].Dispose();
        try
        {
            var profiles = Profile.Load().Where(p => p.Provider == provider).ToList();
            var status = WindowsDefaults.For(provider).Status(profiles);
            choices.Text = $"{provider} Windows default · {status.Label.Replace("&", "&&")}";
            choices.DropDownItems.Add("Manual changes disable automatic switching").Enabled = false;
            choices.DropDownItems.Add("Fresh terminals · includes settings and history").Enabled = false;
            foreach (var profile in profiles)
                choices.DropDownItems.Add(new ToolStripMenuItem(profile.Name.Replace("&", "&&"), null,
                    (_, _) => window.ChangeDefault(provider, profile))
                    { Checked = profile == status.Active, Enabled = profile != status.Active });
            choices.DropDownItems.Add(new ToolStripSeparator());
            choices.DropDownItems.Add("Restore previous default", null,
                (_, _) => window.ChangeDefault(provider, null)).Enabled = status.CanRestore;
            choices.Enabled = true;
        }
        catch (Exception)
        {
            choices.Text = $"{provider} Windows default unavailable";
            choices.Enabled = false;
        }
    }

    protected override void ExitThreadCore()
    {
        automation.Dispose();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposed) return;
        if (disposing)
        {
            disposed = true;
            updates.Dispose();
            automation.Dispose();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
            window.Dispose();
            icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
