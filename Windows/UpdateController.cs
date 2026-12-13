using System.Diagnostics;

namespace Mobius;

internal sealed class UpdateController : IDisposable
{
    private static readonly string Settings = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Mobius", "windows-updates.txt");
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 5000 };
    private readonly NotifyIcon tray;
    private readonly Action exit;
    private readonly Form dialog = new()
    {
        Text = "Mobius updates", StartPosition = FormStartPosition.CenterScreen,
        FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
        AutoScaleMode = AutoScaleMode.Font, ClientSize = new Size(470, 222)
    };
    private readonly Label status = new() { Bounds = new Rectangle(18, 46, 434, 70), UseMnemonic = false };
    private readonly CheckBox automatic = new() { Left = 18, Top = 124, AutoSize = true, Text = "&Check automatically each day" };
    private readonly Button action = new() { Bounds = new Rectangle(134, 169, 210, 35) };
    private readonly Button close = new() { Bounds = new Rectangle(352, 169, 100, 35), Text = "Close" };
    private CancellationTokenSource? busy;
    private WindowsRelease? available;
    private PortableUpdate? ready;
    private DateTime next;
    private bool disposed, restarting, exitRequested;

    internal UpdateController(NotifyIcon tray, Action exit)
    {
        this.tray = tray;
        this.exit = exit;
        dialog.Icon = tray.Icon;
        dialog.Controls.AddRange([new Label { Text = $"Mobius for Windows   •   {WindowsRelease.Current}   •   x64",
            AutoSize = true, Left = 18, Top = 16 }, status, automatic, action, close]);
        dialog.CancelButton = close;
        dialog.FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Dismiss();
            }
        };
        close.Click += (_, _) => Dismiss();
        action.Click += (_, _) => Run(false, true);
        automatic.Checked = true;
        try
        {
            var value = File.ReadAllText(Settings);
            automatic.Checked = value != "off";
            if (long.TryParse(value, out var ticks) && ticks > 0 && ticks <= DateTime.UtcNow.AddDays(1).Ticks)
                next = new DateTime(ticks, DateTimeKind.Utc);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception) { automatic.Checked = false; }
        automatic.CheckedChanged += (_, _) =>
        {
            if (!Save()) MessageBox.Show(dialog, "Cannot save the update preference. It applies only until exit.", dialog.Text);
        };
        tray.BalloonTipClicked += Open;
        timer.Tick += (_, _) =>
        {
            timer.Interval = 3600000;
            if (automatic.Checked && DateTime.UtcNow >= next && !dialog.Visible && ready == null && busy == null)
                Run(true, false);
        };
        timer.Start();
    }

    private bool Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
            File.WriteAllText(Settings, automatic.Checked ? next.Ticks.ToString() : "off");
            return true;
        }
        catch (Exception) { return false; }
    }

    private void Open(object? sender, EventArgs args) => Show();

    internal void Show()
    {
        if (disposed || restarting || exitRequested) return;
        if (!dialog.Visible)
        {
            dialog.Show();
            if (busy == null && available == null) Run(false, false);
        }
        dialog.Activate();
    }

    internal void RequestExit()
    {
        if (disposed || restarting || exitRequested) return;
        exitRequested = true;
        if (busy != null) busy.Cancel();
        else exit();
    }

    private void Dismiss()
    {
        if (restarting) return;
        if (busy != null) { busy.Cancel(); return; }
        dialog.Hide();
        ready?.Dispose();
        ready = null;
        available = null;
    }

    private void Display(string message, string button)
    {
        status.Text = message;
        status.AccessibleName = message;
        action.Text = button;
        action.Enabled = button != "";
        close.Text = button == "" ? "Cancel" : "Close";
    }

    private async void Run(bool background, bool install)
    {
        if (busy != null || restarting || disposed || exitRequested) return;
        using var operation = busy = new CancellationTokenSource();
        var token = operation.Token;
        PortableUpdate? pending = null;
        try
        {
            if (install && available is { } release)
            {
                if (!PortableUpdate.CanInstall)
                {
                    Process.Start(new ProcessStartInfo(release.Page) { UseShellExecute = true });
                    return;
                }
                if (ready != null)
                {
                    Display("Preparing restart…", "");
                    var update = ready;
                    ready = null;
                    await Task.Run(async () =>
                    {
                        using (update) await update.Prepare(release, token);
                    });
                    restarting = true;
                    exit();
                    return;
                }
                Display($"Downloading Windows {release.Version}…", "");
                var progress = new Progress<int>(percent =>
                {
                    if (!disposed && busy == operation && ready == null) status.Text = $"Downloading Windows {release.Version}… {percent}%";
                });
                pending = new PortableUpdate();
                await Task.Run(async () =>
                {
                    try { await pending.Download(release, progress, token); }
                    catch { pending.Dispose(); throw; }
                });
                token.ThrowIfCancellationRequested();
                ready = pending;
                pending = null;
                Display($"Windows {release.Version} verified against GitHub’s SHA-256. Restart to install, or close to discard the download.", "&Install and restart");
                return;
            }

            Display("Checking GitHub Releases…", "");
            next = DateTime.UtcNow.AddDays(1);
            if (automatic.Checked) Save();
            var result = await Task.Run(() => WindowsRelease.Check(token), token);
            token.ThrowIfCancellationRequested();
            if (result == null)
            {
                available = null;
                Display("No newer stable Windows release found.", "&Check again");
                return;
            }
            bool notify = background && !dialog.Visible && result.Version != available?.Version;
            available = result;
            var title = $"Mobius {result.Version} is available.";
            if (PortableUpdate.CanInstall)
                Display($"{title} Download {result.Size / 1048576.0:F1} MB from GitHub. You choose when to restart after verification.", "&Download update");
            else
                Display($"{title} In-place updates require the unelevated portable x64 app with its original filename.", "&Open GitHub release");
            if (notify) tray.ShowBalloonTip(10000, "Mobius update", title + " Click to review.", ToolTipIcon.Info);
        }
        catch (Exception error)
        {
            ready?.Dispose();
            ready = null;
            available = null;
            if (!disposed) Display(operation.IsCancellationRequested ? "Update canceled." :
                error is OperationCanceledException ? "Update timed out. Check your connection." :
                "Update failed. " + error.Message, "&Retry");
        }
        finally
        {
            pending?.Dispose();
            busy = null;
            if (exitRequested && !restarting && !disposed) exit();
        }
    }

    public void Dispose()
    {
        disposed = true;
        timer.Dispose();
        tray.BalloonTipClicked -= Open;
        busy?.Cancel();
        ready?.Dispose();
        dialog.Dispose();
    }
}
